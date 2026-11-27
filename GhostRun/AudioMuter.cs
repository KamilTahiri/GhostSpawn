using GhostRun.Native;
using static GhostRun.Native.Win32Audio;

namespace GhostRun;

/// <summary>
/// Mutes the Core Audio sessions of processes inside ghostrun's job, and only those.
///
/// Windows persists a session's mute state per application (the volume mixer remembers it for the
/// executable), so a mute left behind would also silence the user's own copy of that app later
/// (verified: mute + exit or kill, and the next normal start of the exe is muted). Therefore:
///  * the original state of every muted session is restored after the job has been killed: setting
///    the mute on the expired session still updates the persisted value, and no sound can leak since
///    the processes are already gone;
///  * a journal lists apps that are muted but not yet restored. If ghostrun is killed before it can
///    restore (TerminateProcess), the next run treats those apps as originally unmuted and repairs them;
///  * the shared "System Sounds" session (MessageBox/MessageBeep sounds of every app) is never touched.
/// Sessions are found by polling every 50 ms, so a sound that starts in the first few milliseconds of
/// a new session can be audible very briefly.
/// </summary>
internal sealed class AudioMuter
{
    private static readonly Guid EventContext = new("6a1f4c3e-8b7d-4e52-9c0a-2f5d7e9b1c48"); // "ghostrun"
    private const int PollMs = 50;
    private const int DeviceRefreshPolls = 40; // re-enumerate audio endpoints every ~2 s

    private readonly JobObject _job;
    private readonly Action<string>? _log;
    private readonly ManualResetEvent _stop = new(false);
    private readonly Dictionary<string, Muted> _muted = new(); // by session instance id
    private Thread? _thread;
    private bool _systemSoundsNoted;

    private sealed record Muted(ISimpleAudioVolume Volume, uint Pid, string AppKey, bool OriginallyMuted);

    public AudioMuter(JobObject job, Action<string>? log)
    {
        _job = job;
        _log = log;
    }

    public void Start()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "ghostrun-audio" };
        _thread.Start();
    }

    /// <summary>Stops polling and restores every session's original mute state. Call after the job is drained.</summary>
    public void RestoreAndStop()
    {
        if (_thread is null) return;
        _stop.Set();
        if (!_thread.Join(TimeSpan.FromSeconds(5)))
            Console.Error.WriteLine("ghostrun: audio: restore did not finish within 5 s");
        _thread = null;
    }

    private void Run()
    {
        int hr = CoInitializeEx(0, COINIT_MULTITHREADED);
        if (hr < 0) { Console.Error.WriteLine($"ghostrun: audio: CoInitializeEx failed 0x{hr:X8}; audio is NOT muted"); return; }
        try
        {
            IMMDeviceEnumerator? enumerator = null;
            var managers = new List<IAudioSessionManager2>();
            int polls = 0;
            do
            {
                try
                {
                    if (polls++ % DeviceRefreshPolls == 0)
                    {
                        enumerator ??= CreateEnumerator();
                        managers = GetSessionManagers(enumerator);
                    }
                    Poll(managers);
                }
                catch (Exception ex)
                {
                    _log?.Invoke($"audio: poll failed: {ex.Message}");
                }
            } while (!_stop.WaitOne(PollMs));

            Restore();
        }
        finally
        {
            CoUninitialize();
        }
    }

    private static IMMDeviceEnumerator CreateEnumerator()
    {
        int hr = CoCreateInstance(CLSID_MMDeviceEnumerator, 0, CLSCTX_ALL, typeof(IMMDeviceEnumerator).GUID, out nint p);
        if (hr < 0) throw new InvalidOperationException($"CoCreateInstance(MMDeviceEnumerator) failed 0x{hr:X8}");
        return Wrap<IMMDeviceEnumerator>(p);
    }

    /// <summary>One session manager per active playback endpoint (speakers, headset, HDMI, ...).</summary>
    private static List<IAudioSessionManager2> GetSessionManagers(IMMDeviceEnumerator enumerator)
    {
        var list = new List<IAudioSessionManager2>();
        if (enumerator.EnumAudioEndpoints(eRender, DEVICE_STATE_ACTIVE, out var devices) < 0) return list;
        devices.GetCount(out uint count);
        for (uint i = 0; i < count; i++)
        {
            if (devices.Item(i, out var device) < 0) continue;
            if (device.Activate(typeof(IAudioSessionManager2).GUID, CLSCTX_ALL, 0, out nint p) < 0) continue;
            list.Add(Wrap<IAudioSessionManager2>(p));
        }
        return list;
    }

    private void Poll(List<IAudioSessionManager2> managers)
    {
        var pids = new HashSet<uint>(_job.ProcessIds);
        if (pids.Count == 0) return;

        foreach (var manager in managers)
        {
            // A fresh enumerator each time: it is a snapshot and does not show new sessions.
            if (manager.GetSessionEnumerator(out var sessions) < 0) continue;
            sessions.GetCount(out int n);
            for (int i = 0; i < n; i++)
            {
                if (sessions.GetSession(i, out var session) < 0) continue;
                if (session.IsSystemSoundsSession() == S_OK)
                {
                    if (!_systemSoundsNoted) { _systemSoundsNoted = true; _log?.Invoke("audio: System Sounds session left untouched (shared by all apps)"); }
                    continue;
                }
                // Fails for sessions shared by several processes: those are never ours alone.
                if (session.GetProcessId(out uint pid) != S_OK || !pids.Contains(pid)) continue;

                session.GetSessionInstanceIdentifier(out nint instPtr);
                string instance = TakeString(instPtr) ?? $"pid{pid}#{i}";
                if (_muted.ContainsKey(instance)) continue;

                session.GetSessionIdentifier(out nint idPtr);
                string appKey = AppKey(TakeString(idPtr) ?? instance);
                var volume = (ISimpleAudioVolume)session;
                volume.GetMute(out int wasMuted);
                bool original = wasMuted != 0 && !AudioJournal.Contains(appKey); // journal: muted by a killed ghostrun

                AudioJournal.Add(appKey); // before muting, so a kill right after still leaves a record
                int hr = volume.SetMute(1, EventContext);
                if (hr < 0)
                {
                    _log?.Invoke($"audio: SetMute failed for pid {pid}: 0x{hr:X8}");
                    if (!original) AudioJournal.Remove(appKey);
                    continue;
                }
                _muted[instance] = new Muted(volume, pid, appKey, original);
                _log?.Invoke($"audio: muted session of pid {pid} ({ShortApp(appKey)}), originally {(original ? "muted" : "unmuted")}");
            }
        }
    }

    private void Restore()
    {
        int restored = 0, failed = 0;
        foreach (var m in _muted.Values)
        {
            int hr = m.Volume.SetMute(m.OriginallyMuted ? 1 : 0, EventContext);
            if (hr < 0) { failed++; _log?.Invoke($"audio: restoring pid {m.Pid} failed: 0x{hr:X8}"); continue; }
            restored++;
        }
        // Clear journal entries only for apps whose every session was restored.
        foreach (var key in _muted.Values.Select(m => m.AppKey).Distinct())
            if (failed == 0) AudioJournal.Remove(key);
        if (_muted.Count > 0)
            _log?.Invoke($"audio: restored original mute state of {restored} session(s)" + (failed > 0 ? $", {failed} failed" : ""));
        if (failed > 0)
            Console.Error.WriteLine($"ghostrun: audio: could not restore {failed} session(s); if an app stays muted, unmute it in the Volume mixer");
        _muted.Clear();
    }

    /// <summary>
    /// The session identifier is "{endpoint}|{app path}%b{session guid}". The part after '|' is what the
    /// volume mixer persists per app, independent of the playback device.
    /// </summary>
    private static string AppKey(string sessionIdentifier)
    {
        int bar = sessionIdentifier.IndexOf('|');
        return bar >= 0 ? sessionIdentifier[(bar + 1)..] : sessionIdentifier;
    }

    private static string ShortApp(string appKey)
    {
        int end = appKey.IndexOf("%b", StringComparison.Ordinal);
        string path = end >= 0 ? appKey[..end] : appKey;
        return Path.GetFileName(path);
    }
}

/// <summary>
/// Apps whose mute ghostrun has not restored yet: %LOCALAPPDATA%\GhostRun\audio-restore.txt, one app key
/// per line, guarded by a per-user mutex because several ghostrun instances may run at once.
/// </summary>
internal static class AudioJournal
{
    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GhostRun", "audio-restore.txt");

    public static bool Contains(string key) => Locked(set => set.Contains(key), write: false);
    public static void Add(string key) => Locked(set => set.Add(key), write: true);
    public static void Remove(string key) => Locked(set => set.Remove(key), write: true);

    /// <summary>Entries left by a ghostrun that was killed before restoring.</summary>
    public static int PendingCount => Locked(set => set.Count, write: false);

    private static T Locked<T>(Func<HashSet<string>, T> action, bool write)
    {
        using var mutex = new Mutex(false, @"Local\GhostRun.AudioJournal");
        try { mutex.WaitOne(2000); } catch (AbandonedMutexException) { /* previous owner died: we own it now */ }
        try
        {
            var set = File.Exists(FilePath)
                ? new HashSet<string>(File.ReadAllLines(FilePath).Where(l => l.Length > 0), StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            T result = action(set);
            if (write)
            {
                if (set.Count == 0) { if (File.Exists(FilePath)) File.Delete(FilePath); }
                else
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                    string tmp = $"{FilePath}.{Environment.ProcessId}.tmp";
                    File.WriteAllLines(tmp, set);
                    File.Move(tmp, FilePath, overwrite: true);
                }
            }
            return result;
        }
        catch (IOException) { return default!; }
        catch (UnauthorizedAccessException) { return default!; }
        finally
        {
            try { mutex.ReleaseMutex(); } catch (ApplicationException) { }
        }
    }
}

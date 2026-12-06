using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Text.Json;
using System.Text.Json.Serialization;
using GhostRun.Native;
using static GhostRun.Native.Win32Audio;

namespace GhostRun;

/// <summary>
/// Mutes the Core Audio sessions of processes inside ghostrun's job, and only those.
///
/// Event-driven: an IAudioSessionNotification is registered on every active playback endpoint, so a
/// session created by a job process is muted inside OnSessionCreated, normally before the app has
/// started its stream. Sessions that already exist are handled by an initial enumeration, and a slow
/// safety-net poll (500 ms) catches anything a notification could miss (e.g. a device that appeared later).
///
/// Windows persists a session's mute state per application (the volume mixer remembers it for the
/// executable), so a mute left behind would also silence the user's own copy of that app later
/// (verified: mute + exit or kill, and the next normal start of the exe is muted). Therefore:
///  * the original state of every muted session is restored after the job has been killed: setting
///    the mute on the expired session still updates the persisted value, and no sound can leak since
///    the processes are already gone;
///  * a journal (see <see cref="AudioJournal"/>) lists apps that are muted but not yet restored. If
///    ghostrun is killed before it can restore, the next run treats those apps as originally unmuted;
///  * the shared "System Sounds" session (MessageBox/MessageBeep sounds of every app) is never touched.
///
/// The user's own copies of the same executable, outside the job (see <see cref="HandleOutside"/>).
/// Verified on Windows 11: muting one session never changes another session that is already running,
/// but the volume mixer persists the mute a few seconds later, and a session created after that (the
/// user starting the same app while ghostrun runs) starts muted. SetGroupingParam does not change this:
/// the persisted state is keyed by the session identifier (exe path + session GUID), and grouping GUIDs
/// are already unique per process. Therefore:
///  * a new session outside the job, of an app ghostrun is muting whose pre-ghostrun state was unmuted,
///    that starts muted is unmuted once, inside OnSessionCreated. It is never touched again, so the
///    user can still mute it, and a process the user has muted (a muted session seen by a poll) is left alone;
///  * as a safeguard, after each mute ghostrun checks the outside sessions of the same app it saw unmuted,
///    and unmutes any that the mute dragged along.
/// </summary>
internal sealed partial class AudioMuter
{
    private static readonly Guid EventContext = new("6a1f4c3e-8b7d-4e52-9c0a-2f5d7e9b1c48"); // "ghostrun"
    private const int SafetyPollMs = 500;
    private const int DeviceRefreshPolls = 4; // look for new playback endpoints every ~2 s

    private readonly JobObject _job;
    private readonly Action<string>? _log;
    private readonly ManualResetEvent _stop = new(false);
    private readonly object _gate = new();
    private readonly Dictionary<string, Muted> _muted = new();         // by session instance id
    private readonly Dictionary<string, IAudioSessionManager2> _managers = new(); // by endpoint id
    private readonly Dictionary<string, bool> _appOriginallyMuted = new(StringComparer.OrdinalIgnoreCase); // by app key
    private readonly Dictionary<string, Outside> _outside = new();     // sessions outside the job, by session instance id
    private readonly HashSet<uint> _userMutedPids = new();             // outside processes seen muted: leave them as they are
    private int _pollRound;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private Thread? _thread;
    private nint _sinkPtr;   // our IAudioSessionNotification, as handed to the session managers
    private volatile bool _stopping;
    private bool _systemSoundsNoted;

    private sealed record Muted(ISimpleAudioVolume Volume, uint Pid, string AppKey, bool OriginallyMuted);

    /// <summary>A session of a process outside the job, as last seen.</summary>
    private sealed class Outside(ISimpleAudioVolume volume, uint pid, string appKey)
    {
        public ISimpleAudioVolume Volume { get; } = volume;
        public uint Pid { get; } = pid;
        public string AppKey { get; } = appKey;
        public bool Muted { get; set; }
        public int SeenRound { get; set; }
    }

    public AudioMuter(JobObject job, Action<string>? log)
    {
        _job = job;
        _log = log;
    }

    /// <summary>Statistics for tests and --verbose: how each session was caught.</summary>
    public int MutedByNotification { get; private set; }
    public int MutedByEnumeration { get; private set; }
    public int OutsideUnmuted { get; private set; }

    public void Start()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "ghostrun-audio" };
        _thread.Start();
    }

    /// <summary>Unregisters the notifications and restores every session's original mute state. Call after the job is drained.</summary>
    public void RestoreAndStop()
    {
        if (_thread is null) return;
        _stopping = true;
        _stop.Set();
        if (!_thread.Join(TimeSpan.FromSeconds(5)))
            Console.Error.WriteLine("ghostrun: audio: restore did not finish within 5 s");
        _thread = null;
    }

    private void Run()
    {
        // MTA: notification callbacks arrive on the audio service's worker threads, and the session
        // objects we keep are used from both those threads and this one.
        int hr = CoInitializeEx(0, COINIT_MULTITHREADED);
        if (hr < 0) { Console.Error.WriteLine($"ghostrun: audio: CoInitializeEx failed 0x{hr:X8}; audio is NOT muted"); return; }
        try
        {
            var sink = new SessionCreatedSink(this);
            nint unknown = Wrappers.GetOrCreateComInterfaceForObject(sink, CreateComInterfaceFlags.None);
            Guid iid = typeof(IAudioSessionNotification).GUID;
            Marshal.QueryInterface(unknown, in iid, out _sinkPtr);
            Marshal.Release(unknown);

            IMMDeviceEnumerator? enumerator = null;
            int polls = 0;
            do
            {
                try
                {
                    if (polls++ % DeviceRefreshPolls == 0)
                    {
                        enumerator ??= CreateEnumerator();
                        AttachNewEndpoints(enumerator);
                    }
                    else
                    {
                        foreach (var m in Snapshot()) EnumerateExisting(m, "poll");
                    }
                    PruneOutside();
                }
                catch (Exception ex)
                {
                    _log?.Invoke($"audio: poll failed: {ex.Message}");
                }
            } while (!_stop.WaitOne(SafetyPollMs));

            Detach();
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

    private IAudioSessionManager2[] Snapshot()
    {
        lock (_gate) return _managers.Values.ToArray();
    }

    /// <summary>Registers the notification on every active playback endpoint not seen yet, after enumerating its existing sessions.</summary>
    private void AttachNewEndpoints(IMMDeviceEnumerator enumerator)
    {
        if (enumerator.EnumAudioEndpoints(eRender, DEVICE_STATE_ACTIVE, out var devices) < 0) return;
        devices.GetCount(out uint count);
        for (uint i = 0; i < count; i++)
        {
            if (devices.Item(i, out var device) < 0) continue;
            device.GetId(out nint idPtr);
            string id = TakeString(idPtr) ?? $"#{i}";
            lock (_gate) { if (_managers.ContainsKey(id)) { EnumerateExisting(_managers[id], "poll"); continue; } }
            if (device.Activate(typeof(IAudioSessionManager2).GUID, CLSCTX_ALL, 0, out nint p) < 0) continue;
            var manager = Wrap<IAudioSessionManager2>(p);

            // GetSessionEnumerator must be called before RegisterSessionNotification, or the session
            // manager never delivers OnSessionCreated. It also catches sessions that already exist.
            EnumerateExisting(manager, "initial enumeration");
            int hr = manager.RegisterSessionNotification(_sinkPtr);
            if (hr < 0) _log?.Invoke($"audio: RegisterSessionNotification failed 0x{hr:X8} on {Short(id)}; polling only");
            lock (_gate) _managers[id] = manager;
            _log?.Invoke($"audio: watching endpoint {Short(id)} for new sessions");
        }
    }

    private void Detach()
    {
        foreach (var m in Snapshot())
        {
            int hr = m.UnregisterSessionNotification(_sinkPtr); // releases the manager's reference to our sink
            if (hr < 0) _log?.Invoke($"audio: UnregisterSessionNotification failed 0x{hr:X8}");
        }
        lock (_gate) _managers.Clear();
        if (_sinkPtr != 0) { Marshal.Release(_sinkPtr); _sinkPtr = 0; }
    }

    private void EnumerateExisting(IAudioSessionManager2 manager, string via)
    {
        // A fresh enumerator each time: it is a snapshot and does not show new sessions.
        if (manager.GetSessionEnumerator(out var sessions) < 0) return;
        sessions.GetCount(out int n);
        HashSet<uint>? pids = null;
        for (int i = 0; i < n; i++)
            if (sessions.GetSession(i, out var session) >= 0)
                Handle(session, via, ref pids);
    }

    /// <summary>Called on an audio-service thread for every session created on a watched endpoint.</summary>
    internal void OnSessionCreated(nint newSession)
    {
        if (_stopping || newSession == 0) return;
        try
        {
            // The pointer is an IAudioSessionControl; the cast QueryInterfaces for IAudioSessionControl2.
            var session = (IAudioSessionControl2)WrapBorrowed<object>(newSession);
            HashSet<uint>? pids = null;
            Handle(session, "notification", ref pids);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"audio: OnSessionCreated failed: {ex.Message}");
        }
    }

    private void Handle(IAudioSessionControl2 session, string via, ref HashSet<uint>? pids)
    {
        if (session.IsSystemSoundsSession() == S_OK)
        {
            lock (_gate)
            {
                if (_systemSoundsNoted) return;
                _systemSoundsNoted = true;
            }
            _log?.Invoke("audio: System Sounds session left untouched (shared by all apps)");
            return;
        }
        // Fails for sessions shared by several processes: those are never ours alone.
        if (session.GetProcessId(out uint pid) != S_OK) return;
        pids ??= JobPids();
        if (!pids.Contains(pid))
        {
            HandleOutside(session, pid, via);
            return;
        }

        session.GetSessionInstanceIdentifier(out nint instPtr);
        string instance = TakeString(instPtr) ?? $"pid{pid}";
        lock (_gate)
        {
            if (_stopping || _muted.ContainsKey(instance)) return;

            // Mute first, bookkeeping after: every microsecond before SetMute is audible if the app is
            // already playing. The journal (file I/O) is only needed for the restore, not for the mute.
            long t0 = Stopwatch.GetTimestamp();
            session.GetState(out int state);
            var volume = (ISimpleAudioVolume)session;
            volume.GetMute(out int wasMuted);
            int hr = volume.SetMute(1, EventContext);
            double muteUs = Stopwatch.GetElapsedTime(t0).TotalMicroseconds;
            if (hr < 0)
            {
                _log?.Invoke($"audio: SetMute failed for pid {pid}: 0x{hr:X8}");
                return;
            }

            session.GetSessionIdentifier(out nint idPtr);
            string appKey = AppKey(TakeString(idPtr) ?? instance);
            bool original = wasMuted != 0 && !AudioJournal.Contains(appKey); // journal: muted by a killed ghostrun
            AudioJournal.Add(appKey);
            _muted[instance] = new Muted(volume, pid, appKey, original);
            _appOriginallyMuted.TryAdd(appKey, original); // the first session of the app tells its pre-ghostrun state
            if (via == "notification") MutedByNotification++; else MutedByEnumeration++;
            _log?.Invoke($"audio: muted session of pid {pid} ({ShortApp(appKey)}) via {via} at +{_clock.ElapsedMilliseconds} ms " +
                         $"(SetMute {muteUs:0} us after the check), stream was {(state == 1 ? "already playing" : "not started yet")}, " +
                         $"originally {(original ? "muted" : "unmuted")}");
            GuardOutside(appKey);
        }
    }

    /// <summary>
    /// A session of a process outside the job. A new one (notification) of an app ghostrun is muting that
    /// inherited the persisted mute is unmuted once; every one is remembered for <see cref="GuardOutside"/>.
    /// </summary>
    private void HandleOutside(IAudioSessionControl2 session, uint pid, string via)
    {
        session.GetSessionInstanceIdentifier(out nint instPtr);
        string? instance = TakeString(instPtr);
        if (instance is null) return;
        var volume = (ISimpleAudioVolume)session;
        lock (_gate)
        {
            if (_stopping) return;
            if (_outside.TryGetValue(instance, out var known))
            {
                known.SeenRound = _pollRound;
                if (volume.GetMute(out int nowMuted) < 0) return;
                known.Muted = nowMuted != 0;
                if (known.Muted) _userMutedPids.Add(pid); // muted after ghostrun saw it: the user's choice
                return;
            }

            session.GetSessionIdentifier(out nint idPtr);
            string appKey = AppKey(TakeString(idPtr) ?? instance);
            if (volume.GetMute(out int muted) < 0) return;
            var entry = new Outside(volume, pid, appKey) { Muted = muted != 0, SeenRound = _pollRound };
            _outside[instance] = entry;

            if (!entry.Muted) return;
            bool inherited = via == "notification"                                     // a new session, not one that already existed
                && _appOriginallyMuted.TryGetValue(appKey, out bool wasMuted) && !wasMuted // an app ghostrun muted, unmuted before
                && !_userMutedPids.Contains(pid);                                       // the user has not muted this process
            if (!inherited)
            {
                _userMutedPids.Add(pid);
                return;
            }
            int hr = volume.SetMute(0, EventContext);
            if (hr < 0) { _log?.Invoke($"audio: unmuting new session of pid {pid} (outside the job) failed: 0x{hr:X8}"); return; }
            entry.Muted = false;
            OutsideUnmuted++;
            _log?.Invoke($"audio: unmuted new session of pid {pid} ({ShortApp(appKey)}, outside the job) at +{_clock.ElapsedMilliseconds} ms: " +
                         "it inherited the mute Windows persisted for the app");
        }
    }

    /// <summary>
    /// After muting a session of <paramref name="appKey"/>: an outside session of the same app that was last
    /// seen unmuted and is muted now was muted along with it, so it is unmuted again. Call under _gate.
    /// </summary>
    private void GuardOutside(string appKey)
    {
        foreach (var o in _outside.Values)
        {
            if (o.Muted || !string.Equals(o.AppKey, appKey, StringComparison.OrdinalIgnoreCase)) continue;
            if (o.Volume.GetMute(out int muted) < 0 || muted == 0) continue;
            int hr = o.Volume.SetMute(0, EventContext);
            _log?.Invoke(hr < 0
                ? $"audio: pid {o.Pid} (outside the job) was muted along with the job's session; unmuting failed: 0x{hr:X8}"
                : $"audio: pid {o.Pid} (outside the job) was muted along with the job's session; unmuted it again");
            if (hr >= 0) OutsideUnmuted++;
        }
    }

    /// <summary>Forgets outside sessions no poll has seen for a while (expired and released).</summary>
    private void PruneOutside()
    {
        lock (_gate)
        {
            _pollRound++;
            foreach (var key in _outside.Where(kv => _pollRound - kv.Value.SeenRound > 20).Select(kv => kv.Key).ToList())
                _outside.Remove(key);
        }
    }

    private HashSet<uint> JobPids()
    {
        try { return new HashSet<uint>(_job.ProcessIds); }
        catch { return new HashSet<uint>(); } // job already closed
    }

    private void Restore()
    {
        Muted[] all;
        lock (_gate) { all = _muted.Values.ToArray(); _muted.Clear(); }
        int restored = 0, failed = 0;
        foreach (var m in all)
        {
            int hr = m.Volume.SetMute(m.OriginallyMuted ? 1 : 0, EventContext);
            if (hr < 0) { failed++; _log?.Invoke($"audio: restoring pid {m.Pid} failed: 0x{hr:X8}"); continue; }
            restored++;
        }
        if (failed == 0)
            foreach (var key in all.Select(m => m.AppKey).Distinct()) AudioJournal.Remove(key);
        if (all.Length > 0)
            _log?.Invoke($"audio: restored original mute state of {restored} session(s)" + (failed > 0 ? $", {failed} failed" : "") +
                         $" (caught {MutedByNotification} by notification, {MutedByEnumeration} by enumeration" +
                         (OutsideUnmuted > 0 ? $"; unmuted {OutsideUnmuted} session(s) outside the job)" : ")"));
        if (failed > 0)
            Console.Error.WriteLine($"ghostrun: audio: could not restore {failed} session(s); if an app stays muted, unmute it in the Volume mixer");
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
        return Path.GetFileName(end >= 0 ? appKey[..end] : appKey);
    }

    private static string Short(string endpointId) => endpointId.Length > 12 ? "..." + endpointId[^12..] : endpointId;

    /// <summary>The COM object the session managers call back into.</summary>
    [GeneratedComClass]
    internal sealed partial class SessionCreatedSink(AudioMuter owner) : IAudioSessionNotification
    {
        public int OnSessionCreated(nint newSession)
        {
            owner.OnSessionCreated(newSession);
            return S_OK;
        }
    }
}

/// <summary>
/// Apps whose mute ghostrun has not restored yet, in <c>%USERPROFILE%\.ghostrun\audio-journal.json</c>
/// (override the folder with GHOSTRUN_HOME). Not under %LOCALAPPDATA%: when ghostrun is started from an
/// MSIX-packaged app (e.g. Claude Desktop), Windows silently redirects files created there into the
/// package's LocalCache, so a terminal run and an agent run would each see their own journal. The user
/// profile root is not virtualized. Guarded by a per-session mutex since several ghostruns may run at once.
/// </summary>
internal static class AudioJournal
{
    public static string FilePath { get; } = Path.Combine(
        Environment.GetEnvironmentVariable("GHOSTRUN_HOME") is { Length: > 0 } home
            ? home
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ghostrun"),
        "audio-journal.json");

    /// <summary>The previous location (ghostrun 0.1): migrated once, then deleted.</summary>
    private static readonly string LegacyPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GhostRun", "audio-restore.txt");

    public static bool Contains(string key) => Locked(set => set.Contains(key), write: false);
    public static void Add(string key) => Locked(set => set.Add(key), write: true);
    public static void Remove(string key) => Locked(set => set.Remove(key), write: true);

    private static T Locked<T>(Func<HashSet<string>, T> action, bool write)
    {
        using var mutex = new Mutex(false, @"Local\GhostRun.AudioJournal");
        bool owned = false;
        try { owned = mutex.WaitOne(2000); } catch (AbandonedMutexException) { owned = true; } // previous owner died
        try
        {
            var set = Read(out bool migrated);
            T result = action(set);
            if (write || migrated) Write(set);
            if (migrated) TryDelete(LegacyPath);
            return result;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Console.Error.WriteLine($"ghostrun: audio journal {FilePath}: {ex.Message}");
            return default!;
        }
        finally
        {
            if (owned) mutex.ReleaseMutex();
        }
    }

    private static HashSet<string> Read(out bool migrated)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (File.Exists(FilePath))
        {
            var doc = JsonSerializer.Deserialize(File.ReadAllText(FilePath), JournalJson.Default.JournalFile);
            if (doc?.Apps is { } apps) set.UnionWith(apps);
        }
        migrated = false;
        if (File.Exists(LegacyPath))
        {
            set.UnionWith(File.ReadAllLines(LegacyPath).Where(l => l.Length > 0));
            migrated = true;
        }
        return set;
    }

    private static void Write(HashSet<string> set)
    {
        if (set.Count == 0) { TryDelete(FilePath); return; }
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        string json = JsonSerializer.Serialize(new JournalFile { Version = 1, Apps = set.Order().ToList() }, JournalJson.Default.JournalFile);
        string tmp = $"{FilePath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        File.WriteAllText(tmp, json);
        File.Move(tmp, FilePath, overwrite: true);
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch (IOException) { }
    }
}

internal sealed class JournalFile
{
    public int Version { get; set; } = 1;
    public List<string> Apps { get; set; } = [];
}

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(JournalFile))]
internal sealed partial class JournalJson : JsonSerializerContext;

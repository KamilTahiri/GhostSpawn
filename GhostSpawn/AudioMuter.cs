using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Text.Json;
using System.Text.Json.Serialization;
using GhostSpawn.Native;
using static GhostSpawn.Native.Win32Audio;

namespace GhostSpawn;

/// <summary>
/// Mutes the Core Audio sessions of processes inside ghostspawn's job, and only those.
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
///    the mute on the expired session usually still updates the persisted value, and no sound can leak since
///    the processes are already gone. Because a session can expire with its process, the persisted value itself
///    (see <see cref="PersistedMute"/>) is also cleared, and while ghostspawn runs it is kept at "unmuted" for apps
///    that were unmuted before, so even a kill of every process at once (watchdog included) leaves no mute behind;
///  * a journal (see <see cref="AudioJournal"/>) lists apps that are muted but not yet restored. If
///    ghostspawn is killed before it can restore, its watchdog (see <see cref="Watchdog"/>, which runs this
///    class in track-only mode to hold the same sessions) restores them; failing that, the next run treats
///    those apps as originally unmuted;
///  * the shared "System Sounds" session (MessageBox/MessageBeep sounds of every app) is never touched.
///
/// The user's own copies of the same executable, outside the job (see <see cref="HandleOutside"/>).
/// Verified on Windows 11: muting one session never changes another session that is already running,
/// but the volume mixer persists the mute a few seconds later, and a session created after that (the
/// user starting the same app while ghostspawn runs) starts muted. SetGroupingParam does not change this:
/// the persisted state is keyed by the session identifier (exe path + session GUID), and grouping GUIDs
/// are already unique per process. Therefore:
///  * a new session outside the job, of an app ghostspawn is muting whose pre-ghostspawn state was unmuted,
///    that starts muted is unmuted once, inside OnSessionCreated. It is never touched again, so the
///    user can still mute it, and a process the user has muted (a muted session seen by a poll) is left alone;
///  * as a safeguard, after each mute ghostspawn checks the outside sessions of the same app it saw unmuted,
///    and unmutes any that the mute dragged along.
/// </summary>
internal sealed partial class AudioMuter
{
    private static readonly Guid EventContext = new("6a1f4c3e-8b7d-4e52-9c0a-2f5d7e9b1c48"); // "ghostspawn"
    private const int SafetyPollMs = 500;
    private const int CallbackLockMs = 100;   // OnSessionCreated: longest wait for _gate before the audio thread takes over
    private const int LateCallbackPolls = 4;   // the skipped session shows up in the next enumeration or shortly after
    private const int DeviceRefreshPolls = 4; // look for new playback endpoints every ~2 s
    private const int TrackPollMs = 5000;     // track-only (watchdog): notifications do the work, a slow poll for new devices
    private const int RegistrySettleMs = 250; // after the restore: watch Windows' persisted state for a late write of a dying session
    private const int CommitTimeoutMs = 8000; // the audio service commits ~5 s after a change; never wait longer than this

    private readonly JobObject _job;
    private readonly Action<string>? _log;
    private readonly bool _trackOnly;
    private readonly Action? _onJournaled;
    private int _journaled;
    private ISet<string>? _restoreOnly;
    private readonly HashSet<string> _restoredApps = new(StringComparer.OrdinalIgnoreCase);
    private readonly ManualResetEvent _stop = new(false);
    private readonly object _gate = new();
    private readonly Dictionary<string, Muted> _muted = new();         // by session instance id
    private readonly Dictionary<string, IAudioSessionManager2> _managers = new(); // by endpoint id
    private readonly Dictionary<string, bool> _appOriginallyMuted = new(StringComparer.OrdinalIgnoreCase); // by app key
    private readonly Dictionary<string, Outside> _outside = new();     // sessions outside the job, by session instance id
    private readonly HashSet<uint> _userMutedPids = new();             // outside processes seen muted: leave them as they are
    private readonly Dictionary<uint, bool> _otherRunPids = new();     // outside pids: true = a process of another ghostspawn run
    private readonly HashSet<string> _staleEndpoints = new(StringComparer.OrdinalIgnoreCase); // endpoints whose state changed
    private readonly AutoResetEvent _wake = new(false); // a device change or a mute toggle: act now, not at the next poll
    private int _wantMuting = -1;                       // a pending toggle: -1 none, 0 unmute, 1 mute
    private bool _muting;                               // under _gate: new and tracked job sessions are muted
    private bool _jobQueryFailedNoted;
    private int _pollRound;
    private int _latePolls;   // > 0: a callback was skipped, so a session these polls see first is a new one
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private Thread? _thread;
    private nint _sinkPtr;   // our IAudioSessionNotification, as handed to the session managers
    private nint _deviceSinkPtr; // our IMMNotificationClient, as handed to the device enumerator
    private IMMDeviceEnumerator? _enumerator;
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

    /// <param name="trackOnly">Watchdog mode: only hold references to the job's sessions (no muting, no journal),
    /// so they can still be restored after the processes are gone.</param>
    /// <param name="onJournaled">Called once, on a pool thread, after the first journal entry was written.</param>
    /// <param name="startMuted">Normal mode: false for --allow-audio. The job's sessions are then tracked but left as they
    /// are, until <see cref="RequestMuting"/> (the tray icon's toggle) turns muting on.</param>
    public AudioMuter(JobObject job, Action<string>? log, bool trackOnly = false, Action? onJournaled = null, bool startMuted = true)
    {
        _job = job;
        _log = log;
        _trackOnly = trackOnly;
        _onJournaled = onJournaled;
        _muting = !trackOnly && startMuted;
    }

    /// <summary>True while the job's sessions are being muted (normal mode).</summary>
    public bool Muting { get { lock (_gate) return _muting; } }

    /// <summary>Called on the audio thread after <see cref="RequestMuting"/> took effect, with the new state.</summary>
    public Action<bool>? MutingChanged { get; set; }

    /// <summary>
    /// Turns muting of the job on or off while the run goes on (the tray icon's Mute / Unmute). Returns at once; the
    /// audio thread applies it. Off: every session of the job goes back to its own pre-ghostspawn state and new sessions
    /// are left alone. On: every session of the job is muted again, and so is every new one. Either way the sessions stay
    /// tracked, so the restore when the run ends is the same however often this was toggled.
    /// </summary>
    public void RequestMuting(bool on)
    {
        if (_trackOnly || _stopping) return;
        Volatile.Write(ref _wantMuting, on ? 1 : 0);
        _wake.Set();
    }

    /// <summary>Normal mode: called on the restore, right after the sessions were unmuted and before this process lets go of
    /// them (ghostspawn makes its watchdog let go there, so that its own release is the last one). Not before the unmute: a
    /// kill of the process tree (taskkill /T) ends the app first, so ghostspawn is already in here when it is killed too,
    /// and the watchdog must still hold the sessions then.</summary>
    public Action? BeforeRelease { get; set; }

    /// <summary>Set once every playback endpoint has been enumerated and is being watched.</summary>
    public ManualResetEventSlim Ready { get; } = new(false);

    /// <summary>Statistics for tests and --verbose: how each session was caught.</summary>
    public int MutedByNotification { get; private set; }
    public int MutedByEnumeration { get; private set; }
    public int OutsideUnmuted { get; private set; }
    public int PersistedCleared { get; private set; }

    public void Start()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "ghostspawn-audio" };
        _thread.Start();
    }

    /// <summary>
    /// Unregisters the notifications and restores every session's original mute state. Call after the job is drained.
    /// In track-only mode only the sessions of <paramref name="onlyApps"/> are unmuted, and the journal is left to
    /// the caller. Returns the app keys that were restored.
    /// </summary>
    public IReadOnlySet<string> RestoreAndStop(ISet<string>? onlyApps = null)
    {
        if (_thread is null) return _restoredApps;
        _restoreOnly = onlyApps;
        _stopping = true;
        _stop.Set();
        // Bounded by the waits inside Restore: processes gone, sessions expired, the registry settle and the commit.
        int limitMs = ExitWaitMs + ExpiryWaitMs + RegistrySettleMs + CommitTimeoutMs + 2000;
        if (!_thread.Join(limitMs))
            Console.Error.WriteLine($"ghostspawn: audio: restore did not finish within {limitMs / 1000} s");
        _thread = null;
        return _restoredApps;
    }

    private void Run()
    {
        // MTA: notification callbacks arrive on the audio service's worker threads, and the session
        // objects we keep are used from both those threads and this one.
        int hr = CoInitializeEx(0, COINIT_MULTITHREADED);
        if (hr < 0) { Console.Error.WriteLine($"ghostspawn: audio: CoInitializeEx failed 0x{hr:X8}; audio is NOT muted"); return; }
        try
        {
            var sink = new SessionCreatedSink(this);
            nint unknown = Wrappers.GetOrCreateComInterfaceForObject(sink, CreateComInterfaceFlags.None);
            Guid iid = typeof(IAudioSessionNotification).GUID;
            Marshal.QueryInterface(unknown, in iid, out _sinkPtr);
            Marshal.Release(unknown);

            int polls = 0;
            using var store = _trackOnly ? null : PersistedMute.Watcher.TryCreate();
            WaitHandle[] wake = store is null ? [_stop, _wake] : [_stop, _wake, store.Changed];
            bool storeChanged = false, woken = false;
            do
            {
                try
                {
                    int want = Interlocked.Exchange(ref _wantMuting, -1);
                    if (want >= 0) ApplyMuting(want == 1);
                    // A device notification or a toggle (woken) looks at the endpoints right away: a session on a device
                    // that just appeared or became the default must not wait for the next periodic refresh.
                    bool refresh = _trackOnly || woken || polls++ % DeviceRefreshPolls == 0;
                    if (refresh)
                    {
                        if (_enumerator is null)
                        {
                            _enumerator = CreateEnumerator();
                            WatchDevices(_enumerator);
                        }
                        AttachNewEndpoints(_enumerator);
                        Ready.Set();
                    }
                    else if (!storeChanged)
                    {
                        foreach (var m in Snapshot()) EnumerateExisting(m, "poll");
                    }
                    if (storeChanged) store!.Arm(); // before reading it, so a change made meanwhile signals again
                    if (!_trackOnly && (storeChanged || refresh)) GuardPersisted();
                    PruneOutside();
                    if (Volatile.Read(ref _latePolls) > 0) Interlocked.Decrement(ref _latePolls);
                }
                catch (Exception ex)
                {
                    _log?.Invoke($"audio: poll failed: {ex.Message}");
                }
                int woke = WaitHandle.WaitAny(wake, _trackOnly ? TrackPollMs : SafetyPollMs);
                if (woke == 0) break;
                woken = woke == 1;
                storeChanged = woke == 2;
            } while (true);

            Detach();
            Restore();
        }
        finally
        {
            CoUninitialize();
        }
    }

    /// <summary>
    /// While the job's sessions are muted, keeps the mute Windows persists for those apps at "unmuted" (see
    /// <see cref="PersistedMute"/>): about 5 s after a mute the audio service writes it to the registry, and if every
    /// process is then killed at once (an agent's tool timeout kills the whole tree, watchdog included) nothing could
    /// undo it, so the user's next normal start of the app would be muted. Clearing the value does not change the
    /// running (muted) sessions, and the service does not write it again unless the mute changes. Only apps that were
    /// unmuted before ghostspawn are guarded; an app the user had muted keeps its persisted mute.
    /// </summary>
    private void GuardPersisted()
    {
        string[] apps;
        lock (_gate) apps = _appOriginallyMuted.Where(kv => !kv.Value).Select(kv => kv.Key).ToArray();
        if (apps.Length == 0) return;
        var r = PersistedMute.Unmute(apps, _log);
        if (r.Cleared > 0) PersistedCleared += r.Cleared;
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

    /// <summary>
    /// Asks the device enumerator for endpoint events (IMMNotificationClient): a device that is plugged in, enabled or
    /// made the default is attached at once instead of at the next periodic refresh (up to ~2 s of unmuted sound when an
    /// app follows the default device), and an endpoint whose state changed gets a fresh session manager.
    /// </summary>
    private void WatchDevices(IMMDeviceEnumerator enumerator)
    {
        try
        {
            nint unknown = Wrappers.GetOrCreateComInterfaceForObject(new DeviceSink(this), CreateComInterfaceFlags.None);
            Guid iid = typeof(IMMNotificationClient).GUID;
            Marshal.QueryInterface(unknown, in iid, out nint sink);
            Marshal.Release(unknown);
            int hr = enumerator.RegisterEndpointNotificationCallback(sink);
            if (hr < 0) { Marshal.Release(sink); _log?.Invoke($"audio: RegisterEndpointNotificationCallback failed 0x{hr:X8}; device changes are found by polling"); return; }
            _deviceSinkPtr = sink;
        }
        catch (Exception ex)
        {
            _log?.Invoke($"audio: device notifications unavailable ({ex.Message}); device changes are found by polling");
        }
    }

    /// <summary>Called on an audio-service thread for an endpoint event. Never blocks: the audio thread does the work.</summary>
    internal void OnDeviceEvent(nint deviceId, string what)
    {
        if (_stopping) return;
        string? id = deviceId == 0 ? null : Marshal.PtrToStringUni(deviceId);
        if (id is not null && what != "default") lock (_gate) _staleEndpoints.Add(id);
        _wake.Set();
    }

    /// <summary>
    /// Registers the notification on every active playback endpoint not seen yet, after enumerating its existing sessions.
    /// An endpoint that is no longer active, or whose state changed since the last look (a headset or jack unplugged and
    /// plugged back in), is detached: its session manager belongs to the old device instance and would never report the
    /// sessions an app opens on the device once it is back. It is attached again, fresh, while it is active.
    /// </summary>
    private void AttachNewEndpoints(IMMDeviceEnumerator enumerator)
    {
        if (enumerator.EnumAudioEndpoints(eRender, DEVICE_STATE_ACTIVE, out var devices) < 0) return;
        devices.GetCount(out uint count);
        var ids = new List<(string Id, IMMDevice Device)>();
        for (uint i = 0; i < count; i++)
        {
            if (devices.Item(i, out var device) < 0) continue;
            device.GetId(out nint idPtr);
            ids.Add((TakeString(idPtr) ?? $"#{i}", device));
        }
        DetachEndpoints(ids.Select(d => d.Id).ToHashSet(StringComparer.OrdinalIgnoreCase));
        foreach (var (id, device) in ids)
        {
            // Enumerate outside the lock: Windows holds a lock of its own while it lists sessions and while it reports a new
            // one, and that report (OnSessionCreated) needs _gate. Holding _gate here deadlocked the two (see audio-stress.ps1).
            IAudioSessionManager2? known;
            lock (_gate) _managers.TryGetValue(id, out known);
            if (known is not null) { EnumerateExisting(known, "poll"); continue; }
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

    /// <summary>Drops the managers of endpoints that are not in <paramref name="active"/> or whose state changed.</summary>
    private void DetachEndpoints(HashSet<string> active)
    {
        List<(string Id, IAudioSessionManager2 Manager)> drop;
        lock (_gate)
        {
            drop = _managers.Where(kv => !active.Contains(kv.Key) || _staleEndpoints.Contains(kv.Key)).Select(kv => (kv.Key, kv.Value)).ToList();
            foreach (var (id, _) in drop) _managers.Remove(id);
            _staleEndpoints.Clear();
        }
        foreach (var (id, manager) in drop)
        {
            manager.UnregisterSessionNotification(_sinkPtr); // fails harmlessly on an invalidated device
            _log?.Invoke($"audio: endpoint {Short(id)} changed state; {(active.Contains(id) ? "watching it again with a fresh session manager" : "will watch it again when it is back")}");
        }
    }

    private void Detach()
    {
        if (_deviceSinkPtr != 0 && _enumerator is not null)
        {
            _enumerator.UnregisterEndpointNotificationCallback(_deviceSinkPtr);
            Marshal.Release(_deviceSinkPtr);
            _deviceSinkPtr = 0;
        }
        foreach (var m in Snapshot())
        {
            int hr = m.UnregisterSessionNotification(_sinkPtr); // releases the manager's reference to our sink
            if (hr < 0) _log?.Invoke($"audio: UnregisterSessionNotification failed 0x{hr:X8}");
        }
        lock (_gate) _managers.Clear();
        if (_sinkPtr != 0) { Marshal.Release(_sinkPtr); _sinkPtr = 0; }
    }

    /// <summary>The tray icon's Mute / Unmute, on the audio thread (see <see cref="RequestMuting"/>).</summary>
    private void ApplyMuting(bool on)
    {
        int changed = 0, failed = 0;
        lock (_gate)
        {
            if (_stopping || _muting == on) return;
            _muting = on;
            foreach (var m in _muted.Values)
            {
                // Off: back to the app's own state from before ghostspawn (normally unmuted); on: muted.
                int hr = m.Volume.SetMute(on || m.OriginallyMuted ? 1 : 0, EventContext);
                if (hr < 0) { failed++; continue; } // a session whose process has exited
                changed++;
                if (on && !m.OriginallyMuted) Journal(m.AppKey);
            }
            if (on) foreach (var app in _muted.Values.Select(m => m.AppKey).Distinct(StringComparer.OrdinalIgnoreCase)) GuardOutside(app);
        }
        // Muting again: also take every session of the job that exists right now, in case one was not tracked yet.
        if (on) foreach (var m in Snapshot()) EnumerateExisting(m, "re-mute");
        _log?.Invoke($"audio: {(on ? "muting" : "unmuted")} the job's audio on request at +{_clock.ElapsedMilliseconds} ms " +
                     $"({changed} session(s) changed{(failed > 0 ? $", {failed} already gone" : "")})");
        MutingChanged?.Invoke(on);
    }

    /// <summary>Records that this run muted <paramref name="appKey"/>; the first time, starts the watchdog.</summary>
    private void Journal(string appKey)
    {
        AudioJournal.Add(appKey);
        if (Interlocked.Exchange(ref _journaled, 1) == 0 && _onJournaled is { } cb) ThreadPool.QueueUserWorkItem(_ => cb());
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
        // Never wait for _gate without a limit here: Windows holds its own audio lock during this call, and the thread that
        // has _gate may be waiting for that one. When it is busy, the audio thread enumerates the sessions right after.
        if (!Monitor.TryEnter(_gate, CallbackLockMs)) 
        {
            Volatile.Write(ref _latePolls, LateCallbackPolls);
            _wake.Set();
            _log?.Invoke("audio: a new session was reported while the audio thread was busy: left to its next look");
            return;
        }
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
        finally { Monitor.Exit(_gate); }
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
        if (pids is null) return; // the job could not be read: classify nothing (a poll retries), never "outside"
        if (!pids.Contains(pid))
        {
            if (!_trackOnly) HandleOutside(session, pid, via);
            return;
        }

        session.GetSessionInstanceIdentifier(out nint instPtr);
        string instance = TakeString(instPtr) ?? $"pid{pid}";
        lock (_gate)
        {
            if (_stopping || _muted.ContainsKey(instance)) return;
            if (_trackOnly)
            {
                // Holding the reference keeps the session object alive after its process is gone.
                session.GetSessionIdentifier(out nint trackedId);
                _muted[instance] = new Muted((ISimpleAudioVolume)session, pid, AppKey(TakeString(trackedId) ?? instance), false);
                return;
            }

            // Mute first, bookkeeping after: every microsecond before SetMute is audible if the app is
            // already playing. The journal (file I/O) is only needed for the restore, not for the mute.
            long t0 = Stopwatch.GetTimestamp();
            session.GetState(out int state);
            var volume = (ISimpleAudioVolume)session;
            volume.GetMute(out int wasMuted);
            bool mute = _muting;
            if (mute)
            {
                int hr = volume.SetMute(1, EventContext);
                if (hr < 0)
                {
                    _log?.Invoke($"audio: SetMute failed for pid {pid}: 0x{hr:X8}");
                    return;
                }
            }
            double muteUs = Stopwatch.GetElapsedTime(t0).TotalMicroseconds;

            session.GetSessionIdentifier(out nint idPtr);
            string appKey = AppKey(TakeString(idPtr) ?? instance);
            bool original = wasMuted != 0 && !AudioJournal.Contains(appKey); // journal: muted by a killed ghostspawn
            // Only apps that must be unmuted again need a journal entry: an app that was muted stays right even if nobody
            // restores it. Not muting (--allow-audio, or unmuted from the tray): the session is only tracked, so that a
            // later Mute reaches it; one that starts with a mute a killed ghostspawn left behind gets its own state back.
            if (mute && !original) Journal(appKey);
            else if (!mute && wasMuted != 0 && !original) volume.SetMute(0, EventContext);
            _muted[instance] = new Muted(volume, pid, appKey, original);
            _appOriginallyMuted.TryAdd(appKey, original); // the first session of the app tells its pre-ghostspawn state
            if (!mute)
            {
                _log?.Invoke($"audio: tracking session of pid {pid} ({ShortApp(appKey)}) via {via} at +{_clock.ElapsedMilliseconds} ms, " +
                             $"not muted (audio allowed), originally {(original ? "muted" : "unmuted")}");
                return;
            }
            if (via == "notification") MutedByNotification++; else MutedByEnumeration++;
            _log?.Invoke($"audio: muted session of pid {pid} ({ShortApp(appKey)}) via {via} at +{_clock.ElapsedMilliseconds} ms " +
                         $"(SetMute {muteUs:0} us after the check), stream was {(state == 1 ? "already playing" : "not started yet")}, " +
                         $"originally {(original ? "muted" : "unmuted")}");
            GuardOutside(appKey);
        }
    }

    /// <summary>
    /// A session of a process outside the job. A new one (notification) of an app ghostspawn is muting that
    /// inherited the persisted mute is unmuted once; every one is remembered for <see cref="GuardOutside"/>.
    /// </summary>
    private void HandleOutside(IAudioSessionControl2 session, uint pid, string via)
    {
        if (IsOtherRun(pid)) return;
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
                if (known.Muted) _userMutedPids.Add(pid); // muted after ghostspawn saw it: the user's choice
                return;
            }

            session.GetSessionIdentifier(out nint idPtr);
            string appKey = AppKey(TakeString(idPtr) ?? instance);
            if (volume.GetMute(out int muted) < 0) return;
            var entry = new Outside(volume, pid, appKey) { Muted = muted != 0, SeenRound = _pollRound };
            _outside[instance] = entry;

            if (!entry.Muted) return;
            bool inherited = (via == "notification" || (via == "poll" && Volatile.Read(ref _latePolls) > 0)) // a new session, not one that already existed
                && _appOriginallyMuted.TryGetValue(appKey, out bool wasMuted) && !wasMuted // an app ghostspawn muted, unmuted before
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
    /// A process of another ghostspawn run that is muting the same app is neither the user's copy nor ours: leave it to
    /// that run. Decided once per pid: a run publishes its job before its command starts, so the answer cannot change.
    /// </summary>
    private bool IsOtherRun(uint pid)
    {
        lock (_gate) { if (_otherRunPids.TryGetValue(pid, out bool known)) return known; }
        bool other = ParallelRuns.IsInOtherRun(pid);
        lock (_gate) _otherRunPids[pid] = other;
        if (other) _log?.Invoke($"audio: pid {pid} belongs to another ghostspawn run: left to that run");
        return other;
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

    /// <summary>
    /// The job's processes, or null if the job cannot be read (closed during the shutdown, or an error). Never an empty
    /// set in that case: that would make every session of the job look like the user's own copy outside of it.
    /// </summary>
    private HashSet<uint>? JobPids()
    {
        try { return new HashSet<uint>(_job.ProcessIds); }
        catch (Exception ex)
        {
            lock (_gate)
            {
                if (!_stopping && !_jobQueryFailedNoted) _log?.Invoke($"audio: could not list the job's processes ({ex.Message}); sessions are left alone until it works");
                _jobQueryFailedNoted = true;
            }
            return null;
        }
    }

    private void Restore()
    {
        Muted[] all;
        lock (_gate) { all = _muted.Values.ToArray(); _muted.Clear(); }
        var cmp = StringComparer.OrdinalIgnoreCase;
        // Both ghostspawn and the watchdog restore only after the job's processes were killed: wait for them to be gone
        // (the job counts them out before they are), then for their sessions to expire.
        var dead = all.Select(m => m.Pid).Distinct().Where(pid => WaitGone(pid, ExitWaitMs)).ToHashSet();
        AwaitExpired(all, dead);
        if (_trackOnly)
        {
            foreach (var m in all)
                if (_restoreOnly?.Contains(m.AppKey) == true && m.Volume.SetMute(0, EventContext) >= 0)
                    _restoredApps.Add(m.AppKey);
            // A tree-kill ends the processes before the watchdog wakes up; their sessions may have expired, so clear
            // the mute Windows persisted for the apps directly as well.
            if (_restoreOnly is { Count: > 0 } only)
            {
                var reg = PersistedMute.Unmute(only, _log);
                PersistedCleared += reg.Cleared;
                _restoredApps.UnionWith(only.Where(a => !reg.Failed.Contains(a)));
            }
            else ReleaseSessions(all); // only letting go: ghostspawn has unmuted them itself
            return;
        }
        int restored = 0, failed = 0;
        var failedApps = new HashSet<string>(cmp);
        // Apps whose process died while ghostspawn had their session muted: the audio service recorded them as muted.
        string[] diedMuted = all.Where(m => !m.OriginallyMuted && dead.Contains(m.Pid)).Select(m => m.AppKey).Distinct(cmp).ToArray();
        DateTime unmutedAt = DateTime.UtcNow;
        foreach (var m in all)
        {
            int hr = m.Volume.SetMute(m.OriginallyMuted ? 1 : 0, EventContext);
            if (hr < 0) { failed++; failedApps.Add(m.AppKey); _log?.Invoke($"audio: restoring pid {m.Pid} failed: 0x{hr:X8}"); continue; }
            restored++;
            _restoredApps.Add(m.AppKey);
        }
        if (all.Length > 0) BeforeRelease?.Invoke();
        ReleaseSessions(all);

        // The processes are gone, and a session can expire with them, so SetMute(false) does not always reach the
        // mute Windows persists for the app: clear that in the registry too, and keep clearing it for a moment in case
        // the audio service writes a dying session's (muted) state after us.
        string[] unmute = all.Where(m => !m.OriginallyMuted).Select(m => m.AppKey).Distinct(cmp).ToArray();
        var persisted = PersistedMute.UnmuteAndSettle(unmute, RegistrySettleMs, _log);
        PersistedCleared += persisted.Cleared;
        foreach (string app in unmute)
        {
            if (persisted.Failed.Contains(app)) failedApps.Add(app);
            else if (failedApps.Remove(app)) _restoredApps.Add(app); // the session was gone, but the persisted state is right
        }
        // The unmute of those expired sessions reaches a new copy of the app only at the audio service's next commit
        // (~5 s), or when the last process holding the session (this one or the watchdog) lets go of it, which races a
        // copy started right after ghostspawn exits. Wait for the commit, so that ghostspawn's exit means "restored".
        string[] pending = diedMuted.Where(a => !failedApps.Contains(a)).ToArray();
        // Measured: releasing the last reference alone leaves 7 of 15 copies started right after ghostspawn muted; with
        // this wait, none. So the wait stays, even though ghostspawn now releases last.
        if (pending.Length > 0) PersistedMute.WaitForCommit(pending, unmutedAt, CommitTimeoutMs, _log);

        foreach (var key in all.Select(m => m.AppKey).Distinct(cmp).Where(k => !failedApps.Contains(k))) AudioJournal.Remove(key);
        if (all.Length > 0)
            _log?.Invoke($"audio: restored original mute state of {restored} session(s)" + (failed > 0 ? $", {failed} failed" : "") +
                         $" (caught {MutedByNotification} by notification, {MutedByEnumeration} by enumeration" +
                         (OutsideUnmuted > 0 ? $"; unmuted {OutsideUnmuted} session(s) outside the job" : "") +
                         (PersistedCleared > 0 ? $"; cleared Windows' persisted mute {PersistedCleared} time(s)" : "") + ")");
        if (failedApps.Count > 0)
            Console.Error.WriteLine($"ghostspawn: audio: could not restore {failedApps.Count} app(s); if an app stays muted, unmute it in the Volume mixer");
    }

    /// <summary>
    /// Before restoring the session of a process that has died: waits until the audio service reports the session as
    /// expired, i.e. it has processed the death.
    ///
    /// Measured on Windows 11 (2026-12-12): when a session's process dies, the audio service records the session's mute
    /// at that moment as the state the app's next session starts with. That happens asynchronously. A SetMute(false)
    /// that arrives before it is overwritten by the death's "muted", and the next normal start of the app is muted. A
    /// SetMute(false) after it is kept, and takes effect at the service's next commit (see PersistedMute.WaitForCommit).
    /// Sessions of processes that still run are never expired and are not waited for.
    /// </summary>
    private void AwaitExpired(Muted[] sessions, HashSet<uint> dead)
    {
        var sw = Stopwatch.StartNew();
        int waited = 0;
        foreach (var m in sessions)
        {
            if (!dead.Contains(m.Pid)) continue;
            var control = (IAudioSessionControl2)(object)m.Volume;
            while (control.GetState(out int state) >= 0 && state != AudioSessionStateExpired && sw.ElapsedMilliseconds < ExpiryWaitMs)
            {
                waited++;
                Thread.Sleep(5);
            }
        }
        if (waited > 0) _log?.Invoke($"audio: waited {sw.ElapsedMilliseconds} ms for the audio service to expire the sessions of the killed processes");
    }

    /// <summary>
    /// Drops this process's references to the restored sessions right after their unmute. For an expired session the
    /// audio service applies the state when the last reference goes away (once ghostspawn has let its watchdog go, this
    /// is it), instead of at its next commit. The session wrappers from notifications and enumerations that are no
    /// longer referenced are collected as well.
    /// </summary>
    private static void ReleaseSessions(Muted[] sessions)
    {
        foreach (var m in sessions)
            if ((object)m.Volume is ComObject com) com.FinalRelease();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    private const int AudioSessionStateExpired = 2;
    private const int ExpiryWaitMs = 3000;
    private const int ExitWaitMs = 3000;

    /// <summary>True once process <paramref name="pid"/> has exited (or cannot be found), waiting up to <paramref name="ms"/>.</summary>
    private static bool WaitGone(uint pid, int ms)
    {
        nint h = Win32Process.OpenProcess(Win32Process.SYNCHRONIZE, false, pid);
        if (h == 0) return true;
        try { return Win32Process.WaitForSingleObject(h, (uint)ms) != Win32Process.WAIT_TIMEOUT; }
        finally { Win32Process.CloseHandle(h); }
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

    /// <summary>The COM object the device enumerator calls back into (endpoint added/removed/state/default changes).</summary>
    [GeneratedComClass]
    internal sealed partial class DeviceSink(AudioMuter owner) : IMMNotificationClient
    {
        public int OnDeviceStateChanged(nint deviceId, uint newState) { owner.OnDeviceEvent(deviceId, "state"); return S_OK; }
        public int OnDeviceAdded(nint deviceId) { owner.OnDeviceEvent(deviceId, "added"); return S_OK; }
        public int OnDeviceRemoved(nint deviceId) { owner.OnDeviceEvent(deviceId, "removed"); return S_OK; }
        public int OnDefaultDeviceChanged(int flow, int role, nint defaultDeviceId)
        {
            if (flow == eRender) owner.OnDeviceEvent(defaultDeviceId, "default");
            return S_OK;
        }
        public int OnPropertyValueChanged(nint deviceId, PROPERTYKEY key) => S_OK;
    }
}

/// <summary>
/// Apps whose mute ghostspawn has not restored yet, in <c>%USERPROFILE%\.ghostspawn\audio-journal.json</c>
/// (override the folder with GHOSTSPAWN_HOME). Not under %LOCALAPPDATA%: when ghostspawn is started from an
/// MSIX-packaged app (e.g. Claude Desktop), Windows silently redirects files created there into the
/// package's LocalCache, so a terminal run and an agent run would each see their own journal. The user
/// profile root is not virtualized. Guarded by a per-session mutex since several ghostspawns may run at once.
///
/// Each entry names the ghostspawn that owns it, so a watchdog restores only its own parent's apps and never
/// those of another ghostspawn that is still running. Entries without an owner (<c>apps</c>, also the format
/// of ghostspawn 0.3.1 and older) are leftovers nobody restored; the next run that mutes the app repairs them.
/// </summary>
internal static class AudioJournal
{
    public static string FilePath { get; } = Path.Combine(JournalStore.Folder, "audio-journal.json");

    /// <summary>The previous location (ghostspawn 0.1): migrated once, then deleted.</summary>
    private static readonly string LegacyPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GhostSpawn", "audio-restore.txt");

    private static StringComparer Cmp => StringComparer.OrdinalIgnoreCase;

    /// <summary>True if some ghostspawn muted <paramref name="key"/> and has not restored it (yet).</summary>
    public static bool Contains(string key) => Locked(j => j.Apps.Contains(key, Cmp) || j.Entries.Any(e => Cmp.Equals(e.App, key)), write: false);

    /// <summary>Records that this process muted <paramref name="key"/>.</summary>
    public static void Add(string key) => Locked(j =>
    {
        int me = Environment.ProcessId;
        if (!j.Entries.Any(e => e.Pid == me && Cmp.Equals(e.App, key))) j.Entries.Add(new JournalEntry { App = key, Pid = me, Start = SelfStart.Value });
        return true;
    }, write: true);

    /// <summary>
    /// This process restored <paramref name="key"/>: drops its own entry and every leftover of it (ownerless, or owned
    /// by a ghostspawn that is gone). Entries of other ghostspawns that are still running stay.
    /// </summary>
    public static void Remove(string key) => Locked(j =>
    {
        int me = Environment.ProcessId;
        j.Entries.RemoveAll(e => Cmp.Equals(e.App, key) && (e.Pid == me || !IsRunning(e)));
        j.Apps.RemoveAll(a => Cmp.Equals(a, key));
        return true;
    }, write: true);

    /// <summary>The apps owned by <paramref name="pid"/> (a ghostspawn that has exited).</summary>
    public static List<string> OwnedBy(int pid) =>
        Locked(j => j.Entries.Where(e => e.Pid == pid).Select(e => e.App).Distinct(Cmp).ToList(), write: false) ?? [];

    /// <summary>
    /// Drops the entries of <paramref name="pid"/>: the <paramref name="restored"/> apps are done, the others become
    /// ownerless leftovers for the next run to repair (unless another owner still covers them).
    /// </summary>
    public static void ReleaseOwner(int pid, IReadOnlySet<string> restored) => Locked(j =>
    {
        foreach (var e in j.Entries.Where(e => e.Pid == pid).ToList())
        {
            j.Entries.Remove(e);
            if (restored.Contains(e.App)) j.Apps.RemoveAll(a => Cmp.Equals(a, e.App));
            else if (!j.Apps.Contains(e.App, Cmp)) j.Apps.Add(e.App);
        }
        return true;
    }, write: true);

    private static readonly Lazy<long> SelfStart = new(() => StartTicks(Environment.ProcessId) ?? 0);

    /// <summary>True if the ghostspawn that owns <paramref name="e"/> still runs; the start time guards against PID reuse.</summary>
    private static bool IsRunning(JournalEntry e)
    {
        nint h = Win32Process.OpenProcess(Win32Process.SYNCHRONIZE, false, (uint)e.Pid);
        if (h == 0) return false;
        try
        {
            if (Win32Process.WaitForSingleObject(h, 0) != Win32Process.WAIT_TIMEOUT) return false;
            return e.Start == 0 || StartTicks(e.Pid) is not { } now || now == e.Start; // 0: entry of ghostspawn 0.3.3 or older
        }
        finally { Win32Process.CloseHandle(h); }
    }

    private static long? StartTicks(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return p.StartTime.ToUniversalTime().Ticks;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// The whole read-modify-write runs under the mutex (see <see cref="JournalStore"/>): concurrent runs and watchdogs
    /// each add or drop only their own entries, and none of them can overwrite another's update with a stale copy.
    /// </summary>
    private static T Locked<T>(Func<JournalFile, T> action, bool write)
    {
        try
        {
            return JournalStore.WithLock(@"Local\GhostSpawn.AudioJournal", () =>
            {
                var journal = Read(out bool migrated);
                T result = action(journal);
                if (write || migrated) Write(journal);
                if (migrated) TryDelete(LegacyPath);
                return result;
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException)
        {
            Console.Error.WriteLine($"ghostspawn: audio journal {FilePath}: {ex.Message}");
            return default!;
        }
    }

    private static JournalFile Read(out bool migrated)
    {
        var journal = JournalStore.Read(FilePath, JournalJson.Default.JournalFile, null) ?? new JournalFile();
        migrated = false;
        if (File.Exists(LegacyPath))
        {
            foreach (var line in File.ReadAllLines(LegacyPath).Where(l => l.Length > 0))
                if (!journal.Apps.Contains(line, Cmp)) journal.Apps.Add(line);
            migrated = true;
        }
        return journal;
    }

    private static void Write(JournalFile journal)
    {
        if (journal.Apps.Count == 0 && journal.Entries.Count == 0) { TryDelete(FilePath); return; }
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        journal.Version = 2;
        journal.Apps = journal.Apps.Order(Cmp).ToList();
        JournalStore.Write(FilePath, journal, JournalJson.Default.JournalFile);
    }

    private static void TryDelete(string path)
    {
        try { JournalStore.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}

internal sealed class JournalFile
{
    public int Version { get; set; } = 2;
    /// <summary>Ownerless leftovers (and the whole journal of ghostspawn 0.3.1 and older).</summary>
    public List<string> Apps { get; set; } = [];
    public List<JournalEntry> Entries { get; set; } = [];
}

internal sealed class JournalEntry
{
    public string App { get; set; } = "";
    /// <summary>The ghostspawn process that muted the app.</summary>
    public int Pid { get; set; }
    /// <summary>Start time (UTC ticks) of that process, so a reused PID is not mistaken for it; 0 in older journals.</summary>
    public long Start { get; set; }
}

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(JournalFile))]
internal sealed partial class JournalJson : JsonSerializerContext;

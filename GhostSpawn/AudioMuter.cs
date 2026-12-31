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
///    that were unmuted before, so even a kill of every process at once (watchdog included) leaves no mute behind.
///    Where ghostspawn only sees a private copy of the registry (inside an app container), its watchdog does that;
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
///    that starts muted is unmuted once, inside OnSessionCreated, or by the next poll if that sees it first. It is never
///    touched again, so the user can still mute it, and a process the user has muted (a session that was muted when
///    ghostspawn started, or that it saw unmuted before) is left alone;
///  * as a safeguard, after each mute ghostspawn checks the outside sessions of the same app it saw unmuted,
///    and unmutes any that the mute dragged along.
/// </summary>
internal sealed partial class AudioMuter
{
    private static readonly Guid EventContext = new("6a1f4c3e-8b7d-4e52-9c0a-2f5d7e9b1c48"); // "ghostspawn"
    private const int SafetyPollMs = 500;
    private const int CallbackLockMs = 100;   // OnSessionCreated: longest wait for _gate before the audio thread takes over
    private const int DeviceRefreshPolls = 4; // look for new playback endpoints every ~2 s
    private const int TrackPollMs = 5000;     // track-only (watchdog): notifications do the work, a slow poll for new devices
    private const int GuardPollMs = 250;      // while an unmute is not in effect yet: safety net behind the notifications
    private const int JustOpenedMs = 2000;    // watchdog: a muted copy opened this shortly before the kill was not muted by the user
    private const int CommitTimeoutMs = 8000; // the audio service commits an unmute ~5 s after it; longest wait for that
    private const int WatchdogCommitTimeoutMs = 12000; // nobody waits for the watchdog, so it can be more patient

    private readonly JobObject? _job;
    private volatile Action<string>? _log;
    private readonly bool _trackOnly;
    private readonly Action? _onJournaled;
    private int _journaled;
    private readonly HashSet<string> _claimed = new(StringComparer.OrdinalIgnoreCase);          // apps with a journal entry of this run
    private readonly Dictionary<string, long> _unmutedAt = new(StringComparer.OrdinalIgnoreCase); // apps unmuted while they run
    // Watchdog, once its ghostspawn was killed: that run and its apps (with the time they were unmuted, 0 if not yet).
    private RunId _restoreRun;
    private volatile IReadOnlyDictionary<string, long>? _restoreApps;
    private long _killedAt;       // when that ghostspawn was killed (UTC FILETIME)
    private volatile Func<IEnumerable<string>>? _storeApps; // watchdog: the apps whose persisted mute it keeps off (see GuardPersisted)
    private readonly Action<string>? _storeLog;
    private bool _guarding;       // under _gate: the run is over; every muted copy that shows up now inherited the mute
    private volatile bool _closed; // no callback may touch a session any more
    private int _letGo;           // 1: a pending LetGo
    private readonly ManualResetEventSlim _letGoDone = new(false);
    private readonly HashSet<uint> _undecidedExisting = new();                                  // had a session before we looked, but could not be classified yet
    private readonly HashSet<string> _userMutedApps = new(StringComparer.OrdinalIgnoreCase);    // muted by the user while we were guarding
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
        /// <summary>When it was opened, as far as known (UTC FILETIME): when we first saw it, or for a session that was there
        /// before we looked, when its process started.</summary>
        public long OpenedAt { get; init; }
    }

    /// <param name="job">Null only in watchdog mode, when the job was already gone.</param>
    /// <param name="trackOnly">Watchdog mode: only hold references to the job's sessions (no muting, no journal),
    /// so they can still be restored after the processes are gone (see <see cref="Guard"/>).</param>
    /// <param name="onJournaled">Called once, on a pool thread, after the first journal entry was written.</param>
    /// <param name="startMuted">Normal mode: false for --allow-audio. The job's sessions are then tracked but left as they
    /// are, until <see cref="RequestMuting"/> (the tray icon's toggle) turns muting on.</param>
    /// <param name="storeApps">Watchdog mode, for a ghostspawn that only sees a private copy of the registry: the apps it mutes now.
    /// Their persisted mute is kept off here (see <see cref="GuardPersisted"/>) until <see cref="LetGo"/>.</param>
    /// <param name="storeLog">Where that is logged; a watchdog logs nothing else while its ghostspawn lives.</param>
    public AudioMuter(JobObject? job, Action<string>? log, bool trackOnly = false, Action? onJournaled = null, bool startMuted = true,
                      Func<IEnumerable<string>>? storeApps = null, Action<string>? storeLog = null)
    {
        _storeApps = storeApps;
        _storeLog = storeLog;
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
    /// Restores every session's original mute state, stays until that is in effect for new copies of the apps too (see
    /// <see cref="Settle"/>) and unregisters the notifications. Call after the job is drained. In watchdog mode only the
    /// apps given to <see cref="Guard"/> are restored; without that call the sessions are just let go of.
    /// </summary>
    public void RestoreAndStop()
    {
        if (_thread is null) return;
        _stopping = true;
        _stop.Set();
        // Bounded by the waits inside Restore: processes gone, sessions expired and the commit (extended once at most).
        int limitMs = ExitWaitMs + ExpiryWaitMs + 2 * (_trackOnly ? WatchdogCommitTimeoutMs : CommitTimeoutMs) + 3000;
        if (!_thread.Join(limitMs))
            Console.Error.WriteLine($"ghostspawn: audio: restore did not finish within {limitMs / 1000} s");
        _thread = null;
    }

    /// <summary>Watchdog mode: lets go of the job's sessions (ghostspawn has unmuted them) but keeps watching for new ones,
    /// in case ghostspawn is killed before it has finished.</summary>
    public void LetGo()
    {
        Volatile.Write(ref _letGo, 1);
        _wake.Set();
        _letGoDone.Wait(3000);
    }

    /// <summary>
    /// Watchdog mode, as soon as ghostspawn was killed: from now on the user's own copies of <paramref name="apps"/> that
    /// start with the inherited mute are unmuted here, since ghostspawn no longer does. Returns at once.
    /// </summary>
    /// <param name="killedAt">When that was (UTC FILETIME). On a busy machine the watchdog can be seconds late.</param>
    public void Guard(RunId run, IReadOnlyDictionary<string, long> apps, long killedAt, Action<string> log)
    {
        _log = log;
        _restoreRun = run;
        _killedAt = killedAt;
        _restoreApps = apps;
        _wake.Set();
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
            using var store = _trackOnly && _storeApps is null ? null : PersistedMute.Watcher.TryCreate();
            WaitHandle[] wake = store is null ? [_stop, _wake] : [_stop, _wake, store.Changed];
            bool storeChanged = false, woken = false;
            do
            {
                try
                {
                    int want = Interlocked.Exchange(ref _wantMuting, -1);
                    if (want >= 0) ApplyMuting(want == 1);
                    if (Interlocked.Exchange(ref _letGo, 0) == 1) DropSessions();
                    if (_restoreApps is not null) StartGuarding();
                    // A device notification or a toggle (woken) looks at the endpoints right away: a session on a device
                    // that just appeared or became the default must not wait for the next periodic refresh.
                    bool refresh = woken || (_trackOnly ? !storeChanged || _restoreApps is not null : polls++ % DeviceRefreshPolls == 0);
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
                    if (storeChanged || refresh) GuardPersisted();
                    PruneOutside();
                }
                catch (Exception ex)
                {
                    _log?.Invoke($"audio: poll failed: {ex.Message}");
                }
                int woke = WaitHandle.WaitAny(wake, !_trackOnly ? SafetyPollMs : _restoreApps is null ? TrackPollMs : GuardPollMs);
                if (woke == 0) break;
                woken = woke == 1;
                storeChanged = woke == 2;
            } while (true);

            // Still watching the endpoints: the user may open a copy before the unmute is in effect.
            try { Restore(); }
            finally
            {
                _closed = true;
                Detach();
            }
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
    ///
    /// In an app container this only changes ghostspawn's private copy of the registry, which Windows never reads. There the
    /// watchdog, which runs outside of it, does the same for the apps ghostspawn has journaled.
    /// </summary>
    private void GuardPersisted()
    {
        string[] apps;
        if (_trackOnly) apps = _storeApps?.Invoke().ToArray() ?? [];
        else lock (_gate) apps = _appOriginallyMuted.Where(kv => !kv.Value).Select(kv => kv.Key).ToArray();
        if (apps.Length == 0) return;
        var r = PersistedMute.Unmute(apps, _log ?? _storeLog);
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
        if (_closed) return;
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
            EnumerateExisting(manager, InitialEnumeration);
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
            }
            foreach (var app in _muted.Values.Where(m => !m.OriginallyMuted).Select(m => m.AppKey).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (on)
                {
                    _unmutedAt.Remove(app);
                    AudioJournal.Add(app);
                    Journaled(app);
                }
                else NoteUnmuted(app);
            }
            if (on) foreach (var app in _muted.Values.Select(m => m.AppKey).Distinct(StringComparer.OrdinalIgnoreCase)) GuardOutside(app);
        }
        // Muting again: also take every session of the job that exists right now, in case one was not tracked yet.
        if (on) foreach (var m in Snapshot()) EnumerateExisting(m, "re-mute");
        _log?.Invoke($"audio: {(on ? "muting" : "unmuted")} the job's audio on request at +{_clock.ElapsedMilliseconds} ms " +
                     $"({changed} session(s) changed{(failed > 0 ? $", {failed} already gone" : "")})");
        MutingChanged?.Invoke(on);
    }

    /// <summary>This run now has a journal entry for <paramref name="appKey"/>; the first time, starts the watchdog. Call under _gate.</summary>
    private void Journaled(string appKey)
    {
        _claimed.Add(appKey);
        if (Interlocked.Exchange(ref _journaled, 1) == 0 && _onJournaled is { } cb) ThreadPool.QueueUserWorkItem(_ => cb());
    }

    /// <summary>The app was unmuted while it runs. Its entry stays, with the time: the unmute must still take effect. Call under _gate.</summary>
    private void NoteUnmuted(string appKey)
    {
        if (!_claimed.Contains(appKey)) return;
        long at = PersistedMute.NowAfterOwnWrites();
        _unmutedAt[appKey] = at;
        AudioJournal.MarkUnmuted(ParallelRuns.Own, appKey, at);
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
        if (_closed || newSession == 0) return;
        // Never wait for _gate without a limit here: Windows holds its own audio lock during this call, and the thread that
        // has _gate may be waiting for that one. When it is busy, the audio thread enumerates the sessions right after.
        if (!Monitor.TryEnter(_gate, CallbackLockMs))
        {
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
        if (pids is null) // the job could not be read: classify nothing (a poll retries), never "outside"
        {
            if (via == InitialEnumeration) lock (_gate) _undecidedExisting.Add(pid);
            return;
        }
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
            // Muted already: by the user, or by a ghostspawn whose unmute is still outstanding (the journal knows)? Only apps
            // that must be unmuted again get an entry: an app the user had muted stays right even if nobody restores it.
            bool original = false;
            if (mute || wasMuted != 0)
            {
                original = AudioJournal.Claim(appKey, wasMuted != 0, mute, out bool journaled);
                if (journaled) Journaled(appKey);
            }
            // Not muting (--allow-audio, or unmuted from the tray): the session is only tracked, so that a later Mute
            // reaches it; one that starts with a mute another ghostspawn left behind gets its own state back.
            if (!mute && wasMuted != 0 && !original && volume.SetMute(0, EventContext) >= 0) NoteUnmuted(appKey);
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
    /// A session of a process outside the job. A new one of an app ghostspawn is muting that inherited the persisted mute is
    /// unmuted once; every one is remembered for <see cref="GuardOutside"/>. New is every session that was not there when we
    /// first looked at its device: normally its notification comes first, but a poll can be faster, or find one whose
    /// notification was skipped or never came. (Up to 0.4.3 a poll took such a copy for one the user had muted.)
    /// A watchdog only remembers them while its ghostspawn lives, and unmutes from <see cref="Guard"/> on.
    /// </summary>
    private void HandleOutside(IAudioSessionControl2 session, uint pid, string via)
    {
        bool existing = via == InitialEnumeration;
        if (IsOtherRun(pid) is var other && other != false)
        {
            if (other is null && existing) lock (_gate) _undecidedExisting.Add(pid); // still not a new session when a poll knows more
            return;
        }
        session.GetSessionInstanceIdentifier(out nint instPtr);
        string? instance = TakeString(instPtr);
        if (instance is null) return;
        bool expired = session.GetState(out int state) >= 0 && state == AudioSessionStateExpired;
        var volume = (ISimpleAudioVolume)session;
        lock (_gate)
        {
            if (_closed) return;
            if (_muted.ContainsKey(instance)) return; // a process of the job that is just ending: the job no longer lists it
            if (expired) { _outside.Remove(instance); return; } // its process is gone; do not keep the session alive
            if (_outside.TryGetValue(instance, out var known))
            {
                known.SeenRound = _pollRound;
                if (volume.GetMute(out int nowMuted) < 0) return;
                if (nowMuted != 0 && !known.Muted && _guarding) _userMutedApps.Add(known.AppKey);
                known.Muted = nowMuted != 0;
                if (known.Muted && (!_trackOnly || _guarding)) _userMutedPids.Add(pid); // muted after ghostspawn saw it: the user's choice
                return;
            }

            session.GetSessionIdentifier(out nint idPtr);
            string appKey = AppKey(TakeString(idPtr) ?? instance);
            if (volume.GetMute(out int muted) < 0) return;
            if (muted != 0 && WaitGone(pid, 0)) return; // a process that is just ending, perhaps of a job: not a copy in use
            existing |= _undecidedExisting.Contains(pid);
            var entry = new Outside(volume, pid, appKey) { Muted = muted != 0, SeenRound = _pollRound, OpenedAt = existing ? StartOf(pid) : PersistedMute.Now() };
            _outside[instance] = entry;

            if (!entry.Muted || (_trackOnly && !_guarding)) return;
            if ((!existing || OpenedAroundKill(entry)) && IsOurs(appKey) && !_userMutedPids.Contains(pid)) UnmuteOutside(entry);
            else LeaveMuted(entry);
        }
    }

    private const string InitialEnumeration = "initial enumeration";

    /// <summary>Watchdog: the copy was opened when its ghostspawn had just been killed, or too shortly before that to be sure that
    /// ghostspawn still unmuted it. Judged by the time of the kill, since a busy machine can start the watchdog seconds late.</summary>
    private bool OpenedAroundKill(Outside o) => _trackOnly && _killedAt != 0 && o.OpenedAt >= _killedAt - Ms(JustOpenedMs);

    /// <summary>When the process started (UTC FILETIME); 0 if that cannot be told.</summary>
    private static long StartOf(uint pid) => ParallelRuns.StartTicks((int)pid) is { } ticks ? new DateTime(ticks, DateTimeKind.Utc).ToFileTimeUtc() : 0;

    /// <summary>A muted copy outside the job that ghostspawn did not mute: the user's choice. Call under _gate.</summary>
    private void LeaveMuted(Outside o)
    {
        if (_userMutedPids.Add(o.Pid) && IsOurs(o.AppKey))
            _log?.Invoke($"audio: left pid {o.Pid} ({ShortApp(o.AppKey)}, outside the job) muted: it was muted before, by the user");
    }

    /// <summary>True for an app ghostspawn (or, in watchdog mode, the killed ghostspawn) muted and that was unmuted before. Call under _gate.</summary>
    private bool IsOurs(string appKey) =>
        _trackOnly ? _restoreApps?.ContainsKey(appKey) == true : _appOriginallyMuted.TryGetValue(appKey, out bool wasMuted) && !wasMuted;

    /// <summary>Unmutes a copy outside the job that started with the mute Windows persisted for the app. Call under _gate.</summary>
    private void UnmuteOutside(Outside o)
    {
        int hr = o.Volume.SetMute(0, EventContext);
        if (hr < 0) { _log?.Invoke($"audio: unmuting new session of pid {o.Pid} (outside the job) failed: 0x{hr:X8}"); return; }
        o.Muted = false;
        OutsideUnmuted++;
        _log?.Invoke($"audio: unmuted new session of pid {o.Pid} ({ShortApp(o.AppKey)}, outside the job) at +{_clock.ElapsedMilliseconds} ms: " +
                     "it inherited the mute Windows persisted for the app");
    }

    /// <summary>
    /// The run is over, but until Windows applies the unmute (~5 s, see <see cref="Settle"/>) a copy the user opens still
    /// starts muted: from now on, a muted session that shows up is unmuted once, however it was found. A watchdog also
    /// takes over the copies that opened in the last moments before its ghostspawn was killed, or since then.
    /// </summary>
    private void StartGuarding()
    {
        lock (_gate)
        {
            if (_guarding) return;
            _guarding = true;
            if (!_trackOnly) return;
            foreach (var o in _outside.Values)
            {
                if (o.Volume.GetMute(out int muted) < 0) continue;
                o.Muted = muted != 0;
                if (!o.Muted) continue;
                if (IsOurs(o.AppKey) && OpenedAroundKill(o)) UnmuteOutside(o);
                else LeaveMuted(o);
            }
        }
    }

    /// <summary>
    /// A process of another ghostspawn run that is muting the same app is neither the user's copy nor ours: leave it to
    /// that run. Decided once per pid: a run publishes its job before its command starts, so the answer cannot change.
    /// Null while it cannot be told.
    /// </summary>
    private bool? IsOtherRun(uint pid)
    {
        lock (_gate) { if (_otherRunPids.TryGetValue(pid, out bool known)) return known; }
        if (ParallelRuns.IsInOtherRun(pid) is not { } other) return null;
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
        try { return _job is null ? [] : new HashSet<uint>(_job.ProcessIds); }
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

    /// <summary>An app whose unmute is not in effect for new copies yet.</summary>
    private sealed class Unmuting(string app)
    {
        public string App { get; } = app;
        public long Since { get; set; }      // when it was unmuted (UTC FILETIME)
        public bool Unmuted { get; set; }    // the audio service has accepted an unmute
        public long Deadline { get; set; }
        public long LastDeadline { get; init; }
    }

    private void Restore()
    {
        StartGuarding();
        Muted[] all;
        lock (_gate) { all = _muted.Values.ToArray(); _muted.Clear(); }
        var ownedApps = _restoreApps;
        if (_trackOnly && ownedApps is null) { ReleaseSessions(all); return; } // clean exit: ghostspawn has unmuted them itself

        var cmp = StringComparer.OrdinalIgnoreCase;
        // Both ghostspawn and the watchdog restore only after the job's processes were killed: wait for them to be gone
        // (the job counts them out before they are), then for their sessions to expire.
        var dead = all.Select(m => m.Pid).Distinct().Where(pid => WaitGone(pid, ExitWaitMs)).ToHashSet();
        AwaitExpired(all, dead);

        RunId run = _trackOnly ? _restoreRun : ParallelRuns.Own;
        int timeoutMs = _trackOnly ? WatchdogCommitTimeoutMs : CommitTimeoutMs;
        long start = PersistedMute.Now();
        var apps = new Dictionary<string, Unmuting>(cmp);
        string[] claimed;
        lock (_gate) claimed = ownedApps is not null ? ownedApps.Keys.ToArray() : _claimed.ToArray();
        foreach (string app in claimed)
        {
            // Unmuted before (from the tray, or by ghostspawn before it was killed itself)? Then that time counts.
            long before = ownedApps is not null ? ownedApps[app] : _unmutedAt.GetValueOrDefault(app);
            bool already = before != 0 && all.Where(m => cmp.Equals(m.AppKey, app)).All(m => m.Volume.GetMute(out int muted) < 0 || muted == 0);
            apps[app] = new Unmuting(app)
            {
                Since = already ? before : 0,
                Unmuted = already,
                Deadline = already ? Math.Max(before + Ms(timeoutMs), start + Ms(2000)) : start + Ms(timeoutMs),
                LastDeadline = start + Ms(2 * timeoutMs),
            };
        }

        // First the mute Windows persisted (outside an app container that takes effect at once), then the sessions: the audio
        // service's own write, some seconds from now, is then later than ours and proves that the unmute is in effect.
        var persisted = PersistedMute.Unmute(apps.Values.Where(a => a.Since == 0).Select(a => a.App), _log);
        PersistedCleared += persisted.Cleared;
        long now = PersistedMute.NowAfterOwnWrites();
        foreach (var a in apps.Values.Where(a => a.Since == 0)) a.Since = now;
        int restored = 0, failed = 0;
        foreach (var m in all)
        {
            if (_trackOnly && !apps.ContainsKey(m.AppKey)) continue;
            int hr = m.Volume.SetMute(m.OriginallyMuted ? 1 : 0, EventContext);
            if (hr < 0) { failed++; _log?.Invoke($"audio: restoring pid {m.Pid} failed: 0x{hr:X8}"); continue; }
            restored++;
            if (!m.OriginallyMuted && apps.TryGetValue(m.AppKey, out var a)) a.Unmuted = true;
        }

        // The journal knows from here on that the unmute is under way (and since when), in case this process is killed too.
        // An app a newer or still running ghostspawn mutes as well is that one's to restore.
        var pending = apps.Values.Where(a => !HandedOver(run, a)).ToList();
        if (all.Length > 0) BeforeRelease?.Invoke();
        ReleaseSessions(all);
        var stuck = Settle(run, pending);

        if (all.Length > 0)
            _log?.Invoke($"audio: restored original mute state of {restored} session(s)" + (failed > 0 ? $", {failed} failed" : "") +
                         (_trackOnly ? "" : $" (caught {MutedByNotification} by notification, {MutedByEnumeration} by enumeration") +
                         (OutsideUnmuted > 0 ? $"; unmuted {OutsideUnmuted} session(s) outside the job" : "") +
                         (PersistedCleared > 0 ? $"; cleared Windows' persisted mute {PersistedCleared} time(s)" : "") + (_trackOnly ? "" : ")"));
        foreach (var a in stuck)
        {
            _log?.Invoke($"audio: could not unmute {ShortApp(a.App)}; left for the next ghostspawn run");
            if (_trackOnly) AudioJournal.Abandon(run, a.App); // ghostspawn itself leaves its entry: its watchdog tries once more
        }
        if (stuck.Count > 0 && !_trackOnly)
            Console.Error.WriteLine($"ghostspawn: audio: could not restore {stuck.Count} app(s); if an app stays muted, unmute it in the Volume mixer");
    }

    private bool HandedOver(RunId run, Unmuting a)
    {
        var (outcome, since) = AudioJournal.Settle(run, a.App, a.Unmuted ? a.Since : 0, evidence: 0, graceMs: 0);
        a.Since = Math.Max(a.Since, since);
        if (outcome != AudioJournal.Outcome.HandedOver) return false;
        LogHandover(a);
        return true;
    }

    private void LogHandover(Unmuting a) =>
        _log?.Invoke($"audio: handed {ShortApp(a.App)} over to another ghostspawn run that mutes it now");

    /// <summary>
    /// Stays until the unmute of <paramref name="pending"/> is in effect, i.e. until a copy of the app that starts now starts
    /// unmuted, and only then takes the app out of the journal. Returns the apps for which that did not work out.
    ///
    /// Measured (2026-12-24, see <see cref="PersistedMute"/>): a copy that starts after the unmute but before the audio service
    /// has written it down, normally 5 s later, still starts muted. Up to 0.4.2 the watchdog cleaned the journal at once, so a
    /// ghostspawn started in that window took the mute for the user's own and put it back at its end, for good. Therefore:
    ///  * the proof is the audio service's own write to its store after the unmute, not a fixed wait. A write within the first
    ///    second is not trusted alone, since it can be the late record of the process's death: then the full window passes;
    ///  * the journal entry stays until then. A ghostspawn that starts the app meanwhile sees that the mute is ghostspawn's,
    ///    adds a newer entry, and this one steps back at its next look, without touching the new run's session or entry;
    ///  * a copy the user opens meanwhile is unmuted when its session appears (<see cref="HandleOutside"/>). If the user mutes
    ///    it after that, that is their choice and ends the wait.
    /// </summary>
    private List<Unmuting> Settle(RunId run, List<Unmuting> pending)
    {
        var stuck = new List<Unmuting>();
        if (pending.Count == 0) return stuck;
        using var store = PersistedMute.Watcher.TryCreate();
        WaitHandle[] wake = store is null ? [_wake] : [_wake, store.Changed];
        bool woken = false;
        while (true)
        {
            LookForNewCopies(woken);
            foreach (var a in pending.ToArray())
            {
                if (!SettleOne(run, a, out bool gaveUp)) continue;
                pending.Remove(a);
                if (gaveUp) stuck.Add(a);
            }
            if (pending.Count == 0) return stuck;
            int woke = WaitHandle.WaitAny(wake, GuardPollMs);
            woken = woke == 0;
            if (woke == 1) store!.Arm(); // before reading it, so a change made meanwhile signals again
        }
    }

    private void LookForNewCopies(bool devicesChanged)
    {
        try
        {
            if (devicesChanged && _enumerator is not null) AttachNewEndpoints(_enumerator);
            else foreach (var m in Snapshot()) EnumerateExisting(m, "poll");
        }
        catch (Exception ex) { _log?.Invoke($"audio: poll failed: {ex.Message}"); }
    }

    /// <summary>True once nothing is left to do for the app.</summary>
    private bool SettleOne(RunId run, Unmuting a, out bool gaveUp)
    {
        gaveUp = false;
        bool UserMuted() { lock (_gate) return _userMutedApps.Contains(a.App); }
        var state = PersistedMute.Observe(a.App);
        long now = PersistedMute.Now();
        if (state.Muted && !UserMuted())
        {
            // A dying session's late record, or an entry of another device: undo it, and wait for a write after that.
            var cleared = PersistedMute.Unmute([a.App], _log);
            if (cleared.Cleared > 0)
            {
                PersistedCleared += cleared.Cleared;
                a.Since = PersistedMute.NowAfterOwnWrites();
                a.Deadline = Math.Min(a.LastDeadline, Math.Max(a.Deadline, now + Ms(CommitTimeoutMs)));
            }
        }
        // Nobody holds a session of the app any more (it was killed before the watchdog was ready), so the audio service has
        // nothing to write: then the value cleared above is what counts, provided that it is the real one.
        bool clearedDirectly = !a.Unmuted && !state.Muted && !PersistedMute.IsPrivateCopy && now >= a.Since + Ms(CommitWindowMs);
        bool inEffect = clearedDirectly || (!state.Muted && state.ServiceWrite >= a.Since
            && (state.ServiceWrite >= a.Since + Ms(EarlyWriteMs) || now >= a.Since + Ms(CommitWindowMs)));
        bool late = now >= a.Deadline;
        gaveUp = late && !inEffect && (state.Muted || !a.Unmuted);
        if (inEffect || late) LookForNewCopies(false); // a copy opened just before the commit may only show up now
        bool userMuted = UserMuted();

        long evidence = userMuted || clearedDirectly || (late && !gaveUp) ? long.MaxValue : inEffect ? state.ServiceWrite : 0;
        var (outcome, since) = AudioJournal.Settle(run, a.App, a.Unmuted ? a.Since : 0, evidence, graceMs: userMuted ? 0 : inEffect ? 5000 : 15000);
        if (outcome == AudioJournal.Outcome.Waiting)
        {
            a.Since = Math.Max(a.Since, since); // an older run handed over to this one after a later unmute
            return gaveUp;
        }
        gaveUp = false;
        if (outcome == AudioJournal.Outcome.HandedOver) LogHandover(a);
        else if (userMuted) _log?.Invoke($"audio: the user muted their own copy of {ShortApp(a.App)}: left as it is");
        else if (clearedDirectly) _log?.Invoke($"audio: unmuted {ShortApp(a.App)}: it had no session left, so its persisted mute was cleared directly");
        else if (inEffect) _log?.Invoke($"audio: unmuted {ShortApp(a.App)}: the audio service committed the restored state after {(state.ServiceWrite - a.Since) / 10000} ms");
        else _log?.Invoke($"audio: unmuted {ShortApp(a.App)}: no commit by the audio service seen within {(now - a.Since) / 10000} ms");
        return true;
    }

    private const int EarlyWriteMs = 1000;
    private const int CommitWindowMs = 6500;
    private static long Ms(int ms) => ms * 10_000L;

    private void DropSessions()
    {
        GuardPersisted(); // the last time: from here on the audio service's own writes are ghostspawn's proof
        _storeApps = null;
        Muted[] all;
        lock (_gate) { all = _muted.Values.ToArray(); _muted.Clear(); }
        ReleaseSessions(all);
        _letGoDone.Set();
    }

    /// <summary>
    /// Before restoring the session of a process that has died: waits until the audio service reports the session as
    /// expired, i.e. it has processed the death.
    ///
    /// Measured on Windows 11 (2026-12-12): when a session's process dies, the audio service records the session's mute
    /// at that moment as the state the app's next session starts with. That happens asynchronously. A SetMute(false)
    /// that arrives before it is overwritten by the death's "muted", and the next normal start of the app is muted. A
    /// SetMute(false) after it is kept, and takes effect at the service's next commit (see <see cref="Settle"/>).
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

    /// <summary>
    /// A session of <paramref name="app"/> has just been caught by this run. Returns true if the app was muted by the user
    /// before (its mute is not ghostspawn's), and records this run as the app's newest owner if it will have to unmute it.
    /// One step under the lock: an older run can only let go of the app before it (its unmute is in effect then) or after it
    /// (and sees that a newer run has taken over).
    /// </summary>
    /// <param name="wasMuted">The session started muted.</param>
    /// <param name="willMute">This run mutes it.</param>
    public static bool Claim(string app, bool wasMuted, bool willMute, out bool journaled)
    {
        bool original = wasMuted, added = false;
        Locked(j =>
        {
            bool ours = j.Apps.Contains(app, Cmp) || j.Entries.Any(e => Cmp.Equals(e.App, app))
                || j.Released.Any(r => Cmp.Equals(r.App, app) && r.Until > PersistedMute.Now());
            original = wasMuted && !ours;
            added = !original && (willMute || wasMuted);
            return added && Put(j, app);
        });
        journaled = added;
        return original;
    }

    /// <summary>Records that this process mutes <paramref name="app"/> (again).</summary>
    public static void Add(string app) => Locked(j => Put(j, app));

    private static bool Put(JournalFile j, string app)
    {
        if (j.Entries.FirstOrDefault(e => Cmp.Equals(e.App, app) && IsOf(e, ParallelRuns.Own)) is { } mine)
        {
            if (mine.Since == 0) return false;
            mine.Since = 0;
            return true;
        }
        long newest = j.Entries.Where(e => Cmp.Equals(e.App, app)).Select(e => e.Generation).DefaultIfEmpty().Max();
        j.Entries.Add(new JournalEntry { App = app, Pid = ParallelRuns.Own.Pid, Start = ParallelRuns.Own.Start, Generation = newest + 1 });
        return true;
    }

    /// <summary>Run <paramref name="run"/> has unmuted <paramref name="app"/> at <paramref name="since"/>.</summary>
    public static void MarkUnmuted(RunId run, string app, long since) => Locked(j =>
    {
        foreach (var e in j.Entries.Where(e => Cmp.Equals(e.App, app) && IsOf(e, run))) e.Since = Math.Max(e.Since, since);
        return true;
    });

    public enum Outcome
    {
        /// <summary>The unmute is not in effect yet (or the journal could not be read): ask again.</summary>
        Waiting,
        /// <summary>Another run owns the app now; this one has nothing left to do for it.</summary>
        HandedOver,
        /// <summary>Done: the app is out of the journal.</summary>
        Released,
    }

    /// <summary>
    /// One step of the end of <paramref name="run"/>'s responsibility for <paramref name="app"/>, called by that run or its
    /// watchdog. If another run that still lives, or one that muted the app later, owns the app as well, this run's entry goes
    /// and theirs is left alone. Otherwise the app leaves the journal once <paramref name="evidence"/> shows that the last
    /// unmute is in effect.
    /// </summary>
    /// <param name="since">When this run unmuted the app; 0 if it could not.</param>
    /// <param name="evidence">Time of the write that proves an unmute; 0 for none, long.MaxValue to stop waiting.</param>
    /// <param name="graceMs">A mute seen this long after the release still counts as ghostspawn's: a session that was created
    /// just before the unmute took effect may be looked at only after it.</param>
    /// <returns>Also the time from which on a write counts as proof.</returns>
    public static (Outcome Outcome, long Since) Settle(RunId run, string app, long since, long evidence, int graceMs)
    {
        var result = (Outcome.Waiting, since);
        Locked(j =>
        {
            var entries = j.Entries.Where(e => Cmp.Equals(e.App, app)).ToList();
            var mine = entries.Where(e => IsOf(e, run)).MaxBy(e => e.Generation);
            var next = entries.Where(e => !IsOf(e, run) && (IsNewer(e, mine) || IsRunning(e))).MaxBy(e => (e.Generation, e.Start));
            if (next is not null)
            {
                // If it is waiting for its unmute already, ours may be the later one.
                if (next.Since != 0) next.Since = Math.Max(next.Since, since);
                j.Entries.RemoveAll(e => Cmp.Equals(e.App, app) && IsOf(e, run));
                result = (Outcome.HandedOver, since);
                return true;
            }
            long last = Math.Max(since, mine?.Since ?? 0);
            if (evidence != 0 && evidence >= last)
            {
                // With it go the leftovers of runs before this one: they are repaired as well.
                j.Entries.RemoveAll(e => Cmp.Equals(e.App, app));
                j.Apps.RemoveAll(a => Cmp.Equals(a, app));
                j.Released.RemoveAll(r => Cmp.Equals(r.App, app));
                if (graceMs > 0) j.Released.Add(new ReleasedApp { App = app, Until = PersistedMute.Now() + graceMs * 10_000L });
                result = (Outcome.Released, last);
                return true;
            }
            result = (Outcome.Waiting, last);
            if (mine is null || mine.Since == last) return false;
            mine.Since = last;
            return true;
        });
        return result;
    }

    /// <summary>The apps <paramref name="run"/> has not restored yet, with the time it unmuted them (0: still muted).</summary>
    public static Dictionary<string, long> OwnedBy(RunId run)
    {
        var apps = new Dictionary<string, long>(Cmp);
        Locked(j =>
        {
            foreach (var e in j.Entries.Where(e => IsOf(e, run))) apps[e.App] = Math.Max(apps.GetValueOrDefault(e.App), e.Since);
            return false;
        });
        return apps;
    }

    /// <summary>Nobody could unmute <paramref name="app"/> for <paramref name="run"/>: it becomes an ownerless leftover, which the
    /// next run that mutes the app repairs.</summary>
    public static void Abandon(RunId run, string app) => Locked(j =>
    {
        if (j.Entries.RemoveAll(e => Cmp.Equals(e.App, app) && IsOf(e, run)) == 0) return false;
        if (!j.Apps.Contains(app, Cmp)) j.Apps.Add(app);
        return true;
    });

    private static bool IsOf(JournalEntry e, RunId run) => e.Pid == run.Pid && (e.Start == run.Start || e.Start == 0 || run.Start == 0);

    private static bool IsNewer(JournalEntry e, JournalEntry? than) =>
        than is not null && (e.Generation, e.Start).CompareTo((than.Generation, than.Start)) > 0;

    /// <summary>True if the ghostspawn that owns <paramref name="e"/> still runs; the start time guards against PID reuse.</summary>
    private static bool IsRunning(JournalEntry e)
    {
        nint h = Win32Process.OpenProcess(Win32Process.SYNCHRONIZE, false, (uint)e.Pid);
        if (h == 0) return false;
        try
        {
            if (Win32Process.WaitForSingleObject(h, 0) != Win32Process.WAIT_TIMEOUT) return false;
            return e.Start == 0 || ParallelRuns.StartTicks(e.Pid) is not { } now || now == e.Start; // 0: entry of ghostspawn 0.3.3 or older
        }
        finally { Win32Process.CloseHandle(h); }
    }

    /// <summary>
    /// The whole read-modify-write runs under the mutex (see <see cref="JournalStore"/>): concurrent runs and watchdogs
    /// each add or drop only their own entries, and none of them can overwrite another's update with a stale copy.
    /// <paramref name="action"/> returns whether it changed anything.
    /// </summary>
    private static void Locked(Func<JournalFile, bool> action)
    {
        try
        {
            JournalStore.WithLock(@"Local\GhostSpawn.AudioJournal", () =>
            {
                var journal = Read(out bool migrated);
                if (action(journal) || migrated) Write(journal);
                if (migrated) TryDelete(LegacyPath);
                return 0;
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException)
        {
            Console.Error.WriteLine($"ghostspawn: audio journal {FilePath}: {ex.Message}");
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
        journal.Released.RemoveAll(r => r.Until <= PersistedMute.Now());
        if (journal.Apps.Count == 0 && journal.Entries.Count == 0 && journal.Released.Count == 0) { TryDelete(FilePath); return; }
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        journal.Version = 3;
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
    public int Version { get; set; } = 3;
    /// <summary>Ownerless leftovers (and the whole journal of ghostspawn 0.3.1 and older).</summary>
    public List<string> Apps { get; set; } = [];
    public List<JournalEntry> Entries { get; set; } = [];
    /// <summary>Apps whose unmute took effect moments ago (see AudioJournal.Settle). Older versions ignore and drop them.</summary>
    public List<ReleasedApp> Released { get; set; } = [];
}

internal sealed class ReleasedApp
{
    public string App { get; set; } = "";
    /// <summary>UTC FILETIME; the entry means nothing after it.</summary>
    public long Until { get; set; }
}

internal sealed class JournalEntry
{
    public string App { get; set; } = "";
    /// <summary>The ghostspawn process that muted the app.</summary>
    public int Pid { get; set; }
    /// <summary>Start time (UTC ticks) of that process, so a reused PID is not mistaken for it; 0 in older journals.</summary>
    public long Start { get; set; }
    /// <summary>Higher than that of every entry the app had when this run muted it: the newest owner restores the app.</summary>
    public long Generation { get; set; }
    /// <summary>When the run unmuted the app (UTC FILETIME); 0 while it is muted. The entry stays until that is in effect.</summary>
    public long Since { get; set; }
}

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(JournalFile))]
internal sealed partial class JournalJson : JsonSerializerContext;

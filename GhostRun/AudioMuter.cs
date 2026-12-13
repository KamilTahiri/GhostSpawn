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
///    the mute on the expired session usually still updates the persisted value, and no sound can leak since
///    the processes are already gone. Because a session can expire with its process, the persisted value itself
///    (see <see cref="PersistedMute"/>) is also cleared, and while ghostrun runs it is kept at "unmuted" for apps
///    that were unmuted before, so even a kill of every process at once (watchdog included) leaves no mute behind;
///  * a journal (see <see cref="AudioJournal"/>) lists apps that are muted but not yet restored. If
///    ghostrun is killed before it can restore, its watchdog (see <see cref="Watchdog"/>, which runs this
///    class in track-only mode to hold the same sessions) restores them; failing that, the next run treats
///    those apps as originally unmuted;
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
    private readonly Dictionary<uint, bool> _otherRunPids = new();     // outside pids: true = a process of another ghostrun run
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

    /// <param name="trackOnly">Watchdog mode: only hold references to the job's sessions (no muting, no journal),
    /// so they can still be restored after the processes are gone.</param>
    /// <param name="onJournaled">Called once, on a pool thread, after the first journal entry was written.</param>
    public AudioMuter(JobObject job, Action<string>? log, bool trackOnly = false, Action? onJournaled = null)
    {
        _job = job;
        _log = log;
        _trackOnly = trackOnly;
        _onJournaled = onJournaled;
    }

    /// <summary>Normal mode: called on the restore, once the sessions of the killed processes have expired and before
    /// they are unmuted (ghostrun lets its watchdog go there, so that its own release is the last one).</summary>
    public Action? BeforeRestore { get; set; }

    /// <summary>Set once every playback endpoint has been enumerated and is being watched.</summary>
    public ManualResetEventSlim Ready { get; } = new(false);

    /// <summary>Statistics for tests and --verbose: how each session was caught.</summary>
    public int MutedByNotification { get; private set; }
    public int MutedByEnumeration { get; private set; }
    public int OutsideUnmuted { get; private set; }
    public int PersistedCleared { get; private set; }

    public void Start()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "ghostrun-audio" };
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
            Console.Error.WriteLine($"ghostrun: audio: restore did not finish within {limitMs / 1000} s");
        _thread = null;
        return _restoredApps;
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
            using var store = _trackOnly ? null : PersistedMute.Watcher.TryCreate();
            WaitHandle[] wake = store is null ? [_stop] : [_stop, store.Changed];
            bool storeChanged = false;
            do
            {
                try
                {
                    bool refresh = _trackOnly || polls++ % DeviceRefreshPolls == 0;
                    if (refresh)
                    {
                        enumerator ??= CreateEnumerator();
                        AttachNewEndpoints(enumerator);
                        Ready.Set();
                    }
                    else if (!storeChanged)
                    {
                        foreach (var m in Snapshot()) EnumerateExisting(m, "poll");
                    }
                    if (storeChanged) store!.Arm(); // before reading it, so a change made meanwhile signals again
                    if (!_trackOnly && (storeChanged || refresh)) GuardPersisted();
                    PruneOutside();
                }
                catch (Exception ex)
                {
                    _log?.Invoke($"audio: poll failed: {ex.Message}");
                }
                int woke = WaitHandle.WaitAny(wake, _trackOnly ? TrackPollMs : SafetyPollMs);
                if (woke == 0) break;
                storeChanged = woke == 1;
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
    /// unmuted before ghostrun are guarded; an app the user had muted keeps its persisted mute.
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
            if (!original)
            {
                // Only apps that must be unmuted again need a journal entry: an app that was muted stays right
                // even if nobody restores it.
                AudioJournal.Add(appKey);
                if (Interlocked.Exchange(ref _journaled, 1) == 0 && _onJournaled is { } cb) ThreadPool.QueueUserWorkItem(_ => cb());
            }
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
    /// A process of another ghostrun run that is muting the same app is neither the user's copy nor ours: leave it to
    /// that run. Decided once per pid: a run publishes its job before its command starts, so the answer cannot change.
    /// </summary>
    private bool IsOtherRun(uint pid)
    {
        lock (_gate) { if (_otherRunPids.TryGetValue(pid, out bool known)) return known; }
        bool other = ParallelRuns.IsInOtherRun(pid);
        lock (_gate) _otherRunPids[pid] = other;
        if (other) _log?.Invoke($"audio: pid {pid} belongs to another ghostrun run: left to that run");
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

    private HashSet<uint> JobPids()
    {
        try { return new HashSet<uint>(_job.ProcessIds); }
        catch { return new HashSet<uint>(); } // job already closed
    }

    private void Restore()
    {
        Muted[] all;
        lock (_gate) { all = _muted.Values.ToArray(); _muted.Clear(); }
        var cmp = StringComparer.OrdinalIgnoreCase;
        // Both ghostrun and the watchdog restore only after the job's processes were killed: wait for them to be gone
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
            return;
        }
        int restored = 0, failed = 0;
        var failedApps = new HashSet<string>(cmp);
        // Apps whose process died while ghostrun had their session muted: the audio service recorded them as muted.
        string[] diedMuted = all.Where(m => !m.OriginallyMuted && dead.Contains(m.Pid)).Select(m => m.AppKey).Distinct(cmp).ToArray();
        if (all.Length > 0) BeforeRestore?.Invoke();
        DateTime unmutedAt = DateTime.UtcNow;
        foreach (var m in all)
        {
            int hr = m.Volume.SetMute(m.OriginallyMuted ? 1 : 0, EventContext);
            if (hr < 0) { failed++; failedApps.Add(m.AppKey); _log?.Invoke($"audio: restoring pid {m.Pid} failed: 0x{hr:X8}"); continue; }
            restored++;
            _restoredApps.Add(m.AppKey);
        }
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
        // copy started right after ghostrun exits. Wait for the commit, so that ghostrun's exit means "restored".
        string[] pending = diedMuted.Where(a => !failedApps.Contains(a)).ToArray();
        // Measured: releasing the last reference alone leaves 7 of 15 copies started right after ghostrun muted; with
        // this wait, none. So the wait stays, even though ghostrun now releases last.
        if (pending.Length > 0) PersistedMute.WaitForCommit(pending, unmutedAt, CommitTimeoutMs, _log);

        foreach (var key in all.Select(m => m.AppKey).Distinct(cmp).Where(k => !failedApps.Contains(k))) AudioJournal.Remove(key);
        if (all.Length > 0)
            _log?.Invoke($"audio: restored original mute state of {restored} session(s)" + (failed > 0 ? $", {failed} failed" : "") +
                         $" (caught {MutedByNotification} by notification, {MutedByEnumeration} by enumeration" +
                         (OutsideUnmuted > 0 ? $"; unmuted {OutsideUnmuted} session(s) outside the job" : "") +
                         (PersistedCleared > 0 ? $"; cleared Windows' persisted mute {PersistedCleared} time(s)" : "") + ")");
        if (failedApps.Count > 0)
            Console.Error.WriteLine($"ghostrun: audio: could not restore {failedApps.Count} app(s); if an app stays muted, unmute it in the Volume mixer");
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
    /// audio service applies the state when the last reference goes away (once ghostrun has let its watchdog go, this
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
}

/// <summary>
/// Apps whose mute ghostrun has not restored yet, in <c>%USERPROFILE%\.ghostrun\audio-journal.json</c>
/// (override the folder with GHOSTRUN_HOME). Not under %LOCALAPPDATA%: when ghostrun is started from an
/// MSIX-packaged app (e.g. Claude Desktop), Windows silently redirects files created there into the
/// package's LocalCache, so a terminal run and an agent run would each see their own journal. The user
/// profile root is not virtualized. Guarded by a per-session mutex since several ghostruns may run at once.
///
/// Each entry names the ghostrun that owns it, so a watchdog restores only its own parent's apps and never
/// those of another ghostrun that is still running. Entries without an owner (<c>apps</c>, also the format
/// of ghostrun 0.3.1 and older) are leftovers nobody restored; the next run that mutes the app repairs them.
/// </summary>
internal static class AudioJournal
{
    public static string FilePath { get; } = Path.Combine(JournalStore.Folder, "audio-journal.json");

    /// <summary>The previous location (ghostrun 0.1): migrated once, then deleted.</summary>
    private static readonly string LegacyPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GhostRun", "audio-restore.txt");

    private static StringComparer Cmp => StringComparer.OrdinalIgnoreCase;

    /// <summary>True if some ghostrun muted <paramref name="key"/> and has not restored it (yet).</summary>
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
    /// by a ghostrun that is gone). Entries of other ghostruns that are still running stay.
    /// </summary>
    public static void Remove(string key) => Locked(j =>
    {
        int me = Environment.ProcessId;
        j.Entries.RemoveAll(e => Cmp.Equals(e.App, key) && (e.Pid == me || !IsRunning(e)));
        j.Apps.RemoveAll(a => Cmp.Equals(a, key));
        return true;
    }, write: true);

    /// <summary>The apps owned by <paramref name="pid"/> (a ghostrun that has exited).</summary>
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

    /// <summary>True if the ghostrun that owns <paramref name="e"/> still runs; the start time guards against PID reuse.</summary>
    private static bool IsRunning(JournalEntry e)
    {
        nint h = Win32Process.OpenProcess(Win32Process.SYNCHRONIZE, false, (uint)e.Pid);
        if (h == 0) return false;
        try
        {
            if (Win32Process.WaitForSingleObject(h, 0) != Win32Process.WAIT_TIMEOUT) return false;
            return e.Start == 0 || StartTicks(e.Pid) is not { } now || now == e.Start; // 0: entry of ghostrun 0.3.3 or older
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
            return JournalStore.WithLock(@"Local\GhostRun.AudioJournal", () =>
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
            Console.Error.WriteLine($"ghostrun: audio journal {FilePath}: {ex.Message}");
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
    /// <summary>Ownerless leftovers (and the whole journal of ghostrun 0.3.1 and older).</summary>
    public List<string> Apps { get; set; } = [];
    public List<JournalEntry> Entries { get; set; } = [];
}

internal sealed class JournalEntry
{
    public string App { get; set; } = "";
    /// <summary>The ghostrun process that muted the app.</summary>
    public int Pid { get; set; }
    /// <summary>Start time (UTC ticks) of that process, so a reused PID is not mistaken for it; 0 in older journals.</summary>
    public long Start { get; set; }
}

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(JournalFile))]
internal sealed partial class JournalJson : JsonSerializerContext;

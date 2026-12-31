using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using GhostSpawn.Native;

namespace GhostSpawn;

internal sealed record GhostSpawnOptions(
    IReadOnlyList<string> Command,
    string? DesktopName,
    TimeSpan? Timeout,
    bool WaitAll,
    bool Verbose,
    string? ScreenshotPath = null,
    bool AllowAudio = false,
    bool KeepGpu = false,
    bool NoTray = false,
    bool SoftwareRender = false);

/// <summary>
/// Runs a command on a private, never-switched-to desktop inside a kill-on-close Job Object.
/// Exit code: the child's exit code; 124 on --timeout; 130 on Ctrl+C / Ctrl+Break / console close / a stop from the tray.
/// </summary>
internal sealed unsafe class GhostSpawner
{
    public const int ExitTimeout = 124;
    public const int ExitInterrupted = 130;

    private static GhostSpawner? s_current;

    private const int AudioReadyMs = 3000; // normally some 100 ms

    private readonly GhostSpawnOptions _options;
    private readonly ManualResetEvent _cancel = new(false);
    private readonly ManualResetEvent _cleanupDone = new(false);
    private readonly object _cleanupLock = new();
    private volatile string? _cancelReason;

    private HiddenDesktop? _desktop;
    private JobObject? _job;
    private SuspendedProcess? _process;
    private AudioMuter? _audio;
    private bool _wpfSoftware;
    private IDisposable? _registration;
    private EventWaitHandle? _stop; // set by the tray icon's Stop (see TrayIcon)
    private EventWaitHandle? _muteRequest, _unmuteRequest; // set by the tray icon's Mute / Unmute toggle
    private readonly ManualResetEvent _controlDone = new(false);
    private Thread? _control;
    private InstanceCheck? _instance;
    private long _resumedAt;
    private int? _mainExitCode;          // set once the main process has exited
    private TimeSpan? _mainExitedAfter;  // how long after ResumeThread
    private bool _cleanedUp;
    private readonly string _jobName = $@"Local\GhostSpawn.Job.{Environment.ProcessId}.{Guid.NewGuid():N}";
    private readonly object _watchdogLock = new();
    private readonly List<RunningWatchdog> _watchdogs = []; // under _watchdogLock; at most one per scope

    /// <param name="Release">Set on a normal shutdown: the watchdog lets go of the audio sessions (see <see cref="ReleaseWatchdogs"/>).</param>
    /// <param name="Released">Set by the watchdog once it has.</param>
    private sealed record RunningWatchdog(string Scope, uint Pid, EventWaitHandle Release, EventWaitHandle Released);

    public GhostSpawner(GhostSpawnOptions options) => _options = options;

    private void Log(string message)
    {
        if (_options.Verbose) Console.Error.WriteLine($"[ghostspawn] {message}");
    }

    public int Run()
    {
        s_current = this;
        Win32Error.ThrowIfFalse(Win32Process.SetConsoleCtrlHandler(&OnConsoleCtrl, true), "SetConsoleCtrlHandler(add)");
        try
        {
            WpfRendering.RepairIfOrphaned(_options.Verbose ? Log : null);
            if (_options.SoftwareRender || (_options.ScreenshotPath is not null && !_options.KeepGpu))
                _wpfSoftware = WpfRendering.Acquire(_options.Verbose ? Log : null); // before the command can start a WPF renderer

            // PID + random part: a desktop outlives its creator while any process still holds a handle to it, so a PID
            // alone could reopen a dead run's desktop, and a parallel run's windows would then bleed into this capture.
            string desktopName = _options.DesktopName ?? $"GhostSpawn_{Environment.ProcessId}_{Guid.NewGuid():N}";
            _desktop = HiddenDesktop.Create(desktopName);
            Log($"CreateDesktopW(\"{desktopName}\", GENERIC_ALL) -> 0x{_desktop.DangerousHandle:X} ({_desktop.FullName})");

            _job = JobObject.CreateKillOnClose(_jobName);
            Log($"CreateJobObjectW(\"{_jobName}\") -> 0x{_job.DangerousHandle:X} (KILL_ON_JOB_CLOSE | DIE_ON_UNHANDLED_EXCEPTION)");
            var (app, commandLine) = CommandLineBuilder.Build(_options.Command);
            Log($"command line: {commandLine}" + (app is null ? "" : $"  [image: {app}]"));

            // The stop event exists before the run is published, so the tray never lists a run it cannot stop.
            _stop = new EventWaitHandle(false, EventResetMode.ManualReset,
                ParallelRuns.StopEventName(Environment.ProcessId, ParallelRuns.OwnStartTicks));
            _muteRequest = new EventWaitHandle(false, EventResetMode.AutoReset, ParallelRuns.MuteEventName(Environment.ProcessId, ParallelRuns.OwnStartTicks));
            _unmuteRequest = new EventWaitHandle(false, EventResetMode.AutoReset, ParallelRuns.UnmuteEventName(Environment.ProcessId, ParallelRuns.OwnStartTicks));
            // Before the command starts: parallel runs must recognise its processes as another run's, not the user's.
            bool tray = !_options.NoTray && !TrayIcon.DisabledByEnvironment;
            _registration = ParallelRuns.Register(_jobName, Path.GetFileName(_options.Command[0]), noTray: !tray, _options.Verbose ? Log : null,
                exePath: app, audio: _options.AllowAudio ? "unmuted" : "muted");
            if (tray) TrayIcon.EnsureRunning(_options.Verbose ? Log : null);
            if (_wpfSoftware) StartWatchdog(Watchdog.WpfScope);

            string? environment = _options.SoftwareRender ? SoftwareRendering.ChildEnvironment() : null;
            _process = SuspendedProcess.Start(app, commandLine, _desktop.FullName, environment, _options.Verbose ? Log : null);
            try
            {
                _job.Assign(_process.ProcessHandle);
            }
            catch
            {
                _process.Kill(1); // never leave an unjobbed, suspended process behind
                throw;
            }
            Log($"AssignProcessToJobObject(pid {_process.ProcessId}) ok");
            // In the job and still suspended: its own PID can't be mistaken for a copy outside, nothing has run yet.
            _instance = InstanceCheck.Start(_process.ProcessHandle, _process.ProcessId, _desktop, _job, _options.Verbose ? Log : null);
            // Started before the process runs, so its first audio session is caught within one poll. With --allow-audio
            // it only tracks the job's sessions, so that the tray icon's Mute can still silence the run later.
            _audio = new AudioMuter(_job, _options.Verbose ? Log : null, onJournaled: () => StartWatchdog(Watchdog.AudioScope), startMuted: !_options.AllowAudio);
            _audio.MutingChanged = OnMutingChanged;
            _audio.Start();
            StartAudioControl();
            Log(_options.AllowAudio
                ? "audio: --allow-audio: the job's sessions are not muted (the tray icon can mute them)"
                : "audio: muting sessions of processes in the job (--allow-audio to disable)");
            // Listening before the app runs: otherwise a session it opens meanwhile is only found by a poll, already playing.
            if (!_options.AllowAudio && !_audio.Ready.Wait(AudioReadyMs)) Log($"audio: not watching every device yet after {AudioReadyMs} ms; starting the command anyway");
            _process.Resume();
            _resumedAt = Stopwatch.GetTimestamp();
            Log("ResumeThread ok");

            int exitCode = Wait();
            Log($"exit code {exitCode}");
            return exitCode;
        }
        finally
        {
            Cleanup();
            Win32Process.SetConsoleCtrlHandler(&OnConsoleCtrl, false);
            s_current = null;
        }
    }

    /// <summary>
    /// Starts a detached watchdog (see <see cref="Watchdog"/>) the first time this run records state of that kind that
    /// must be undone, and waits up to 3 s until it is ready. Failures are logged, never fatal.
    ///
    /// Both start outside the caller's job and process tree (see <see cref="DetachedProcess.StartOrphan"/>). The audio watchdog
    /// starts under Explorer where the job forbids that, so that it still survives a kill of everything the caller
    /// started, and where this run only sees a private copy of HKCU (inside a packaged app, e.g. an agent in the Claude desktop
    /// app): the mute Windows remembers for the app is in the real one, which only a process outside can clear. The WPF
    /// switch lives in HKCU as well, but in the copy this run's app reads, so it has a watchdog of its own that stays on this
    /// run's side.
    /// </summary>
    private void StartWatchdog(string scope)
    {
        lock (_watchdogLock)
        {
            if (_cleanedUp || Watchdog.Disabled || _watchdogs.Any(w => w.Scope == scope)) return;
            try
            {
                string ready = $@"Local\GhostSpawn.WatchdogReady.{Guid.NewGuid():N}";
                string release = $@"Local\GhostSpawn.WatchdogRelease.{Guid.NewGuid():N}";
                using var readyEvent = new EventWaitHandle(false, EventResetMode.ManualReset, ready);
                var releaseEvent = new EventWaitHandle(false, EventResetMode.ManualReset, release);
                var releasedEvent = new EventWaitHandle(false, EventResetMode.ManualReset, release + Watchdog.ReleasedSuffix);
                bool keepStore = scope == Watchdog.AudioScope && PersistedMute.IsPrivateCopy;
                var explorer = scope != Watchdog.AudioScope ? ExplorerParent.Never : keepStore ? ExplorerParent.First : ExplorerParent.Fallback;
                string exe = Environment.ProcessPath ?? throw new InvalidOperationException("own path unknown");
                string arguments = $"--watchdog {Environment.ProcessId} {CommandLineBuilder.Quote(_jobName)} " +
                             $"{CommandLineBuilder.Quote(ready)} {CommandLineBuilder.Quote(release)} {(keepStore ? Watchdog.AudioStoreScope : scope)} {ParallelRuns.OwnStartTicks}";
                uint pid;
                DetachedPlacement placement;
                try { pid = DetachedProcess.StartOrphan(exe, arguments, explorer, out placement); }
                catch { releaseEvent.Dispose(); releasedEvent.Dispose(); throw; }
                _watchdogs.Add(new RunningWatchdog(scope, pid, releaseEvent, releasedEvent));
                bool ok = readyEvent.WaitOne(3000);
                string where = placement switch
                {
                    DetachedPlacement.UnderExplorer when keepStore => "HKCU is a packaged app's private copy here: under Explorer",
                    DetachedPlacement.UnderExplorer => "breakaway not allowed: under Explorer",
                    DetachedPlacement.OutsideJob => "outside the caller's job and process tree",
                    _ => "breakaway not allowed: inside the caller's job",
                };
                Log($"watchdog pid {pid} started for {(scope == Watchdog.AudioScope ? "muted audio" : "WPF render switch")} ({where}), {(ok ? "ready" : "not ready after 3 s")}");
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"ghostspawn: could not start the {scope} watchdog ({ex.Message}); if ghostspawn is killed, the next run repairs its changes");
            }
        }
    }

    /// <summary>
    /// Normal shutdown, once the audio sessions of the ended processes are unmuted: makes the audio watchdog let go of them
    /// and waits until it has. Then ghostspawn's own release, right after, is the last one, which makes the audio service
    /// apply the unmute before ghostspawn returns. The watchdogs stay until ghostspawn has exited: if it is killed before
    /// that, they still clean up its journals.
    /// </summary>
    private void ReleaseWatchdogs()
    {
        lock (_watchdogLock)
        {
            foreach (var w in _watchdogs)
            {
                if (w.Scope == Watchdog.AudioScope)
                {
                    var sw = Stopwatch.StartNew();
                    w.Release.Set();
                    Log(w.Released.WaitOne(3000)
                        ? $"watchdog pid {w.Pid} released the audio sessions after {sw.ElapsedMilliseconds} ms"
                        : $"watchdog pid {w.Pid} did not release the audio sessions within 3 s");
                }
                w.Release.Dispose();
                w.Released.Dispose();
            }
            _watchdogs.Clear();
        }
    }

    private void ReleaseWpf()
    {
        if (!_wpfSoftware) return;
        _wpfSoftware = false;
        WpfRendering.Release(_options.Verbose ? Log : null);
    }

    private int Wait()
    {
        var deadline = _options.Timeout is { } t ? Stopwatch.GetTimestamp() + (long)(t.TotalSeconds * Stopwatch.Frequency) : (long?)null;

        uint Remaining()
        {
            if (deadline is null) return Win32Process.INFINITE;
            long left = deadline.Value - Stopwatch.GetTimestamp();
            return left <= 0 ? 0 : (uint)Math.Min(left * 1000 / Stopwatch.Frequency, Win32Process.INFINITE - 1);
        }

        nint* handles = stackalloc nint[3];
        handles[0] = _process!.ProcessHandle;
        handles[1] = _cancel.SafeWaitHandle.DangerousGetHandle();
        handles[2] = _stop!.SafeWaitHandle.DangerousGetHandle();

        uint result = Win32Process.WaitForMultipleObjects(3, handles, false, Remaining());
        switch (result)
        {
            case Win32Process.WAIT_OBJECT_0:
                break;
            case Win32Process.WAIT_OBJECT_0 + 1:
                Log($"{_cancelReason ?? "cancel"} received, terminating job");
                return ExitInterrupted;
            case Win32Process.WAIT_OBJECT_0 + 2:
                return Stopped();
            case Win32Process.WAIT_TIMEOUT:
                Log($"timeout after {_options.Timeout!.Value.TotalSeconds:0.###}s, terminating job");
                return ExitTimeout;
            default:
                throw Win32Error.Last("WaitForMultipleObjects");
        }

        int exitCode = unchecked((int)_process.ExitCode);
        _mainExitCode = exitCode;
        _mainExitedAfter = Stopwatch.GetElapsedTime(_resumedAt);
        Log($"main process {_process.ProcessId} exited with {exitCode}");

        if (_options.WaitAll)
        {
            // Wait for the rest of the tree (e.g. `cmd /c start app.exe` exits at once, the app stays).
            uint active;
            while ((active = _job!.ActiveProcesses) > 0)
            {
                uint slice = Math.Min(Remaining(), 100);
                if (deadline is not null && slice == 0)
                {
                    Log($"timeout with {active} process(es) still in the job, terminating job");
                    return ExitTimeout;
                }
                int signaled = WaitHandle.WaitAny([_cancel, _stop], (int)slice);
                if (signaled == 0)
                {
                    Log($"{_cancelReason ?? "cancel"} received, terminating job");
                    return ExitInterrupted;
                }
                if (signaled == 1) return Stopped();
            }
            Log("--wait-all: job is empty");
        }
        return exitCode;
    }

    /// <summary>Turns the tray icon's Mute / Unmute events into requests to the audio muter, until the cleanup starts.</summary>
    private void StartAudioControl()
    {
        _control = new Thread(() =>
        {
            WaitHandle[] waits = [_controlDone, _muteRequest!, _unmuteRequest!];
            int which;
            while ((which = WaitHandle.WaitAny(waits)) != 0)
                _audio?.RequestMuting(which == 1);
        }) { IsBackground = true, Name = "ghostspawn-audio-control" };
        _control.Start();
    }

    private void OnMutingChanged(bool muted)
    {
        ParallelRuns.UpdateAudio(muted ? "muted" : "unmuted", _options.Verbose ? Log : null);
        Console.Error.WriteLine(muted ? "ghostspawn: audio muted from the tray icon" : "ghostspawn: audio unmuted from the tray icon");
    }

    private int Stopped()
    {
        Console.Error.WriteLine("ghostspawn: stop requested from the tray icon; ending the command");
        return ExitInterrupted;
    }

    /// <summary>Kill the job, wait for it to drain, close job + desktop. Idempotent, thread-safe.</summary>
    private void Cleanup()
    {
        lock (_cleanupLock)
        {
            if (_cleanedUp) return;
            _cleanedUp = true;
            _controlDone.Set(); // no more toggles: the restore below is the last word on the audio
            try
            {
                if (_job is not null && !_job.IsClosed)
                {
                    uint active = SafeActive(_job);
                    if (_options.Verbose && _desktop is not null && active > 0) LogWindows(_desktop);
                    FinishInstanceCheck(); // before the kill: a window still open now counts as shown here
                    if (_options.ScreenshotPath is { } shot && _desktop is not null) TakeScreenshot(_desktop, shot, active);
                    if (active > 0)
                    {
                        _job.Terminate(1);
                        Log($"TerminateJobObject: killing {active} process(es)");
                        // Termination is asynchronous; wait until the processes are really gone so the
                        // desktop has no users left when we close it.
                        var sw = Stopwatch.StartNew();
                        while (SafeActive(_job) > 0 && sw.ElapsedMilliseconds < 5000) Thread.Sleep(10);
                        Log($"job drained in {sw.ElapsedMilliseconds} ms, {SafeActive(_job)} process(es) left");
                    }
                    // The WPF switch first: the audio restore below lets the watchdog go, which would otherwise repair it.
                    ReleaseWpf();
                    // After the kill: restoring the original mute state cannot let any sound through now.
                    if (_audio is not null) _audio.BeforeRelease = ReleaseWatchdogs;
                    _audio?.RestoreAndStop();
                    _job.Dispose();
                    Log("job handle closed");
                }
                FinishInstanceCheck(); // also when the run failed before the job could be checked above
                _process?.Dispose();
                _registration?.Dispose();
                _stop?.Dispose();
                _control?.Join(1000);
                _muteRequest?.Dispose();
                _unmuteRequest?.Dispose();
                ReleaseWpf(); // after the kill, and also when the run failed before the job existed

                if (_desktop is not null)
                {
                    bool ok = _desktop.Close(out int err);
                    Log(ok ? $"CloseDesktop(\"{_desktop.Name}\") ok" : $"CloseDesktop(\"{_desktop.Name}\") failed: error {err}");
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"ghostspawn: cleanup error: {ex.Message}");
                // Last resort: closing the job handle still kills the tree (KILL_ON_JOB_CLOSE).
                try { _job?.Terminate(1); } catch { }
                try { _audio?.RestoreAndStop(); } catch { }
                try { ReleaseWpf(); } catch { }
                try { _instance?.Dispose(); } catch { }
                _registration?.Dispose();
                _job?.Dispose();
                _desktop?.Dispose();
            }
            finally
            {
                _cleanupDone.Set();
            }
        }
    }

    /// <summary>The likely-handoff warning, if the run started with an already-running warning. Runs once.</summary>
    private void FinishInstanceCheck()
    {
        if (_instance is null) return;
        try { _instance.Finish(_mainExitCode, _mainExitedAfter); }
        finally { _instance.Dispose(); _instance = null; }
    }

    /// <summary>Capture before the job is killed. A failed capture is reported but never changes the exit code.</summary>
    private void TakeScreenshot(HiddenDesktop desktop, string path, uint activeProcesses)
    {
        try
        {
            var r = Screenshot.Capture(desktop, path, _options.Verbose ? Log : null);
            Log($"screenshot saved: {Path.GetFullPath(path)} ({r.Width}x{r.Height}, {r.Windows} window(s), top: \"{r.TopTitle}\")");
        }
        catch (Exception ex)
        {
            string hint = activeProcesses == 0 ? " (every process had already exited; try --wait-all or --timeout)" : "";
            Console.Error.WriteLine($"ghostspawn: screenshot failed: {ex.Message}{hint}");
        }
    }

    private static uint SafeActive(JobObject job)
    {
        try { return job.ActiveProcesses; } catch { return 0; }
    }

    private void LogWindows(HiddenDesktop desktop)
    {
        try
        {
            var windows = desktop.EnumerateWindows();
            Log($"{windows.Count} top-level window(s) on {desktop.FullName}:");
            foreach (var w in windows.Where(w => w.Visible || w.Title.Length > 0))
                Log($"  hwnd 0x{w.Handle:X} pid {w.ProcessId} visible={w.Visible} class=\"{w.ClassName}\" title=\"{w.Title}\"");
        }
        catch (Exception ex)
        {
            Log($"window enumeration failed: {ex.Message}");
        }
    }

    [UnmanagedCallersOnly]
    private static int OnConsoleCtrl(uint ctrlType)
    {
        GhostSpawner? runner = s_current;
        if (runner is null) return 0;

        runner._cancelReason = ctrlType switch
        {
            Win32Process.CTRL_C_EVENT => "Ctrl+C",
            Win32Process.CTRL_BREAK_EVENT => "Ctrl+Break",
            Win32Process.CTRL_CLOSE_EVENT => "console close",
            Win32Process.CTRL_LOGOFF_EVENT => "logoff",
            Win32Process.CTRL_SHUTDOWN_EVENT => "shutdown",
            _ => $"console event {ctrlType}",
        };
        runner._cancel.Set();

        if (ctrlType is Win32Process.CTRL_CLOSE_EVENT or Win32Process.CTRL_LOGOFF_EVENT or Win32Process.CTRL_SHUTDOWN_EVENT)
        {
            // Windows kills this process as soon as the handler returns (or after ~5 s), so the cleanup
            // has to finish here. The main thread does it; if it is stuck, do it ourselves.
            if (!runner._cleanupDone.WaitOne(3000)) runner.Cleanup();
        }
        return 1; // handled: keep running so the main thread can clean up
    }
}

internal static class CommandLineBuilder
{
    /// <summary>
    /// Resolves the program via PATH/PATHEXT (CreateProcessW itself only appends ".exe") and quotes
    /// arguments per the MSVCRT/CommandLineToArgvW rules. Batch files are run through cmd.exe, since
    /// CreateProcessW cannot start them directly in a documented way.
    /// </summary>
    public static (string? Application, string CommandLine) Build(IReadOnlyList<string> command)
    {
        string program = command[0];
        string? resolved = Resolve(program);
        IEnumerable<string> rest = command.Skip(1);

        string ext = Path.GetExtension(resolved ?? program).ToLowerInvariant();
        if (ext is ".cmd" or ".bat")
        {
            string comspec = Environment.GetEnvironmentVariable("ComSpec") is { Length: > 0 } c
                ? c : Path.Combine(Environment.SystemDirectory, "cmd.exe");
            string inner = string.Join(' ', new[] { Quote(resolved ?? program) }.Concat(rest.Select(Quote)));
            // /s strips exactly the outer quotes, so the inner command line is passed through verbatim.
            return (comspec, $"{Quote(comspec)} /d /s /c \"{inner}\"");
        }

        string cmdLine = string.Join(' ', new[] { Quote(resolved ?? program) }.Concat(rest.Select(Quote)));
        return (resolved, cmdLine);
    }

    private static string? Resolve(string program)
    {
        var exts = (Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD")
            .Split(';', StringSplitOptions.RemoveEmptyEntries);

        IEnumerable<string> Candidates(string basePath) =>
            (Path.HasExtension(basePath) ? new[] { basePath } : Array.Empty<string>())
            .Concat(exts.Select(e => basePath + e));

        if (program.Contains('\\') || program.Contains('/') || Path.IsPathRooted(program))
            return Candidates(program).Where(File.Exists).Select(Path.GetFullPath).FirstOrDefault();

        var dirs = (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(d => d.Trim('"'));
        foreach (string dir in dirs)
        {
            string? hit;
            try { hit = Candidates(Path.Combine(dir, program)).FirstOrDefault(File.Exists); }
            catch (ArgumentException) { continue; } // malformed PATH entry
            if (hit is not null) return Path.GetFullPath(hit);
        }
        return null; // let CreateProcessW try (and report the error)
    }

    public static string Quote(string arg)
    {
        if (arg.Length > 0 && arg.IndexOfAny(new[] { ' ', '\t', '\n', '\v', '"' }) < 0) return arg;

        var sb = new StringBuilder(arg.Length + 2).Append('"');
        for (int i = 0; i < arg.Length; i++)
        {
            int backslashes = 0;
            while (i < arg.Length && arg[i] == '\\') { backslashes++; i++; }

            if (i == arg.Length) { sb.Append('\\', backslashes * 2); break; }
            if (arg[i] == '"') sb.Append('\\', backslashes * 2 + 1).Append('"');
            else sb.Append('\\', backslashes).Append(arg[i]);
        }
        return sb.Append('"').ToString();
    }
}

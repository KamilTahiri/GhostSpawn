using GhostSpawn.Native;
using static GhostSpawn.Native.Win32Audio;

namespace GhostSpawn;

/// <summary>
/// <c>ghostspawn --watchdog &lt;parent-pid&gt; &lt;job-name&gt; &lt;ready-event&gt; &lt;release-event&gt; audio|wpf</c>: a detached helper that undoes a ghostspawn
/// run's changes when that run is killed before it can do so itself (TerminateProcess, an agent's tool timeout).
///
/// A ghostspawn starts it, outside its own job and any job it is in, as soon as it records state that must be undone
/// (an app muted in audio-journal.json, the WPF switch in wpf-render.json): one per kind, because they must live in
/// different places (see GhostSpawner.StartWatchdog). Both run out of reach of a kill of the caller's
/// process tree; where the caller's job forbids that, the audio watchdog runs under Explorer, and the WPF one stays
/// in the job, because it needs the run's view of HKCU. The WPF one only waits for the parent and repairs the switch. The audio watchdog:
///  * runs under Explorer too when its ghostspawn only sees a private copy of HKCU (scope <c>audio-store</c>). It then also does
///    what that ghostspawn cannot: keep the mute Windows remembers for the apps at "unmuted" while they run;
///  * opens the run's job by name and holds references to the job's audio sessions (AudioMuter, track-only).
///    This is required: a session disappears as soon as its process dies, unless someone holds it, and only a
///    held session can still change the mute that Windows persists for the app;
///  * blocks on the parent process handle;
///  * on a normal shutdown the parent sets the release event once it has unmuted the sessions, and the watchdog drops its
///    references to them, so the parent is the last holder; it then waits for the parent to exit;
///  * when the parent is gone: if it exited normally its journals are clean and the watchdog just exits. If not, it
///    unmutes copies of the app the user opens from now on (they inherit the mute), and while the job's processes still
///    run (only ghostspawn was killed) it ends the job first, still muted (its own job handle kept KILL_ON_JOB_CLOSE from
///    firing), so both kill paths continue the same way: wait until the processes have exited and their sessions expired,
///    unmute the sessions it still holds, and stay until the audio service has committed that, normally 5 s later. Only
///    then does it take the app out of the journal (see AudioMuter.Settle);
///  * if another ghostspawn mutes the same app by then, the watchdog hands the app over and exits: it touches neither that
///    run's sessions nor its journal entry.
/// If a step fails, the journal entries stay (ownerless) and the next ghostspawn run repairs them, as before.
/// Diagnostics go to %USERPROFILE%\.ghostspawn\watchdog.log, since the watchdog has no console.
/// </summary>
internal static class Watchdog
{
    /// <summary>Set GHOSTSPAWN_NO_WATCHDOG=1 to never start one (tests of the next-run repair use it).</summary>
    public static bool Disabled => Environment.GetEnvironmentVariable("GHOSTSPAWN_NO_WATCHDOG") is "1" or "true";

    public const string AudioScope = "audio", WpfScope = "wpf";

    /// <summary><see cref="AudioScope"/> for a ghostspawn whose HKCU is a private copy: this watchdog guards the real one.</summary>
    public const string AudioStoreScope = "audio-store";

    /// <summary>The release event's name plus this: the event the watchdog sets once it holds no audio session any more.</summary>
    public const string ReleasedSuffix = ".done";

    private static readonly string LogPath = Path.Combine(Path.GetDirectoryName(AudioJournal.FilePath)!, "watchdog.log");

    /// <param name="parentRun">The ghostspawn that started this watchdog.</param>
    /// <param name="releaseEvent">Set by a ghostspawn that is shutting down normally, once it has unmuted the job's audio
    /// sessions: the watchdog then lets go of them, so ghostspawn holds the last reference (see AudioMuter.ReleaseSessions).</param>
    /// <param name="scope"><see cref="AudioScope"/>, <see cref="AudioStoreScope"/> or <see cref="WpfScope"/>: the only state this
    /// watchdog may touch.</param>
    public static int Run(RunId parentRun, string jobName, string readyEvent, string releaseEvent, string scope)
    {
        int parentPid = parentRun.Pid;
        bool audio = scope is AudioScope or AudioStoreScope;
        nint parent = Win32Process.OpenProcess(Win32Process.SYNCHRONIZE | Win32Process.PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)parentPid);
        if (parent == 0 && System.Runtime.InteropServices.Marshal.GetLastPInvokeError() == Win32Process.ERROR_ACCESS_DENIED)
        {
            // It may well be running: never take "cannot open it" for "it is gone", that would end its job.
            Log($"{scope} watchdog: ghostspawn pid {parentPid} cannot be opened (access denied); giving up");
            return 1;
        }
        // The WPF watchdog holds no job handle: that would keep KILL_ON_JOB_CLOSE from firing when ghostspawn is killed.
        JobObject? job = audio ? JobObject.Open(jobName) : null;
        AudioMuter? tracker = null;
        EventWaitHandle? release = null;
        if (!EventWaitHandle.TryOpenExisting(releaseEvent, out release)) release = null;
        try
        {
            if (audio)
            {
                // Should it end up in the container after all (no Explorer to start under), it has nothing to guard.
                bool keepStore = scope == AudioStoreScope && !PersistedMute.IsPrivateCopy;
                tracker = new AudioMuter(job, null, trackOnly: true, storeApps: keepStore ? () => AudioJournal.OwnedBy(parentRun).Keys : null, storeLog: Log);
                tracker.Start();
            }
            using var parentExit = parent == 0 ? null : new ManualResetEvent(false) { SafeWaitHandle = new Microsoft.Win32.SafeHandles.SafeWaitHandle(parent, ownsHandle: false) };
            // A parent that is killed before we are ready needs us right away: copies the user opens now start muted.
            if (tracker is not null) WaitHandle.WaitAny(parentExit is null ? [tracker.Ready.WaitHandle] : [tracker.Ready.WaitHandle, parentExit], 5000);
            Signal(readyEvent);

            if (parentExit is not null)
            {
                // 0% CPU until the parent exits or releases us.
                WaitHandle[] waits = release is null ? [parentExit] : [parentExit, release];
                if (WaitHandle.WaitAny(waits) == 1)
                {
                    // Our parent has unmuted the sessions: let go of them. Then stay until it has exited. A kill of the process
                    // tree can still hit it now, before it has cleaned the journal and seen the unmute committed.
                    tracker?.LetGo();
                    Signal(releaseEvent + ReleasedSuffix);
                    parentExit.WaitOne();
                }
            }
            if (tracker is null)
            {
                ParallelRuns.Withdraw(parentPid); // a clean exit already did; a killed run could not
                WpfRendering.RepairIfOrphaned(Log); // nothing to do after a clean exit
                return 0;
            }

            var apps = AudioJournal.OwnedBy(parentRun);
            if (apps.Count > 0)
            {
                Log($"ghostspawn pid {parentPid} exited without cleaning up: {apps.Count} muted app(s)");
                tracker.Guard(parentRun, apps, ExitTime(parent), Log);
            }
            if (job is not null && SafeActive(job) > 0)
            {
                // Only ghostspawn was killed, the job's processes still run. End them first, still muted (so nothing is
                // heard), the same way a tree-kill ends them: on Windows 11 26200 an unmute only sticks once the audio
                // service has finished the session of a process that died, and an unmute just before the kill did not
                // always reach a copy started right after (measured: 2 of 10 runs). One order for both paths.
                try { job.Terminate(1); } catch (Exception ex) { Log($"TerminateJobObject failed: {ex.Message}"); }
                var sw = System.Diagnostics.Stopwatch.StartNew();
                while (SafeActive(job) > 0 && sw.ElapsedMilliseconds < 5000) Thread.Sleep(20);
                Log($"ended the job first: drained in {sw.ElapsedMilliseconds} ms, {SafeActive(job)} process(es) left");
            }
            // Only now: until its processes are gone, other runs must recognise them as ghostspawn's, not the user's.
            ParallelRuns.Withdraw(parentPid);
            tracker.RestoreAndStop(); // "it has exited" means: the next start of the app is unmuted, or another run's to restore
            return 0;
        }
        catch (Exception ex)
        {
            Log($"watchdog for pid {parentPid} failed: {ex}");
            return 1;
        }
        finally
        {
            release?.Dispose();
            job?.Dispose();
            if (parent != 0) Win32Process.CloseHandle(parent);
        }
    }

    /// <summary>When the process ended (UTC FILETIME). If it was gone before we could open it: when we started, since it started us.</summary>
    private static long ExitTime(nint process)
    {
        if (process != 0 && Win32Process.GetProcessTimes(process, out _, out long exit, out _, out _) && exit != 0) return exit;
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        return self.StartTime.ToFileTimeUtc();
    }

    private static void Signal(string name)
    {
        try { if (EventWaitHandle.TryOpenExisting(name, out var e)) using (e) e.Set(); } catch { }
    }

    private static uint SafeActive(JobObject job)
    {
        try { return job.ActiveProcesses; } catch { return 0; }
    }

    private static void Log(string message)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
            if (File.Exists(LogPath) && new FileInfo(LogPath).Length > 256 * 1024) File.Delete(LogPath);
            File.AppendAllText(LogPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{Environment.ProcessId}] {message}{Environment.NewLine}");
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

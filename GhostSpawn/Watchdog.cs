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
///  * opens the run's job by name and holds references to the job's audio sessions (AudioMuter, track-only).
///    This is required: a session disappears as soon as its process dies, unless someone holds it, and only a
///    held session can still change the mute that Windows persists for the app;
///  * blocks on the parent process handle;
///  * on a normal shutdown the parent sets the release event once it has unmuted the sessions, and the watchdog drops its
///    references to them, so the parent is the last holder; it then waits for the parent to exit;
///  * when the parent is gone: if it exited normally its journals are clean and the watchdog just exits. If not:
///    while the job's processes still run (only ghostspawn was killed), it ends the job first, still muted (its own job
///    handle kept KILL_ON_JOB_CLOSE from firing), so both kill paths continue the same way: wait until the processes
///    have exited and their sessions expired, unmute the sessions it still holds, clear the mute Windows persisted for
///    those apps in the registry (see <see cref="PersistedMute"/>), wait for the audio service to commit the unmute,
///    and exit.
/// If a step fails, the journal entries stay (ownerless) and the next ghostspawn run repairs them, as before.
/// Diagnostics go to %USERPROFILE%\.ghostspawn\watchdog.log, since the watchdog has no console.
/// </summary>
internal static class Watchdog
{
    /// <summary>Set GHOSTSPAWN_NO_WATCHDOG=1 to never start one (tests of the next-run repair use it).</summary>
    public static bool Disabled => Environment.GetEnvironmentVariable("GHOSTSPAWN_NO_WATCHDOG") is "1" or "true";

    public const string AudioScope = "audio", WpfScope = "wpf";

    /// <summary>The release event's name plus this: the event the watchdog sets once it holds no audio session any more.</summary>
    public const string ReleasedSuffix = ".done";

    private const int RegistrySettleMs = 800; // watch briefly for a dying session's late registry write
    private const int CommitTimeoutMs = 12000; // the audio service commits ~5 s after a change; never wait forever

    private static readonly string LogPath = Path.Combine(Path.GetDirectoryName(AudioJournal.FilePath)!, "watchdog.log");

    /// <param name="releaseEvent">Set by a ghostspawn that is shutting down normally, once its processes are gone: the
    /// watchdog then exits at once, which releases every reference it holds to the job's audio sessions. ghostspawn waits
    /// for that before it unmutes, so ghostspawn holds the last reference, and its own release is what makes the audio
    /// service apply the unmute (see AudioMuter.ReleaseSessions).</param>
    /// <param name="scope"><see cref="AudioScope"/> or <see cref="WpfScope"/>: the only state this watchdog may touch.</param>
    public static int Run(int parentPid, string jobName, string readyEvent, string releaseEvent, string scope)
    {
        bool audio = scope == AudioScope;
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
        bool comOk = false;
        DateTime? releasedAt = null;
        try
        {
            if (job is not null)
            {
                tracker = new AudioMuter(job, null, trackOnly: true);
                tracker.Start();
                comOk = tracker.Ready.Wait(5000);
            }
            Signal(readyEvent);

            if (parent != 0)
            {
                // 0% CPU until the parent exits or releases us.
                using var parentExit = new ManualResetEvent(false) { SafeWaitHandle = new Microsoft.Win32.SafeHandles.SafeWaitHandle(parent, ownsHandle: false) };
                WaitHandle[] waits = release is null ? [parentExit] : [parentExit, release];
                if (WaitHandle.WaitAny(waits) == 1)
                {
                    // Our parent has unmuted the sessions: let go of them. Then stay until it has exited. A kill of the process
                    // tree can still hit it now, before it has cleaned the journal and seen the unmute committed.
                    releasedAt = DateTime.UtcNow;
                    tracker?.RestoreAndStop(new HashSet<string>());
                    tracker = null;
                    Signal(releaseEvent + ReleasedSuffix);
                    parentExit.WaitOne();
                }
            }
            ParallelRuns.Withdraw(parentPid); // a clean exit already did; a killed run could not
            if (!audio)
            {
                WpfRendering.RepairIfOrphaned(Log); // nothing to do after a clean exit
                return 0;
            }

            var apps = AudioJournal.OwnedBy(parentPid);
            if (apps.Count == 0)
            {
                tracker?.RestoreAndStop(new HashSet<string>()); // clean exit: nothing to undo
                return 0;
            }

            Log($"ghostspawn pid {parentPid} exited without cleaning up: {apps.Count} muted app(s)");
            var appSet = new HashSet<string>(apps, StringComparer.OrdinalIgnoreCase);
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
            // The processes are gone (or going): the restore waits until they have exited and their sessions expired,
            // then unmutes the sessions it still holds; the registry below covers builds that persist the mute there.
            DateTime unmutedAt = releasedAt ?? DateTime.UtcNow;
            IReadOnlySet<string> restored = tracker?.RestoreAndStop(appSet) ?? new HashSet<string>();

            // Whatever happened to the sessions, clear the mute Windows persisted for the apps right away so the
            // journal can be released immediately, then keep watching briefly in case the audio service writes a dying
            // session's muted state after us.
            var persisted = PersistedMute.Unmute(appSet, Log);
            var done = new HashSet<string>(restored, StringComparer.OrdinalIgnoreCase);
            done.UnionWith(apps.Where(a => !persisted.Failed.Contains(a)));
            done.ExceptWith(persisted.Failed);
            AudioJournal.ReleaseOwner(parentPid, done);
            foreach (var app in apps)
                Log(done.Contains(app)
                    ? $"unmuted {app}{(restored.Contains(app) ? "" : " (persisted state only: no live session)")}"
                    : $"could not unmute {app} (clearing Windows' persisted mute failed); left for the next ghostspawn run");

            if (appSet.Count > 0) PersistedMute.UnmuteAndSettle(appSet, RegistrySettleMs, Log);
            // A process that dies muted makes the audio service record the app as muted at once, and an unmute of its
            // expired session only takes effect at the service's next commit (~5 s; see PersistedMute). Stay until that
            // commit, so that "the watchdog has exited" means "the next start of the app is unmuted".
            if (restored.Count > 0 || releasedAt is not null) PersistedMute.WaitForCommit(appSet, unmutedAt, CommitTimeoutMs, Log);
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

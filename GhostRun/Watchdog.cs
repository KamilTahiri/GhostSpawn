using GhostRun.Native;
using static GhostRun.Native.Win32Audio;

namespace GhostRun;

/// <summary>
/// <c>ghostrun --watchdog &lt;parent-pid&gt; &lt;job-name&gt; &lt;ready-event&gt;</c>: a detached helper that undoes a ghostrun
/// run's changes when that run is killed before it can do so itself (TerminateProcess, an agent's tool timeout).
///
/// A ghostrun starts it, outside its own job and any job it is in, as soon as it records state that must be undone
/// (an app muted in audio-journal.json, the WPF switch in wpf-render.json). The watchdog then:
///  * opens the run's job by name and holds references to the job's audio sessions (AudioMuter, track-only).
///    This is required: a session disappears as soon as its process dies, unless someone holds it, and only a
///    held session can still change the mute that Windows persists for the app;
///  * blocks on the parent process handle;
///  * when the parent is gone: if it exited normally its journals are clean and the watchdog just exits. If not:
///    while the job's processes still run (only ghostrun was killed), it first unmutes their still-active sessions and
///    then terminates the job (its own job handle kept KILL_ON_JOB_CLOSE from firing); when they are gone already
///    (the whole tree was killed at once), it unmutes the sessions it still holds. Either way it then clears the mute
///    Windows persisted for those apps in the registry (see <see cref="PersistedMute"/>), since a session that expired
///    with its process cannot change it any more, repairs the WPF switch, and exits.
/// If a step fails, the journal entries stay (ownerless) and the next ghostrun run repairs them, as before.
/// Diagnostics go to %USERPROFILE%\.ghostrun\watchdog.log, since the watchdog has no console.
/// </summary>
internal static class Watchdog
{
    /// <summary>Set GHOSTRUN_NO_WATCHDOG=1 to never start one (tests of the next-run repair use it).</summary>
    public static bool Disabled => Environment.GetEnvironmentVariable("GHOSTRUN_NO_WATCHDOG") is "1" or "true";

    private const int RegistrySettleMs = 800; // watch briefly for a dying session's late registry write

    private static readonly string LogPath = Path.Combine(Path.GetDirectoryName(AudioJournal.FilePath)!, "watchdog.log");

    public static int Run(int parentPid, string jobName, string readyEvent)
    {
        nint parent = Win32Process.OpenProcess(Win32Process.SYNCHRONIZE | Win32Process.PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)parentPid);
        JobObject? job = JobObject.Open(jobName);
        AudioMuter? tracker = null;
        bool comOk = false;
        try
        {
            if (job is not null)
            {
                tracker = new AudioMuter(job, null, trackOnly: true);
                tracker.Start();
                comOk = tracker.Ready.Wait(5000);
            }
            Signal(readyEvent);

            if (parent != 0) Win32Process.WaitForSingleObject(parent, Win32Process.INFINITE); // 0% CPU until the parent exits
            ParallelRuns.Withdraw(parentPid); // a clean exit already did; a killed run could not

            var apps = AudioJournal.OwnedBy(parentPid);
            bool wpfLeft = WpfRendering.IsOwnedBy(parentPid);
            if (apps.Count == 0 && !wpfLeft)
            {
                tracker?.RestoreAndStop(new HashSet<string>()); // clean exit: nothing to undo
                return 0;
            }

            Log($"ghostrun pid {parentPid} exited without cleaning up: {apps.Count} muted app(s){(wpfLeft ? ", WPF journal present" : "")}");
            var appSet = new HashSet<string>(apps, StringComparer.OrdinalIgnoreCase);
            IReadOnlySet<string> restored = new HashSet<string>();
            if (job is not null && SafeActive(job) > 0)
            {
                // Only ghostrun was killed, the job's processes still run: unmute while their sessions are still
                // active, so SetMute(false) certainly reaches the state Windows persists, then end the job right away
                // (its sound is audible for the few milliseconds in between).
                restored = tracker?.RestoreAndStop(appSet) ?? restored;
                try { job.Terminate(1); } catch (Exception ex) { Log($"TerminateJobObject failed: {ex.Message}"); }
                var sw = System.Diagnostics.Stopwatch.StartNew();
                while (SafeActive(job) > 0 && sw.ElapsedMilliseconds < 5000) Thread.Sleep(20);
                Log($"unmuted {restored.Count} app(s) first, then ended the job: drained in {sw.ElapsedMilliseconds} ms, {SafeActive(job)} process(es) left");
            }
            else
            {
                // The whole tree was killed at once (an agent's tool timeout): the processes are gone already, and their
                // sessions may have expired with them. Unmute what is still held; the registry below covers the rest.
                restored = tracker?.RestoreAndStop(appSet) ?? restored;
            }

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
                    : $"could not unmute {app} (clearing Windows' persisted mute failed); left for the next ghostrun run");

            WpfRendering.RepairIfOrphaned(Log);
            if (appSet.Count > 0) PersistedMute.UnmuteAndSettle(appSet, RegistrySettleMs, Log);
            return 0;
        }
        catch (Exception ex)
        {
            Log($"watchdog for pid {parentPid} failed: {ex}");
            return 1;
        }
        finally
        {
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

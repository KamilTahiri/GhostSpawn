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
///  * when the parent is gone: if it exited normally its journals are clean and the watchdog just exits. If not,
///    it terminates the job (its own job handle kept KILL_ON_JOB_CLOSE from firing), waits until the job is
///    empty, unmutes the parent's apps, repairs the WPF switch, and exits.
/// If a step fails, the journal entries stay (ownerless) and the next ghostrun run repairs them, as before.
/// Diagnostics go to %USERPROFILE%\.ghostrun\watchdog.log, since the watchdog has no console.
/// </summary>
internal static class Watchdog
{
    /// <summary>Set GHOSTRUN_NO_WATCHDOG=1 to never start one (tests of the next-run repair use it).</summary>
    public static bool Disabled => Environment.GetEnvironmentVariable("GHOSTRUN_NO_WATCHDOG") is "1" or "true";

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

            var apps = AudioJournal.OwnedBy(parentPid);
            bool wpfLeft = WpfRendering.IsOwnedBy(parentPid);
            if (apps.Count == 0 && !wpfLeft)
            {
                tracker?.RestoreAndStop(new HashSet<string>()); // clean exit: nothing to undo
                return 0;
            }

            Log($"ghostrun pid {parentPid} exited without cleaning up: {apps.Count} muted app(s){(wpfLeft ? ", WPF journal present" : "")}");
            if (job is not null)
            {
                try { job.Terminate(1); } catch (Exception ex) { Log($"TerminateJobObject failed: {ex.Message}"); }
                var sw = System.Diagnostics.Stopwatch.StartNew();
                while (SafeActive(job) > 0 && sw.ElapsedMilliseconds < 5000) Thread.Sleep(20);
                Log($"job drained in {sw.ElapsedMilliseconds} ms, {SafeActive(job)} process(es) left");
            }

            // Only after the kill: unmuting can no longer let any sound through.
            var restored = tracker?.RestoreAndStop(new HashSet<string>(apps, StringComparer.OrdinalIgnoreCase))
                           ?? new HashSet<string>();
            AudioJournal.ReleaseOwner(parentPid, restored);
            foreach (var app in apps)
                Log(restored.Contains(app)
                    ? $"unmuted {app}"
                    : $"could not unmute {app} ({(job is null ? "job already gone" : comOk ? "no session held" : "audio not ready")}); left for the next ghostrun run");

            WpfRendering.RepairIfOrphaned(Log);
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

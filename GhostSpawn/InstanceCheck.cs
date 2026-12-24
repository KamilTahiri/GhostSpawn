using System.Diagnostics;
using GhostSpawn.Native;

namespace GhostSpawn;

/// <summary>
/// Warns when the app ghostspawn starts is already running outside ghostspawn in this login session.
///
/// ghostspawn isolates the desktop, not files, ports, accounts or an app's single-instance IPC. A copy the user (or
/// anything else) already runs can make the new process hand its arguments over and exit: with a named pipe, mutex
/// or COM (VS Code), the file then opens in that copy's window, on the user's desktop. Or both copies work on the
/// same documents and ports. ghostspawn cannot know which apps do this, so it does not keep a list of apps: it reports
/// the fact (same exe path, outside its job and outside other ghostspawn runs) on stderr and goes on.
///
/// <list type="bullet">
/// <item><c>ghostspawn: warning: already-running exe="..." pids=1,2 hint="..."</c> when the command starts.</item>
/// <item><c>ghostspawn: warning: likely-handoff exe="..." exit=0 elapsed=1.2s hint="..."</c> at the end of the run, when
/// that warning was given, the command's main process exited with 0 within <see cref="HandoffWindow"/>, and no visible
/// window of the job ever appeared on the hidden desktop.</item>
/// </list>
/// Shells and runtimes are skipped (many copies of them always run and say nothing about the app); a command started
/// through a .cmd/.bat runs as cmd.exe and is skipped the same way. <c>GHOSTSPAWN_NO_INSTANCE_WARNING=1</c> turns both
/// warnings off.
/// </summary>
internal sealed class InstanceCheck : IDisposable
{
    public static readonly TimeSpan HandoffWindow = TimeSpan.FromSeconds(10);

    private static readonly HashSet<string> SkippedExes = new(StringComparer.OrdinalIgnoreCase)
    {
        "powershell", "pwsh", "cmd", "conhost", "node", "dotnet", "python", "pythonw", "java", "wt", "ghostspawn",
    };

    public static bool Disabled => Environment.GetEnvironmentVariable("GHOSTSPAWN_NO_INSTANCE_WARNING") == "1";

    private readonly string _exe;
    private readonly HiddenDesktop _desktop;
    private readonly JobObject _job;
    private readonly Action<string>? _log;
    private readonly Thread _watcher;
    private readonly ManualResetEventSlim _stop = new(false);
    private volatile bool _windowSeen;
    private bool _stopped;

    private InstanceCheck(string exe, HiddenDesktop desktop, JobObject job, Action<string>? log)
    {
        _exe = exe;
        _desktop = desktop;
        _job = job;
        _log = log;
        _watcher = new Thread(Watch) { IsBackground = true, Name = "ghostspawn window watcher" };
        _watcher.Start();
    }

    /// <summary>
    /// Call after the command's main process is in the job and before it resumes. Writes the already-running warning
    /// and returns a check that watches the hidden desktop for windows, or null when there is nothing to warn about.
    /// Never throws: the warning is advice, never a reason to fail the run.
    /// </summary>
    public static InstanceCheck? Start(nint mainProcess, uint mainPid, HiddenDesktop desktop, JobObject job, Action<string>? log)
    {
        if (Disabled) return null;
        try
        {
            string? exe = Win32Process.ImagePath(mainProcess);
            if (exe is null || SkippedExes.Contains(Path.GetFileNameWithoutExtension(exe))) return null;

            uint[] others = FindOutside(exe, mainPid, job);
            if (others.Length == 0) return null;
            Console.Error.WriteLine(
                $"ghostspawn: warning: already-running exe=\"{exe}\" pids={string.Join(',', others)} " +
                "hint=\"another copy runs in this session; it may take over this launch (its window, not the hidden desktop) " +
                "or share files, ports and accounts with it. Pass the app's isolated-profile option or close that copy. " +
                "GHOSTSPAWN_NO_INSTANCE_WARNING=1 silences this\"");
            return new InstanceCheck(exe, desktop, job, log);
        }
        catch (Exception ex)
        {
            log?.Invoke($"instance check failed: {ex.Message}");
            return null;
        }
    }

    /// <summary>PIDs of processes in this session with the same image path, outside this job and other ghostspawn runs.</summary>
    private static uint[] FindOutside(string exe, uint mainPid, JobObject job)
    {
        string name = Path.GetFileNameWithoutExtension(exe);
        int session = Process.GetCurrentProcess().SessionId;
        var found = new List<uint>();
        foreach (Process p in Process.GetProcesses())
        {
            using (p)
            {
                uint pid = (uint)p.Id;
                if (pid == mainPid || pid == Environment.ProcessId) continue;
                try
                {
                    if (p.SessionId != session || !string.Equals(p.ProcessName, name, StringComparison.OrdinalIgnoreCase)) continue;
                }
                catch (InvalidOperationException) { continue; } // exited meanwhile

                nint h = Win32Process.OpenProcess(Win32Process.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
                if (h == 0) continue; // protected or gone
                try
                {
                    if (!string.Equals(Win32Process.ImagePath(h), exe, StringComparison.OrdinalIgnoreCase)) continue;
                    if (Win32Process.IsProcessInJob(h, job.DangerousHandle, out bool inJob) && inJob) continue;
                }
                finally
                {
                    Win32Process.CloseHandle(h);
                }
                if (ParallelRuns.IsInOtherRun(pid) != false) continue;
                found.Add(pid);
            }
        }
        found.Sort();
        return found.ToArray();
    }

    /// <summary>Polls the hidden desktop for a visible top-level window of a process in the job.</summary>
    private void Watch()
    {
        do
        {
            if (VisibleJobWindow()) { _windowSeen = true; return; }
        } while (!_stop.Wait(100));
    }

    private bool VisibleJobWindow()
    {
        try
        {
            var windows = _desktop.EnumerateWindows();
            if (!windows.Any(w => w.Visible)) return false;
            var pids = new HashSet<uint>(_job.ProcessIds);
            return windows.Any(w => w.Visible && pids.Contains(w.ProcessId)); // not the input-language badge
        }
        catch (Exception)
        {
            return false; // desktop or job already closing
        }
    }

    /// <summary>
    /// Call once at the end of the run, before the job is killed and the desktop closed. Writes the likely-handoff
    /// warning when the main process exited with 0 within <see cref="HandoffWindow"/> and no window ever appeared.
    /// </summary>
    public void Finish(int? mainExitCode, TimeSpan? mainExitedAfter)
    {
        StopWatcher();
        if (!_windowSeen && VisibleJobWindow()) _windowSeen = true;
        _log?.Invoke($"instance check: main exit {mainExitCode?.ToString() ?? "none"} after " +
                     $"{mainExitedAfter?.TotalSeconds.ToString("0.0") ?? "-"} s, window seen: {_windowSeen}");
        if (_windowSeen || mainExitCode != 0 || mainExitedAfter is not { } elapsed || elapsed > HandoffWindow) return;
        Console.Error.WriteLine(
            $"ghostspawn: warning: likely-handoff exe=\"{_exe}\" exit=0 elapsed={elapsed.TotalSeconds:0.0}s " +
            "hint=\"the command ended without showing a window here; the already-running copy probably took it over, " +
            "on the desktop where that copy runs\"");
    }

    private void StopWatcher()
    {
        if (_stopped) return;
        _stopped = true;
        _stop.Set();
        _watcher.Join(2000);
    }

    public void Dispose()
    {
        StopWatcher();
        _stop.Dispose();
    }
}

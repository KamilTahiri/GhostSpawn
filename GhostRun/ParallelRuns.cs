using System.Diagnostics;
using GhostRun.Native;

namespace GhostRun;

/// <summary>
/// The ghostrun runs active right now, so that a run can tell another run's processes from the user's own.
///
/// AudioMuter treats a session of the app it mutes, but outside its own job, as the user's own copy of that app, and
/// unmutes it if it starts muted (it inherited the mute Windows persisted). With two ghostrun runs of the same exe at
/// once, each would take the other's wrapped process for such a copy and unmute it. So every run publishes its job name
/// in %USERPROFILE%\.ghostrun\runs\&lt;pid&gt;.&lt;start&gt;.job before its command starts, and a run checks an outside process
/// against the jobs listed there. Files of runs that are gone (killed) are deleted by whoever finds them.
///
/// Next to it, &lt;pid&gt;.&lt;start&gt;.info names the command (for the tray icon's menu, see <see cref="TrayIcon"/>; a second
/// line "no-tray" keeps a run started with --no-tray out of the icon's list and lifetime), and every
/// run owns the named event <see cref="StopEventName"/>: setting it asks that run to end its command and clean up as
/// on a timeout. The .job format is unchanged, so ghostrun 0.3.x runs still read it.
/// </summary>
internal static class ParallelRuns
{
    private static readonly string Folder = Path.Combine(JournalStore.Folder, "runs");

    /// <summary>A run that is active right now, as the tray icon lists it.</summary>
    public sealed record RunInfo(int OwnerPid, long StartTicks, string Command, bool NoTray = false)
    {
        public string StopEvent => StopEventName(OwnerPid, StartTicks);
        public DateTime StartedUtc => new(StartTicks, DateTimeKind.Utc);
    }

    /// <summary>Start time of this ghostrun process, as used in its entry's file name and its stop event's name.</summary>
    public static long OwnStartTicks { get; } = StartTicks(Environment.ProcessId) ?? 0;

    /// <summary>Name of the event that asks run <paramref name="ownerPid"/> to stop (Local\: this session only).</summary>
    public static string StopEventName(int ownerPid, long startTicks) => $@"Local\GhostRun.Stop.{ownerPid}.{startTicks}";

    /// <summary>Publishes this run's job; dispose to withdraw it. Never throws: without it only the safeguard is lost.</summary>
    /// <param name="command">What the tray menu shows for this run (the program's file name).</param>
    /// <param name="noTray">The run opted out of the tray icon: the icon neither lists it nor stays up for it.</param>
    public static IDisposable Register(string jobName, string command, bool noTray, Action<string>? log)
    {
        string path = Path.Combine(Folder, $"{Environment.ProcessId}.{OwnStartTicks}.job");
        string info = Path.ChangeExtension(path, ".info");
        try
        {
            Directory.CreateDirectory(Folder);
            LiveOthers(); // prune entries of killed runs that nobody has come across yet
            WriteAtomic(info, noTray ? $"{command}\nno-tray" : command); // first: whoever sees the .job can read the .info
            WriteAtomic(path, jobName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log?.Invoke($"could not publish this run in {Folder}: {ex.Message}");
        }
        return new Registration(path, info);
    }

    /// <summary>Runs whose ghostrun is still alive, oldest first; entries of runs that are gone are deleted.</summary>
    public static List<RunInfo> Active()
    {
        var runs = new List<RunInfo>();
        foreach (var (file, owner, start) in Entries())
        {
            if (StartTicks(owner) is not { } now || (start != 0 && now != start)) { DeleteEntry(file); continue; }
            string[] lines;
            try { lines = File.ReadAllLines(Path.ChangeExtension(file, ".info")); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { lines = []; } // ghostrun 0.3.x
            runs.Add(new RunInfo(owner, start, lines.Length > 0 ? lines[0].Trim() : "", lines.Skip(1).Any(l => l.Trim() == "no-tray")));
        }
        runs.Sort((a, b) => a.StartTicks.CompareTo(b.StartTicks));
        return runs;
    }

    private static void WriteAtomic(string path, string text)
    {
        string tmp = $"{path}.{Guid.NewGuid():N}.tmp";
        File.WriteAllText(tmp, text);
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>The watchdog of a run that was killed withdraws that run's entry.</summary>
    public static void Withdraw(int ownerPid)
    {
        foreach (var (file, owner, _) in Entries())
            if (owner == ownerPid) DeleteEntry(file);
    }

    /// <summary>True if <paramref name="pid"/> is a process of another, still running ghostrun run.</summary>
    public static bool IsInOtherRun(uint pid)
    {
        foreach (string file in LiveOthers())
        {
            string jobName;
            try { jobName = File.ReadAllText(file).Trim(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            using var job = JobObject.Open(jobName);
            if (job is null) continue;
            try { if (job.ProcessIds.Contains(pid)) return true; }
            catch (System.ComponentModel.Win32Exception) { }
        }
        return false;
    }

    /// <summary>Entry files of other runs that still run; files of runs that are gone are deleted on the way.</summary>
    private static List<string> LiveOthers()
    {
        var live = new List<string>();
        foreach (var (file, owner, start) in Entries())
        {
            if (owner == Environment.ProcessId) continue;
            if (StartTicks(owner) is { } now && (start == 0 || now == start)) live.Add(file);
            else DeleteEntry(file); // that run is gone: its job died with it, or its watchdog ends it
        }
        return live;
    }

    private static IEnumerable<(string File, int Owner, long Start)> Entries()
    {
        string[] files;
        try { files = Directory.GetFiles(Folder, "*.job"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { yield break; }
        foreach (string file in files)
        {
            string[] parts = Path.GetFileNameWithoutExtension(file).Split('.');
            if (parts.Length == 2 && int.TryParse(parts[0], out int owner) && long.TryParse(parts[1], out long start))
                yield return (file, owner, start);
        }
    }

    /// <summary>Start time of a live process (UTC ticks), or null if it is gone or cannot be queried.</summary>
    public static long? StartTicks(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return p.HasExited ? null : p.StartTime.ToUniversalTime().Ticks;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static void DeleteEntry(string jobFile)
    {
        TryDelete(jobFile);
        TryDelete(Path.ChangeExtension(jobFile, ".info"));
    }

    private sealed class Registration(string path, string info) : IDisposable
    {
        public void Dispose()
        {
            TryDelete(path); // first: a run without a .job is no longer listed
            TryDelete(info);
        }
    }
}

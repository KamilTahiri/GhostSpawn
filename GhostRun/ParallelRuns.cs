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
/// </summary>
internal static class ParallelRuns
{
    private static readonly string Folder = Path.Combine(JournalStore.Folder, "runs");

    /// <summary>Publishes this run's job; dispose to withdraw it. Never throws: without it only the safeguard is lost.</summary>
    public static IDisposable Register(string jobName, Action<string>? log)
    {
        string path = Path.Combine(Folder, $"{Environment.ProcessId}.{StartTicks(Environment.ProcessId) ?? 0}.job");
        try
        {
            Directory.CreateDirectory(Folder);
            LiveOthers(); // prune entries of killed runs that nobody has come across yet
            string tmp = $"{path}.{Guid.NewGuid():N}.tmp";
            File.WriteAllText(tmp, jobName);
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log?.Invoke($"could not publish this run in {Folder}: {ex.Message}");
        }
        return new Registration(path);
    }

    /// <summary>The watchdog of a run that was killed withdraws that run's entry.</summary>
    public static void Withdraw(int ownerPid)
    {
        foreach (var (file, owner, _) in Entries())
            if (owner == ownerPid) TryDelete(file);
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
            else TryDelete(file); // that run is gone: its job died with it, or its watchdog ends it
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

    private static long? StartTicks(int pid)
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

    private sealed class Registration(string path) : IDisposable
    {
        public void Dispose() => TryDelete(path);
    }
}

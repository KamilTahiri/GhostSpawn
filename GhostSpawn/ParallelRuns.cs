using System.Diagnostics;
using GhostSpawn.Native;

namespace GhostSpawn;

/// <summary>
/// The ghostspawn runs active right now, so that a run can tell another run's processes from the user's own.
///
/// AudioMuter treats a session of the app it mutes, but outside its own job, as the user's own copy of that app, and
/// unmutes it if it starts muted (it inherited the mute Windows persisted). With two ghostspawn runs of the same exe at
/// once, each would take the other's wrapped process for such a copy and unmute it. So every run publishes its job name
/// in %USERPROFILE%\.ghostspawn\runs\&lt;pid&gt;.&lt;start&gt;.job before its command starts, and a run checks an outside process
/// against the jobs listed there. Files of runs that are gone (killed) are deleted by whoever finds them.
///
/// Next to it, &lt;pid&gt;.&lt;start&gt;.info describes the run for the tray icon's flyout (see <see cref="TrayIcon"/>): the
/// command on its first line, then optional lines "no-tray" (a run started with --no-tray stays out of the icon's list and
/// lifetime), "path=&lt;exe&gt;" (whose icon the flyout draws) and "audio=muted|unmuted" (the live state, rewritten when it
/// changes). Every run owns the named events <see cref="StopEventName"/> (setting it asks that run to end its command and
/// clean up as on a timeout) and <see cref="MuteEventName"/> / <see cref="UnmuteEventName"/> (the run mutes or unmutes
/// its job's audio, see <see cref="AudioMuter.RequestMuting"/>; the tray never touches audio itself). The .job format is
/// unchanged, so ghostspawn 0.3.x runs still read it.
/// </summary>
internal static class ParallelRuns
{
    private static readonly string Folder = Path.Combine(JournalStore.Folder, "runs");

    /// <summary>A run that is active right now, as the tray icon lists it.</summary>
    /// <param name="Audio">"muted", "unmuted", or "" for a run that does not say (ghostspawn 0.4.0 and older).</param>
    public sealed record RunInfo(int OwnerPid, long StartTicks, string Command, bool NoTray = false, string ExePath = "", string Audio = "")
    {
        public string StopEvent => StopEventName(OwnerPid, StartTicks);
        public string MuteEvent => MuteEventName(OwnerPid, StartTicks);
        public string UnmuteEvent => UnmuteEventName(OwnerPid, StartTicks);
        public DateTime StartedUtc => new(StartTicks, DateTimeKind.Utc);
    }

    /// <summary>Start time of this ghostspawn process, as used in its entry's file name and its stop event's name.</summary>
    public static long OwnStartTicks { get; } = StartTicks(Environment.ProcessId) ?? 0;

    /// <summary>Name of the event that asks run <paramref name="ownerPid"/> to stop (Local\: this session only).</summary>
    public static string StopEventName(int ownerPid, long startTicks) => $@"Local\GhostSpawn.Stop.{ownerPid}.{startTicks}";

    /// <summary>Names of the events that ask run <paramref name="ownerPid"/> to mute / unmute its job's audio.</summary>
    public static string MuteEventName(int ownerPid, long startTicks) => $@"Local\GhostSpawn.Mute.{ownerPid}.{startTicks}";
    public static string UnmuteEventName(int ownerPid, long startTicks) => $@"Local\GhostSpawn.Unmute.{ownerPid}.{startTicks}";

    /// <summary>Publishes this run's job; dispose to withdraw it. Never throws: without it only the safeguard is lost.</summary>
    /// <param name="command">What the tray menu shows for this run (the program's file name).</param>
    /// <param name="noTray">The run opted out of the tray icon: the icon neither lists it nor stays up for it.</param>
    /// <param name="exePath">The program's full path (its icon in the flyout), or null.</param>
    /// <param name="audio">"muted" or "unmuted": the run's audio state at the start.</param>
    public static IDisposable Register(string jobName, string command, bool noTray, Action<string>? log, string? exePath = null, string audio = "muted")
    {
        string path = Path.Combine(Folder, $"{Environment.ProcessId}.{OwnStartTicks}.job");
        string info = Path.ChangeExtension(path, ".info");
        s_info = (info, command, noTray, exePath);
        try
        {
            Directory.CreateDirectory(Folder);
            LiveOthers(); // prune entries of killed runs that nobody has come across yet
            WriteAtomic(info, InfoText(audio)); // first: whoever sees the .job can read the .info
            WriteAtomic(path, jobName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log?.Invoke($"could not publish this run in {Folder}: {ex.Message}");
        }
        return new Registration(path, info);
    }

    private static (string Path, string Command, bool NoTray, string? ExePath)? s_info;
    private static readonly object s_infoLock = new(); // an update never recreates the .info after the withdrawal

    private static string InfoText(string audio)
    {
        var (_, command, noTray, exe) = s_info!.Value;
        var lines = new List<string> { command };
        if (noTray) lines.Add("no-tray");
        if (!string.IsNullOrEmpty(exe)) lines.Add($"path={exe}");
        lines.Add($"audio={audio}");
        return string.Join('\n', lines);
    }

    /// <summary>Publishes this run's live audio state ("muted" / "unmuted") for the tray flyout. Never throws.</summary>
    public static void UpdateAudio(string audio, Action<string>? log)
    {
        lock (s_infoLock)
        {
            if (s_info is not { } i || !File.Exists(i.Path)) return;
            try { WriteAtomic(i.Path, InfoText(audio)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { log?.Invoke($"could not update {i.Path}: {ex.Message}"); }
        }
    }

    /// <summary>Runs whose ghostspawn is still alive, oldest first; entries of runs that are gone are deleted.</summary>
    public static List<RunInfo> Active()
    {
        var runs = new List<RunInfo>();
        foreach (var (file, owner, start) in Entries())
        {
            if (StartTicks(owner) is not { } now || (start != 0 && now != start)) { DeleteEntry(file); continue; }
            string[] lines;
            try { lines = File.ReadAllLines(Path.ChangeExtension(file, ".info")); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { lines = []; } // ghostspawn 0.3.x
            var extra = lines.Skip(1).Select(l => l.Trim()).ToList();
            string Value(string key) => extra.FirstOrDefault(l => l.StartsWith(key + "=", StringComparison.Ordinal))?[(key.Length + 1)..] ?? "";
            runs.Add(new RunInfo(owner, start, lines.Length > 0 ? lines[0].Trim() : "", extra.Contains("no-tray"), Value("path"), Value("audio")));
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

    /// <summary>True if <paramref name="pid"/> is a process of another, still running ghostspawn run.</summary>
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
            lock (s_infoLock)
            {
                s_info = null;
                TryDelete(path); // first: a run without a .job is no longer listed
                TryDelete(info);
            }
        }
    }
}

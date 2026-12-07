using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32;

namespace GhostRun;

/// <summary>
/// Makes WPF apps render in software while a --screenshot run is active.
///
/// Hardware-rendered WPF (Direct3D 9) presents its frames in a way that never reaches the redirection surface
/// of a window on a desktop that is not shown: PrintWindow, BitBlt and even the app's own window DC return a blank
/// (white) client area, or a stale, partial frame from before the first Direct3D present (e.g. only the left part
/// of a gallery). Software-rendered WPF draws with GDI into the same surface, so it captures exactly.
///
/// WPF has no per-process switch an outsider can set, only the per-user value
/// HKCU\Software\Microsoft\Avalon.Graphics\DisableHWAcceleration, read by each WPF process when it starts rendering.
/// So ghostrun sets it for the run and puts the original state back afterwards. Concurrent ghostrun runs share one
/// journal (%USERPROFILE%\.ghostrun\wpf-render.json: original state + owner PIDs); the last owner restores, and a
/// run that finds a journal whose owners are all dead (ghostrun was hard-killed) restores it first.
/// A user who already set DisableHWAcceleration=1 is left alone.
/// </summary>
internal static class WpfRendering
{
    private const string KeyPath = @"Software\Microsoft\Avalon.Graphics";
    private const string ValueName = "DisableHWAcceleration";

    public static string FilePath { get; } = Path.Combine(
        Environment.GetEnvironmentVariable("GHOSTRUN_HOME") is { Length: > 0 } home
            ? home
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ghostrun"),
        "wpf-render.json");

    /// <summary>Switches WPF to software rendering for this run. Returns true if this process must call <see cref="Release"/>.</summary>
    public static bool Acquire(Action<string>? log) => Locked(log, journal =>
    {
        var me = Owner.Self();
        if (journal is not null && journal.Owners.Count > 0)
        {
            journal.Owners.Add(me);
            Write(journal);
            log?.Invoke($"wpf: software rendering already on for another ghostrun run (pids {string.Join(',', journal.Owners.Select(o => o.Pid))})");
            return true;
        }

        using var key = Registry.CurrentUser.CreateSubKey(KeyPath, writable: true);
        object? current = key.GetValue(ValueName);
        if (current is int and not 0)
        {
            log?.Invoke($"wpf: HKCU\\{KeyPath}\\{ValueName} is already {current}: left as it is");
            return false;
        }
        if (current is not (null or int))
        {
            log?.Invoke($"wpf: HKCU\\{KeyPath}\\{ValueName} has an unexpected type ({key.GetValueKind(ValueName)}): left as it is, WPF windows may capture blank");
            return false;
        }
        // Journal first: if ghostrun dies between the two writes, the next run still knows what to put back.
        Write(new Journal { Original = current as int?, Owners = [me] });
        key.SetValue(ValueName, 1, RegistryValueKind.DWord);
        log?.Invoke($"wpf: set HKCU\\{KeyPath}\\{ValueName}=1 for this run (was {(current is null ? "not set" : current)}; --keep-gpu to disable)");
        return true;
    }, onError: false);

    /// <summary>Drops this process from the owners; the last owner puts the original value back.</summary>
    public static void Release(Action<string>? log) => Locked(log, journal =>
    {
        if (journal is null) return true;
        int me = Environment.ProcessId;
        journal.Owners.RemoveAll(o => o.Pid == me || !o.IsAlive());
        if (journal.Owners.Count > 0) { Write(journal); log?.Invoke("wpf: another ghostrun run still needs software rendering, value kept"); }
        else Restore(journal, log, "restored");
        return true;
    }, onError: true);

    /// <summary>Called at every start: undoes the change of a ghostrun run that was killed before it could restore it.</summary>
    public static void RepairIfOrphaned(Action<string>? log)
    {
        if (!File.Exists(FilePath)) return; // the common case: no lock, no I/O beyond one stat
        Locked(log, journal =>
        {
            if (journal is null) return true;
            journal.Owners.RemoveAll(o => !o.IsAlive());
            if (journal.Owners.Count == 0) Restore(journal, log, "repaired after an interrupted ghostrun run:");
            return true;
        }, onError: true);
    }

    /// <summary>True if the WPF journal lists <paramref name="pid"/> as an owner (used by the watchdog).</summary>
    public static bool IsOwnedBy(int pid) =>
        File.Exists(FilePath) && Locked(null, journal => journal?.Owners.Any(o => o.Pid == pid) == true, onError: false);

    private static void Restore(Journal journal, Action<string>? log, string what)
    {
        using (var key = Registry.CurrentUser.CreateSubKey(KeyPath, writable: true))
        {
            if (journal.Original is { } v) key.SetValue(ValueName, v, RegistryValueKind.DWord);
            else key.DeleteValue(ValueName, throwOnMissingValue: false);
        }
        TryDelete(FilePath);
        log?.Invoke($"wpf: {what} HKCU\\{KeyPath}\\{ValueName} {(journal.Original is { } o ? $"= {o}" : "removed (was not set)")}");
    }

    private static bool Locked(Action<string>? log, Func<Journal?, bool> action, bool onError)
    {
        using var mutex = new Mutex(false, @"Local\GhostRun.WpfRender");
        bool owned = false;
        try { owned = mutex.WaitOne(2000); } catch (AbandonedMutexException) { owned = true; } // previous owner died
        try
        {
            Journal? journal = File.Exists(FilePath)
                ? JsonSerializer.Deserialize(File.ReadAllText(FilePath), WpfJournalJson.Default.Journal)
                : null;
            return action(journal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or System.Security.SecurityException)
        {
            Console.Error.WriteLine($"ghostrun: WPF render switch ({FilePath}): {ex.Message}");
            return onError;
        }
        finally
        {
            if (owned) mutex.ReleaseMutex();
        }
    }

    private static void Write(Journal journal)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        string tmp = $"{FilePath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(journal, WpfJournalJson.Default.Journal));
        File.Move(tmp, FilePath, overwrite: true);
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch (IOException) { }
    }

    internal sealed class Journal
    {
        public int Version { get; set; } = 1;
        /// <summary>DisableHWAcceleration before the first owner changed it; null = the value did not exist.</summary>
        public int? Original { get; set; }
        public List<Owner> Owners { get; set; } = [];
    }

    /// <summary>A ghostrun process; the start time guards against PID reuse.</summary>
    internal sealed class Owner
    {
        public int Pid { get; set; }
        public long StartTicks { get; set; }

        public static Owner Self()
        {
            using var p = Process.GetCurrentProcess();
            return new Owner { Pid = p.Id, StartTicks = p.StartTime.ToUniversalTime().Ticks };
        }

        public bool IsAlive()
        {
            try
            {
                using var p = Process.GetProcessById(Pid);
                return !p.HasExited && p.StartTime.ToUniversalTime().Ticks == StartTicks;
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                return false;
            }
        }
    }
}

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(WpfRendering.Journal))]
internal sealed partial class WpfJournalJson : JsonSerializerContext;

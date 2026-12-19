using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace GhostSpawn;

/// <summary>
/// Cross-process access to one of ghostspawn's JSON journals (audio-journal.json, wpf-render.json). Every ghostspawn run
/// and every watchdog of the user's session reads and writes them, often at the same moment, so:
///  * all access happens under a named mutex. The names are the ones ghostspawn 0.3.x used, so an older ghostspawn that
///    is still running during an upgrade keeps serializing with this one. A mutex abandoned by a killed process is
///    taken over (its owner died between two consistent states: writes are atomic, so the file is still whole).
///    If the mutex cannot be taken in time the operation fails instead of running unlocked, which could lose entries;
///  * writes go to a unique temp file, are flushed to disk and then renamed over the journal (MoveFileEx
///    REPLACE_EXISTING), so a reader never sees a half-written file;
///  * transient sharing violations (an antivirus or indexer briefly holding the file) are retried;
///  * a journal that does not parse is moved aside (*.corrupt-*.json) instead of blocking every later run.
/// </summary>
internal static class JournalStore
{
    /// <summary>Long enough for a queue of parallel runs and watchdogs: each holds the lock for milliseconds.</summary>
    private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(15);
    private const int IoAttempts = 8;

    public static string Folder { get; } =
        Environment.GetEnvironmentVariable("GHOSTSPAWN_HOME") is { Length: > 0 } home
            ? home
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ghostspawn");

    /// <summary>Runs <paramref name="action"/> while holding the named mutex. Throws <see cref="TimeoutException"/> if it cannot be taken.</summary>
    public static T WithLock<T>(string mutexName, Func<T> action)
    {
        using var mutex = new Mutex(false, mutexName);
        bool owned;
        try { owned = mutex.WaitOne(LockTimeout); }
        catch (AbandonedMutexException) { owned = true; } // the previous holder died; ownership passed to us
        if (!owned) throw new TimeoutException($"{mutexName} was not released within {LockTimeout.TotalSeconds:0} s");
        try { return action(); }
        finally { mutex.ReleaseMutex(); }
    }

    /// <summary>Reads and parses the journal; null if it does not exist. A corrupt file is moved aside and reported as missing.</summary>
    public static T? Read<T>(string path, JsonTypeInfo<T> type, Action<string>? log) where T : class
    {
        string? text = Retry(() => File.Exists(path) ? File.ReadAllText(path) : null);
        if (text is null) return null;
        try
        {
            return JsonSerializer.Deserialize(text, type);
        }
        catch (JsonException ex)
        {
            string aside = Path.ChangeExtension(path, $".corrupt-{DateTime.Now:yyyyMMdd-HHmmss}-{Environment.ProcessId}.json");
            Retry(() => { File.Move(path, aside, overwrite: true); return 0; });
            string message = $"ghostspawn: {path} could not be read ({ex.Message}); moved aside to {aside}";
            Console.Error.WriteLine(message);
            log?.Invoke(message);
            return null;
        }
    }

    /// <summary>Atomically replaces the journal with <paramref name="value"/>.</summary>
    public static void Write<T>(string path, T value, JsonTypeInfo<T> type)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(value, type);
        string tmp = $"{path}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                fs.Write(json);
                fs.Flush(flushToDisk: true);
            }
            Retry(() => { File.Move(tmp, path, overwrite: true); return 0; });
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    public static void Delete(string path) => Retry(() => { if (File.Exists(path)) File.Delete(path); return 0; });

    /// <summary>Retries sharing violations and access-denied-while-pending-delete with a short backoff.</summary>
    private static T Retry<T>(Func<T> io)
    {
        for (int attempt = 1; ; attempt++)
        {
            try { return io(); }
            catch (Exception ex) when (attempt < IoAttempts && IsTransient(ex))
            {
                Thread.Sleep(15 * attempt);
            }
        }
    }

    // Missing files and a full disk are not transient; sharing violations and pending deletes usually are.
    private static bool IsTransient(Exception ex) => ex switch
    {
        FileNotFoundException or DirectoryNotFoundException => false,
        IOException io => io.HResult != unchecked((int)0x80070070), // ERROR_DISK_FULL
        UnauthorizedAccessException => true,
        _ => false,
    };
}

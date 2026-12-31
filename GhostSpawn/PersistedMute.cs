using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.AccessControl;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace GhostSpawn;

/// <summary>
/// The per-app audio state Windows persists, in
/// <c>HKCU\SOFTWARE\Microsoft\Internet Explorer\LowRegistry\Audio\PolicyConfig\PropertyStore</c>.
///
/// Each subkey's default value is "{endpoint}|{app path}%b{session guid}" (the part after '|' is ghostspawn's app key,
/// see AudioMuter.AppKey); its <c>{219ED5A0-9CBF-4F3A-B927-37C9E5C5F14F}</c> subkey holds serialized PROPVARIANTs:
/// value <c>5</c> is the mute, a VT_BOOL (bytes 0-1 = 0x000B, bytes 8-9 = VARIANT_BOOL, 0xFFFF = muted).
///
/// Measured on Windows 11 26200 (2026-12-24, 60 trials without ghostspawn):
///  * a new session of the app starts with the value stored here at that moment, nothing else;
///  * the audio service writes a changed mute ~5 s after the change, and at once when the session's process dies muted;
///  * an unmute of a session whose process is gone is therefore in effect once the service has written it, ~5 s later
///    (rarely sooner). A copy of the app started before that write starts muted, one started after it does not;
///  * clearing the value here works at once, but only in the user's real registry. Inside an app container (an agent that
///    runs in the Claude desktop app) the write lands in the package's private copy: Windows never sees it, and from then on
///    it hides the value the service writes. The time of the service's writes stays visible there.
/// That is why ghostspawn keeps the value of the apps it mutes at "unmuted" while it runs, and why it never takes its own write
/// for proof that an unmute is in effect: it waits for the audio service's (see <see cref="Observe"/>). Where its HKCU is a
/// private copy (<see cref="IsPrivateCopy"/>), its audio watchdog runs outside the container and keeps the real value at
/// "unmuted". Either way a kill of every process at once is harmless, and a copy of the app that starts at any
/// moment of the run starts unmuted. (An earlier note here said that newer builds keep the mute in the audio
/// service's memory. That was the container's private registry at work.)
/// </summary>
internal static partial class PersistedMute
{
    private const string StorePath = @"SOFTWARE\Microsoft\Internet Explorer\LowRegistry\Audio\PolicyConfig\PropertyStore";
    private const string PropertySet = "{219ED5A0-9CBF-4F3A-B927-37C9E5C5F14F}";
    private const string MuteValue = "5";
    private const ushort VT_BOOL = 11;

    private static readonly Lazy<bool> s_privateCopy = new(DetectPrivateCopy);

    /// <summary>
    /// True if this process runs in an MSIX app's container, so that its writes to HKCU land in a private copy the audio service
    /// never reads. The usual checks miss it: such a process has no package identity of its own (GetCurrentPackageFullName says
    /// "no package"), and the names of its registry keys look normal. The container redirects new files under %LOCALAPPDATA%
    /// as well, though, and there Windows does tell where a file really is (measured 2026-12-31, Windows 11 26200).
    /// </summary>
    public static bool IsPrivateCopy => s_privateCopy.Value;

    private static bool DetectPrivateCopy()
    {
        try
        {
            string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), $"ghostspawn-{Guid.NewGuid():N}.tmp");
            using var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
            var buffer = new char[1024];
            uint length = GetFinalPathNameByHandleW(file.SafeFileHandle, buffer, (uint)buffer.Length, 0);
            if (length == 0 || length > buffer.Length) return false;
            return new string(buffer, 0, (int)length).Contains(@"\LocalCache\Local\", StringComparison.OrdinalIgnoreCase)
                && !path.Contains(@"\LocalCache\Local\", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (IsRegistryError(ex)) { return false; }
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial uint GetFinalPathNameByHandleW(SafeFileHandle hFile, [Out] char[] lpszFilePath, uint cchFilePath, uint dwFlags);

    /// <param name="Cleared">Persisted mutes switched off.</param>
    /// <param name="Failed">Apps with a persisted mute that could not be switched off (or every app, if the store could not be read).</param>
    public sealed record Result(int Cleared, IReadOnlySet<string> Failed);

    /// <summary>Switches off the persisted mute of every entry of <paramref name="appKeys"/>. Entries without a mute are left alone.</summary>
    public static Result Unmute(IEnumerable<string> appKeys, Action<string>? log)
    {
        var wanted = new HashSet<string>(appKeys, StringComparer.OrdinalIgnoreCase);
        var failed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int cleared = 0;
        if (wanted.Count == 0) return new(0, failed);
        try
        {
            using var store = Registry.CurrentUser.OpenSubKey(StorePath);
            if (store is null) return new(0, failed); // nothing persisted for any app yet
            foreach (string name in store.GetSubKeyNames())
            {
                string? app;
                try
                {
                    using var entry = store.OpenSubKey(name);
                    app = AppOf(entry?.GetValue(null) as string);
                }
                catch (Exception ex) when (IsRegistryError(ex)) { continue; }
                if (app is null || !wanted.Contains(app)) continue;

                try
                {
                    using var props = store.OpenSubKey($@"{name}\{PropertySet}", writable: true);
                    if (props?.GetValue(MuteValue) is not byte[] v || v.Length < 10 || BitConverter.ToUInt16(v, 0) != VT_BOOL)
                        continue; // no mute persisted for this entry (or a format we do not know: leave it)
                    if (BitConverter.ToInt16(v, 8) == 0) continue;
                    v[8] = 0;
                    v[9] = 0;
                    props.SetValue(MuteValue, v, RegistryValueKind.Binary);
                    if (LastWrite(props) is { } ft)
                    {
                        s_ownWrites[name] = ft;
                        s_lastOwnWrite = Math.Max(s_lastOwnWrite, ft);
                    }
                    cleared++;
                    log?.Invoke($"audio: cleared the mute Windows persisted for {ShortApp(app)} (PropertyStore\\{name})");
                }
                catch (Exception ex) when (IsRegistryError(ex))
                {
                    failed.Add(app);
                    log?.Invoke($"audio: clearing the persisted mute of {ShortApp(app)} (PropertyStore\\{name}) failed: {ex.Message}");
                }
            }
        }
        catch (Exception ex) when (IsRegistryError(ex))
        {
            log?.Invoke($"audio: reading the persisted audio state failed: {ex.Message}");
            failed.UnionWith(wanted);
        }
        return new(cleared, failed);
    }

    /// <param name="ServiceWrite">When the audio service last wrote the app's state (UTC FILETIME), 0 if never. Writes of this
    /// process do not count.</param>
    /// <param name="Muted">An entry of the app says muted. Reliable; the opposite is not, inside an app container.</param>
    public readonly record struct State(long ServiceWrite, bool Muted);

    /// <summary>The persisted state of <paramref name="appKey"/> as it is right now, over all of its playback devices.</summary>
    public static State Observe(string appKey)
    {
        long latest = 0;
        bool muted = false;
        try
        {
            using var store = Registry.CurrentUser.OpenSubKey(StorePath);
            if (store is null) return default;
            foreach (string name in store.GetSubKeyNames())
            {
                try
                {
                    using var entry = store.OpenSubKey(name);
                    if (!string.Equals(AppOf(entry?.GetValue(null) as string), appKey, StringComparison.OrdinalIgnoreCase)) continue;
                    using var props = store.OpenSubKey($@"{name}\{PropertySet}");
                    if (props is null) continue;
                    muted |= props.GetValue(MuteValue) is byte[] { Length: >= 10 } v && BitConverter.ToUInt16(v, 0) == VT_BOOL && BitConverter.ToInt16(v, 8) != 0;
                    if (LastWrite(props) is { } ft && !(s_ownWrites.TryGetValue(name, out long own) && own == ft)) latest = Math.Max(latest, ft);
                }
                catch (Exception ex) when (IsRegistryError(ex)) { } // deleted while listing
            }
        }
        catch (Exception ex) when (IsRegistryError(ex)) { }
        return new(latest, muted);
    }

    /// <summary>Entry name -> the last-write time it got from this process (see <see cref="Unmute"/>).</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> s_ownWrites = new();

    private static long s_lastOwnWrite;

    /// <summary>Now, but later than every write of this process: another process (a watchdog) that looks for writes from this
    /// time on then never takes one of ours for the audio service's.</summary>
    public static long NowAfterOwnWrites() => Math.Max(Now(), s_lastOwnWrite + 1);

    /// <summary>The clock the registry stamps its keys with (coarser than DateTime.UtcNow, which can be ahead of it).</summary>
    public static long Now()
    {
        GetSystemTimeAsFileTime(out long ft);
        return ft;
    }

    [LibraryImport("kernel32.dll")]
    private static partial void GetSystemTimeAsFileTime(out long ft);

    private static long? LastWrite(RegistryKey key) =>
        RegQueryInfoKeyW(key.Handle, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, out long ft) == 0 ? ft : null;

    [LibraryImport("advapi32.dll")]
    private static partial int RegQueryInfoKeyW(SafeRegistryHandle hKey, nint lpClass, nint lpcchClass, nint lpReserved, nint lpcSubKeys,
        nint lpcbMaxSubKeyLen, nint lpcbMaxClassLen, nint lpcValues, nint lpcbMaxValueNameLen, nint lpcbMaxValueLen,
        nint lpcbSecurityDescriptor, out long lpftLastWriteTime);

    private static string? AppOf(string? sessionIdentifier)
    {
        if (sessionIdentifier is null) return null;
        int bar = sessionIdentifier.IndexOf('|');
        return bar >= 0 ? sessionIdentifier[(bar + 1)..] : null;
    }

    private static string ShortApp(string appKey)
    {
        int end = appKey.IndexOf("%b", StringComparison.Ordinal);
        return Path.GetFileName(end >= 0 ? appKey[..end] : appKey);
    }

    private static bool IsRegistryError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or SecurityException or ObjectDisposedException;

    /// <summary>Signals <see cref="Changed"/> when anything under the store changes. One-shot: call <see cref="Arm"/> again after each signal.</summary>
    public sealed class Watcher : IDisposable
    {
        private const uint REG_NOTIFY_CHANGE_NAME = 0x1;
        private const uint REG_NOTIFY_CHANGE_LAST_SET = 0x4;
        private const uint REG_NOTIFY_THREAD_AGNOSTIC = 0x10000000; // keeps working when the arming thread exits

        private readonly RegistryKey _key;
        public AutoResetEvent Changed { get; } = new(false);

        private Watcher(RegistryKey key) => _key = key;

        /// <summary>Null if the store does not exist (yet) or cannot be watched; callers then poll.</summary>
        public static Watcher? TryCreate()
        {
            try
            {
                var key = Registry.CurrentUser.OpenSubKey(StorePath, RegistryKeyPermissionCheck.ReadSubTree, RegistryRights.ReadKey);
                if (key is null) return null;
                var w = new Watcher(key);
                if (w.Arm()) return w;
                w.Dispose();
            }
            catch (Exception ex) when (IsRegistryError(ex)) { }
            return null;
        }

        public bool Arm() => RegNotifyChangeKeyValue(_key.Handle, true, REG_NOTIFY_CHANGE_NAME | REG_NOTIFY_CHANGE_LAST_SET | REG_NOTIFY_THREAD_AGNOSTIC,
                                                     Changed.SafeWaitHandle, true) == 0;

        public void Dispose()
        {
            _key.Dispose(); // closing the key ends the notification (and signals the event once)
            Changed.Dispose();
        }
    }

    [LibraryImport("advapi32.dll")]
    private static partial int RegNotifyChangeKeyValue(SafeRegistryHandle hKey, [MarshalAs(UnmanagedType.Bool)] bool bWatchSubtree,
                                                       uint dwNotifyFilter, SafeWaitHandle hEvent, [MarshalAs(UnmanagedType.Bool)] bool fAsynchronous);
}

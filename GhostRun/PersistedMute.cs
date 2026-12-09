using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.AccessControl;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace GhostRun;

/// <summary>
/// The per-app audio state Windows persists, in
/// <c>HKCU\SOFTWARE\Microsoft\Internet Explorer\LowRegistry\Audio\PolicyConfig\PropertyStore</c>.
///
/// Each subkey's default value is "{endpoint}|{app path}%b{session guid}" (the part after '|' is ghostrun's app key,
/// see AudioMuter.AppKey); its <c>{219ED5A0-9CBF-4F3A-B927-37C9E5C5F14F}</c> subkey holds serialized PROPVARIANTs:
/// value <c>5</c> is the mute, a VT_BOOL (bytes 0-1 = 0x000B, bytes 8-9 = VARIANT_BOOL, 0xFFFF = muted).
///
/// Measured on Windows 11:
///  * a new session reads this value when it is created, so clearing it is enough to make the next normal start of
///    the app unmuted, even when no session of the app exists any more (a tree-kill took every process at once);
///  * the audio service writes a changed mute ~5 s later, or at once when the session's process dies;
///  * once written, clearing it while the muted session keeps running changes neither that session nor the
///    registry later on, not even when the process is killed.
/// That is why ghostrun keeps the persisted value of the apps it mutes at "unmuted" while it runs (see
/// AudioMuter's guard), and its restore and its watchdog clear it again after the processes are gone.
/// </summary>
internal static partial class PersistedMute
{
    private const string StorePath = @"SOFTWARE\Microsoft\Internet Explorer\LowRegistry\Audio\PolicyConfig\PropertyStore";
    private const string PropertySet = "{219ED5A0-9CBF-4F3A-B927-37C9E5C5F14F}";
    private const string MuteValue = "5";
    private const ushort VT_BOOL = 11;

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

    /// <summary>
    /// <see cref="Unmute"/>, then keeps watching the store for <paramref name="settleMs"/> and clears again whenever it
    /// changes: the audio service may still write a session's final (muted) state just after its process died.
    /// </summary>
    public static Result UnmuteAndSettle(IReadOnlyCollection<string> appKeys, int settleMs, Action<string>? log)
    {
        if (appKeys.Count == 0) return new(0, new HashSet<string>());
        using var watcher = Watcher.TryCreate();
        var result = Unmute(appKeys, log);
        if (watcher is null) return result;
        int cleared = result.Cleared;
        var sw = Stopwatch.StartNew();
        long left;
        while ((left = settleMs - sw.ElapsedMilliseconds) > 0 && watcher.Changed.WaitOne((int)left))
        {
            watcher.Arm();
            result = Unmute(appKeys, log);
            cleared += result.Cleared;
        }
        return result with { Cleared = cleared };
    }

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

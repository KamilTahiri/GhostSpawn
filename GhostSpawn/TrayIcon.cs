using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using GhostSpawn.Native;
using static GhostSpawn.Native.Win32Tray;

namespace GhostSpawn;

/// <summary>
/// <c>ghostspawn --tray</c>: an on-demand notification-area icon that lists the active ghostspawn runs and can stop them.
///
/// Lifecycle (no process while nothing runs):
///  * every run publishes itself in <see cref="ParallelRuns"/> and then calls <see cref="EnsureRunning"/>: if no tray
///    helper holds the session's tray mutex, it starts one, detached and on the visible desktop (WinSta0\Default);
///  * the helper polls the registry every 250 ms, keeps the tooltip at "GhostSpawn - N running", and once no run has
///    been active for <see cref="Grace"/> it removes the icon (NIM_DELETE) and exits. Before it exits it releases the
///    mutex and looks once more: a run that published itself meanwhile, and saw the mutex still held, is then picked
///    up (the helper takes the mutex back) or has started a new helper (the helper exits);
///  * a click on the icon opens the flyout (<see cref="TrayFlyout"/>): one row per run with its icon, name, live elapsed
///    time, a Mute / Unmute toggle and a Stop button, and "Stop all" with 2+ runs. A click on the icon while it is open
///    only closes it, and the click (or double-click) that closed it never reopens it (<see cref="ReopenGuard"/>);
///  * Stop / Stop all set the run's named stop event (<see cref="ParallelRuns.StopEventName"/>). The run then ends its
///    job and cleans up exactly as on a timeout (exit code 130). Only a run whose ghostspawn has not exited
///    <see cref="UnresponsiveAfter"/> after that is terminated, and its watchdog or the next run repairs the leftovers.
///    Mute / Unmute set the run's mute or unmute event: the run itself changes its audio (the helper never calls WASAPI).
///
/// The helper is pure Win32 (Shell_NotifyIconW, a hidden window, a GDI-painted popup), never part of a run, and a failure
/// here never affects a run: <see cref="EnsureRunning"/> swallows every error. Diagnostics: %USERPROFILE%\.ghostspawn\tray.log.
/// The mutex name is derived from the registry folder, so a GHOSTSPAWN_HOME of its own (tests) gets a helper of its own.
/// </summary>
internal static unsafe class TrayIcon
{
    /// <summary>How long the icon outlives the last run. A ghostspawn takes ~0.5-1.5 s from its start to publishing
    /// itself (single-file start-up, desktop and job setup), so a shorter grace would make back-to-back runs flicker.</summary>
    public static readonly TimeSpan Grace = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan UnresponsiveAfter = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan StartupWait = TimeSpan.FromSeconds(5);
    private const uint CallbackMessage = WM_APP + 1;
    private const uint TimerId = 1, PollMs = 250;

    public static string MutexName { get; } = $@"Local\GhostSpawnTray.{FolderHash()}";
    private static readonly string LogPath = Path.Combine(JournalStore.Folder, "tray.log");

    /// <summary>GHOSTSPAWN_NO_TRAY=1 (or true) never shows the icon.</summary>
    public static bool DisabledByEnvironment => Environment.GetEnvironmentVariable("GHOSTSPAWN_NO_TRAY") is "1" or "true";

    // ---- run side -------------------------------------------------------------------------------------------------

    /// <summary>
    /// Starts the tray helper unless one already runs for this registry. Call after the run has published itself.
    /// Never throws and never waits for the helper.
    /// </summary>
    public static void EnsureRunning(Action<string>? log)
    {
        try
        {
            if (!InteractiveSession(out string why)) { log?.Invoke($"tray: not started ({why})"); return; }
            if (Mutex.TryOpenExisting(MutexName, out Mutex? existing)) { existing.Dispose(); log?.Invoke("tray: helper already running"); return; }
            string exe = Environment.ProcessPath ?? throw new InvalidOperationException("own path unknown");
            string desktop = Environment.GetEnvironmentVariable("GHOSTSPAWN_TRAY_DESKTOP") is { Length: > 0 } d ? d : @"WinSta0\Default";
            uint pid = DetachedProcess.Start(exe, $"{CommandLineBuilder.Quote(exe)} --tray", out var placement, desktop);
            log?.Invoke($"tray: helper pid {pid} started on {desktop}" + (placement == DetachedPlacement.CallersJob ? " (inside the caller's job)" : ""));
        }
        catch (Exception ex)
        {
            log?.Invoke($"tray: could not start the helper: {ex.Message}");
        }
    }

    /// <summary>False for services (session 0) and for window stations the user cannot see.</summary>
    private static bool InteractiveSession(out string why)
    {
        why = "";
        if (Process.GetCurrentProcess().SessionId == 0) { why = "session 0"; return false; }
        nint winsta = GetProcessWindowStation();
        USEROBJECTFLAGS flags;
        if (winsta == 0 || !GetUserObjectInformation(winsta, UOI_FLAGS, &flags, (uint)sizeof(USEROBJECTFLAGS), out _))
        { why = "no window station"; return false; }
        if ((flags.dwFlags & WSF_VISIBLE) == 0) { why = "window station not visible"; return false; }
        return true;
    }

    private static string FolderHash()
    {
        string folder = Path.GetFullPath(JournalStore.Folder).TrimEnd('\\').ToUpperInvariant();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(folder)))[..16];
    }

    // ---- helper side ----------------------------------------------------------------------------------------------

    private static nint s_hwnd;
    private static uint s_taskbarCreated;
    private static bool s_iconAdded;
    private static nint s_icon;
    private static (int W, int H, bool Light) s_iconKey;
    private static long s_menuClosedAt;
    private static string s_tip = "";
    private static List<ParallelRuns.RunInfo> s_runs = [];
    private static long s_lastActive;
    private static readonly long s_startedAt = Stopwatch.GetTimestamp();
    private static bool s_sawRun;
    private static int s_loggedCount = -1;
    private static Mutex? s_mutex;
    private static readonly Dictionary<(int Pid, long Start), long> s_stopRequested = [];

    public static int Run()
    {
        s_mutex = TryTakeMutex();
        if (s_mutex is null) return 0; // another helper serves this registry
        Win32Process.IsProcessInJob(Win32Process.GetCurrentProcess(), 0, out bool inJob);
        Log($"started (mutex {MutexName}, desktop {CurrentDesktopHint()}{(inJob ? ", inside a job: ends with its caller's job" : "")})");
        try
        {
            SetProcessDpiAwarenessContext(-4); // per-monitor v2: crisp icon and menu
            s_taskbarCreated = RegisterWindowMessage("TaskbarCreated");
            s_hwnd = CreateHiddenWindow();
            TrayFlyout.Closed = () => s_menuClosedAt = Stopwatch.GetTimestamp();
            EnsureGlyph();
            s_lastActive = Stopwatch.GetTimestamp();
            Refresh();
            SetTimer(s_hwnd, TimerId, PollMs, 0);

            MSG msg;
            while (GetMessage(&msg, 0, 0, 0) > 0)
            {
                TranslateMessage(&msg);
                DispatchMessage(&msg);
            }
            return 0;
        }
        catch (Exception ex)
        {
            Log($"failed: {ex.Message}");
            return 1;
        }
        finally
        {
            RemoveIcon();
            if (s_icon != 0) DestroyIcon(s_icon);
            ReleaseMutex();
            Log("exited");
        }
    }

    private static Mutex? TryTakeMutex()
    {
        var m = new Mutex(false, MutexName);
        bool owned;
        try { owned = m.WaitOne(0); }
        catch (AbandonedMutexException) { owned = true; } // a helper was killed: take over
        if (owned) return m;
        m.Dispose();
        return null;
    }

    private static void ReleaseMutex()
    {
        if (s_mutex is null) return;
        try { s_mutex.ReleaseMutex(); } catch (ApplicationException) { }
        s_mutex.Dispose();
        s_mutex = null;
    }

    private static string CurrentDesktopHint() =>
        Environment.GetEnvironmentVariable("GHOSTSPAWN_TRAY_DESKTOP") is { Length: > 0 } d ? d : @"WinSta0\Default";

    private static nint CreateHiddenWindow()
    {
        nint instance = GetModuleHandle(0);
        fixed (char* cls = "GhostSpawnTrayWindow")
        {
            var wc = new WNDCLASSEXW { cbSize = (uint)sizeof(WNDCLASSEXW), lpfnWndProc = &WndProc, hInstance = instance, lpszClassName = cls };
            if (RegisterClassEx(&wc) == 0) throw Win32Error.Last("RegisterClassExW");
            // A hidden top-level window (never shown), not a message-only one: only top-level windows receive
            // the TaskbarCreated broadcast that tells us to add the icon again after Explorer restarts.
            nint hwnd = CreateWindowEx(0, cls, cls, 0, 0, 0, 0, 0, 0, 0, instance, 0);
            if (hwnd == 0) throw Win32Error.Last("CreateWindowExW");
            return hwnd;
        }
    }

    [UnmanagedCallersOnly]
    private static nint WndProc(nint hwnd, uint msg, nint wParam, nint lParam)
    {
        try
        {
            switch (msg)
            {
                case WM_TIMER:
                    Refresh();
                    return 0;
                case CallbackMessage:
                    // NOTIFYICON_VERSION_4: the event is in LOWORD(lParam), the anchor point in wParam. Only a completed
                    // click (NIN_SELECT, sent on button-up), Enter/Space (NIN_KEYSELECT) and a right click / Shift+F10
                    // (WM_CONTEXTMENU) count; WM_LBUTTONDBLCLK and the raw button messages are ignored.
                    uint ev = (uint)(lParam & 0xFFFF);
                    if (ev is NIN_SELECT or NIN_KEYSELECT or WM_CONTEXTMENU)
                        OnIconActivated(ev, (short)(wParam & 0xFFFF), (short)((wParam >> 16) & 0xFFFF));
                    return 0;
                case WM_SETTINGCHANGE: // light/dark taskbar switched (lParam "ImmersiveColorSet"), icon metrics changed
                case WM_DISPLAYCHANGE:
                case WM_DPICHANGED:
                    EnsureGlyph();
                    break;
                case WM_QUERYENDSESSION:
                    return 1;
                case WM_ENDSESSION:
                case WM_CLOSE:
                    DestroyWindow(hwnd);
                    return 0;
                case WM_DESTROY:
                    RemoveIcon();
                    PostQuitMessage(0);
                    return 0;
            }
            if (msg == s_taskbarCreated && s_taskbarCreated != 0)
            {
                s_iconAdded = false; // Explorer restarted (also after a DPI change): our icon is gone
                EnsureGlyph();
                UpdateIcon();
                return 0;
            }
        }
        catch (Exception ex)
        {
            Log($"window procedure: {ex.Message}");
        }
        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    /// <summary>Re-reads the registry, updates the icon and decides whether to exit.</summary>
    private static void Refresh()
    {
        s_runs = TrayRuns();
        if (s_runs.Count != s_loggedCount)
        {
            s_loggedCount = s_runs.Count;
            Log($"{s_runs.Count} active run(s)" + (s_runs.Count > 0 ? $": {string.Join(", ", s_runs.Select(r => $"{r.Command} (pid {r.OwnerPid})"))}" : ""));
        }
        long now = Stopwatch.GetTimestamp();
        CheckUnresponsive(now);
        if (s_runs.Count > 0)
        {
            s_sawRun = true;
            s_lastActive = now;
            UpdateIcon();
            return;
        }
        // Nothing runs. At startup, wait a little for the run that started us (it publishes itself first, but be lenient).
        TimeSpan idle = Stopwatch.GetElapsedTime(s_lastActive);
        if (!s_sawRun && Stopwatch.GetElapsedTime(s_startedAt) < StartupWait) return;
        if (s_sawRun && idle < Grace) { UpdateIcon(); return; }
        if (TrayFlyout.IsOpen) return; // never tear the window down under an open flyout: exit once it has closed

        RemoveIcon();
        ReleaseMutex();
        // A run that published itself after our last look, and saw our mutex, started no helper: serve it.
        if (TrayRuns().Count > 0 && (s_mutex = TryTakeMutex()) is not null)
        {
            Log("a run started while exiting: staying");
            s_lastActive = Stopwatch.GetTimestamp();
            return;
        }
        Log("no active run: icon removed");
        DestroyWindow(s_hwnd);
    }

    /// <summary>The runs the icon lists, as of the last poll (every 250 ms).</summary>
    internal static IReadOnlyList<ParallelRuns.RunInfo> Runs => s_runs;

    /// <summary>Active runs that did not opt out of the tray (--no-tray, GHOSTSPAWN_NO_TRAY=1).</summary>
    private static List<ParallelRuns.RunInfo> TrayRuns() => ParallelRuns.Active().Where(r => !r.NoTray).ToList();

    private static void UpdateIcon()
    {
        string tip = s_runs.Count switch
        {
            0 => "GhostSpawn \u2014 finishing",
            1 => "GhostSpawn — 1 running",
            var n => $"GhostSpawn — {n} running",
        };
        if (s_iconAdded && tip == s_tip) return;
        var data = NewData();
        data.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP | NIF_SHOWTIP;
        data.uCallbackMessage = CallbackMessage;
        data.hIcon = s_icon;
        CopyTo(tip, data.szTip, 128);
        if (!s_iconAdded)
        {
            if (!Shell_NotifyIcon(NIM_ADD, &data))
            {
                // No taskbar on this desktop, or Explorer not up yet: retry on the next poll / TaskbarCreated.
                if (s_tip != "!add") Log("NIM_ADD failed (no notification area on this desktop yet); will retry");
                s_tip = "!add";
                return;
            }
            data.uVersion = NOTIFYICON_VERSION_4;
            Shell_NotifyIcon(NIM_SETVERSION, &data);
            s_iconAdded = true;
            Log($"icon added: {tip}");
        }
        else
        {
            Shell_NotifyIcon(NIM_MODIFY, &data);
            Log($"tooltip: {tip}");
        }
        s_tip = tip;
    }

    private static void RemoveIcon()
    {
        if (!s_iconAdded) return;
        var data = NewData();
        Shell_NotifyIcon(NIM_DELETE, &data);
        s_iconAdded = false;
        s_tip = "";
        Log("icon deleted");
    }

    private static NOTIFYICONDATAW NewData() => new() { cbSize = (uint)sizeof(NOTIFYICONDATAW), hWnd = s_hwnd, uID = 1 };

    /// <summary>How long after the flyout closed a click on the icon still counts as the click (or the second click of a
    /// double-click) that closed it, and is ignored: clicking the icon deactivates the flyout before Explorer reports it.</summary>
    private static TimeSpan ReopenGuard => TimeSpan.FromMilliseconds(Math.Clamp(GetDoubleClickTime(), 250u, 900u));

    private static void OnIconActivated(uint ev, int x, int y)
    {
        if (TrayFlyout.IsOpen)
        {
            TrayFlyout.Close("tray icon clicked"); // a click on the icon while the flyout is open only closes it
            return;
        }
        if (s_menuClosedAt != 0 && Stopwatch.GetElapsedTime(s_menuClosedAt) < ReopenGuard)
        {
            Log($"icon event 0x{ev:X} right after the flyout closed: ignored");
            return;
        }
        TrayFlyout.Show(s_hwnd, x, y);
    }

    internal static bool IsStopping(ParallelRuns.RunInfo run) => s_stopRequested.ContainsKey((run.OwnerPid, run.StartTicks));

    /// <summary>Sets the run's stop event; the run then cleans up and exits by itself.</summary>
    internal static void RequestStop(ParallelRuns.RunInfo run)
    {
        var key = (run.OwnerPid, run.StartTicks);
        if (s_stopRequested.ContainsKey(key)) return;
        if (EventWaitHandle.TryOpenExisting(run.StopEvent, out EventWaitHandle? ev))
        {
            using (ev) ev.Set();
            s_stopRequested[key] = Stopwatch.GetTimestamp();
            Log($"stop requested for pid {run.OwnerPid} ({run.Command})");
        }
        else
        {
            Log($"pid {run.OwnerPid} has no stop event (older ghostspawn?): left running");
        }
    }

    /// <summary>Sets the run's mute or unmute event; the run changes its own audio and publishes the new state.</summary>
    internal static bool RequestAudio(ParallelRuns.RunInfo run, bool mute)
    {
        if (!EventWaitHandle.TryOpenExisting(mute ? run.MuteEvent : run.UnmuteEvent, out EventWaitHandle? ev))
        {
            Log($"pid {run.OwnerPid} has no {(mute ? "mute" : "unmute")} event (older ghostspawn?)");
            return false;
        }
        using (ev) ev.Set();
        Log($"{(mute ? "mute" : "unmute")} requested for pid {run.OwnerPid} ({run.Command})");
        return true;
    }

    /// <summary>A run asked to stop that is still there long after any cleanup would have finished is hung: end it.</summary>
    private static void CheckUnresponsive(long now)
    {
        foreach (var ((pid, start), asked) in s_stopRequested.ToArray())
        {
            if (ParallelRuns.StartTicks(pid) != start) { s_stopRequested.Remove((pid, start)); continue; } // exited
            if (Stopwatch.GetElapsedTime(asked, now) < UnresponsiveAfter) continue;
            s_stopRequested.Remove((pid, start));
            nint h = Win32Process.OpenProcess(PROCESS_TERMINATE, false, (uint)pid);
            if (h == 0) continue;
            bool ok = TerminateProcess(h, 1);
            Win32Process.CloseHandle(h);
            Log($"pid {pid} did not stop within {UnresponsiveAfter.TotalSeconds:0} s: terminated ({(ok ? "ok" : "failed")}); its watchdog or the next run repairs the audio/WPF state");
        }
    }

    internal static string Elapsed(TimeSpan t) =>
        t.TotalHours >= 1 ? $"{(int)t.TotalHours}h {t.Minutes:00}m"
        : t.TotalMinutes >= 1 ? $"{(int)t.TotalMinutes}m {t.Seconds:00}s"
        : $"{Math.Max(0, (int)t.TotalSeconds)}s";

    /// <summary>
    /// (Re)creates the glyph when the small-icon size at the taskbar's DPI or the taskbar's light/dark mode changed, and
    /// hands it to the notification area. Called at start-up, on WM_SETTINGCHANGE / WM_DISPLAYCHANGE / WM_DPICHANGED,
    /// and when Explorer restarts (TaskbarCreated).
    /// </summary>
    private static void EnsureGlyph()
    {
        uint dpi = s_hwnd != 0 && GetDpiForWindow(s_hwnd) is > 0 and var d ? d : 96;
        int w = GetSystemMetricsForDpi(SM_CXSMICON, dpi) is > 0 and var cx ? cx : 16;
        int h = GetSystemMetricsForDpi(SM_CYSMICON, dpi) is > 0 and var cy ? cy : w;
        var key = (W: w, H: h, Light: TaskbarIsLight());
        if (s_icon != 0 && key == s_iconKey) return;
        nint icon = CreateGlyph(w, h, key.Light);
        nint old = s_icon;
        s_icon = icon;
        s_iconKey = key;
        if (s_iconAdded)
        {
            var data = NewData();
            data.uFlags = NIF_ICON;
            data.hIcon = s_icon;
            Shell_NotifyIcon(NIM_MODIFY, &data);
        }
        if (old != 0) DestroyIcon(old);
        Log($"glyph {w}x{h} at {dpi} dpi for a {(key.Light ? "light" : "dark")} taskbar");
    }

    /// <summary>
    /// True when the taskbar is light (Settings &gt; Personalization &gt; Colors &gt; "Choose your default Windows mode").
    /// No value: dark, Windows' default. GHOSTSPAWN_TRAY_THEME=light|dark overrides it (tests).
    /// </summary>
    internal static bool SystemIsLight() => TaskbarIsLight();

    private static bool TaskbarIsLight()
    {
        switch (Environment.GetEnvironmentVariable("GHOSTSPAWN_TRAY_THEME"))
        {
            case "light": return true;
            case "dark": return false;
        }
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("SystemUsesLightTheme") is int v && v != 0;
        }
        catch (Exception) { return false; }
    }

    private static nint CreateGlyph(int width, int height, bool lightTaskbar)
    {
        byte[] pixels = TrayIconArt.Render(width, height, lightTaskbar);
        var bmi = new BITMAPINFOHEADER
        {
            biSize = (uint)sizeof(BITMAPINFOHEADER), biWidth = width, biHeight = -height, // top-down 32-bit ARGB
            biPlanes = 1, biBitCount = 32,
        };
        nint color = CreateDIBSection(0, &bmi, 0, out void* bits, 0, 0);
        if (color == 0) throw Win32Error.Last("CreateDIBSection");
        Marshal.Copy(pixels, 0, (nint)bits, pixels.Length);
        var mask = new byte[((width + 15) / 16) * 2 * height]; // 1 bpp, WORD-aligned rows, all 0: the alpha channel decides
        nint hMask;
        fixed (byte* m = mask) hMask = CreateBitmap(width, height, 1, 1, m);
        try
        {
            var info = new ICONINFO { fIcon = 1, hbmMask = hMask, hbmColor = color };
            nint icon = CreateIconIndirect(&info);
            if (icon == 0) throw Win32Error.Last("CreateIconIndirect");
            return icon;
        }
        finally
        {
            DeleteObject(color);
            DeleteObject(hMask);
        }
    }

    internal static void Log(string message)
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

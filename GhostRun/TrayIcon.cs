using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using GhostRun.Native;
using static GhostRun.Native.Win32Tray;

namespace GhostRun;

/// <summary>
/// <c>ghostrun --tray</c>: an on-demand notification-area icon that lists the active ghostrun runs and can stop them.
///
/// Lifecycle (no process while nothing runs):
///  * every run publishes itself in <see cref="ParallelRuns"/> and then calls <see cref="EnsureRunning"/>: if no tray
///    helper holds the session's tray mutex, it starts one, detached and on the visible desktop (WinSta0\Default);
///  * the helper polls the registry every 250 ms, keeps the tooltip at "GhostRun - N running", and once no run has
///    been active for <see cref="Grace"/> it removes the icon (NIM_DELETE) and exits. Before it exits it releases the
///    mutex and looks once more: a run that published itself meanwhile, and saw the mutex still held, is then picked
///    up (the helper takes the mutex back) or has started a new helper (the helper exits);
///  * the menu has no destructive item at its top level: each run is a submenu whose last item is "Stop &lt;exe&gt;", and
///    "Stop all" (only with 2+ runs) is a submenu too, so a stray click near the icon can at most open a submenu. A
///    click on the icon while the menu is open only closes it, and the click (or double-click) that closed it never
///    reopens it (<see cref="ReopenGuard"/>);
///  * Stop / Stop all set the run's named stop event (<see cref="ParallelRuns.StopEventName"/>). The run then ends its
///    job and cleans up exactly as on a timeout (exit code 130). Only a run whose ghostrun has not exited
///    <see cref="UnresponsiveAfter"/> after that is terminated, and its watchdog or the next run repairs the leftovers.
///
/// The helper is pure Win32 (Shell_NotifyIconW, a hidden window, a popup menu), never part of a run, and a failure
/// here never affects a run: <see cref="EnsureRunning"/> swallows every error. Diagnostics: %USERPROFILE%\.ghostrun\tray.log.
/// The mutex name is derived from the registry folder, so a GHOSTRUN_HOME of its own (tests) gets a helper of its own.
/// </summary>
internal static unsafe class TrayIcon
{
    /// <summary>How long the icon outlives the last run. A ghostrun takes ~0.5-1.5 s from its start to publishing
    /// itself (single-file start-up, desktop and job setup), so a shorter grace would make back-to-back runs flicker.</summary>
    public static readonly TimeSpan Grace = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan UnresponsiveAfter = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan StartupWait = TimeSpan.FromSeconds(5);
    private const uint CallbackMessage = WM_APP + 1;
    private const uint TimerId = 1, PollMs = 250;
    private const nuint CmdStopAll = 1, CmdFirstRun = 100;

    public static string MutexName { get; } = $@"Local\GhostRunTray.{FolderHash()}";
    private static readonly string LogPath = Path.Combine(JournalStore.Folder, "tray.log");

    /// <summary>GHOSTRUN_NO_TRAY=1 (or true) never shows the icon.</summary>
    public static bool DisabledByEnvironment => Environment.GetEnvironmentVariable("GHOSTRUN_NO_TRAY") is "1" or "true";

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
            string desktop = Environment.GetEnvironmentVariable("GHOSTRUN_TRAY_DESKTOP") is { Length: > 0 } d ? d : @"WinSta0\Default";
            uint pid = DetachedProcess.Start(exe, $"{CommandLineBuilder.Quote(exe)} --tray", out bool brokeAway, desktop);
            log?.Invoke($"tray: helper pid {pid} started on {desktop}" + (brokeAway ? "" : " (inside the caller's job)"));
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
    private static bool s_menuOpen;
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
        Environment.GetEnvironmentVariable("GHOSTRUN_TRAY_DESKTOP") is { Length: > 0 } d ? d : @"WinSta0\Default";

    private static nint CreateHiddenWindow()
    {
        nint instance = GetModuleHandle(0);
        fixed (char* cls = "GhostRunTrayWindow")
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
        if (s_menuOpen) return; // never tear the window down under an open menu: exit once it has closed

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

    /// <summary>Active runs that did not opt out of the tray (--no-tray, GHOSTRUN_NO_TRAY=1).</summary>
    private static List<ParallelRuns.RunInfo> TrayRuns() => ParallelRuns.Active().Where(r => !r.NoTray).ToList();

    private static void UpdateIcon()
    {
        string tip = s_runs.Count switch
        {
            0 => "GhostRun \u2014 finishing",
            1 => "GhostRun — 1 running",
            var n => $"GhostRun — {n} running",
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

    /// <summary>How long after the menu closed a click on the icon still counts as the click (or the second click of a
    /// double-click) that closed it, and is ignored: Explorer reports the button-up of a click that dismissed the menu.</summary>
    private static TimeSpan ReopenGuard => TimeSpan.FromMilliseconds(Math.Clamp(GetDoubleClickTime(), 250u, 900u));

    private static void OnIconActivated(uint ev, int x, int y)
    {
        if (s_menuOpen)
        {
            // Re-entered from the menu's own modal loop: a click on the icon while the menu is open only closes it.
            EndMenu();
            return;
        }
        if (s_menuClosedAt != 0 && Stopwatch.GetElapsedTime(s_menuClosedAt) < ReopenGuard)
        {
            Log($"icon event 0x{ev:X} right after the menu closed: ignored");
            return;
        }
        ShowMenu(x, y);
    }

    private const uint MenuFlags = TPM_RETURNCMD | TPM_NONOTIFY | TPM_RIGHTBUTTON | TPM_LEFTALIGN | TPM_BOTTOMALIGN | TPM_VERTICAL;

    /// <summary>
    /// The menu. Its top level only informs and opens submenus: a header, one submenu per run, and "Stop all" as a
    /// submenu when 2+ runs are active. The commands that stop something are one level down.
    /// </summary>
    private static void ShowMenu(int x, int y)
    {
        var runs = TrayRuns();
        nint menu = CreatePopupMenu(); // DestroyMenu(menu) also destroys the submenus appended to it
        if (menu == 0) return;
        try
        {
            AppendMenu(menu, MF_STRING | MF_GRAYED, 0, runs.Count == 0 ? "GhostRun — no active runs" : $"GhostRun — {runs.Count} running");
            if (runs.Count > 0) AppendMenu(menu, MF_SEPARATOR, 0, null);
            for (int i = 0; i < runs.Count; i++)
            {
                var r = runs[i];
                string name = MenuText(r.Command.Length > 0 ? r.Command : $"ghostrun pid {r.OwnerPid}");
                string elapsed = Elapsed(DateTime.UtcNow - r.StartedUtc);
                bool stopping = s_stopRequested.ContainsKey((r.OwnerPid, r.StartTicks));
                nint sub = CreatePopupMenu();
                if (sub == 0) continue;
                AppendMenu(sub, MF_STRING | MF_GRAYED, 0, $"ghostrun PID {r.OwnerPid} · Running {elapsed}");
                AppendMenu(sub, MF_SEPARATOR, 0, null);
                AppendMenu(sub, MF_STRING | (stopping ? MF_GRAYED : 0), CmdFirstRun + (nuint)i, stopping ? $"Stopping {name}…" : $"Stop {name}");
                AppendMenu(menu, MF_POPUP, (nuint)sub, stopping ? $"{name} ({elapsed}) — stopping…" : $"{name} ({elapsed})");
            }
            if (runs.Count >= 2)
            {
                nint sub = CreatePopupMenu();
                if (sub != 0)
                {
                    AppendMenu(sub, MF_STRING, CmdStopAll, $"Stop all {runs.Count} runs");
                    AppendMenu(menu, MF_SEPARATOR, 0, null);
                    AppendMenu(menu, MF_POPUP, (nuint)sub, "Stop all");
                }
            }

            // Open the menu beside the icon, never over it: the icon's rectangle (also inside Windows 11's overflow
            // flyout) is excluded, so a second click on the icon hits the icon, not a menu item.
            var id = new NOTIFYICONIDENTIFIER { cbSize = (uint)sizeof(NOTIFYICONIDENTIFIER), hWnd = s_hwnd, uID = 1 };
            bool haveCursor = GetCursorPos(out POINT cursor);
            RECT exclude;
            if (Shell_NotifyIconGetRect(&id, out RECT icon) == 0)
            {
                exclude = icon;
                x = haveCursor && cursor.X >= icon.Left && cursor.X < icon.Right ? cursor.X : icon.Left;
            }
            else
            {
                if (haveCursor) { x = cursor.X; y = cursor.Y; } // else the anchor point Explorer sent
                exclude = new RECT { Left = x - 2, Top = y - 2, Right = x + 2, Bottom = y + 2 };
            }
            var tpm = new TPMPARAMS { cbSize = (uint)sizeof(TPMPARAMS), rcExclude = exclude };

            SetForegroundWindow(s_hwnd); // required, or the menu does not close when the user clicks elsewhere
            int cmd;
            s_menuOpen = true;
            try { cmd = TrackPopupMenuEx(menu, MenuFlags, x, exclude.Top, s_hwnd, &tpm); }
            finally
            {
                s_menuOpen = false;
                s_menuClosedAt = Stopwatch.GetTimestamp();
            }
            PostMessage(s_hwnd, WM_NULL, 0, 0); // lets the next click outside close a menu reliably (KB135788)
            if (cmd == (int)CmdStopAll)
            {
                Log($"menu: Stop all {runs.Count} runs");
                foreach (var r in runs) RequestStop(r);
            }
            else if (cmd >= (int)CmdFirstRun && cmd - (int)CmdFirstRun < runs.Count) RequestStop(runs[cmd - (int)CmdFirstRun]);
        }
        finally
        {
            DestroyMenu(menu);
        }
    }

    /// <summary>A single '&amp;' in menu text underlines the next letter: show it as written.</summary>
    private static string MenuText(string text) => text.Replace("&", "&&");

    /// <summary>Sets the run's stop event; the run then cleans up and exits by itself.</summary>
    private static void RequestStop(ParallelRuns.RunInfo run)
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
            Log($"pid {run.OwnerPid} has no stop event (older ghostrun?): left running");
        }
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
    /// No value: dark, Windows' default. GHOSTRUN_TRAY_THEME=light|dark overrides it (tests).
    /// </summary>
    private static bool TaskbarIsLight()
    {
        switch (Environment.GetEnvironmentVariable("GHOSTRUN_TRAY_THEME"))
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

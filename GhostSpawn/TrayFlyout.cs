using System.Diagnostics;
using GhostSpawn.Native;
using static GhostSpawn.Native.Win32Flyout;
using static GhostSpawn.Native.Win32Tray;

namespace GhostSpawn;

/// <summary>
/// The tray icon's flyout: a borderless popup (WS_POPUP, WS_EX_TOOLWINDOW | WS_EX_TOPMOST), pure Win32 + GDI/GDI+, with
/// Windows 11 rounded corners and a 1 px border in the system's light/dark theme.
///
/// One row per active run: the program's own icon (or a console glyph), its name, a live elapsed time, and two buttons on
/// the right, well apart: a speaker that mutes / unmutes the run's audio, and Stop. With 2+ runs a bottom bar, under a
/// divider, holds "Stop all" on the far left, away from the icon the flyout opened from. The icon and name do nothing
/// when clicked. Buttons act on release over the same button, and not at all within the double-click time after the
/// flyout opened, so the click (or double-click) that opened it can never stop anything.
///
/// The flyout never touches a run or its audio itself: Stop sets the run's stop event and Mute / Unmute its mute or unmute
/// event (see <see cref="ParallelRuns"/>); the run does the work and publishes its new audio state, which the flyout shows.
///
/// It closes when it loses activation (a click elsewhere), on Esc, on a click on the tray icon, and when no run is left.
/// For tests and assistive tools its window text describes what it shows (one line per run), and the private message
/// <see cref="WM_GETHITPOINT"/> returns the centre of a row's part in client coordinates.
/// </summary>
internal static unsafe class TrayFlyout
{
    /// <summary>wParam: row index (-1: the bottom bar), lParam: <see cref="Part"/>. Returns MAKELONG(x, y) or -1.</summary>
    public const uint WM_GETHITPOINT = WM_APP + 2;
    private const uint TimerId = 2, TickMs = 250;
    private static readonly TimeSpan PendingFor = TimeSpan.FromSeconds(4);

    public enum Part { None = 0, Label = 1, Icon = 2, Mute = 3, Stop = 4, StopAll = 5 }

    // Layout, in DIPs.
    private const int Width = 360, Pad = 6, HeaderH = 34, RowH = 54, FooterH = 48, IconSize = 24;
    private const int MuteW = 36, StopW = 76, ButtonH = 32, ButtonGap = 16, StopAllW = 104, Radius = 4;

    private static nint s_hwnd, s_owner;
    private static uint s_dpi = 96;
    private static bool s_light, s_dwmBorder, s_tracking, s_above;
    private static int s_anchorEdge; // the flyout's bottom (opened above the icon) or top (below it), in screen pixels
    private static long s_openedAt;
    private static (int Row, Part Part) s_hover = (-2, Part.None), s_pressed = (-2, Part.None);
    private static List<ParallelRuns.RunInfo> s_rows = [];
    private static string s_text = "";
    private static nint s_font, s_fontBold, s_fontSmall, s_fontGlyph, s_fontGlyphSmall;
    private static nuint s_gdip;
    private static bool s_classRegistered;
    private static readonly Dictionary<string, nint> s_icons = [];
    private static readonly Dictionary<(int Pid, long Start), (bool Muted, long At)> s_pending = [];

    /// <summary>Called after the flyout was destroyed (whatever closed it).</summary>
    public static Action? Closed { get; set; }

    public static bool IsOpen => s_hwnd != 0;

    private static TimeSpan OpenGuard => TimeSpan.FromMilliseconds(Math.Clamp(GetDoubleClickTime(), 250u, 900u));

    // ---- open / close ---------------------------------------------------------------------------------------------

    /// <summary>Opens the flyout beside the tray icon (never under the cursor). <paramref name="x"/>/<paramref name="y"/>: the
    /// anchor point Explorer sent, used only when the icon's rectangle is unknown.</summary>
    public static void Show(nint owner, int x, int y)
    {
        if (s_hwnd != 0) return;
        s_owner = owner;
        s_rows = TrayIcon.Runs.ToList();
        s_light = TrayIcon.SystemIsLight();
        EnsureClass();
        EnsureGdiPlus();

        var id = new NOTIFYICONIDENTIFIER { cbSize = (uint)sizeof(NOTIFYICONIDENTIFIER), hWnd = owner, uID = 1 };
        RECT anchor;
        if (Shell_NotifyIconGetRect(&id, out RECT icon) == 0) anchor = icon;
        else
        {
            if (GetCursorPos(out POINT c)) { x = c.X; y = c.Y; }
            anchor = new RECT { Left = x - 2, Top = y - 2, Right = x + 2, Bottom = y + 2 };
        }
        nint monitor = MonitorFromRect(&anchor, MONITOR_DEFAULTTONEAREST);
        s_dpi = GetDpiForMonitor(monitor, 0, out uint dx, out _) == 0 && dx > 0 ? dx : 96;
        var mi = new MONITORINFO { cbSize = (uint)sizeof(MONITORINFO) };
        RECT work = GetMonitorInfo(monitor, &mi) ? mi.rcWork : new RECT { Left = 0, Top = 0, Right = 1920, Bottom = 1080 };

        int w = S(Width), h = S(HeightDips(s_rows.Count)), gap = S(8);
        // Right-aligned to the icon (the bottom bar's "Stop all" sits at the far left, away from it), above the icon when
        // there is room (bottom taskbar), else below it (top taskbar); always inside the work area.
        int left = Math.Clamp(anchor.Right - w, work.Left + gap, Math.Max(work.Left + gap, work.Right - w - gap));
        s_above = anchor.Top - gap - h >= work.Top;
        int top = s_above ? anchor.Top - gap - h : Math.Min(anchor.Bottom + gap, work.Bottom - h);
        s_anchorEdge = s_above ? top + h : top;

        fixed (char* cls = "GhostSpawnTrayFlyout")
        fixed (char* title = "GhostSpawn")
            s_hwnd = CreateWindowEx(WS_EX_TOOLWINDOW | WS_EX_TOPMOST, cls, title, WS_POPUP, left, top, w, h, owner, 0, GetModuleHandle(0), 0);
        if (s_hwnd == 0) { TrayIcon.Log($"flyout: CreateWindowExW failed ({System.Runtime.InteropServices.Marshal.GetLastPInvokeError()})"); return; }

        uint real = GetDpiForWindow(s_hwnd);
        if (real > 0 && real != s_dpi) { s_dpi = real; Resize(); }
        ApplyFrame();
        CreateFonts();
        s_openedAt = Stopwatch.GetTimestamp();
        s_hover = s_pressed = (-2, Part.None);
        UpdateText();
        ShowWindow(s_hwnd, SW_SHOW);
        SetForegroundWindow(s_hwnd); // the click on the icon lets us take the foreground; losing it closes the flyout
        SetTimer(s_hwnd, TimerId, TickMs, 0);
        TrayIcon.Log($"flyout: opened with {s_rows.Count} run(s) at {left},{top} {w}x{h} ({s_dpi} dpi, {(s_light ? "light" : "dark")}, {(s_above ? "above" : "below")} the icon)");
    }

    public static void Close(string why)
    {
        if (s_hwnd == 0) return;
        TrayIcon.Log($"flyout: closed ({why})");
        DestroyWindow(s_hwnd); // WM_DESTROY clears the state
    }

    private static void EnsureClass()
    {
        if (s_classRegistered) return;
        fixed (char* cls = "GhostSpawnTrayFlyout")
        {
            var wc = new WNDCLASSEXW
            {
                cbSize = (uint)sizeof(WNDCLASSEXW), lpfnWndProc = &WndProc, hInstance = GetModuleHandle(0), lpszClassName = cls,
                hCursor = LoadCursor(0, IDC_ARROW),
            };
            if (RegisterClassEx(&wc) == 0) throw Win32Error.Last("RegisterClassExW(flyout)");
        }
        s_classRegistered = true;
    }

    private static void EnsureGdiPlus()
    {
        if (s_gdip != 0) return;
        var input = new GdiplusStartupInput { GdiplusVersion = 1 };
        try { if (GdiplusStartup(out nuint token, &input, 0) == 0) s_gdip = token; }
        catch (DllNotFoundException) { } // buttons are then drawn square
    }

    /// <summary>Rounded corners (Windows 11) and a theme-coloured 1 px border drawn by DWM; else the border is painted.</summary>
    private static void ApplyFrame()
    {
        int corner = DWMWCP_ROUND;
        DwmSetWindowAttribute(s_hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, &corner, sizeof(int));
        uint border = Palette.Border;
        s_dwmBorder = DwmSetWindowAttribute(s_hwnd, DWMWA_BORDER_COLOR, &border, sizeof(uint)) == 0;
    }

    private static void Resize()
    {
        int h = S(HeightDips(s_rows.Count));
        if (!GetWindowRect(s_hwnd, out RECT r)) return;
        int top = s_above ? s_anchorEdge - h : s_anchorEdge;
        SetWindowPos(s_hwnd, 0, r.Left, top, S(Width), h, SWP_NOZORDER | SWP_NOACTIVATE);
    }

    private static int HeightDips(int rows) => Pad + HeaderH + Math.Max(rows, 1) * RowH + (rows >= 2 ? FooterH : 0) + Pad;

    private static int S(int dips) => (int)Math.Round(dips * s_dpi / 96.0);

    // ---- layout -----------------------------------------------------------------------------------------------------

    private static RECT RowRect(int i)
    {
        int top = S(Pad + HeaderH + i * RowH);
        return new RECT { Left = S(Pad), Top = top, Right = S(Width - Pad), Bottom = top + S(RowH) };
    }

    private static RECT PartRect(int row, Part part)
    {
        if (part == Part.StopAll)
        {
            int y = S(Pad + HeaderH + s_rows.Count * RowH) + S(FooterH - ButtonH) / 2 + S(2);
            return new RECT { Left = S(Pad + 8), Top = y, Right = S(Pad + 8 + StopAllW), Bottom = y + S(ButtonH) };
        }
        RECT r = RowRect(row);
        int by = r.Top + (S(RowH) - S(ButtonH)) / 2;
        var stop = new RECT { Left = r.Right - S(8 + StopW), Top = by, Right = r.Right - S(8), Bottom = by + S(ButtonH) };
        var mute = new RECT { Left = stop.Left - S(ButtonGap + MuteW), Top = by, Right = stop.Left - S(ButtonGap), Bottom = by + S(ButtonH) };
        int iy = r.Top + (S(RowH) - S(IconSize)) / 2;
        var icon = new RECT { Left = r.Left + S(10), Top = iy, Right = r.Left + S(10 + IconSize), Bottom = iy + S(IconSize) };
        return part switch
        {
            Part.Stop => stop,
            Part.Mute => mute,
            Part.Icon => icon,
            Part.Label => new RECT { Left = icon.Right + S(12), Top = r.Top, Right = mute.Left - S(10), Bottom = r.Bottom },
            _ => default,
        };
    }

    private static (int Row, Part Part) HitTest(int x, int y)
    {
        static bool In(RECT r, int x, int y) => x >= r.Left && x < r.Right && y >= r.Top && y < r.Bottom;
        if (s_rows.Count >= 2 && In(PartRect(-1, Part.StopAll), x, y)) return (-1, Part.StopAll);
        for (int i = 0; i < s_rows.Count; i++)
        {
            if (!In(RowRect(i), x, y)) continue;
            foreach (var p in (ReadOnlySpan<Part>)[Part.Stop, Part.Mute, Part.Icon, Part.Label])
                if (In(PartRect(i, p), x, y)) return (i, p);
            return (i, Part.None);
        }
        return (-2, Part.None);
    }

    // ---- state ------------------------------------------------------------------------------------------------------

    /// <summary>Muted, unmuted, or null when the run does not publish its audio state (an older ghostspawn).</summary>
    private static bool? IsMuted(ParallelRuns.RunInfo run)
    {
        bool? published = run.Audio switch { "muted" => true, "unmuted" => false, _ => null };
        var key = (run.OwnerPid, run.StartTicks);
        if (s_pending.TryGetValue(key, out var p))
        {
            if (published == p.Muted || Stopwatch.GetElapsedTime(p.At) > PendingFor) s_pending.Remove(key);
            else return p.Muted; // the request is on its way: show what was asked for
        }
        return published;
    }

    private static bool Enabled(int row, Part part) => part switch
    {
        Part.StopAll => s_rows.Count >= 2 && s_rows.Any(r => !TrayIcon.IsStopping(r)),
        Part.Stop => row >= 0 && row < s_rows.Count && !TrayIcon.IsStopping(s_rows[row]),
        Part.Mute => row >= 0 && row < s_rows.Count && !TrayIcon.IsStopping(s_rows[row]) && IsMuted(s_rows[row]) is not null,
        _ => false,
    };

    private static string Name(ParallelRuns.RunInfo r) => r.Command.Length > 0 ? r.Command : $"ghostspawn pid {r.OwnerPid}";

    private static string Detail(int i)
    {
        var r = s_rows[i];
        if (TrayIcon.IsStopping(r)) return "Stopping…";
        bool? muted = IsMuted(r);
        if (s_hover.Row == i && s_hover.Part == Part.Mute && muted is { } m) return m ? "Unmute this run's audio" : "Mute this run's audio";
        if (s_hover.Row == i && s_hover.Part == Part.Stop) return "Stop this run now";
        string audio = muted switch { true => "Muted", false => "Sound on", null => "Audio state unknown" };
        return $"Running {TrayIcon.Elapsed(DateTime.UtcNow - r.StartedUtc)} · {audio}";
    }

    /// <summary>The window text: what the flyout shows, one line per run (read by tests and assistive tools).</summary>
    private static void UpdateText()
    {
        var lines = new List<string> { $"GhostSpawn — {s_rows.Count} running" };
        for (int i = 0; i < s_rows.Count; i++)
        {
            var r = s_rows[i];
            string audio = IsMuted(r) switch { true => "muted", false => "unmuted", null => "unknown" };
            lines.Add($"{i}: {Name(r)} | {TrayIcon.Elapsed(DateTime.UtcNow - r.StartedUtc)} | audio={audio}{(TrayIcon.IsStopping(r) ? " | stopping" : "")}");
        }
        if (s_rows.Count >= 2) lines.Add("Stop all");
        string text = string.Join('\n', lines);
        if (text == s_text) return;
        s_text = text;
        SetWindowText(s_hwnd, text);
        InvalidateRect(s_hwnd, 0, false); // the elapsed time ticks every second
    }

    private static void OnTick()
    {
        var runs = TrayIcon.Runs.ToList();
        if (runs.Count == 0) { Close("no active run left"); return; }
        bool resize = runs.Count != s_rows.Count;
        s_rows = runs;
        if (resize) { Resize(); s_hover = s_pressed = (-2, Part.None); InvalidateRect(s_hwnd, 0, false); }
        UpdateText();
    }

    private static void Act((int Row, Part Part) target)
    {
        if (!Enabled(target.Row, target.Part)) return;
        switch (target.Part)
        {
            case Part.StopAll:
                TrayIcon.Log($"flyout: Stop all {s_rows.Count} runs");
                foreach (var r in s_rows) TrayIcon.RequestStop(r);
                break;
            case Part.Stop:
                TrayIcon.RequestStop(s_rows[target.Row]);
                break;
            case Part.Mute:
                var run = s_rows[target.Row];
                bool mute = IsMuted(run) == false;
                if (TrayIcon.RequestAudio(run, mute)) s_pending[(run.OwnerPid, run.StartTicks)] = (mute, Stopwatch.GetTimestamp());
                break;
        }
        UpdateText();
        InvalidateRect(s_hwnd, 0, false);
    }

    // ---- window procedure -------------------------------------------------------------------------------------------

    [System.Runtime.InteropServices.UnmanagedCallersOnly]
    private static nint WndProc(nint hwnd, uint msg, nint wParam, nint lParam)
    {
        try
        {
            int x = (short)(lParam & 0xFFFF), y = (short)((lParam >> 16) & 0xFFFF);
            switch (msg)
            {
                case WM_ACTIVATE:
                    if ((wParam & 0xFFFF) == WA_INACTIVE && hwnd == s_hwnd) Close("clicked outside");
                    return 0;
                case WM_KEYDOWN:
                    if (wParam == VK_ESCAPE) Close("Esc");
                    return 0;
                case WM_TIMER:
                    OnTick();
                    return 0;
                case WM_MOUSEMOVE:
                {
                    if (!s_tracking && s_pressed.Part == Part.None) // while a button is held the capture delivers every move
                    {
                        var tme = new TRACKMOUSEEVENT { cbSize = (uint)sizeof(TRACKMOUSEEVENT), dwFlags = TME_LEAVE, hwndTrack = hwnd };
                        s_tracking = TrackMouseEvent(&tme);
                    }
                    var hit = HitTest(x, y);
                    if (hit != s_hover) { s_hover = hit; InvalidateRect(hwnd, 0, false); }
                    return 0;
                }
                case WM_MOUSELEAVE:
                    s_tracking = false;
                    if (s_hover.Part != Part.None) { s_hover = (-2, Part.None); InvalidateRect(hwnd, 0, false); }
                    return 0;
                case WM_SETCURSOR:
                    if (s_hover.Part is Part.Mute or Part.Stop or Part.StopAll && Enabled(s_hover.Row, s_hover.Part))
                    {
                        SetCursor(LoadCursor(0, IDC_HAND));
                        return 1;
                    }
                    break;
                case WM_LBUTTONDOWN:
                {
                    var hit = HitTest(x, y);
                    s_hover = hit;
                    if (hit.Part is Part.Mute or Part.Stop or Part.StopAll && Enabled(hit.Row, hit.Part))
                    {
                        s_pressed = hit;
                        SetCapture(hwnd);
                    }
                    InvalidateRect(hwnd, 0, false);
                    return 0;
                }
                case WM_LBUTTONUP:
                {
                    var hit = HitTest(x, y);
                    var pressed = s_pressed;
                    s_pressed = (-2, Part.None);
                    if (GetCapture() == hwnd) ReleaseCapture();
                    InvalidateRect(hwnd, 0, false);
                    if (hit.Part is Part.Label or Part.Icon or Part.None)
                    {
                        if (hit.Row >= 0 && hit.Row < s_rows.Count) TrayIcon.Log($"flyout: click on {Name(s_rows[hit.Row])}'s {(hit.Part == Part.Icon ? "icon" : hit.Part == Part.Label ? "name" : "row")}: nothing to do");
                        return 0;
                    }
                    if (pressed != hit) return 0; // released elsewhere: no action
                    if (Stopwatch.GetElapsedTime(s_openedAt) < OpenGuard)
                    {
                        TrayIcon.Log($"flyout: {hit.Part} clicked right after opening: ignored");
                        return 0;
                    }
                    Act(hit);
                    return 0;
                }
                case WM_CAPTURECHANGED:
                    if (s_pressed.Part != Part.None) { s_pressed = (-2, Part.None); InvalidateRect(hwnd, 0, false); }
                    return 0;
                case WM_GETHITPOINT:
                {
                    int row = (int)wParam;
                    var part = (Part)(int)lParam;
                    if (part == Part.StopAll ? s_rows.Count < 2 : row < 0 || row >= s_rows.Count || part == Part.None) return -1;
                    RECT r = PartRect(row, part);
                    return ((r.Top + r.Bottom) / 2 << 16) | ((r.Left + r.Right) / 2 & 0xFFFF);
                }
                case WM_DPICHANGED:
                    s_dpi = (uint)(wParam & 0xFFFF);
                    CreateFonts();
                    ClearIcons();
                    Resize();
                    InvalidateRect(hwnd, 0, false);
                    return 0;
                case WM_ERASEBKGND:
                    return 1; // everything is painted in WM_PAINT, double-buffered
                case WM_PAINT:
                    Paint(hwnd);
                    return 0;
                case WM_DESTROY:
                    KillTimer(hwnd, TimerId);
                    if (hwnd == s_hwnd)
                    {
                        s_hwnd = 0;
                        s_text = "";
                        s_tracking = false;
                        DeleteFonts();
                        ClearIcons();
                        Closed?.Invoke();
                    }
                    return 0;
            }
        }
        catch (Exception ex)
        {
            TrayIcon.Log($"flyout: {ex.Message}");
        }
        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    // ---- painting ---------------------------------------------------------------------------------------------------

    /// <summary>Win11 flyout colours, chosen for WCAG AA contrast of every text against its background.</summary>
    private static class Palette
    {
        public static uint Background => s_light ? Rgb(249, 249, 249) : Rgb(43, 43, 43);
        public static uint Border => s_light ? Rgb(196, 196, 196) : Rgb(80, 80, 80);
        public static uint Divider => s_light ? Rgb(222, 222, 222) : Rgb(64, 64, 64);
        public static uint Text => s_light ? Rgb(26, 26, 26) : Rgb(255, 255, 255);
        public static uint Secondary => s_light ? Rgb(92, 92, 92) : Rgb(204, 204, 204);
        public static uint Disabled => s_light ? Rgb(140, 140, 140) : Rgb(140, 140, 140);
        public static uint Button => s_light ? Rgb(255, 255, 255) : Rgb(55, 55, 55);
        public static uint ButtonHover => s_light ? Rgb(240, 240, 240) : Rgb(68, 68, 68);
        public static uint ButtonPressed => s_light ? Rgb(229, 229, 229) : Rgb(48, 48, 48);
        public static uint ButtonBorder => s_light ? Rgb(208, 208, 208) : Rgb(78, 78, 78);
        public static uint StopHover => s_light ? Rgb(253, 231, 233) : Rgb(92, 36, 40);
        public static uint StopPressed => s_light ? Rgb(249, 210, 214) : Rgb(76, 30, 33);
        public static uint StopBorder => s_light ? Rgb(232, 165, 172) : Rgb(150, 64, 70);
        public static uint StopText => s_light ? Rgb(176, 32, 24) : Rgb(255, 170, 178);
    }

    private static uint Rgb(int r, int g, int b) => (uint)(r | (g << 8) | (b << 16));
    private static uint Argb(uint colorref) => 0xFF000000 | ((colorref & 0xFF) << 16) | (colorref & 0xFF00) | ((colorref >> 16) & 0xFF);

    private static void Paint(nint hwnd)
    {
        PAINTSTRUCT ps;
        nint hdc = BeginPaint(hwnd, &ps);
        try
        {
            GetClientRect(hwnd, out RECT client);
            int w = client.Right, h = client.Bottom;
            nint mem = CreateCompatibleDC(hdc);
            nint bmp = CreateCompatibleBitmap(hdc, w, h);
            nint oldBmp = SelectObject(mem, bmp);
            try
            {
                Fill(mem, client, Palette.Background);
                if (!s_dwmBorder) Frame(mem, client, Palette.Border);
                DrawShapes(mem);
                DrawContent(mem);
                BitBlt(hdc, 0, 0, w, h, mem, 0, 0, SRCCOPY);
            }
            finally
            {
                SelectObject(mem, oldBmp);
                DeleteObject(bmp);
                DeleteDC(mem);
            }
        }
        finally
        {
            EndPaint(hwnd, &ps);
        }
    }

    private static (uint Fill, uint Border) ButtonColors(int row, Part part)
    {
        bool enabled = Enabled(row, part);
        bool danger = part is Part.Stop or Part.StopAll;
        bool pressed = enabled && s_pressed == (row, part) && s_hover == (row, part);
        bool hover = enabled && s_hover == (row, part);
        if (!enabled) return (Palette.Background, Palette.Divider);
        if (danger) return pressed ? (Palette.StopPressed, Palette.StopBorder) : hover ? (Palette.StopHover, Palette.StopBorder) : (Palette.Button, Palette.ButtonBorder);
        return pressed ? (Palette.ButtonPressed, Palette.ButtonBorder) : hover ? (Palette.ButtonHover, Palette.ButtonBorder) : (Palette.Button, Palette.ButtonBorder);
    }

    /// <summary>Button backgrounds (anti-aliased rounded rectangles, GDI+) and the divider.</summary>
    private static void DrawShapes(nint hdc)
    {
        var buttons = new List<(int Row, Part Part)>();
        for (int i = 0; i < s_rows.Count; i++) { buttons.Add((i, Part.Mute)); buttons.Add((i, Part.Stop)); }
        if (s_rows.Count >= 2)
        {
            buttons.Add((-1, Part.StopAll));
            int y = S(Pad + HeaderH + s_rows.Count * RowH) + S(2);
            Fill(hdc, new RECT { Left = S(Pad + 8), Top = y, Right = S(Width - Pad - 8), Bottom = y + Math.Max(1, S(1)) }, Palette.Divider);
        }
        nint g = 0;
        if (s_gdip != 0 && GdipCreateFromHDC(hdc, out g) == 0)
        {
            GdipSetSmoothingMode(g, 4);   // anti-alias
            GdipSetPixelOffsetMode(g, 4); // half: pixel-exact edges
        }
        try
        {
            foreach (var (row, part) in buttons)
            {
                RECT r = PartRect(row, part);
                var (fill, border) = ButtonColors(row, part);
                if (g == 0) { Fill(hdc, r, fill); Frame(hdc, r, border); continue; }
                RoundRect(g, r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top, S(Radius), fill, 0);
                RoundRect(g, r.Left + 0.5f, r.Top + 0.5f, r.Right - r.Left - 1, r.Bottom - r.Top - 1, S(Radius) - 0.5f, 0, border);
            }
        }
        finally
        {
            if (g != 0) GdipDeleteGraphics(g);
        }
    }

    private static void RoundRect(nint g, float x, float y, float w, float h, float radius, uint fill, uint stroke)
    {
        float d = Math.Max(1, radius * 2);
        if (GdipCreatePath(0, out nint path) != 0) return;
        try
        {
            GdipAddPathArc(path, x, y, d, d, 180, 90);
            GdipAddPathArc(path, x + w - d, y, d, d, 270, 90);
            GdipAddPathArc(path, x + w - d, y + h - d, d, d, 0, 90);
            GdipAddPathArc(path, x, y + h - d, d, d, 90, 90);
            GdipClosePathFigure(path);
            if (fill != 0 && GdipCreateSolidFill(Argb(fill), out nint brush) == 0) { GdipFillPath(g, brush, path); GdipDeleteBrush(brush); }
            if (stroke != 0 && GdipCreatePen1(Argb(stroke), 1f, 2, out nint pen) == 0) { GdipDrawPath(g, pen, path); GdipDeletePen(pen); }
        }
        finally
        {
            GdipDeletePath(path);
        }
    }

    private static void DrawContent(nint hdc)
    {
        SetBkMode(hdc, TRANSPARENT);
        var header = new RECT { Left = S(Pad + 12), Top = S(Pad), Right = S(Width - Pad - 12), Bottom = S(Pad + HeaderH) };
        Text(hdc, s_fontBold, $"GhostSpawn — {s_rows.Count} running", header, Palette.Secondary, DT_LEFT);

        for (int i = 0; i < s_rows.Count; i++)
        {
            var run = s_rows[i];
            bool stopping = TrayIcon.IsStopping(run);
            RECT icon = PartRect(i, Part.Icon);
            nint hIcon = AppIcon(run.ExePath, icon.Right - icon.Left);
            if (hIcon != 0) DrawIconEx(hdc, icon.Left, icon.Top, hIcon, icon.Right - icon.Left, icon.Bottom - icon.Top, 0, 0, DI_NORMAL);
            else Text(hdc, s_fontGlyph, "", icon, Palette.Secondary, DT_CENTER); // console: CommandPrompt glyph

            RECT label = PartRect(i, Part.Label);
            int mid = (label.Top + label.Bottom) / 2;
            Text(hdc, s_fontBold, Name(run), label with { Bottom = mid + S(1) }, stopping ? Palette.Disabled : Palette.Text, DT_LEFT);
            Text(hdc, s_fontSmall, Detail(i), label with { Top = mid + S(1), Bottom = mid + S(20) }, Palette.Secondary, DT_LEFT, top: true);

            RECT mute = PartRect(i, Part.Mute);
            bool? muted = IsMuted(run);
            // The speaker shows the current state, as in Windows' volume mixer: crossed out while muted.
            Text(hdc, s_fontGlyph, muted == false ? "" : "", mute, Enabled(i, Part.Mute) ? Palette.Text : Palette.Disabled, DT_CENTER);

            RECT stop = PartRect(i, Part.Stop);
            bool stopHot = Enabled(i, Part.Stop) && s_hover == (i, Part.Stop);
            uint stopColor = !Enabled(i, Part.Stop) ? Palette.Disabled : stopHot ? Palette.StopText : Palette.Text;
            DrawGlyphLabel(hdc, stop, "", stopping ? "…" : "Stop", stopColor);
        }
        if (s_rows.Count >= 2)
        {
            RECT all = PartRect(-1, Part.StopAll);
            bool hot = Enabled(-1, Part.StopAll) && s_hover == (-1, Part.StopAll);
            DrawGlyphLabel(hdc, all, "", "Stop all", !Enabled(-1, Part.StopAll) ? Palette.Disabled : hot ? Palette.StopText : Palette.Text);
        }
    }

    /// <summary>A small glyph followed by a label, centred together in <paramref name="r"/>.</summary>
    private static void DrawGlyphLabel(nint hdc, RECT r, string glyph, string label, uint color)
    {
        int glyphW = S(12), space = S(7);
        int textW = MeasureWidth(hdc, s_font, label);
        int left = r.Left + (r.Right - r.Left - glyphW - space - textW) / 2;
        Text(hdc, s_fontGlyphSmall, glyph, r with { Left = left, Right = left + glyphW }, color, DT_CENTER);
        Text(hdc, s_font, label, r with { Left = left + glyphW + space, Right = r.Right }, color, DT_LEFT);
    }

    private static int MeasureWidth(nint hdc, nint font, string text)
    {
        nint old = SelectObject(hdc, font);
        var r = new RECT();
        fixed (char* t = text) DrawText(hdc, t, text.Length, &r, DT_SINGLELINE | DT_NOPREFIX | 0x400 /*DT_CALCRECT*/);
        SelectObject(hdc, old);
        return r.Right - r.Left;
    }

    private static void Text(nint hdc, nint font, string text, RECT r, uint color, uint align, bool top = false)
    {
        nint old = SelectObject(hdc, font);
        SetTextColor(hdc, color);
        uint flags = align | DT_SINGLELINE | DT_NOPREFIX | DT_END_ELLIPSIS | (top ? 0 : DT_VCENTER);
        fixed (char* t = text) DrawText(hdc, t, text.Length, &r, flags);
        SelectObject(hdc, old);
    }

    private static void Fill(nint hdc, RECT r, uint color)
    {
        nint brush = CreateSolidBrush(color);
        FillRect(hdc, &r, brush);
        DeleteObject(brush);
    }

    private static void Frame(nint hdc, RECT r, uint color)
    {
        int t = Math.Max(1, S(1));
        Fill(hdc, r with { Bottom = r.Top + t }, color);
        Fill(hdc, r with { Top = r.Bottom - t }, color);
        Fill(hdc, r with { Right = r.Left + t }, color);
        Fill(hdc, r with { Left = r.Right - t }, color);
    }

    // ---- fonts and icons ------------------------------------------------------------------------------------------------

    private static void CreateFonts()
    {
        DeleteFonts();
        nint Font(int px, int weight, string face) => CreateFont(-S(px), 0, 0, 0, weight, 0, 0, 0, 1 /*DEFAULT_CHARSET*/, 0, 0, CLEARTYPE_QUALITY, 0, face);
        s_font = Font(14, FW_NORMAL, "Segoe UI");
        s_fontBold = Font(14, FW_SEMIBOLD, "Segoe UI");
        s_fontSmall = Font(12, FW_NORMAL, "Segoe UI");
        string glyphFace = HasFace("Segoe Fluent Icons") ? "Segoe Fluent Icons" : "Segoe MDL2 Assets"; // Windows 11 / 10
        s_fontGlyph = Font(16, FW_NORMAL, glyphFace);
        s_fontGlyphSmall = Font(11, FW_NORMAL, glyphFace);
    }

    private static bool HasFace(string face)
    {
        nint font = CreateFont(-12, 0, 0, 0, FW_NORMAL, 0, 0, 0, 1, 0, 0, 0, 0, face);
        nint dc = CreateCompatibleDC(0);
        nint old = SelectObject(dc, font);
        char* buf = stackalloc char[64];
        int n = GetTextFace(dc, 64, buf);
        string got = n > 0 ? new string(buf, 0, Math.Max(0, n - 1)) : "";
        SelectObject(dc, old);
        DeleteDC(dc);
        DeleteObject(font);
        return string.Equals(got, face, StringComparison.OrdinalIgnoreCase);
    }

    private static void DeleteFonts()
    {
        foreach (nint f in (ReadOnlySpan<nint>)[s_font, s_fontBold, s_fontSmall, s_fontGlyph, s_fontGlyphSmall]) if (f != 0) DeleteObject(f);
        s_font = s_fontBold = s_fontSmall = s_fontGlyph = s_fontGlyphSmall = 0;
    }

    /// <summary>The program's own icon at exactly <paramref name="size"/> pixels, or 0 (no path, or no icon in the file).</summary>
    private static nint AppIcon(string path, int size)
    {
        if (string.IsNullOrEmpty(path)) return 0;
        string key = $"{path}|{size}";
        if (s_icons.TryGetValue(key, out nint cached)) return cached;
        nint icon = 0;
        try
        {
            if (File.Exists(path) && SHDefExtractIcon(path, 0, 0, out nint large, out nint small, (uint)(size | (size << 16))) == 0)
            {
                icon = large;
                if (small != 0) DestroyIcon(small);
            }
        }
        catch (Exception ex) { TrayIcon.Log($"flyout: icon of {path}: {ex.Message}"); }
        s_icons[key] = icon;
        return icon;
    }

    private static void ClearIcons()
    {
        foreach (nint i in s_icons.Values) if (i != 0) DestroyIcon(i);
        s_icons.Clear();
    }
}

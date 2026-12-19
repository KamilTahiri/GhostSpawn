// Drives the tray helper's real flyout, for tray-test.ps1. Runs on the same (hidden) desktop as the helper, so it finds
// the helper's windows and posts them what Explorer and the mouse would send: the notification-area icon events, and
// mouse moves / button presses at the points the flyout reports for each row's parts (TrayFlyout.WM_GETHITPOINT). It
// reads what the flyout shows from its window text (one line per run). C# 5 (Add-Type).
// Prints "FLYOUT ..." lines (the flyout as shown) and "CHECK <1|0> <text>" lines that the test turns into PASS/FAIL.
//   TrayMenuProbe two <exeA> <exeB> - 2 runs: layout, open guard, live timer, inert name/icon, Esc, icon toggle,
//                                     double-click, deactivation, then Stop <exeB> (the flyout stays open and shrinks)
//   TrayMenuProbe one <exe>         - 1 run: layout without "Stop all", Esc
//   TrayMenuProbe mute <exe>        - clicks <exe>'s Mute / Unmute toggle once, prints "AUDIO <before> -> <after>"
//   TrayMenuProbe stopall           - 2+ runs: "Stop all" asks every run to stop
//   TrayMenuProbe show [row part]   - opens it and leaves it open (a part held down): for screenshots
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

public static class TrayMenuProbe
{
    const uint CallbackMessage = 0x8001;   // WM_APP + 1 in TrayIcon.cs
    const uint WM_GETHITPOINT = 0x8002;    // WM_APP + 2 in TrayFlyout.cs
    const uint NIN_SELECT = 0x400, NIN_KEYSELECT = 0x401, WM_CONTEXTMENU = 0x7B, WM_LBUTTONDBLCLK = 0x203;
    const uint WM_ACTIVATE = 0x6, WM_KEYDOWN = 0x100, WM_MOUSEMOVE = 0x200, WM_LBUTTONDOWN = 0x201, WM_LBUTTONUP = 0x202;
    const uint VK_ESCAPE = 0x1B;
    const int Label = 1, Icon = 2, Mute = 3, Stop = 4, StopAll = 5;

    [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindow(string cls, string name);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder sb, int n);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] static extern uint GetDoubleClickTime();
    [DllImport("user32.dll")] static extern bool SetProcessDpiAwarenessContext(IntPtr value);

    static IntPtr s_tray;
    static int s_failed;

    static void Check(bool ok, string text) { Console.WriteLine("CHECK " + (ok ? "1 " : "0 ") + text); if (!ok) s_failed++; }

    static bool WaitFor(Func<bool> cond, int ms)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!cond() && sw.ElapsedMilliseconds < ms) Thread.Sleep(50);
        return cond();
    }

    static IntPtr Flyout() { IntPtr h = FindWindow("GhostSpawnTrayFlyout", null); return h != IntPtr.Zero && IsWindowVisible(h) ? h : IntPtr.Zero; }
    static bool IsOpen() { return Flyout() != IntPtr.Zero; }

    static string[] Lines()
    {
        IntPtr h = Flyout();
        if (h == IntPtr.Zero) return new string[0];
        var sb = new StringBuilder(4096);
        GetWindowText(h, sb, sb.Capacity);
        return sb.ToString().Split('\n');
    }

    struct Row { public int Index; public string Name, Elapsed, Audio; public bool Stopping; }

    static List<Row> Rows()
    {
        var rows = new List<Row>();
        foreach (string line in Lines())
        {
            var m = Regex.Match(line, @"^(\d+): (.*?) \| (.*?) \| audio=(\w+)( \| stopping)?$");
            if (m.Success) rows.Add(new Row { Index = int.Parse(m.Groups[1].Value), Name = m.Groups[2].Value, Elapsed = m.Groups[3].Value, Audio = m.Groups[4].Value, Stopping = m.Groups[5].Success });
        }
        return rows;
    }

    static int RowOf(string exe) { foreach (var r in Rows()) if (r.Name == exe) return r.Index; return -1; }
    static Row RowNamed(string exe) { foreach (var r in Rows()) if (r.Name == exe) return r; return new Row { Index = -1, Audio = "", Elapsed = "" }; }

    static void IconEvent(uint ev) { PostMessage(s_tray, CallbackMessage, (IntPtr)((300 << 16) | 300), (IntPtr)ev); }

    static bool Open(uint ev, string how)
    {
        IconEvent(ev);
        bool open = WaitFor(IsOpen, 3000);
        Check(open, "the flyout opens on " + how);
        return open && WaitFor(delegate { return Rows().Count > 0; }, 1000); // it publishes its rows before it shows
    }

    /// <summary>Moves the mouse onto a part of a row and clicks it (button down + up), as a user would, then waits
    /// <paramref name="settleMs"/> for the flyout to handle it.</summary>
    static bool Click(int row, int part, int settleMs = 250)
    {
        IntPtr h = Flyout();
        if (h == IntPtr.Zero) return false;
        long pt = SendMessage(h, WM_GETHITPOINT, (IntPtr)row, (IntPtr)part).ToInt64();
        if (pt == -1) return false;
        IntPtr l = (IntPtr)(int)(pt & 0xFFFFFFFF);
        PostMessage(h, WM_MOUSEMOVE, IntPtr.Zero, l);
        Thread.Sleep(60);
        PostMessage(h, WM_LBUTTONDOWN, (IntPtr)1, l);
        Thread.Sleep(60);
        PostMessage(h, WM_LBUTTONUP, IntPtr.Zero, l);
        Thread.Sleep(settleMs);
        return true;
    }

    static void Esc() { IntPtr h = Flyout(); if (h != IntPtr.Zero) PostMessage(h, WM_KEYDOWN, (IntPtr)VK_ESCAPE, IntPtr.Zero); }

    static void Dump() { foreach (string l in Lines()) Console.WriteLine("FLYOUT " + l); }

    static int GuardMs() { return (int)Math.Min(900, Math.Max(250, GetDoubleClickTime())) + 150; }

    static void CheckLayout(int runs)
    {
        Dump();
        string[] lines = Lines();
        Check(lines.Length > 0 && lines[0] == "GhostSpawn — " + runs + " running", "the header reads 'GhostSpawn — " + runs + " running' (got '" + (lines.Length > 0 ? lines[0] : "") + "')");
        var rows = Rows();
        Check(rows.Count == runs, "one row per run (" + rows.Count + ")");
        bool ok = true;
        foreach (var r in rows) if (!Regex.IsMatch(r.Elapsed, @"^\d+[smh]") || (r.Audio != "muted" && r.Audio != "unmuted")) ok = false;
        Check(ok, "every row shows a live elapsed time and the run's audio state (muted by default)");
        bool hasStopAll = Array.IndexOf(lines, "Stop all") >= 0;
        IntPtr h = Flyout();
        bool stopAllPoint = h != IntPtr.Zero && SendMessage(h, WM_GETHITPOINT, (IntPtr)(-1), (IntPtr)StopAll).ToInt64() != -1;
        if (runs >= 2) Check(hasStopAll && stopAllPoint, "a 'Stop all' button sits in the bottom bar with 2+ runs");
        else Check(!hasStopAll && !stopAllPoint, "no 'Stop all' with a single run");
        bool partsOk = true;
        for (int i = 0; i < rows.Count; i++)
        {
            long mute = SendMessage(h, WM_GETHITPOINT, (IntPtr)i, (IntPtr)Mute).ToInt64(), stop = SendMessage(h, WM_GETHITPOINT, (IntPtr)i, (IntPtr)Stop).ToInt64();
            long label = SendMessage(h, WM_GETHITPOINT, (IntPtr)i, (IntPtr)Label).ToInt64();
            int mx = (int)(mute & 0xFFFF), sx = (int)(stop & 0xFFFF), lx = (int)(label & 0xFFFF);
            if (mute == -1 || stop == -1 || label == -1 || !(lx < mx && mx < sx)) partsOk = false;
        }
        Check(partsOk, "each row: name on the left, then the Mute toggle, then Stop on the far right");
    }

    public static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false); // the flyout text has em dashes and middle dots
        // Per-monitor aware like the flyout: otherwise Windows scales the client coordinates of the mouse messages this
        // process posts (e.g. by 120/96), and the clicks land beside the buttons.
        SetProcessDpiAwarenessContext((IntPtr)(-4));
        string scenario = args[0];
        WaitFor(delegate { return (s_tray = FindWindow("GhostSpawnTrayWindow", null)) != IntPtr.Zero; }, 10000);
        Check(s_tray != IntPtr.Zero, "found the tray helper's window on this desktop");
        if (s_tray == IntPtr.Zero) return 1;

        if (scenario == "one")
        {
            if (Open(NIN_SELECT, "a click")) { CheckLayout(1); Esc(); }
            Check(WaitFor(delegate { return !IsOpen(); }, 2000), "Esc closes the flyout");
            return s_failed;
        }

        if (scenario == "show")
        {
            // For screenshots: opens the flyout and leaves it open, the mouse over row <args[1]>'s part <args[2]>.
            if (!Open(NIN_SELECT, "a click")) return s_failed;
            Dump();
            if (args.Length > 2)
            {
                long pt = SendMessage(Flyout(), WM_GETHITPOINT, (IntPtr)int.Parse(args[1]), (IntPtr)int.Parse(args[2])).ToInt64();
                // A held button: the hover/pressed look stays (a move alone is undone at once by WM_MOUSELEAVE, since no
                // real cursor is over a window on a hidden desktop).
                if (pt != -1)
                {
                    IntPtr l = (IntPtr)(int)(pt & 0xFFFFFFFF);
                    PostMessage(Flyout(), WM_LBUTTONDOWN, (IntPtr)1, l);
                    Thread.Sleep(200);
                    PostMessage(Flyout(), WM_MOUSEMOVE, (IntPtr)1, l); // after the move Windows synthesizes on SetCapture
                }
            }
            return s_failed;
        }

        if (scenario == "mute")
        {
            string exe = args[1];
            if (!Open(NIN_SELECT, "a click")) return s_failed;
            Thread.Sleep(GuardMs());
            Row before = RowNamed(exe);
            Check(before.Index >= 0, "the flyout lists " + exe);
            Click(before.Index, Mute);
            Row after = RowNamed(exe);
            Check(after.Audio != before.Audio && (after.Audio == "muted" || after.Audio == "unmuted"), "clicking the speaker toggles the row at once (" + before.Audio + " -> " + after.Audio + ")");
            Check(IsOpen(), "the flyout stays open after the toggle");
            Console.WriteLine("AUDIO " + before.Audio + " -> " + after.Audio);
            Esc();
            Check(WaitFor(delegate { return !IsOpen(); }, 2000), "Esc closes the flyout");
            return s_failed;
        }

        if (scenario == "stopall")
        {
            if (!Open(NIN_KEYSELECT, "Enter on the icon")) return s_failed;
            Thread.Sleep(GuardMs());
            int n = Rows().Count;
            Check(n >= 2 && Click(-1, StopAll), "'Stop all' is there with " + n + " runs and was clicked");
            bool all = WaitFor(delegate { var rs = Rows(); if (rs.Count == 0) return !IsOpen(); foreach (var r in rs) if (!r.Stopping) return false; return true; }, 2000);
            Check(all, "every row shows 'stopping' (or the flyout closed with the last run)");
            Console.WriteLine("STOPPED all");
            WaitFor(delegate { return !IsOpen(); }, 20000);
            Check(!IsOpen(), "the flyout closes by itself once no run is left");
            return s_failed;
        }

        // scenario "two"
        string exeA = args[1], exeB = args[2];
        if (!Open(NIN_SELECT, "a click")) return s_failed;

        // The click (or double-click) that opened it must never act: Stop right after opening is ignored. Clicked
        // before the layout checks, so a busy machine cannot push the click past the double-click time.
        Click(RowOf(exeB), Stop);
        Check(IsOpen() && !RowNamed(exeB).Stopping, "Stop clicked within the double-click time after opening does nothing");
        CheckLayout(2);

        // Live timer: the elapsed time ticks while the flyout stays open.
        string t0 = RowNamed(exeA).Elapsed;
        Thread.Sleep(2300);
        string t1 = RowNamed(exeA).Elapsed;
        Check(t0 != t1 && t1.Length > 0, "the elapsed time updates live while open (" + t0 + " -> " + t1 + ")");

        // The program's name and icon are inert.
        Click(RowOf(exeA), Label);
        Click(RowOf(exeA), Icon);
        var rows = Rows();
        Check(IsOpen() && rows.Count == 2 && !rows[0].Stopping && !rows[1].Stopping, "clicking a run's name or icon does nothing (still open, nothing stopping)");

        // Esc closes it.
        Esc();
        Check(WaitFor(delegate { return !IsOpen(); }, 2000), "Esc closes the flyout");

        // A click on the icon while it is open only closes it; that click's button-up and a double-click right after
        // must not reopen it.
        Thread.Sleep(1000);
        if (Open(WM_CONTEXTMENU, "a right click"))
        {
            IconEvent(NIN_SELECT);
            Check(WaitFor(delegate { return !IsOpen(); }, 1500), "a click on the tray icon while the flyout is open closes it");
            IconEvent(NIN_SELECT);
            IconEvent(WM_LBUTTONDBLCLK);
            Thread.Sleep(1200);
            Check(!IsOpen(), "the closing click's button-up and a double-click right after do not reopen it");
        }

        // Losing activation (a click anywhere outside) closes it.
        Thread.Sleep(1000);
        if (Open(NIN_KEYSELECT, "Enter on the icon"))
        {
            PostMessage(Flyout(), WM_ACTIVATE, (IntPtr)0 /* WA_INACTIVE */, IntPtr.Zero);
            Check(WaitFor(delegate { return !IsOpen(); }, 1500), "deactivation (a click outside the flyout) closes it");
        }

        // Stop exactly one run with its own Stop button; the flyout stays open and shrinks to the remaining run.
        Thread.Sleep(1000);
        if (!Open(NIN_SELECT, "a click")) return s_failed;
        RECT big; GetWindowRect(Flyout(), out big);
        Thread.Sleep(GuardMs());
        // No settle time: a run that stops quickly leaves the list within one 250 ms poll, so look at once.
        Check(Click(RowOf(exeB), Stop, 0), "clicked Stop on " + exeB);
        Check(WaitFor(delegate { return RowNamed(exeB).Stopping; }, 1500), exeB + " shows 'stopping' at once");
        Console.WriteLine("STOPPED " + exeB);
        bool gone = WaitFor(delegate { return IsOpen() && Rows().Count == 1 && RowOf(exeA) >= 0; }, 20000);
        Check(gone, "once " + exeB + " has ended, the open flyout lists only " + exeA);
        RECT small; GetWindowRect(Flyout(), out small);
        Check(small.Bottom - small.Top < big.Bottom - big.Top && Array.IndexOf(Lines(), "Stop all") < 0,
            "it shrank (" + (big.Bottom - big.Top) + " -> " + (small.Bottom - small.Top) + " px) and dropped 'Stop all'");
        Esc();
        Check(WaitFor(delegate { return !IsOpen(); }, 2000), "Esc closes it");
        return s_failed;
    }
}

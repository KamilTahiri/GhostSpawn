// Drives the tray helper's real popup menu, for tray-test.ps1. Runs on the same (hidden) desktop as the helper, so it
// finds the helper's window and menus and posts it the notification-area events Explorer would send. C# 5 (Add-Type).
// Prints "MENU ..." lines (the menu as shown) and "CHECK <1|0> <text>" lines that the test turns into PASS/FAIL.
//   TrayMenuProbe two <exe>  - 2 runs: layout, click-toggle, double-click, Esc, then Stop <exe> through its submenu
//   TrayMenuProbe one <exe>  - 1 run: layout without "Stop all"
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

public static class TrayMenuProbe
{
    const uint CallbackMessage = 0x8001; // WM_APP + 1 in TrayIcon.cs
    const uint NIN_SELECT = 0x400, NIN_KEYSELECT = 0x401, WM_CONTEXTMENU = 0x7B, WM_LBUTTONDBLCLK = 0x203;
    const uint WM_KEYDOWN = 0x100, WM_KEYUP = 0x101, MN_GETHMENU = 0x1E1;
    const uint VK_RETURN = 0x0D, VK_ESCAPE = 0x1B, VK_DOWN = 0x28;
    const uint MF_BYPOSITION = 0x400, MF_GRAYED = 0x1, MF_DISABLED = 0x2, MF_HILITE = 0x80, MF_SEPARATOR = 0x800, MF_POPUP = 0x10;

    delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindow(string cls, string name);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc f, IntPtr l);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder sb, int n);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern int GetMenuItemCount(IntPtr m);
    [DllImport("user32.dll")] static extern uint GetMenuState(IntPtr m, uint pos, uint flags);
    [DllImport("user32.dll")] static extern uint GetMenuItemID(IntPtr m, int pos);
    [DllImport("user32.dll")] static extern IntPtr GetSubMenu(IntPtr m, int pos);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetMenuString(IntPtr m, uint pos, StringBuilder sb, int n, uint flags);

    static IntPtr s_tray;
    static uint s_thread;
    static int s_failed;

    static void Check(bool ok, string text) { Console.WriteLine("CHECK " + (ok ? "1 " : "0 ") + text); if (!ok) s_failed++; }

    static bool WaitFor(Func<bool> cond, int ms)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!cond() && sw.ElapsedMilliseconds < ms) Thread.Sleep(50);
        return cond();
    }

    static List<IntPtr> MenuWindows()
    {
        var list = new List<IntPtr>();
        EnumWindows(delegate (IntPtr h, IntPtr l)
        {
            var sb = new StringBuilder(64);
            uint pid;
            if (IsWindowVisible(h) && GetClassName(h, sb, 64) > 0 && sb.ToString() == "#32768" && GetWindowThreadProcessId(h, out pid) == s_thread) list.Add(h);
            return true;
        }, IntPtr.Zero);
        return list;
    }

    static bool MenuOpen() { return MenuWindows().Count > 0; }

    static void Icon(uint ev) { PostMessage(s_tray, CallbackMessage, (IntPtr)((300 << 16) | 300), (IntPtr)ev); }

    static void Key(uint vk)
    {
        var w = MenuWindows();
        IntPtr target = w.Count > 0 ? w[0] : s_tray;
        PostMessage(target, WM_KEYDOWN, (IntPtr)vk, IntPtr.Zero);
        PostMessage(target, WM_KEYUP, (IntPtr)vk, (IntPtr)unchecked((int)0xC0000001));
        Thread.Sleep(200);
    }

    struct Item { public string Text; public bool Grayed, Separator, Popup, Hilite; public uint Id; public IntPtr Sub; }

    static List<Item> Items(IntPtr m)
    {
        var items = new List<Item>();
        int n = GetMenuItemCount(m);
        for (int i = 0; i < n; i++)
        {
            uint st = GetMenuState(m, (uint)i, MF_BYPOSITION);
            var sb = new StringBuilder(256);
            GetMenuString(m, (uint)i, sb, 256, MF_BYPOSITION);
            IntPtr sub = GetSubMenu(m, i);
            items.Add(new Item
            {
                Text = sb.ToString(), Grayed = (st & (MF_GRAYED | MF_DISABLED)) != 0, Separator = (st & MF_SEPARATOR) != 0,
                Popup = sub != IntPtr.Zero, Hilite = (st & MF_HILITE) != 0, Id = sub != IntPtr.Zero ? 0 : GetMenuItemID(m, i), Sub = sub,
            });
        }
        return items;
    }

    static string Describe(Item it)
    {
        if (it.Separator) return "----";
        return it.Text + (it.Grayed ? " [grayed]" : "") + (it.Popup ? " [submenu]" : " [id " + it.Id + "]");
    }

    static void Dump(IntPtr m, string indent)
    {
        foreach (var it in Items(m))
        {
            Console.WriteLine("MENU " + indent + Describe(it));
            if (it.Popup) Dump(it.Sub, indent + "    ");
        }
    }

    static IntPtr OpenTopMenu(uint ev, string how)
    {
        Icon(ev);
        bool open = WaitFor(MenuOpen, 3000);
        Check(open, "the menu opens on " + how);
        if (!open) return IntPtr.Zero;
        Thread.Sleep(150);
        return SendMessage(MenuWindows()[0], MN_GETHMENU, IntPtr.Zero, IntPtr.Zero);
    }

    static void CheckLayout(IntPtr m, int runs)
    {
        Dump(m, "");
        var items = Items(m);
        Check(items.Count > 0 && items[0].Grayed && items[0].Text == "GhostRun — " + runs + " running", "the header is grayed 'GhostRun — " + runs + " running' (got '" + (items.Count > 0 ? items[0].Text : "") + "')");
        bool noCommand = true;
        foreach (var it in items) if (!it.Separator && !it.Grayed && !it.Popup) noCommand = false;
        Check(noCommand, "the top level has no command: every enabled item only opens a submenu");
        int runItems = 0;
        bool runsOk = true;
        foreach (var it in items)
        {
            if (!it.Popup || it.Text == "Stop all") continue;
            runItems++;
            var sub = Items(it.Sub);
            string exe = it.Text.Substring(0, Math.Max(0, it.Text.LastIndexOf(" (")));
            if (!(sub.Count == 3 && sub[0].Grayed && sub[0].Text.StartsWith("ghostrun PID ") && sub[0].Text.Contains("· Running ")
                  && sub[1].Separator && !sub[2].Grayed && !sub[2].Popup && sub[2].Text == "Stop " + exe)) runsOk = false;
        }
        Check(runItems == runs, "one submenu per run (" + runItems + ")");
        Check(runsOk, "each run's submenu is: grayed 'ghostrun PID n · Running t', separator, 'Stop <exe>'");
        Item last = items[items.Count - 1];
        if (runs >= 2)
        {
            var sub = last.Popup ? Items(last.Sub) : new List<Item>();
            Check(last.Popup && last.Text == "Stop all" && items[items.Count - 2].Separator && sub.Count == 1 && sub[0].Text == "Stop all " + runs + " runs" && !sub[0].Popup,
                "the bottom item is a separated 'Stop all' submenu holding 'Stop all " + runs + " runs'");
        }
        else
        {
            bool any = false;
            foreach (var it in items) if (it.Text.StartsWith("Stop all")) any = true;
            Check(!any, "no 'Stop all' with a single run");
        }
    }

    /// <summary>Presses Down until the item matching <paramref name="pred"/> is highlighted.</summary>
    static bool HighlightItem(IntPtr m, Func<Item, bool> pred)
    {
        for (int i = 0; i < 12; i++)
        {
            foreach (var it in Items(m)) if (it.Hilite && pred(it)) return true;
            Key(VK_DOWN);
        }
        return false;
    }

    public static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false); // the menu text has em dashes and middle dots
        string scenario = args[0], exe = args[1];
        WaitFor(delegate { return (s_tray = FindWindow("GhostRunTrayWindow", null)) != IntPtr.Zero; }, 10000);
        Check(s_tray != IntPtr.Zero, "found the tray helper's window on this desktop");
        if (s_tray == IntPtr.Zero) return 1;
        uint pid;
        s_thread = GetWindowThreadProcessId(s_tray, out pid);

        if (scenario == "one")
        {
            IntPtr m = OpenTopMenu(NIN_SELECT, "a click");
            if (m != IntPtr.Zero) { CheckLayout(m, 1); Key(VK_ESCAPE); }
            Check(WaitFor(delegate { return !MenuOpen(); }, 2000), "Esc closes the menu");
            return s_failed;
        }

        // Layout with two runs.
        IntPtr top = OpenTopMenu(NIN_SELECT, "a click");
        if (top == IntPtr.Zero) return s_failed;
        CheckLayout(top, 2);

        // Clicking the icon again while the menu is open only closes it; the button-up of that click and a
        // double-click right after must not reopen it.
        Icon(NIN_SELECT);
        Check(WaitFor(delegate { return !MenuOpen(); }, 1500), "a click on the icon while the menu is open closes it");
        Icon(NIN_SELECT);       // the button-up Explorer reports for the click that closed the menu
        Icon(WM_LBUTTONDBLCLK); // ... and a double-click's second click
        Thread.Sleep(1200);
        Check(!MenuOpen(), "the closing click's button-up and a double-click right after do not reopen it");

        // Right click opens it; Esc dismisses it (as a click elsewhere does).
        Thread.Sleep(1000);
        if (OpenTopMenu(WM_CONTEXTMENU, "a right click") != IntPtr.Zero) Key(VK_ESCAPE);
        Check(WaitFor(delegate { return !MenuOpen(); }, 2000), "Esc dismisses it cleanly");
        Thread.Sleep(1000);
        Check(!MenuOpen(), "it stays closed");

        // Stop one run through its submenu, with the keyboard.
        Thread.Sleep(500);
        top = OpenTopMenu(NIN_KEYSELECT, "Enter on the icon");
        if (top == IntPtr.Zero) return s_failed;
        bool onRun = HighlightItem(top, delegate (Item it) { return it.Popup && it.Text.StartsWith(exe + " ("); });
        Check(onRun, "Down reaches the run's item " + exe);
        Key(VK_RETURN);
        bool subOpen = WaitFor(delegate { return MenuWindows().Count >= 2; }, 2000);
        Check(subOpen && MenuOpen(), "Enter on the run's item only opens its submenu");
        IntPtr sub = IntPtr.Zero;
        foreach (var it in Items(top)) if (it.Popup && it.Text.StartsWith(exe + " (")) sub = it.Sub;
        bool onStop = sub != IntPtr.Zero && HighlightItem(sub, delegate (Item it) { return it.Text == "Stop " + exe; });
        Check(onStop, "Down reaches 'Stop " + exe + "' in the submenu");
        if (onStop) Key(VK_RETURN);
        Check(WaitFor(delegate { return !MenuOpen(); }, 2000), "choosing Stop closes the menu");
        Console.WriteLine("STOPPED " + exe);
        return s_failed;
    }
}

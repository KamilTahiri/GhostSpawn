// Test app for instance-test.ps1. Compiled by the test (Add-Type -OutputType ConsoleApplication) and copied to a
// unique file name, so that only copies the test starts share its exe path.
//   InstanceProbe.exe sleep <seconds> [exitCode]   no window: sleeps, then exits with exitCode (default 0)
//   InstanceProbe.exe window <seconds>             shows a small window for <seconds>, then exits with 0
using System;
using System.Threading;
using System.Windows.Forms;

public static class InstanceProbe
{
    [STAThread]
    public static int Main(string[] args)
    {
        string mode = args.Length > 0 ? args[0] : "sleep";
        int seconds = args.Length > 1 ? int.Parse(args[1]) : 2;
        if (mode == "window")
        {
            var form = new Form { Text = "GhostSpawn instance probe", Width = 300, Height = 200 };
            var timer = new System.Windows.Forms.Timer { Interval = seconds * 1000 };
            timer.Tick += delegate { timer.Stop(); form.Close(); };
            timer.Start();
            Application.Run(form);
            return 0;
        }
        Thread.Sleep(seconds * 1000);
        return args.Length > 2 ? int.Parse(args[2]) : 0;
    }
}

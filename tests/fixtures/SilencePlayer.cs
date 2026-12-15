// Test app for audio-test.ps1: opens a real Core Audio session by looping a SILENT wav (all-zero samples) for the
// number of seconds given as the first argument (default 6). Nothing is audible, but the process shows up in the
// volume mixer like any app playing sound. Compiled by the test (Add-Type -OutputType ConsoleApplication) and copied
// to a unique file name per test section, because Windows remembers the mute per executable path.
//   SilencePlayer [seconds] [--delay <ms>] [--child]
//   --delay: open the audio session only after <ms> (an app that starts making sound minutes in, like a playtest)
//   --child: play nothing itself, start a copy of itself that plays (audio from a child process), and wait for it
using System;
using System.IO;
using System.Media;
using System.Text;
using System.Threading;

public static class SilencePlayer
{
    public static int Main(string[] args)
    {
        int seconds = args.Length > 0 && !args[0].StartsWith("--") ? int.Parse(args[0]) : 6;
        int delayMs = 0;
        bool child = false;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--delay" && i + 1 < args.Length) delayMs = int.Parse(args[++i]);
            else if (args[i] == "--child") child = true;
        }
        if (child)
        {
            string self = System.Diagnostics.Process.GetCurrentProcess().MainModule.FileName;
            var psi = new System.Diagnostics.ProcessStartInfo(self, seconds + (delayMs > 0 ? " --delay " + delayMs : "")) { UseShellExecute = false };
            using (var p = System.Diagnostics.Process.Start(psi))
            {
                Console.WriteLine("started child pid " + p.Id);
                p.WaitForExit();
                return p.ExitCode;
            }
        }
        if (delayMs > 0) Thread.Sleep(delayMs);
        const int rate = 44100, samples = rate; // 1 s, 16-bit mono
        var wav = new MemoryStream();
        var w = new BinaryWriter(wav);
        w.Write(Encoding.ASCII.GetBytes("RIFF")); w.Write(36 + samples * 2); w.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
        w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(rate); w.Write(rate * 2); w.Write((short)2); w.Write((short)16);
        w.Write(Encoding.ASCII.GetBytes("data")); w.Write(samples * 2); w.Write(new byte[samples * 2]);
        w.Flush();
        wav.Position = 0;
        using (var player = new SoundPlayer(wav))
        {
            player.PlayLooping();
            Console.WriteLine("playing silence as pid " + System.Diagnostics.Process.GetCurrentProcess().Id);
            Thread.Sleep(TimeSpan.FromSeconds(seconds));
            player.Stop();
        }
        return 0;
    }
}

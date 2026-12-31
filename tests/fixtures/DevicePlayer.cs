// Test app for own-copy-test.ps1: plays silence on given playback devices at given times (WASAPI, every buffer flagged silent)
// and logs the mute state of its own audio sessions, so a test sees how a copy of an app starts without a race.
//   DevicePlayer <seconds> [--seg <endpoint id|default>|<startMs>|<endMs>]...   (no --seg: the default device, all the time)
//   DevicePlayer --devices    lists the active playback endpoints, the default one first
// Output: "<ms since start> seg<N> open muted=<0|1>", "... seg<N> muted=<0|1>" on each change, "... seg<N> close muted=<0|1>".
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

public static class DevicePlayer
{
    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] class MMDeviceEnumerator { }
    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceEnumerator
    {
        int EnumAudioEndpoints(int flow, int mask, out IMMDeviceCollection devices);
        int GetDefaultAudioEndpoint(int flow, int role, out IMMDevice device);
        int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
    }
    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceCollection { int GetCount(out int count); int Item(int i, out IMMDevice device); }
    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDevice
    {
        int Activate(ref Guid iid, int ctx, IntPtr p, [MarshalAs(UnmanagedType.IUnknown)] out object o);
        int OpenPropertyStore(int access, out IntPtr store);
        int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
    }
    [ComImport, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioClient
    {
        void Initialize(int share, int flags, long duration, long period, IntPtr format, IntPtr session);
        void GetBufferSize(out int frames);
        void GetStreamLatency(out long latency);
        void GetCurrentPadding(out int padding);
        [PreserveSig] int IsFormatSupported(int share, IntPtr f, out IntPtr closest);
        void GetMixFormat(out IntPtr format);
        void GetDevicePeriod(out long def, out long min);
        void Start();
        void Stop();
        void Reset();
        void SetEventHandle(IntPtr h);
        void GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object o);
    }
    [ComImport, Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioRenderClient { void GetBuffer(int frames, out IntPtr data); void ReleaseBuffer(int frames, int flags); }
    [ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ISimpleAudioVolume
    {
        int SetMasterVolume(float level, ref Guid ctx); int GetMasterVolume(out float level);
        int SetMute(int mute, ref Guid ctx); int GetMute(out int mute);
    }

    static readonly Stopwatch Clock = Stopwatch.StartNew();
    static void Log(string s) { lock (Clock) { Console.WriteLine(Clock.ElapsedMilliseconds + " " + s); Console.Out.Flush(); } }

    static void Segment(int n, string id, int start, int end)
    {
        Thread.Sleep(Math.Max(0, start - (int)Clock.ElapsedMilliseconds));
        try
        {
            var en = (IMMDeviceEnumerator)new MMDeviceEnumerator();
            IMMDevice dev;
            if (id == "default") en.GetDefaultAudioEndpoint(0, 1, out dev); else en.GetDevice(id, out dev);
            Guid iid = typeof(IAudioClient).GUID; object o; dev.Activate(ref iid, 23, IntPtr.Zero, out o);
            var client = (IAudioClient)o;
            IntPtr fmt; client.GetMixFormat(out fmt);
            client.Initialize(0, 0, 10000000, 0, fmt, IntPtr.Zero);
            iid = typeof(ISimpleAudioVolume).GUID; client.GetService(ref iid, out o); var vol = (ISimpleAudioVolume)o;
            int last; vol.GetMute(out last);
            Log("seg" + n + " open muted=" + last);
            iid = typeof(IAudioRenderClient).GUID; client.GetService(ref iid, out o); var render = (IAudioRenderClient)o;
            int size; client.GetBufferSize(out size);
            IntPtr data; render.GetBuffer(size, out data); render.ReleaseBuffer(size, 2 /* SILENT */);
            client.Start();
            while (Clock.ElapsedMilliseconds < end)
            {
                int pad; client.GetCurrentPadding(out pad);
                if (size - pad > size / 2) { render.GetBuffer(size - pad, out data); render.ReleaseBuffer(size - pad, 2); }
                int m; vol.GetMute(out m);
                if (m != last) { last = m; Log("seg" + n + " muted=" + m); }
                Thread.Sleep(5);
            }
            client.Stop();
            Marshal.FinalReleaseComObject(vol); Marshal.FinalReleaseComObject(render); Marshal.FinalReleaseComObject(client);
            Log("seg" + n + " close muted=" + last);
        }
        catch (Exception ex) { Log("seg" + n + " error " + ex.Message); }
    }

    [MTAThread]
    public static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "--devices")
        {
            var en = (IMMDeviceEnumerator)new MMDeviceEnumerator(); IMMDevice d; string def; en.GetDefaultAudioEndpoint(0, 1, out d); d.GetId(out def);
            Console.WriteLine(def); IMMDeviceCollection c; en.EnumAudioEndpoints(0, 1, out c); int n; c.GetCount(out n);
            for (int i = 0; i < n; i++) { string s; c.Item(i, out d); d.GetId(out s); if (s != def) Console.WriteLine(s); }
            return 0;
        }
        int seconds = args.Length > 0 && !args[0].StartsWith("--") ? int.Parse(args[0]) : 6;
        var threads = new List<Thread>();
        for (int i = 0; i + 1 < args.Length; i++)
            if (args[i] == "--seg")
            {
                var p = args[i + 1].Split('|'); int n = threads.Count + 1;
                threads.Add(new Thread(() => Segment(n, p[0], int.Parse(p[1]), int.Parse(p[2]))));
            }
        if (threads.Count == 0) threads.Add(new Thread(() => Segment(1, "default", 0, seconds * 1000)));
        foreach (var t in threads) { t.IsBackground = true; t.Start(); }
        Thread.Sleep(seconds * 1000);
        foreach (var t in threads) t.Join(500);
        return 0;
    }
}

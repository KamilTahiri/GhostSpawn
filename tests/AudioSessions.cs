// Test helper (compiled by PowerShell's Add-Type, .NET Framework): lists Core Audio sessions on all
// active render endpoints with their process id, system-sounds flag, mute state and current peak.
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace GhostSpawnTests
{
    public class SessionInfo
    {
        public uint Pid; public bool IsSystemSounds; public bool Muted; public float Volume; public float Peak;
        public int State; public string Device; public string SessionId; public string InstanceId; public Guid Grouping;
        public override string ToString()
        {
            return string.Format("pid={0} system={1} muted={2} vol={3:0.00} peak={4:0.000} state={5} dev={6} grouping={7} id={8}",
                Pid, IsSystemSounds, Muted, Volume, Peak, State, Device, Grouping, SessionId);
        }
    }

    public static class AudioSessions
    {
        [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] class MMDeviceEnumerator { }

        [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMMDeviceEnumerator
        {
            int EnumAudioEndpoints(int dataFlow, int stateMask, out IMMDeviceCollection devices);
        }

        [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMMDeviceCollection
        {
            int GetCount(out int count);
            int Item(int index, out IMMDevice device);
        }

        [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMMDevice
        {
            int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
            int OpenPropertyStore(int access, out IntPtr store);
            int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        }

        [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IAudioSessionManager2
        {
            int GetAudioSessionControl(IntPtr a, int b, out IntPtr c);
            int GetSimpleAudioVolume(IntPtr a, int b, out IntPtr c);
            int GetSessionEnumerator(out IAudioSessionEnumerator e);
        }

        [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IAudioSessionEnumerator
        {
            int GetCount(out int count);
            int GetSession(int index, out IAudioSessionControl2 session);
        }

        [ComImport, Guid("bfb7ff88-7239-4fc9-8fa2-07c950be9c6d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IAudioSessionControl2
        {
            int GetState(out int state);
            int GetDisplayName(out IntPtr name);
            int SetDisplayName(IntPtr a, IntPtr b);
            int GetIconPath(out IntPtr a);
            int SetIconPath(IntPtr a, IntPtr b);
            int GetGroupingParam(out Guid g);
            int SetGroupingParam(ref Guid g, IntPtr ctx);
            int RegisterAudioSessionNotification(IntPtr a);
            int UnregisterAudioSessionNotification(IntPtr a);
            int GetSessionIdentifier(out IntPtr a);
            int GetSessionInstanceIdentifier(out IntPtr a);
            int GetProcessId(out uint pid);
            [PreserveSig] int IsSystemSoundsSession();
        }

        [ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface ISimpleAudioVolume
        {
            int SetMasterVolume(float level, ref Guid ctx);
            int GetMasterVolume(out float level);
            int SetMute(int mute, ref Guid ctx);
            int GetMute(out int mute);
        }

        [ComImport, Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IAudioMeterInformation
        {
            int GetPeakValue(out float peak);
        }

        /// <summary>Sets the mute state of every session of <paramref name="pid"/>; returns how many were changed.</summary>
        public static int SetMute(uint pid, bool mute)
        {
            int changed = 0;
            ForEachSession((s, p) =>
            {
                if (p != pid) return;
                Guid ctx = Guid.Empty;
                ((ISimpleAudioVolume)s).SetMute(mute ? 1 : 0, ref ctx);
                changed++;
            });
            return changed;
        }

        static readonly List<IAudioSessionControl2> held = new List<IAudioSessionControl2>();

        /// <summary>Keeps references to every session of <paramref name="pid"/> (they then outlive the process); returns how many.</summary>
        public static int Hold(uint pid)
        {
            ForEachSession((s, p) => { if (p == pid) held.Add(s); });
            return held.Count;
        }

        /// <summary>SetMute on every held session (see <see cref="Hold"/>); returns the HRESULTs.</summary>
        public static int[] SetMuteHeld(bool mute)
        {
            var hr = new List<int>();
            foreach (var s in held) { Guid ctx = Guid.Empty; hr.Add(((ISimpleAudioVolume)s).SetMute(mute ? 1 : 0, ref ctx)); }
            return hr.ToArray();
        }

        public static void ReleaseHeld()
        {
            foreach (var s in held) Marshal.FinalReleaseComObject(s);
            held.Clear();
        }

        /// <summary>Gives every session of <paramref name="pid"/> the grouping GUID <paramref name="grouping"/>; returns how many.</summary>
        public static int SetGrouping(uint pid, Guid grouping)
        {
            int changed = 0;
            ForEachSession((s, p) =>
            {
                if (p != pid) return;
                s.SetGroupingParam(ref grouping, IntPtr.Zero);
                changed++;
            });
            return changed;
        }

        static string Take(IntPtr p)
        {
            if (p == IntPtr.Zero) return null;
            try { return Marshal.PtrToStringUni(p); } finally { Marshal.FreeCoTaskMem(p); }
        }

        static void ForEachSession(Action<IAudioSessionControl2, uint> action)
        {
            var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumerator();
            IMMDeviceCollection devices;
            enumerator.EnumAudioEndpoints(0, 1, out devices);
            int count; devices.GetCount(out count);
            for (int d = 0; d < count; d++)
            {
                IMMDevice device; devices.Item(d, out device);
                Guid iid = typeof(IAudioSessionManager2).GUID;
                object o; device.Activate(ref iid, 23, IntPtr.Zero, out o);
                IAudioSessionEnumerator sessions; ((IAudioSessionManager2)o).GetSessionEnumerator(out sessions);
                int n; sessions.GetCount(out n);
                for (int i = 0; i < n; i++)
                {
                    IAudioSessionControl2 s; sessions.GetSession(i, out s);
                    uint pid; s.GetProcessId(out pid);
                    action(s, pid);
                }
            }
        }

        public static List<SessionInfo> List()
        {
            var result = new List<SessionInfo>();
            var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumerator();
            IMMDeviceCollection devices;
            enumerator.EnumAudioEndpoints(0 /*eRender*/, 1 /*ACTIVE*/, out devices);
            int count; devices.GetCount(out count);
            for (int d = 0; d < count; d++)
            {
                IMMDevice device; devices.Item(d, out device);
                string id; device.GetId(out id);
                Guid iid = typeof(IAudioSessionManager2).GUID;
                object o; device.Activate(ref iid, 23 /*CLSCTX_ALL*/, IntPtr.Zero, out o);
                var mgr = (IAudioSessionManager2)o;
                IAudioSessionEnumerator sessions; mgr.GetSessionEnumerator(out sessions);
                int n; sessions.GetCount(out n);
                for (int i = 0; i < n; i++)
                {
                    IAudioSessionControl2 s; sessions.GetSession(i, out s);
                    var info = new SessionInfo { Device = id.Length > 12 ? id.Substring(id.Length - 12) : id };
                    s.GetProcessId(out info.Pid);
                    info.IsSystemSounds = s.IsSystemSoundsSession() == 0;
                    s.GetState(out info.State);
                    s.GetGroupingParam(out info.Grouping);
                    IntPtr idp; s.GetSessionIdentifier(out idp); info.SessionId = Take(idp);
                    s.GetSessionInstanceIdentifier(out idp); info.InstanceId = Take(idp);
                    var vol = (ISimpleAudioVolume)s;
                    int m; vol.GetMute(out m); info.Muted = m != 0;
                    vol.GetMasterVolume(out info.Volume);
                    ((IAudioMeterInformation)s).GetPeakValue(out info.Peak);
                    result.Add(info);
                }
            }
            return result;
        }
    }
}

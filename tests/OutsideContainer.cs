// Test helper (compiled by PowerShell's Add-Type, .NET Framework): starts a command outside the caller's app container, tells
// whether the caller is in one, and finds, freezes and resumes a process.
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace GhostSpawnTests
{
    public static class OutsideContainer
    {
        [StructLayout(LayoutKind.Sequential)]
        struct STARTUPINFOEX
        {
            public int cb; public IntPtr reserved, desktop, title; public int x, y, xSize, ySize, xChars, yChars, fill, flags;
            public short showWindow, cbReserved2; public IntPtr reserved2, stdIn, stdOut, stdErr, attributes;
        }
        [StructLayout(LayoutKind.Sequential)] struct PROCESS_INFORMATION { public IntPtr process, thread; public int pid, tid; }
        [DllImport("kernel32", SetLastError = true)] static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
        [DllImport("kernel32")] static extern bool CloseHandle(IntPtr handle);
        [DllImport("kernel32", SetLastError = true)] static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref IntPtr size);
        [DllImport("kernel32", SetLastError = true)] static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, IntPtr attribute, ref IntPtr value, IntPtr size, IntPtr previous, IntPtr returned);
        [DllImport("kernel32")] static extern void DeleteProcThreadAttributeList(IntPtr list);
        [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool CreateProcessW(string app, StringBuilder command, IntPtr pa, IntPtr ta, bool inherit, uint flags, IntPtr env, string dir, ref STARTUPINFOEX si, out PROCESS_INFORMATION pi);
        [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)] static extern int GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder path, int length, int flags);
        [DllImport("ntdll")] static extern int NtSuspendProcess(IntPtr process);
        [DllImport("ntdll")] static extern int NtResumeProcess(IntPtr process);
        [DllImport("ntdll")] static extern int NtQueryInformationProcess(IntPtr process, int kind, IntPtr buffer, int length, out int needed);

        const uint PROCESS_CREATE_PROCESS = 0x0080, PROCESS_SUSPEND_RESUME = 0x0800, PROCESS_QUERY_LIMITED_INFORMATION = 0x1000, CREATE_NO_WINDOW = 0x08000000, EXTENDED_STARTUPINFO_PRESENT = 0x00080000;
        static readonly IntPtr PROC_THREAD_ATTRIBUTE_PARENT_PROCESS = (IntPtr)0x00020000;

        /// <summary>True if the caller runs in a packaged (MSIX) app's container: its new files under %LOCALAPPDATA% are redirected.</summary>
        public static bool CallerIsInside()
        {
            string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ghostspawn-test-" + Guid.NewGuid().ToString("N") + ".tmp");
            using (var f = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose))
            {
                var real = new StringBuilder(1024);
                GetFinalPathNameByHandleW(f.SafeFileHandle, real, real.Capacity, 0);
                return real.ToString().IndexOf(@"\LocalCache\Local\", StringComparison.OrdinalIgnoreCase) >= 0;
            }
        }

        /// <summary>Starts a console command without a window as a child of this session's Explorer; returns its pid.</summary>
        public static int Start(string command)
        {
            int explorer = 0, session = Process.GetCurrentProcess().SessionId;
            foreach (var p in Process.GetProcessesByName("explorer")) if (p.SessionId == session) { explorer = p.Id; break; }
            IntPtr parent = OpenProcess(PROCESS_CREATE_PROCESS, false, explorer);
            if (parent == IntPtr.Zero) throw new Win32Exception();
            IntPtr size = IntPtr.Zero;
            InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size); // size query: fails by design
            IntPtr list = Marshal.AllocHGlobal(size);
            try
            {
                if (!InitializeProcThreadAttributeList(list, 1, 0, ref size)) throw new Win32Exception();
                if (!UpdateProcThreadAttribute(list, 0, PROC_THREAD_ATTRIBUTE_PARENT_PROCESS, ref parent, (IntPtr)IntPtr.Size, IntPtr.Zero, IntPtr.Zero)) throw new Win32Exception();
                var si = new STARTUPINFOEX { cb = Marshal.SizeOf(typeof(STARTUPINFOEX)), attributes = list };
                PROCESS_INFORMATION pi;
                if (!CreateProcessW(null, new StringBuilder(command), IntPtr.Zero, IntPtr.Zero, false, CREATE_NO_WINDOW | EXTENDED_STARTUPINFO_PRESENT, IntPtr.Zero, Environment.SystemDirectory, ref si, out pi))
                    throw new Win32Exception();
                CloseHandle(pi.process); CloseHandle(pi.thread);
                DeleteProcThreadAttributeList(list);
                return pi.pid;
            }
            finally { Marshal.FreeHGlobal(list); CloseHandle(parent); }
        }

        /// <summary>Waits for a process with this name whose command line contains the one text and not the other; returns its pid, 0 if none came.</summary>
        public static int WaitFor(string name, string text, string without, int milliseconds)
        {
            for (var sw = Stopwatch.StartNew(); sw.ElapsedMilliseconds < milliseconds; System.Threading.Thread.Sleep(5))
                foreach (var p in Process.GetProcessesByName(name))
                {
                    string line = CommandLine(p.Id);
                    if (line.Contains(text) && !line.Contains(without)) return p.Id;
                }
            return 0;
        }

        static string CommandLine(int pid)
        {
            const int ProcessCommandLineInformation = 60;
            IntPtr p = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (p == IntPtr.Zero) return "";
            IntPtr buffer = Marshal.AllocHGlobal(65536 + 64);
            try
            {
                int needed;
                if (NtQueryInformationProcess(p, ProcessCommandLineInformation, buffer, 65536 + 64, out needed) < 0) return "";
                // UNICODE_STRING { ushort bytes, max; wchar* text } followed by the text itself.
                return Marshal.PtrToStringUni(Marshal.ReadIntPtr(buffer, IntPtr.Size), (ushort)Marshal.ReadInt16(buffer) / 2);
            }
            finally { Marshal.FreeHGlobal(buffer); CloseHandle(p); }
        }

        /// <summary>Freezes (or resumes) every thread of a process.</summary>
        public static void Freeze(int pid, bool freeze)
        {
            IntPtr p = OpenProcess(PROCESS_SUSPEND_RESUME, false, pid);
            if (p == IntPtr.Zero) throw new Win32Exception();
            try { int status = freeze ? NtSuspendProcess(p) : NtResumeProcess(p); if (status < 0) throw new InvalidOperationException("NTSTATUS 0x" + status.ToString("X8")); }
            finally { CloseHandle(p); }
        }
    }
}

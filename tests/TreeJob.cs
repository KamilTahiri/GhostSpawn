// Test helper (compiled by PowerShell's Add-Type, .NET Framework): a Job Object like the one an AI agent's tool
// runner puts a command in. Start() launches a command line suspended, assigns it to the job, then resumes it, so
// every process it starts is in the job; Terminate() kills them all at once, as a tool timeout does.
using System;
using System.Runtime.InteropServices;

namespace GhostSpawnTests
{
    public sealed class TreeJob : IDisposable
    {
        const uint JOB_OBJECT_LIMIT_BREAKAWAY_OK = 0x00000800;
        const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x00002000;
        const int JobObjectExtendedLimitInformation = 9;
        const uint CREATE_SUSPENDED = 0x00000004;
        const uint CREATE_NO_WINDOW = 0x08000000;

        [StructLayout(LayoutKind.Sequential)]
        struct BASIC_LIMIT
        {
            public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass, SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct EXTENDED_LIMIT
        {
            public BASIC_LIMIT Basic;
            public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount;
            public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct STARTUPINFO
        {
            public int cb; public string lpReserved, lpDesktop, lpTitle;
            public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
            public short wShowWindow, cbReserved2; public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct PROCESS_INFORMATION { public IntPtr hProcess, hThread; public int dwProcessId, dwThreadId; }

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern IntPtr CreateJobObject(IntPtr a, string name);
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool SetInformationJobObject(IntPtr job, int cls, ref EXTENDED_LIMIT info, int size);
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool TerminateJobObject(IntPtr job, uint exitCode);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool CreateProcess(string app, System.Text.StringBuilder cmd, IntPtr pa, IntPtr ta, bool inherit, uint flags,
                                         IntPtr env, string dir, ref STARTUPINFO si, out PROCESS_INFORMATION pi);
        [DllImport("kernel32.dll")] static extern uint ResumeThread(IntPtr thread);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);

        IntPtr _job;

        /// <param name="allowBreakaway">JOB_OBJECT_LIMIT_BREAKAWAY_OK: ghostspawn's watchdog can then leave the job and
        /// survive the kill. Without it the watchdog is inside the job and dies with everything else.</param>
        public TreeJob(bool allowBreakaway)
        {
            _job = CreateJobObject(IntPtr.Zero, null);
            if (_job == IntPtr.Zero) throw new System.ComponentModel.Win32Exception();
            var info = new EXTENDED_LIMIT();
            info.Basic.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE | (allowBreakaway ? JOB_OBJECT_LIMIT_BREAKAWAY_OK : 0);
            if (!SetInformationJobObject(_job, JobObjectExtendedLimitInformation, ref info, Marshal.SizeOf(typeof(EXTENDED_LIMIT))))
                throw new System.ComponentModel.Win32Exception();
        }

        /// <summary>Starts <paramref name="commandLine"/> inside the job (no window); returns its pid.</summary>
        public int Start(string commandLine)
        {
            var si = new STARTUPINFO(); si.cb = Marshal.SizeOf(typeof(STARTUPINFO));
            PROCESS_INFORMATION pi;
            if (!CreateProcess(null, new System.Text.StringBuilder(commandLine), IntPtr.Zero, IntPtr.Zero, false,
                               CREATE_SUSPENDED | CREATE_NO_WINDOW, IntPtr.Zero, null, ref si, out pi))
                throw new System.ComponentModel.Win32Exception();
            try
            {
                if (!AssignProcessToJobObject(_job, pi.hProcess)) throw new System.ComponentModel.Win32Exception();
                ResumeThread(pi.hThread);
                return pi.dwProcessId;
            }
            finally { CloseHandle(pi.hThread); CloseHandle(pi.hProcess); }
        }

        /// <summary>TerminateJobObject: every process in the job (and in jobs nested in it) is killed at once.</summary>
        public void Terminate()
        {
            if (!TerminateJobObject(_job, 1)) throw new System.ComponentModel.Win32Exception();
        }

        public void Dispose()
        {
            if (_job != IntPtr.Zero) { CloseHandle(_job); _job = IntPtr.Zero; }
        }
    }
}

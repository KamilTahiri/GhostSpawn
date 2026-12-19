using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace GhostSpawn.Native;

/// <summary>Raw kernel32 Job Object imports and structures.</summary>
internal static unsafe partial class Win32JobObject
{
    public const uint JOB_OBJECT_LIMIT_DIE_ON_UNHANDLED_EXCEPTION = 0x00000400;
    public const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x00002000;
    public const uint JOB_OBJECT_QUERY = 0x0004;
    public const uint JOB_OBJECT_TERMINATE = 0x0008;

    public const int JobObjectBasicAccountingInformation = 1;
    public const int JobObjectBasicProcessIdList = 3;
    public const int JobObjectExtendedLimitInformation = 9;

    [StructLayout(LayoutKind.Sequential)]
    public struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct IO_COUNTERS
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
        public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct JOBOBJECT_BASIC_ACCOUNTING_INFORMATION
    {
        public long TotalUserTime, TotalKernelTime, ThisPeriodTotalUserTime, ThisPeriodTotalKernelTime;
        public uint TotalPageFaultCount, TotalProcesses, ActiveProcesses, TotalTerminatedProcesses;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateJobObjectW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial SafeFileHandle CreateJobObject(nint lpJobAttributes, string? lpName);

    [LibraryImport("kernel32.dll", EntryPoint = "OpenJobObjectW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial SafeFileHandle OpenJobObject(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, string lpName);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetInformationJobObject(SafeFileHandle hJob, int infoClass, void* lpInfo, uint cbInfoLength);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool QueryInformationJobObject(SafeFileHandle hJob, int infoClass, void* lpInfo, uint cbInfoLength, out uint lpReturnLength);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool AssignProcessToJobObject(SafeFileHandle hJob, nint hProcess);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool TerminateJobObject(SafeFileHandle hJob, uint uExitCode);
}

/// <summary>
/// A Job Object with KILL_ON_JOB_CLOSE: when the last handle closes (including when this process
/// dies for any reason), every process in the job is terminated by the kernel.
/// </summary>
internal sealed unsafe class JobObject : IDisposable
{
    private readonly SafeFileHandle _handle;

    private JobObject(SafeFileHandle handle) => _handle = handle;

    public nint DangerousHandle => _handle.DangerousGetHandle();

    /// <param name="name">Optional object name (e.g. Local\...), so the watchdog can open the same job.</param>
    public static JobObject CreateKillOnClose(string? name = null)
    {
        SafeFileHandle handle = Win32JobObject.CreateJobObject(0, name);
        if (handle.IsInvalid)
        {
            var ex = Win32Error.Last("CreateJobObjectW");
            handle.SetHandleAsInvalid();
            throw ex;
        }

        var info = new Win32JobObject.JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
        // DIE_ON_UNHANDLED_EXCEPTION: a crashing GUI child must not pop a WER dialog that the user
        // cannot see (WER UI may show on the hidden desktop) and that would keep the process alive.
        info.BasicLimitInformation.LimitFlags =
            Win32JobObject.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE | Win32JobObject.JOB_OBJECT_LIMIT_DIE_ON_UNHANDLED_EXCEPTION;

        if (!Win32JobObject.SetInformationJobObject(handle, Win32JobObject.JobObjectExtendedLimitInformation,
                &info, (uint)sizeof(Win32JobObject.JOBOBJECT_EXTENDED_LIMIT_INFORMATION)))
        {
            var ex = Win32Error.Last("SetInformationJobObject(JobObjectExtendedLimitInformation)");
            handle.Dispose();
            throw ex;
        }
        return new JobObject(handle);
    }

    /// <summary>Opens a named job for querying and terminating; null if it no longer exists.</summary>
    public static JobObject? Open(string name)
    {
        SafeFileHandle handle = Win32JobObject.OpenJobObject(Win32JobObject.JOB_OBJECT_QUERY | Win32JobObject.JOB_OBJECT_TERMINATE, false, name);
        if (!handle.IsInvalid) return new JobObject(handle);
        handle.SetHandleAsInvalid();
        return null;
    }

    public void Assign(nint hProcess) =>
        Win32Error.ThrowIfFalse(Win32JobObject.AssignProcessToJobObject(_handle, hProcess), "AssignProcessToJobObject");

    /// <summary>Kills every process in the job. Safe to call when the job is already empty.</summary>
    public void Terminate(uint exitCode) =>
        Win32Error.ThrowIfFalse(Win32JobObject.TerminateJobObject(_handle, exitCode), "TerminateJobObject");

    /// <summary>Processes in the job that have not exited yet.</summary>
    public uint ActiveProcesses
    {
        get
        {
            var info = new Win32JobObject.JOBOBJECT_BASIC_ACCOUNTING_INFORMATION();
            Win32Error.ThrowIfFalse(Win32JobObject.QueryInformationJobObject(_handle,
                Win32JobObject.JobObjectBasicAccountingInformation, &info,
                (uint)sizeof(Win32JobObject.JOBOBJECT_BASIC_ACCOUNTING_INFORMATION), out _),
                "QueryInformationJobObject(JobObjectBasicAccountingInformation)");
            return info.ActiveProcesses;
        }
    }

    /// <summary>PIDs of the processes currently in the job (JobObjectBasicProcessIdList).</summary>
    public uint[] ProcessIds
    {
        get
        {
            // JOBOBJECT_BASIC_PROCESS_ID_LIST: DWORD assigned, DWORD inList, ULONG_PTR ids[]
            const int capacity = 1024;
            int headerSize = 2 * sizeof(uint);
            int size = headerSize + capacity * sizeof(nuint);
            byte* buffer = stackalloc byte[size];
            if (!Win32JobObject.QueryInformationJobObject(_handle, Win32JobObject.JobObjectBasicProcessIdList, buffer, (uint)size, out _))
                throw Win32Error.Last("QueryInformationJobObject(JobObjectBasicProcessIdList)");
            uint inList = ((uint*)buffer)[1];
            var ids = new uint[inList];
            nuint* list = (nuint*)(buffer + headerSize);
            for (int i = 0; i < inList; i++) ids[i] = (uint)list[i];
            return ids;
        }
    }

    public bool IsClosed => _handle.IsClosed;

    public void Dispose() => _handle.Dispose();
}

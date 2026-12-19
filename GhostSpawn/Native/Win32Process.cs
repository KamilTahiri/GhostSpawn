using System.Runtime.InteropServices;

namespace GhostSpawn.Native;

/// <summary>Raw kernel32 process, handle and console imports.</summary>
internal static unsafe partial class Win32Process
{
    public const uint CREATE_SUSPENDED = 0x00000004;
    public const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;
    public const uint EXTENDED_STARTUPINFO_PRESENT = 0x00080000;
    public const uint DETACHED_PROCESS = 0x00000008;
    public const uint CREATE_NEW_PROCESS_GROUP = 0x00000200;
    public const uint CREATE_BREAKAWAY_FROM_JOB = 0x01000000;
    public const uint CREATE_NO_WINDOW = 0x08000000;
    public const int ERROR_ACCESS_DENIED = 5;

    public const uint SYNCHRONIZE = 0x00100000;
    public const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    public const uint STARTF_USESTDHANDLES = 0x00000100;

    public const int STD_INPUT_HANDLE = -10;
    public const int STD_OUTPUT_HANDLE = -11;
    public const int STD_ERROR_HANDLE = -12;

    public const uint DUPLICATE_SAME_ACCESS = 0x00000002;

    public static readonly nint PROC_THREAD_ATTRIBUTE_HANDLE_LIST = 0x00020002;

    public const uint INFINITE = 0xFFFFFFFF;
    public const uint WAIT_OBJECT_0 = 0x00000000;
    public const uint WAIT_TIMEOUT = 0x00000102;
    public const uint WAIT_FAILED = 0xFFFFFFFF;

    public const uint CTRL_C_EVENT = 0;
    public const uint CTRL_BREAK_EVENT = 1;
    public const uint CTRL_CLOSE_EVENT = 2;
    public const uint CTRL_LOGOFF_EVENT = 5;
    public const uint CTRL_SHUTDOWN_EVENT = 6;

    [StructLayout(LayoutKind.Sequential)]
    public struct STARTUPINFOW
    {
        public uint cb;
        public nint lpReserved;
        public nint lpDesktop;
        public nint lpTitle;
        public uint dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public ushort wShowWindow, cbReserved2;
        public nint lpReserved2;
        public nint hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct STARTUPINFOEXW
    {
        public STARTUPINFOW StartupInfo;
        public nint lpAttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct PROCESS_INFORMATION
    {
        public nint hProcess, hThread;
        public uint dwProcessId, dwThreadId;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateProcessW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool CreateProcess(
        char* lpApplicationName, char* lpCommandLine, nint lpProcessAttributes, nint lpThreadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool bInheritHandles, uint dwCreationFlags, nint lpEnvironment,
        char* lpCurrentDirectory, STARTUPINFOEXW* lpStartupInfo, PROCESS_INFORMATION* lpProcessInformation);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool InitializeProcThreadAttributeList(nint lpAttributeList, int dwAttributeCount, uint dwFlags, ref nuint lpSize);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool UpdateProcThreadAttribute(nint lpAttributeList, uint dwFlags, nint attribute, void* lpValue, nuint cbSize, nint lpPreviousValue, nint lpReturnSize);

    [LibraryImport("kernel32.dll")]
    public static partial void DeleteProcThreadAttributeList(nint lpAttributeList);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial nint OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

    [LibraryImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool QueryFullProcessImageName(nint hProcess, uint dwFlags, char* lpExeName, ref uint lpdwSize);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool IsProcessInJob(nint processHandle, nint jobHandle, [MarshalAs(UnmanagedType.Bool)] out bool result);

    /// <summary>Full Win32 path of a process's image, or null if it cannot be read.</summary>
    public static string? ImagePath(nint hProcess)
    {
        char* buffer = stackalloc char[1024];
        uint size = 1024;
        return QueryFullProcessImageName(hProcess, 0, buffer, ref size) ? new string(buffer, 0, (int)size) : null;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial uint ResumeThread(nint hThread);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool TerminateProcess(nint hProcess, uint uExitCode);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetExitCodeProcess(nint hProcess, out uint lpExitCode);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial uint WaitForSingleObject(nint hHandle, uint dwMilliseconds);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial uint WaitForMultipleObjects(uint nCount, nint* lpHandles, [MarshalAs(UnmanagedType.Bool)] bool bWaitAll, uint dwMilliseconds);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial nint GetStdHandle(int nStdHandle);

    [LibraryImport("kernel32.dll")]
    public static partial nint GetCurrentProcess();

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool DuplicateHandle(nint hSourceProcessHandle, nint hSourceHandle, nint hTargetProcessHandle,
        out nint lpTargetHandle, uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwOptions);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool CloseHandle(nint hObject);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetConsoleCtrlHandler(delegate* unmanaged<uint, int> handlerRoutine, [MarshalAs(UnmanagedType.Bool)] bool add);
}

/// <summary>A process created suspended. Owns the process handle; the thread handle is closed on Resume.</summary>
internal sealed unsafe class SuspendedProcess : IDisposable
{
    private nint _hThread;

    public nint ProcessHandle { get; private set; }
    public uint ProcessId { get; }

    private SuspendedProcess(in Win32Process.PROCESS_INFORMATION pi)
    {
        ProcessHandle = pi.hProcess;
        _hThread = pi.hThread;
        ProcessId = pi.dwProcessId;
    }

    /// <summary>
    /// CreateProcessW(CREATE_SUSPENDED) on <paramref name="desktop"/> with this console's stdin/stdout/stderr.
    /// Only the three standard handles are inherited (PROC_THREAD_ATTRIBUTE_HANDLE_LIST), so no other
    /// inheritable handle of this process leaks into the child tree.
    /// </summary>
    public static SuspendedProcess Start(string? applicationName, string commandLine, string desktop, Action<string>? log)
    {
        // Inheritable duplicates of our std handles. Duplicating (instead of flipping HANDLE_FLAG_INHERIT
        // on the originals) leaves our own handles untouched, and gives three distinct values even when
        // stdout and stderr are the same object (the handle list rejects duplicates).
        nint stdIn = DuplicateInheritable(Win32Process.STD_INPUT_HANDLE, "stdin", log);
        nint stdOut = DuplicateInheritable(Win32Process.STD_OUTPUT_HANDLE, "stdout", log);
        nint stdErr = DuplicateInheritable(Win32Process.STD_ERROR_HANDLE, "stderr", log);
        nint* inherit = stackalloc nint[3];
        int inheritCount = 0;
        foreach (nint h in new[] { stdIn, stdOut, stdErr })
            if (h != 0) inherit[inheritCount++] = h;

        nint attrList = 0;
        nint desktopPtr = Marshal.StringToHGlobalUni(desktop);
        // CreateProcessW may write to lpCommandLine, so it must be a mutable, NUL-terminated buffer.
        char[] cmdBuffer = new char[commandLine.Length + 1];
        commandLine.CopyTo(0, cmdBuffer, 0, commandLine.Length);
        try
        {
            if (inheritCount > 0)
            {
                nuint size = 0;
                Win32Process.InitializeProcThreadAttributeList(0, 1, 0, ref size); // size query: fails by design
                attrList = Marshal.AllocHGlobal((nint)size);
                Win32Error.ThrowIfFalse(Win32Process.InitializeProcThreadAttributeList(attrList, 1, 0, ref size),
                    "InitializeProcThreadAttributeList");
                if (!Win32Process.UpdateProcThreadAttribute(attrList, 0, Win32Process.PROC_THREAD_ATTRIBUTE_HANDLE_LIST,
                        inherit, (nuint)(inheritCount * sizeof(nint)), 0, 0))
                {
                    var ex = Win32Error.Last("UpdateProcThreadAttribute(PROC_THREAD_ATTRIBUTE_HANDLE_LIST)");
                    Win32Process.DeleteProcThreadAttributeList(attrList);
                    Marshal.FreeHGlobal(attrList);
                    attrList = 0;
                    throw ex;
                }
            }

            var si = new Win32Process.STARTUPINFOEXW();
            si.StartupInfo.cb = (uint)sizeof(Win32Process.STARTUPINFOEXW);
            si.StartupInfo.lpDesktop = desktopPtr;
            si.StartupInfo.dwFlags = Win32Process.STARTF_USESTDHANDLES;
            si.StartupInfo.hStdInput = stdIn;
            si.StartupInfo.hStdOutput = stdOut;
            si.StartupInfo.hStdError = stdErr;
            si.lpAttributeList = attrList;

            uint flags = Win32Process.CREATE_SUSPENDED | Win32Process.CREATE_UNICODE_ENVIRONMENT;
            if (attrList != 0) flags |= Win32Process.EXTENDED_STARTUPINFO_PRESENT;

            var pi = new Win32Process.PROCESS_INFORMATION();
            bool ok;
            fixed (char* app = applicationName)
            fixed (char* cmd = cmdBuffer)
            {
                ok = Win32Process.CreateProcess(app, cmd, 0, 0, bInheritHandles: inheritCount > 0, flags, 0, null, &si, &pi);
            }
            if (!ok) throw Win32Error.Last($"CreateProcessW({applicationName ?? "<search>"}, \"{commandLine}\")");

            log?.Invoke($"CreateProcessW -> pid {pi.dwProcessId} (suspended), lpDesktop=\"{desktop}\", " +
                        $"STARTF_USESTDHANDLES with {inheritCount} inherited std handle(s)");
            return new SuspendedProcess(pi);
        }
        finally
        {
            if (attrList != 0)
            {
                Win32Process.DeleteProcThreadAttributeList(attrList);
                Marshal.FreeHGlobal(attrList);
            }
            Marshal.FreeHGlobal(desktopPtr);
            // The child has its own copies now (or creation failed); ours are no longer needed.
            for (int i = 0; i < inheritCount; i++) Win32Process.CloseHandle(inherit[i]);
        }
    }

    private static nint DuplicateInheritable(int which, string label, Action<string>? log)
    {
        nint h = Win32Process.GetStdHandle(which);
        if (h == 0 || h == -1)
        {
            log?.Invoke($"{label}: no standard handle, child gets none");
            return 0;
        }
        nint self = Win32Process.GetCurrentProcess();
        if (!Win32Process.DuplicateHandle(self, h, self, out nint dup, 0, bInheritHandle: true, Win32Process.DUPLICATE_SAME_ACCESS))
            throw Win32Error.Last($"DuplicateHandle({label})");
        return dup;
    }

    public void Resume()
    {
        if (Win32Process.ResumeThread(_hThread) == 0xFFFFFFFF) throw Win32Error.Last("ResumeThread");
        Win32Process.CloseHandle(_hThread);
        _hThread = 0;
    }

    public void Kill(uint exitCode) => Win32Process.TerminateProcess(ProcessHandle, exitCode);

    public uint ExitCode
    {
        get
        {
            Win32Error.ThrowIfFalse(Win32Process.GetExitCodeProcess(ProcessHandle, out uint code), "GetExitCodeProcess");
            return code;
        }
    }

    public void Dispose()
    {
        if (_hThread != 0) { Win32Process.CloseHandle(_hThread); _hThread = 0; }
        if (ProcessHandle != 0) { Win32Process.CloseHandle(ProcessHandle); ProcessHandle = 0; }
    }
}

internal static unsafe class DetachedProcess
{
    /// <summary>
    /// Starts a process with no console, no inherited handles (so it never holds our caller's stdout pipe
    /// open), in the system directory (so it never locks the caller's working folder), and outside any job
    /// this process is in (CREATE_BREAKAWAY_FROM_JOB), so killing us or our job does not kill it. Where the
    /// job forbids breakaway, it is started inside that job instead. Returns the pid.
    /// </summary>
    /// <param name="desktop">Desktop to start it on (e.g. WinSta0\Default); null: the caller's.</param>
    public static uint Start(string exe, string commandLine, out bool brokeAway, string? desktop = null)
    {
        char[] cmd = new char[commandLine.Length + 1];
        commandLine.CopyTo(0, cmd, 0, commandLine.Length);
        string dir = Environment.SystemDirectory;
        uint baseFlags = Win32Process.DETACHED_PROCESS | Win32Process.CREATE_NO_WINDOW | Win32Process.CREATE_NEW_PROCESS_GROUP;
        foreach (bool breakaway in new[] { true, false })
        {
            var si = new Win32Process.STARTUPINFOEXW();
            si.StartupInfo.cb = (uint)sizeof(Win32Process.STARTUPINFOW);
            var pi = new Win32Process.PROCESS_INFORMATION();
            uint flags = baseFlags | (breakaway ? Win32Process.CREATE_BREAKAWAY_FROM_JOB : 0);
            bool ok;
            fixed (char* app = exe)
            fixed (char* c = cmd)
            fixed (char* d = dir)
            fixed (char* desk = desktop)
            {
                si.StartupInfo.lpDesktop = (nint)desk;
                ok = Win32Process.CreateProcess(app, c, 0, 0, bInheritHandles: false, flags, 0, d, &si, &pi);
            }
            if (ok)
            {
                Win32Process.CloseHandle(pi.hThread);
                Win32Process.CloseHandle(pi.hProcess);
                brokeAway = breakaway;
                return pi.dwProcessId;
            }
            if (!breakaway || Marshal.GetLastPInvokeError() != Win32Process.ERROR_ACCESS_DENIED)
                throw Win32Error.Last($"CreateProcessW({exe})");
        }
        throw new InvalidOperationException("unreachable");
    }
}

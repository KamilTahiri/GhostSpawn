using System.Runtime.InteropServices;

namespace GhostSpawn.Native;

/// <summary>Raw process, handle and console imports.</summary>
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
    public const uint PROCESS_CREATE_PROCESS = 0x0080;

    public const uint STARTF_USESTDHANDLES = 0x00000100;

    public const int STD_INPUT_HANDLE = -10;
    public const int STD_OUTPUT_HANDLE = -11;
    public const int STD_ERROR_HANDLE = -12;

    public const uint DUPLICATE_SAME_ACCESS = 0x00000002;

    public static readonly nint PROC_THREAD_ATTRIBUTE_HANDLE_LIST = 0x00020002;
    public static readonly nint PROC_THREAD_ATTRIBUTE_PARENT_PROCESS = 0x00020000;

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
    public static partial char* GetEnvironmentStringsW();

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool FreeEnvironmentStringsW(char* block);

    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    public static partial char** CommandLineToArgvW(string commandLine, out int count);

    [LibraryImport("kernel32.dll")]
    public static partial nint LocalFree(nint memory);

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

    /// <summary>Times are UTC FILETIMEs; <paramref name="exit"/> means nothing while the process runs.</summary>
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetProcessTimes(nint hProcess, out long creation, out long exit, out long kernel, out long user);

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
    public static SuspendedProcess Start(string? applicationName, string commandLine, string desktop,
        string? environment, Action<string>? log)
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
            fixed (char* env = environment) // null keeps normal inheritance
            {
                ok = Win32Process.CreateProcess(app, cmd, 0, 0, bInheritHandles: inheritCount > 0, flags, (nint)env, null, &si, &pi);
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

/// <summary>Where <see cref="DetachedProcess"/> could start a process, best first.</summary>
internal enum DetachedPlacement { OutsideJob, UnderExplorer, CallersJob }

/// <summary>When <see cref="DetachedProcess.StartOrphan"/> may make the user's Explorer the parent: never, only where the caller's
/// job forbids breakaway, or as the first choice (to leave the caller's app container).</summary>
internal enum ExplorerParent { Never, Fallback, First }

internal static unsafe class DetachedProcess
{
    /// <summary>First argument of the stub <see cref="StartOrphan"/> uses; the rest is the command line to start.</summary>
    public const string StubSwitch = "--start-detached";

    /// <summary>
    /// Starts a process with no console, no inherited handles (so it never holds our caller's stdout pipe
    /// open), in the system directory (so it never locks the caller's working folder), and outside any job
    /// this process is in (CREATE_BREAKAWAY_FROM_JOB), so killing us or our job does not kill it. Where the
    /// job forbids breakaway, it is started inside that job instead. Returns the pid.
    /// </summary>
    /// <param name="desktop">Desktop to start it on (e.g. WinSta0\Default); null: the caller's.</param>
    public static uint Start(string exe, string commandLine, out DetachedPlacement placement, string? desktop = null)
    {
        placement = DetachedPlacement.OutsideJob;
        uint pid = Create(exe, commandLine, desktop, Win32Process.CREATE_BREAKAWAY_FROM_JOB, 0);
        if (pid == 0 && Marshal.GetLastPInvokeError() == Win32Process.ERROR_ACCESS_DENIED)
        {
            placement = DetachedPlacement.CallersJob;
            pid = Create(exe, commandLine, desktop, 0, 0);
        }
        return pid != 0 ? pid : throw Win32Error.Last($"CreateProcessW({exe})");
    }

    /// <summary>
    /// Starts this exe with <paramref name="arguments"/> so that it also survives a kill of our process tree by parent pid
    /// (taskkill /T): leaving the job does not change the parent. A stub (this exe with <see cref="StubSwitch"/>) breaks
    /// away, starts the process and exits, so nothing links the process to us any more.
    ///
    /// With <paramref name="explorer"/> it can be started as a child of the user's Explorer instead. That leaves the job too,
    /// but choosing another parent is what some security products look for, so it is used only where the job forbids
    /// breakaway, or where the process must leave a packaged (MSIX) caller's container: under Explorer it sees the real HKCU,
    /// not the package's private copy.
    /// </summary>
    public static uint StartOrphan(string exe, string arguments, ExplorerParent explorer, out DetachedPlacement placement)
    {
        string direct = $"{CommandLineBuilder.Quote(exe)} {arguments}", viaStub = $"{CommandLineBuilder.Quote(exe)} {StubSwitch} {arguments}";
        if (explorer == ExplorerParent.First && TryStartUnderExplorer(exe, direct, null) is { } outside)
        {
            placement = DetachedPlacement.UnderExplorer;
            return outside;
        }
        placement = DetachedPlacement.OutsideJob;
        uint stub = Create(exe, viaStub, null, Win32Process.CREATE_BREAKAWAY_FROM_JOB, 0, out nint process);
        if (stub == 0 && Marshal.GetLastPInvokeError() == Win32Process.ERROR_ACCESS_DENIED)
        {
            if (explorer == ExplorerParent.Fallback && TryStartUnderExplorer(exe, direct, null) is { } child)
            {
                placement = DetachedPlacement.UnderExplorer;
                return child;
            }
            placement = DetachedPlacement.CallersJob;
            stub = Create(exe, viaStub, null, 0, 0, out process);
        }
        if (stub == 0) throw Win32Error.Last($"CreateProcessW({exe})");
        try
        {
            if (Win32Process.WaitForSingleObject(process, 10_000) != Win32Process.WAIT_OBJECT_0) throw new TimeoutException("the launcher stub did not finish within 10 s");
            Win32Error.ThrowIfFalse(Win32Process.GetExitCodeProcess(process, out uint pid), "GetExitCodeProcess");
            return pid != 0 ? pid : throw new InvalidOperationException("the launcher stub could not start the process");
        }
        finally { Win32Process.CloseHandle(process); }
    }

    /// <summary>The stub's side of <see cref="StartOrphan"/>: the exit code is the pid of the started process, 0 if that failed.</summary>
    public static int RunStub(IEnumerable<string> arguments)
    {
        string exe = Environment.ProcessPath!;
        return unchecked((int)Create(exe, string.Join(' ', arguments.Prepend(exe).Select(CommandLineBuilder.Quote)), null, 0, 0));
    }

    /// <summary>
    /// Null if there is no Explorer in this session we may use. Not used when elevated: the child gets Explorer's
    /// token, and without elevation it could not open this process or its job.
    /// </summary>
    private static uint? TryStartUnderExplorer(string exe, string commandLine, string? desktop)
    {
        if (Environment.IsPrivilegedProcess) return null;
        string shell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        int session;
        using (var self = System.Diagnostics.Process.GetCurrentProcess()) session = self.SessionId;
        uint started = 0;
        foreach (var p in System.Diagnostics.Process.GetProcessesByName("explorer"))
        {
            using (p)
            {
                if (started != 0 || p.SessionId != session) continue;
                nint parent = Win32Process.OpenProcess(Win32Process.PROCESS_CREATE_PROCESS | Win32Process.PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)p.Id);
                if (parent == 0) continue; // another user's, or we run with fewer rights
                try
                {
                    if (string.Equals(Win32Process.ImagePath(parent), shell, StringComparison.OrdinalIgnoreCase))
                        started = Create(exe, commandLine, desktop, 0, parent);
                }
                finally { Win32Process.CloseHandle(parent); }
            }
        }
        return started != 0 ? started : null;
    }

    /// <summary>CreateProcessW; returns the pid, or 0 with the error in Marshal.GetLastPInvokeError.</summary>
    /// <param name="parent">Handle of the process to use as the parent; 0: this process.</param>
    private static uint Create(string exe, string commandLine, string? desktop, uint extraFlags, nint parent)
    {
        uint pid = Create(exe, commandLine, desktop, extraFlags, parent, out nint process);
        if (pid != 0) Win32Process.CloseHandle(process);
        return pid;
    }

    /// <param name="process">The new process's handle, to be closed by the caller; 0 on failure.</param>
    private static uint Create(string exe, string commandLine, string? desktop, uint extraFlags, nint parent, out nint process)
    {
        process = 0;
        char[] cmd = new char[commandLine.Length + 1];
        commandLine.CopyTo(0, cmd, 0, commandLine.Length);
        string dir = Environment.SystemDirectory;
        uint flags = Win32Process.DETACHED_PROCESS | Win32Process.CREATE_NO_WINDOW | Win32Process.CREATE_NEW_PROCESS_GROUP | extraFlags;
        var si = new Win32Process.STARTUPINFOEXW();
        si.StartupInfo.cb = (uint)sizeof(Win32Process.STARTUPINFOW);
        nint attrList = 0;
        try
        {
            if (parent != 0)
            {
                nuint size = 0;
                Win32Process.InitializeProcThreadAttributeList(0, 1, 0, ref size); // size query: fails by design
                nint buffer = Marshal.AllocHGlobal((nint)size);
                if (!Win32Process.InitializeProcThreadAttributeList(buffer, 1, 0, ref size)) { Marshal.FreeHGlobal(buffer); return 0; }
                attrList = buffer;
                if (!Win32Process.UpdateProcThreadAttribute(attrList, 0, Win32Process.PROC_THREAD_ATTRIBUTE_PARENT_PROCESS, &parent, (nuint)sizeof(nint), 0, 0))
                    return 0;
                si.StartupInfo.cb = (uint)sizeof(Win32Process.STARTUPINFOEXW);
                si.lpAttributeList = attrList;
                flags |= Win32Process.EXTENDED_STARTUPINFO_PRESENT;
            }
            var pi = new Win32Process.PROCESS_INFORMATION();
            fixed (char* app = exe)
            fixed (char* c = cmd)
            fixed (char* d = dir)
            fixed (char* desk = desktop)
            {
                si.StartupInfo.lpDesktop = (nint)desk;
                if (!Win32Process.CreateProcess(app, c, 0, 0, bInheritHandles: false, flags, 0, d, &si, &pi)) return 0;
            }
            Win32Process.CloseHandle(pi.hThread);
            process = pi.hProcess;
            return pi.dwProcessId;
        }
        finally
        {
            if (attrList != 0)
            {
                Win32Process.DeleteProcThreadAttributeList(attrList);
                Marshal.FreeHGlobal(attrList);
            }
        }
    }
}

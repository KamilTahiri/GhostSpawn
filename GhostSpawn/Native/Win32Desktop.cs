using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace GhostSpawn.Native;

/// <summary>Raw user32 desktop / window-station imports.</summary>
internal static unsafe partial class Win32Desktop
{
    public const uint GENERIC_ALL = 0x10000000;
    public const int UOI_NAME = 2;

    [LibraryImport("user32.dll", EntryPoint = "CreateDesktopW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial SafeDesktopHandle CreateDesktop(
        string lpszDesktop, nint lpszDevice, nint pDevmode, uint dwFlags, uint dwDesiredAccess, nint lpsa);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool CloseDesktop(nint hDesktop);

    /// <summary>Returns a pseudo-like handle that must NOT be closed.</summary>
    [LibraryImport("user32.dll", SetLastError = true)]
    public static partial nint GetProcessWindowStation();

    [LibraryImport("user32.dll", EntryPoint = "GetUserObjectInformationW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetUserObjectInformation(nint hObj, int nIndex, void* pvInfo, uint nLength, out uint lpnLengthNeeded);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool EnumDesktopWindows(SafeDesktopHandle hDesktop, delegate* unmanaged<nint, nint, int> lpfn, nint lParam);

    [LibraryImport("user32.dll", EntryPoint = "GetWindowTextW", SetLastError = true)]
    public static partial int GetWindowText(nint hWnd, char* lpString, int nMaxCount);

    [LibraryImport("user32.dll", EntryPoint = "GetClassNameW", SetLastError = true)]
    public static partial int GetClassName(nint hWnd, char* lpClassName, int nMaxCount);

    [LibraryImport("user32.dll")]
    public static partial uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool IsWindowVisible(nint hWnd);
}

internal sealed class SafeDesktopHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    public SafeDesktopHandle() : base(ownsHandle: true) { }
    protected override bool ReleaseHandle() => Win32Desktop.CloseDesktop(handle);
}

internal readonly record struct DesktopWindow(nint Handle, uint ProcessId, string ClassName, string Title, bool Visible);

/// <summary>An isolated desktop in the caller's window station. Dispose closes the handle.</summary>
internal sealed unsafe class HiddenDesktop : IDisposable
{
    private readonly SafeDesktopHandle _handle;

    /// <summary>Short name, e.g. <c>GhostSpawn_1234</c>.</summary>
    public string Name { get; }

    /// <summary>Value for STARTUPINFO.lpDesktop, e.g. <c>WinSta0\GhostSpawn_1234</c>.</summary>
    public string FullName { get; }

    private HiddenDesktop(SafeDesktopHandle handle, string name, string windowStation)
    {
        _handle = handle;
        Name = name;
        FullName = $"{windowStation}\\{name}";
    }

    /// <summary>
    /// Creates (or opens, if a desktop with this name already exists in the window station) a desktop.
    /// A new desktop is never switched to, so it is invisible and never receives input.
    /// </summary>
    public static HiddenDesktop Create(string name)
    {
        if (name.Length == 0 || name.Contains('\\'))
            throw new ArgumentException($"Invalid desktop name '{name}': must be non-empty and contain no backslash.");

        string winsta = GetWindowStationName();
        SafeDesktopHandle handle = Win32Desktop.CreateDesktop(name, 0, 0, 0, Win32Desktop.GENERIC_ALL, 0);
        if (handle.IsInvalid)
        {
            var ex = Win32Error.Last($"CreateDesktopW(\"{name}\")");
            handle.SetHandleAsInvalid();
            throw ex;
        }
        return new HiddenDesktop(handle, name, winsta);
    }

    public nint DangerousHandle => _handle.DangerousGetHandle();

    /// <summary>Name of the window station this process is connected to (normally <c>WinSta0</c>).</summary>
    public static string GetWindowStationName()
    {
        nint winsta = Win32Desktop.GetProcessWindowStation();
        if (winsta == 0) throw Win32Error.Last("GetProcessWindowStation");

        char* buffer = stackalloc char[256];
        if (!Win32Desktop.GetUserObjectInformation(winsta, Win32Desktop.UOI_NAME, buffer, 256 * sizeof(char), out _))
            throw Win32Error.Last("GetUserObjectInformationW(UOI_NAME)");
        return new string(buffer);
    }

    /// <summary>Top-level windows currently living on this desktop.</summary>
    public List<DesktopWindow> EnumerateWindows()
    {
        var windows = new List<DesktopWindow>();
        GCHandle gc = GCHandle.Alloc(windows);
        try
        {
            // Returns FALSE with error 0 when the desktop simply has no windows.
            if (!Win32Desktop.EnumDesktopWindows(_handle, &EnumCallback, GCHandle.ToIntPtr(gc))
                && Marshal.GetLastWin32Error() != 0)
                throw Win32Error.Last("EnumDesktopWindows");
        }
        finally
        {
            gc.Free();
        }
        return windows;
    }

    [UnmanagedCallersOnly]
    private static int EnumCallback(nint hWnd, nint lParam)
    {
        var list = (List<DesktopWindow>)GCHandle.FromIntPtr(lParam).Target!;
        char* title = stackalloc char[256];
        char* cls = stackalloc char[256];
        int titleLen = Win32Desktop.GetWindowText(hWnd, title, 256);
        int clsLen = Win32Desktop.GetClassName(hWnd, cls, 256);
        Win32Desktop.GetWindowThreadProcessId(hWnd, out uint pid);
        list.Add(new DesktopWindow(hWnd, pid, new string(cls, 0, Math.Max(clsLen, 0)),
            new string(title, 0, Math.Max(titleLen, 0)), Win32Desktop.IsWindowVisible(hWnd)));
        return 1; // continue
    }

    public void Dispose() => _handle.Dispose();

    /// <summary>Closes the desktop handle and reports whether CloseDesktop succeeded.</summary>
    public bool Close(out int error)
    {
        error = 0;
        if (_handle.IsClosed) return true;
        nint raw = _handle.DangerousGetHandle();
        _handle.SetHandleAsInvalid(); // we close it ourselves so we can see the result
        bool ok = Win32Desktop.CloseDesktop(raw);
        if (!ok) error = Marshal.GetLastWin32Error();
        return ok;
    }
}

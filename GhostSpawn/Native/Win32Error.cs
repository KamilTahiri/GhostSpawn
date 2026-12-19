using System.ComponentModel;
using System.Runtime.InteropServices;

namespace GhostSpawn.Native;

internal static class Win32Error
{
    /// <summary>
    /// Builds a descriptive exception from the calling thread's last Win32 error.
    /// Call it immediately after the failing P/Invoke (all imports use SetLastError = true).
    /// </summary>
    public static Win32Exception Last(string api)
    {
        int code = Marshal.GetLastWin32Error();
        string message = new Win32Exception(code).Message;
        return new Win32Exception(code, $"{api} failed: {message} (error {code}, 0x{code:X8})");
    }

    public static void ThrowIfFalse(bool ok, string api)
    {
        if (!ok) throw Last(api);
    }
}

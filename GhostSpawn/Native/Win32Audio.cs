using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace GhostSpawn.Native;

// Windows Core Audio (MMDevice + WASAPI session) interfaces, declared with the COM source generator
// so they work in a trimmed single-file build (classic [ComImport] interop is disabled by trimming).
// Every vtable slot is declared in order; slots ghostspawn never calls use placeholder signatures.

internal static partial class Win32Audio
{
    public static readonly Guid CLSID_MMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    public const int eRender = 0;
    public const uint DEVICE_STATE_ACTIVE = 0x1;
    public const uint CLSCTX_ALL = 0x17;
    public const uint COINIT_MULTITHREADED = 0x0;
    public const int S_OK = 0;

    [LibraryImport("ole32.dll")]
    public static partial int CoInitializeEx(nint pvReserved, uint dwCoInit);

    [LibraryImport("ole32.dll")]
    public static partial void CoUninitialize();

    [LibraryImport("ole32.dll")]
    public static partial int CoCreateInstance(in Guid rclsid, nint pUnkOuter, uint dwClsContext, in Guid riid, out nint ppv);

    public static readonly StrategyBasedComWrappers Wrappers = new();

    /// <summary>Wraps a raw interface pointer (and releases the caller's reference).</summary>
    public static T Wrap<T>(nint ptr) where T : class
    {
        try { return (T)Wrappers.GetOrCreateObjectForComInstance(ptr, CreateObjectFlags.UniqueInstance); }
        finally { Marshal.Release(ptr); }
    }

    /// <summary>Wraps a borrowed interface pointer (callback argument): the wrapper takes its own reference.</summary>
    public static T WrapBorrowed<T>(nint ptr) where T : class =>
        (T)Wrappers.GetOrCreateObjectForComInstance(ptr, CreateObjectFlags.UniqueInstance);

    /// <summary>Reads and frees a CoTaskMem-allocated LPWSTR.</summary>
    public static string? TakeString(nint p)
    {
        if (p == 0) return null;
        try { return Marshal.PtrToStringUni(p); }
        finally { Marshal.FreeCoTaskMem(p); }
    }
}

[GeneratedComInterface, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
internal partial interface IMMDeviceEnumerator
{
    [PreserveSig] int EnumAudioEndpoints(int dataFlow, uint stateMask, out IMMDeviceCollection devices);
    [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out nint endpoint);
    [PreserveSig] int GetDevice(nint id, out nint device);
    [PreserveSig] int RegisterEndpointNotificationCallback(nint client);
    [PreserveSig] int UnregisterEndpointNotificationCallback(nint client);
}

[GeneratedComInterface, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E")]
internal partial interface IMMDeviceCollection
{
    [PreserveSig] int GetCount(out uint count);
    [PreserveSig] int Item(uint index, out IMMDevice device);
}

[GeneratedComInterface, Guid("D666063F-1587-4E43-81F1-B948E807363F")]
internal partial interface IMMDevice
{
    [PreserveSig] int Activate(in Guid iid, uint clsCtx, nint activationParams, out nint iface);
    [PreserveSig] int OpenPropertyStore(uint access, out nint store);
    [PreserveSig] int GetId(out nint id);
    [PreserveSig] int GetState(out uint state);
}

[GeneratedComInterface, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F")]
internal partial interface IAudioSessionManager2
{
    // IAudioSessionManager
    [PreserveSig] int GetAudioSessionControl(nint sessionGuid, uint flags, out nint control);
    [PreserveSig] int GetSimpleAudioVolume(nint sessionGuid, uint flags, out nint volume);
    // IAudioSessionManager2
    [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator sessions);
    [PreserveSig] int RegisterSessionNotification(nint notification);
    [PreserveSig] int UnregisterSessionNotification(nint notification);
    [PreserveSig] int RegisterDuckNotification(nint sessionId, nint notification);
    [PreserveSig] int UnregisterDuckNotification(nint notification);
}

[GeneratedComInterface, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8")]
internal partial interface IAudioSessionEnumerator
{
    [PreserveSig] int GetCount(out int count);
    [PreserveSig] int GetSession(int index, out IAudioSessionControl2 session);
}

[GeneratedComInterface, Guid("bfb7ff88-7239-4fc9-8fa2-07c950be9c6d")]
internal partial interface IAudioSessionControl2
{
    // IAudioSessionControl
    [PreserveSig] int GetState(out int state);
    [PreserveSig] int GetDisplayName(out nint name);
    [PreserveSig] int SetDisplayName(nint name, nint eventContext);
    [PreserveSig] int GetIconPath(out nint path);
    [PreserveSig] int SetIconPath(nint path, nint eventContext);
    [PreserveSig] int GetGroupingParam(out Guid grouping);
    [PreserveSig] int SetGroupingParam(nint grouping, nint eventContext);
    [PreserveSig] int RegisterAudioSessionNotification(nint events);
    [PreserveSig] int UnregisterAudioSessionNotification(nint events);
    // IAudioSessionControl2
    [PreserveSig] int GetSessionIdentifier(out nint id);
    [PreserveSig] int GetSessionInstanceIdentifier(out nint id);
    [PreserveSig] int GetProcessId(out uint pid);
    /// <summary>S_OK (0) = the shared System Sounds session, S_FALSE (1) = not.</summary>
    [PreserveSig] int IsSystemSoundsSession();
    [PreserveSig] int SetDuckingPreference(int optOut);
}

/// <summary>
/// Callback the session manager invokes when any process creates a new audio session on that endpoint.
/// Implemented by ghostspawn (see AudioMuter.SessionCreatedSink); <paramref name="newSession"/> is a borrowed
/// IAudioSessionControl pointer.
/// </summary>
[GeneratedComInterface, Guid("641DD20B-4D41-49CC-ABA3-174B9477BB08")]
internal partial interface IAudioSessionNotification
{
    [PreserveSig] int OnSessionCreated(nint newSession);
}

[StructLayout(LayoutKind.Sequential)]
internal struct PROPERTYKEY
{
    public Guid fmtid;
    public uint pid;
}

/// <summary>
/// Callback the device enumerator invokes when an endpoint is added, removed, enabled/disabled/unplugged or becomes the
/// default for a role. Implemented by ghostspawn (see AudioMuter.DeviceSink). The id strings are borrowed.
/// </summary>
[GeneratedComInterface, Guid("7991EEC9-7E89-4D85-8390-6C703CEC60C0")]
internal partial interface IMMNotificationClient
{
    [PreserveSig] int OnDeviceStateChanged(nint deviceId, uint newState);
    [PreserveSig] int OnDeviceAdded(nint deviceId);
    [PreserveSig] int OnDeviceRemoved(nint deviceId);
    [PreserveSig] int OnDefaultDeviceChanged(int flow, int role, nint defaultDeviceId);
    [PreserveSig] int OnPropertyValueChanged(nint deviceId, PROPERTYKEY key);
}

[GeneratedComInterface, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8")]
internal partial interface ISimpleAudioVolume
{
    [PreserveSig] int SetMasterVolume(float level, in Guid eventContext);
    [PreserveSig] int GetMasterVolume(out float level);
    [PreserveSig] int SetMute(int mute, in Guid eventContext);
    [PreserveSig] int GetMute(out int mute);
}

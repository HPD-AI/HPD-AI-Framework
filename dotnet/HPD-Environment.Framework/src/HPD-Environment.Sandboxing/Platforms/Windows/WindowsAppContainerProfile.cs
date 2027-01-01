namespace HPD.Environment.Sandboxing.Platforms.Windows;

using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;

[SupportedOSPlatform("windows")]
internal sealed partial class WindowsAppContainerProfile : IDisposable
{
    private readonly string _name = $"HPD.Sandbox.{Guid.NewGuid():N}";
    private readonly WindowsLaunchSecurity.SecurityIdentifierHandle _capability = new(WindowsSandboxCapability.Value);
    private readonly WindowsLaunchSecurity.SecurityIdentifierHandle _userCapability = new(WindowsSandboxCapability.ValueOfThisUser);
    private IntPtr _sid;

    public WindowsAppContainerProfile()
    {
        Marshal.ThrowExceptionForHR(CreateAppContainerProfile(_name, _name, _name, IntPtr.Zero, 0, out _sid));
    }

    /// <summary>By which Windows names its folders.</summary>
    public string Name => _name;

    internal IntPtr SidPointer => _sid != IntPtr.Zero ? _sid : throw new ObjectDisposedException(nameof(WindowsAppContainerProfile));
    /// <summary><see cref="WindowsSandboxCapability"/>, as long as the profile.</summary>
    internal IntPtr CapabilityPointer => _sid != IntPtr.Zero ? _capability.DangerousGetHandle() : throw new ObjectDisposedException(nameof(WindowsAppContainerProfile));

    /// <summary><see cref="WindowsSandboxCapability.OfThisUser"/>, as long as the profile.</summary>
    internal IntPtr UserCapabilityPointer => _sid != IntPtr.Zero ? _userCapability.DangerousGetHandle() : throw new ObjectDisposedException(nameof(WindowsAppContainerProfile));

    public SecurityIdentifier Sid => new(SidPointer);

    public void Dispose()
    {
        if (_sid == IntPtr.Zero)
            return;

        Marshal.ThrowExceptionForHR(DeleteAppContainerProfile(_name));
        FreeSid(_sid);
        _sid = IntPtr.Zero;
        _capability.Dispose();
        _userCapability.Dispose();
    }

    [LibraryImport("userenv.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int CreateAppContainerProfile(string name, string display, string description,
        IntPtr capabilities, uint count, out IntPtr sid);

    [LibraryImport("userenv.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int DeleteAppContainerProfile(string name);

    [LibraryImport("advapi32.dll")]
    private static partial IntPtr FreeSid(IntPtr sid);
}

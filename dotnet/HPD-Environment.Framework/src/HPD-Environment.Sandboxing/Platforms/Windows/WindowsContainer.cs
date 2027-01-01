namespace HPD.Environment.Sandboxing.Platforms.Windows;

using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

/// <summary>
/// A container of Windows 11: processes that are started in it see the folders it was made with and each other, and nothing else of the machine.
/// Unlike an AppContainer it needs no change to who may use a folder, and its programs may make pipes with names of their own.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed partial class WindowsContainer : SafeHandleZeroOrMinusOneIsInvalid
{
    private const string Library = "processmodel.dll";
    private const ulong Denying = 0x1, Seeing = 0x4, Inward = 0x8, Needed = Denying | Seeing | Inward;

    public WindowsContainer() : base(ownsHandle: true) { }

    /// <param name="write">Folders in which its programs may do everything.</param>
    /// <param name="read">Folders they may read.</param>
    /// <param name="see">Folders of which they see that they are there, and the names in them.</param>
    public static WindowsContainer Create(
        IReadOnlyList<string> write, IReadOnlyList<string> read, IReadOnlyList<string> see, ulong userInterface = WindowsContainerSpecification.Separate)
    {
        byte[] specification = WindowsContainerSpecification.Write(write, read, see, userInterface);
        int result = CreateProcessSecurityEnvironment(specification, (uint)specification.Length, 0, out var container);
        if (result < 0)
        {
            container.Dispose();
            throw new System.ComponentModel.Win32Exception(result, $"Windows could not make a container (0x{result:X8}).");
        }

        return container;
    }

    /// <summary>What this Windows can do of it, as a number of its own, or null without containers.</summary>
    internal static ulong? Supported()
    {
        try { return QueryProcessSecurityEnvironmentSupport(out ulong features) < 0 ? null : features; }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException) { return null; }
    }

    /// <summary>Whether containers here can do all that a sandbox needs. The first versions of Windows that have them cannot.</summary>
    public static bool IsAvailable => s_available.Value;

    private static readonly Lazy<bool> s_available = new(() => Supported() is { } features && (features & Needed) == Needed);

    protected override bool ReleaseHandle()
    {
        CloseProcessSecurityEnvironment(handle);
        return true;
    }

    [LibraryImport(Library), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int CreateProcessSecurityEnvironment(byte[] specification, uint size, uint flags, out WindowsContainer container);

    [LibraryImport(Library), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int QueryProcessSecurityEnvironmentSupport(out ulong features);

    [LibraryImport(Library), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial void CloseProcessSecurityEnvironment(IntPtr container);
}

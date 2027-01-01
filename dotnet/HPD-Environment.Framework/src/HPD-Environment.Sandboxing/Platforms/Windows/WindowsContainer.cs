namespace HPD.Environment.Sandboxing.Platforms.Windows;

using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

/// <summary>
/// A container of Windows 11: processes that are started in it see the folders it was made with and each other, and nothing else of the machine.
/// Unlike an AppContainer it needs no change to who may use a folder, and its programs may make pipes with names of their own.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed partial class WindowsContainer : WindowsConfinement
{
    private const string Library = "processmodel.dll";
    private const ulong Denying = 0x1, Seeing = 0x4, Inward = 0x8, Needed = Denying | Seeing | Inward;

    private WindowsContainer(ContainerHandle handle) => Handle = handle;

    public ContainerHandle Handle { get; }

    /// <param name="write">Folders in which its programs may do everything.</param>
    /// <param name="read">Folders they may read.</param>
    /// <param name="see">Folders of which they see that they are there, and the names in them.</param>
    public static WindowsContainer Create(
        IReadOnlyList<string> write, IReadOnlyList<string> read, IReadOnlyList<string> see, ulong userInterface = WindowsContainerSpecification.Separate)
    {
        byte[] specification = WindowsContainerSpecification.Write(write, read, see, userInterface);
        int result = CreateProcessSecurityEnvironment(specification, (uint)specification.Length, 0, out var handle);
        if (result < 0)
        {
            handle.Dispose();
            throw new System.ComponentModel.Win32Exception(result, $"Windows could not make a container (0x{result:X8}).");
        }

        return new WindowsContainer(handle);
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

    /// <summary>Found with a process that never runs, because Windows tells it only of one that is in the container.</summary>
    public override string? Name => _name ??= FindName();

    private string? _name;

    private unsafe string? FindName()
    {
        string program = Path.Combine(System.Environment.SystemDirectory, "cmd.exe");
        using var job = WindowsLaunchSecurity.CreateProcessTreeJob();
        var (process, _, _) = WindowsLaunchSecurity.StartRestrictedProcess(null, job, program, $"\"{program}\"", System.Environment.SystemDirectory,
            // Windows replaces the last three, and does not start the process without them.
            new[] { "SystemRoot", "LOCALAPPDATA", "TEMP", "TMP" }.ToDictionary(static name => name, static _ => System.Environment.SystemDirectory),
            confinement: this, suspended: true);
        using (process)
        {
            try
            {
                if (!OpenProcessToken(process, TokenQuery, out var token))
                    return null;
                byte* identity = stackalloc byte[IntPtr.Size + SecurityIdentifier.MaxBinaryLength];
                using (token)
                {
                    if (!GetTokenInformation(token, TokenAppContainerSid, identity, IntPtr.Size + SecurityIdentifier.MaxBinaryLength, out _) || *(IntPtr*)identity == IntPtr.Zero)
                        return null;
                }

                using var known = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                    $@"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppContainer\Mappings\{new SecurityIdentifier(*(IntPtr*)identity)}");
                return known?.GetValue("Moniker") as string;
            }
            finally
            {
                TerminateJobObject(job, 1);
            }
        }
    }

    public override void Dispose() => Handle.Dispose();

    internal sealed class ContainerHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public ContainerHandle() : base(ownsHandle: true) { }

        protected override bool ReleaseHandle()
        {
            CloseProcessSecurityEnvironment(handle);
            return true;
        }
    }

    private const uint TokenQuery = 8;
    private const int TokenAppContainerSid = 31;

    [LibraryImport(Library), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int CreateProcessSecurityEnvironment(byte[] specification, uint size, uint flags, out ContainerHandle container);

    [LibraryImport(Library), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int QueryProcessSecurityEnvironmentSupport(out ulong features);

    [LibraryImport(Library), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial void CloseProcessSecurityEnvironment(IntPtr container);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool GetTokenInformation(SafeAccessTokenHandle token, int kind, byte* buffer, int size, out int needed);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TerminateJobObject(SafeFileHandle job, uint code);
}

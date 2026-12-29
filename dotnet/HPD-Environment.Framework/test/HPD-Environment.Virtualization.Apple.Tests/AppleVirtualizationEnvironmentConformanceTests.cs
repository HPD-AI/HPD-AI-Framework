namespace HPD.Environment.Virtualization.Apple.Tests;

using HPD.Environment.Contracts;
using HPD.Environment.ProviderConformance;
using HPD.Environment.Runtime;
using HPD.Environment.Virtualization.Apple;
using Xunit;

/// <summary>What every environment must enforce, in real guests. Needs a Mac, the signed helper and guest disks; see the variables below.</summary>
public sealed class AppleVirtualizationEnvironmentConformanceTests : LinuxSandboxConformanceTests
{
    private readonly RealGuest _guest = RealGuest.Parse(System.Environment.GetEnvironmentVariable);
    private int _guests;

    protected override void RequireProvider()
    {
        Skip.IfNot(OperatingSystem.IsMacOS(), "Virtual machines of this kind need a Mac.");
        Skip.IfNot(_guest.CanRun, _guest.SkipReason);
    }

    protected override bool RunsOnLinux => true;

    protected override ProvisionedEnvironment Create(string? folder = null, SandboxInternet? internet = null) =>
        new AppleVirtualizationEnvironment(
            () => _guest.CreateProviderOptions(Path.Combine(Root, "disks-" + Interlocked.Increment(ref _guests))), folder)
        {
            Internet = internet ?? SandboxInternet.All,
        };

    private sealed record RealGuest(
        bool CanRun,
        string SkipReason,
        string HelperPath,
        string KernelPath,
        string InitrdPath,
        string SystemDiskPath,
        string RuntimeDiskPath,
        string AppDataDiskPath,
        string? SerialLogPath,
        string? KernelCommandLine,
        string? ExpectedGuestAgentVersion)
    {
        public static RealGuest Parse(Func<string, string?> getEnvironment)
        {
            string[] required =
            [
                "HPD_APPLEVZ_REAL_CONTAINER_SMOKE",
                "HPD_APPLEVZ_REAL_HELPER_PATH",
                "HPD_APPLEVZ_GUEST_KERNEL",
                "HPD_APPLEVZ_GUEST_INITRD",
                "HPD_APPLEVZ_GUEST_SYSTEM_DISK",
                "HPD_APPLEVZ_GUEST_RUNTIME_DISK",
                "HPD_APPLEVZ_GUEST_APP_DATA_DISK",
                "HPD_APPLEVZ_EXPECTED_GUEST_AGENT_VERSION",
            ];

            string[] missing = required
                .Where(name => string.IsNullOrWhiteSpace(getEnvironment(name)))
                .ToArray();
            if (missing.Length > 0)
            {
                return Empty("Missing real Apple Virtualization env vars: " + string.Join(", ", missing));
            }

            if (getEnvironment("HPD_APPLEVZ_REAL_CONTAINER_SMOKE") != "1")
            {
                return Empty("Set HPD_APPLEVZ_REAL_CONTAINER_SMOKE=1 to opt into real Apple Virtualization acceptance.");
            }

            string helper = getEnvironment("HPD_APPLEVZ_REAL_HELPER_PATH")!;
            string kernel = getEnvironment("HPD_APPLEVZ_GUEST_KERNEL")!;
            string initrd = getEnvironment("HPD_APPLEVZ_GUEST_INITRD")!;
            string systemDisk = getEnvironment("HPD_APPLEVZ_GUEST_SYSTEM_DISK")!;
            string runtimeDisk = getEnvironment("HPD_APPLEVZ_GUEST_RUNTIME_DISK")!;
            string appDataDisk = getEnvironment("HPD_APPLEVZ_GUEST_APP_DATA_DISK")!;
            string[] paths = [helper, kernel, initrd, systemDisk, runtimeDisk, appDataDisk];
            string[] missingFiles = paths
                .Where(path => !File.Exists(path))
                .ToArray();
            if (missingFiles.Length > 0)
            {
                return Empty("Real Apple Virtualization files are missing: " + string.Join(", ", missingFiles));
            }

            return new RealGuest(
                true,
                string.Empty,
                helper,
                kernel,
                initrd,
                systemDisk,
                runtimeDisk,
                appDataDisk,
                NullIfWhiteSpace(getEnvironment("HPD_APPLEVZ_GUEST_SERIAL_LOG")),
                NullIfWhiteSpace(getEnvironment("HPD_APPLEVZ_GUEST_KERNEL_CMDLINE")),
                NullIfWhiteSpace(getEnvironment("HPD_APPLEVZ_EXPECTED_GUEST_AGENT_VERSION")));
        }

        public AppleVirtualizationProviderOptions CreateProviderOptions(string scratch) =>
            new()
            {
                HelperPath = HelperPath,
                HelperTransportMode = AppleVirtualizationHelperTransportMode.StdIo,
                GuestImage = new AppleVirtualizationGuestImageOptions
                {
                    BootLoader = AppleVirtualizationGuestBootLoaderKind.LinuxBootLoader,
                    KernelPath = KernelPath,
                    InitrdPath = InitrdPath,
                    DiskAttachments =
                    [
                        DiskAttachment(AppleVirtualizationDiskRole.System, Copy(SystemDiskPath, scratch)),
                        DiskAttachment(AppleVirtualizationDiskRole.Runtime, Copy(RuntimeDiskPath, scratch)),
                        DiskAttachment(AppleVirtualizationDiskRole.AppData, Copy(AppDataDiskPath, scratch)),
                    ],
                    SerialLogPath = SerialLogPath,
                    KernelCommandLine = KernelCommandLine,
                    ExpectedGuestAgentVersion = ExpectedGuestAgentVersion,
                },
                FeatureGates = new AppleVirtualizationProviderFeatureGates
                {
                    EnableRealHelperActivation = true,
                    EnableRealVmBoot = true,
                    EnableVmConfigurationValidation = true,
                },
            };

        // A guest writes to its disks.
        private static string Copy(string disk, string directory)
        {
            string copy = Path.Combine(Directory.CreateDirectory(directory).FullName, Guid.NewGuid().ToString("N") + Path.GetExtension(disk));
            File.Copy(disk, copy);
            return copy;
        }

        private static RealGuest Empty(string reason) =>
            new(false, reason, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, null, null, null);

        private static AppleVirtualizationDiskAttachmentOptions DiskAttachment(
            AppleVirtualizationDiskRole role,
            string path) =>
            new()
            {
                Role = role,
                DiskImagePath = path,
                CachingMode = AppleVirtualizationDiskCachingMode.Cached,
                SynchronizationMode = AppleVirtualizationDiskSynchronizationMode.Full,
            };

        private static string? NullIfWhiteSpace(string? value) =>
            string.IsNullOrWhiteSpace(value) ? null : value;
    }
}

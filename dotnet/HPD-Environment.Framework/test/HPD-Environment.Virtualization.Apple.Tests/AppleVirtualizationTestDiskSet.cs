using HPD.Environment.Virtualization.Apple;

namespace HPD.Environment.Virtualization.Apple.Tests;

internal static class AppleVirtualizationTestDiskSet
{
    public static IReadOnlyList<AppleVirtualizationDiskAttachmentOptions> Create(
        string? systemPath,
        string? runtimePath = null,
        string? appDataPath = null)
    {
        string system = systemPath ?? string.Empty;
        return
        [
            Attachment(AppleVirtualizationDiskRole.System, system),
            Attachment(AppleVirtualizationDiskRole.Runtime, runtimePath ?? system + ".runtime"),
            Attachment(AppleVirtualizationDiskRole.AppData, appDataPath ?? system + ".apps"),
        ];
    }

    /// <summary>The settings of a guest that boots, with empty files for its disks. The helper of the test is all that sees them.</summary>
    public static AppleVirtualizationProviderOptions BootingGuest(string directory)
    {
        string File(string name)
        {
            string path = System.IO.Path.Combine(directory, name);
            System.IO.File.WriteAllText(path, string.Empty);
            return path;
        }

        System.IO.Directory.CreateDirectory(directory);
        string helper = File("helper");
        System.IO.File.SetUnixFileMode(helper, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return new()
        {
            HelperPath = helper,
            GuestImage = new()
            {
                SerialLogPath = System.IO.Path.Combine(directory, "serial.log"),
                KernelPath = File("kernel"),
                InitrdPath = File("initrd"),
                DiskAttachments = Create(File("system.img"), File("runtime.img"), File("apps.img")),
            },
            FeatureGates = new() { EnableRealHelperActivation = true, EnableRealVmBoot = true },
        };
    }

    public static string? Path(
        AppleVirtualizationGuestImageOptions options,
        AppleVirtualizationDiskRole role) =>
        options.DiskAttachments.SingleOrDefault(attachment => attachment.Role == role)
            ?.DiskImagePath;

    public static AppleVirtualizationGuestImageOptions ReplaceSystem(
        AppleVirtualizationGuestImageOptions options,
        string systemPath) =>
        options with { DiskAttachments = Create(systemPath) };

    private static AppleVirtualizationDiskAttachmentOptions Attachment(
        AppleVirtualizationDiskRole role,
        string path) =>
        new()
        {
            Role = role,
            DiskImagePath = path,
            CachingMode = AppleVirtualizationDiskCachingMode.Cached,
            SynchronizationMode = AppleVirtualizationDiskSynchronizationMode.Full,
        };
}

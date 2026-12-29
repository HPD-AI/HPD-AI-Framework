namespace HPD.Environment.Containers.Docker;

using HPD.Environment.Contracts;
using HPD.Environment.Sandboxing.Platforms.Linux;

/// <summary>
/// The programs that run sandboxes inside a container (<c>eng/build-sandbox-helper.sh</c>). They are static, so they work in every Linux
/// image, and are mounted into it.
/// </summary>
internal static class SandboxHelperFiles
{
    /// <summary>Where they are in a container.</summary>
    public const string InContainer = "/opt/hpd-sandbox";

    public const string Helper = $"{InContainer}/hpd-sandbox-helper";
    public const string Run = $"{InContainer}/hpd-sandbox-run";

    /// <summary>Starts the parts of a desktop, whose programs the image has.</summary>
    public const string Desktop = "/opt/hpd-desktop";

    /// <summary>The script on this machine.</summary>
    public static string DesktopPath => Path.Combine(AppContext.BaseDirectory, "hpd-sandbox", "hpd-desktop");

    /// <summary>The socket of the helper. No sandbox sees the container's <c>/tmp</c>.</summary>
    public const string Socket = "/tmp/.hpd-sandbox";

    private static readonly string[] Programs = ["bwrap", "hpd-sandbox-helper", "hpd-sandbox-init", "hpd-sandbox-run"];

    /// <summary>The folder with the programs for an image of this architecture, as the engine names it.</summary>
    public static string Find(string architecture)
    {
        string? name = architecture switch { "amd64" => "linux-x64", "arm64" => "linux-arm64", _ => null };
        if (name is null)
            throw new SandboxRequestException(
                SandboxErrorCodes.CapabilityUnsupported, $"Sandboxes in a container need an amd64 or arm64 Linux image, and this one is for '{architecture}'.");
        string folder = Path.Combine(AppContext.BaseDirectory, "hpd-sandbox", name);
        if (Programs.FirstOrDefault(program => !File.Exists(Path.Combine(folder, program))) is { } missing)
            throw new SandboxRequestException(
                SandboxErrorCodes.CapabilityUnsupported,
                $"'{Path.Combine(folder, missing)}' is missing, without which a container can hold no sandbox. It comes with the package; in this repository eng/build-sandbox-helper.sh builds it.");
        if (!OperatingSystem.IsWindows())
        {
            foreach (string program in Programs)
                LinuxSandboxInit.AllowRunning(Path.Combine(folder, program));
        }

        return folder;
    }
}

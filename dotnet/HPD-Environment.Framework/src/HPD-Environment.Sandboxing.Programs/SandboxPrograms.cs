namespace HPD.Environment.Sandboxing.Programs;

using System.Runtime.InteropServices;
using HPD.Environment.Contracts;
using HPD.Environment.Sandboxing.Platforms.Linux;

/// <summary>
/// The programs that run sandboxes inside a Linux container or virtual machine (<c>eng/build-sandbox-helper.sh</c>). They are static, so they
/// work in every image, and are mounted into it.
/// </summary>
internal static class SandboxPrograms
{
    /// <summary>Where they are inside.</summary>
    public const string Inside = "/opt/hpd-sandbox";

    public const string Helper = $"{Inside}/hpd-sandbox-helper";
    public const string Run = $"{Inside}/hpd-sandbox-run";

    /// <summary>The socket of the helper. No sandbox sees the <c>/tmp</c> around it.</summary>
    public const string Socket = "/tmp/.hpd-sandbox";

    private static readonly string[] Names = ["bwrap", "hpd-sandbox-helper", "hpd-sandbox-init", "hpd-sandbox-run"];

    /// <summary>The folder on this machine with the programs for this architecture.</summary>
    public static string Find(Architecture architecture)
    {
        string name = architecture switch
        {
            Architecture.X64 => "linux-x64",
            Architecture.Arm64 => "linux-arm64",
            _ => throw new SandboxRequestException(
                SandboxErrorCodes.CapabilityUnsupported, $"The programs that run sandboxes are for x64 and arm64, not for {architecture}."),
        };
        string folder = Path.Combine(AppContext.BaseDirectory, "hpd-sandbox", name);
        if (Names.FirstOrDefault(program => !File.Exists(Path.Combine(folder, program))) is { } missing)
            throw new SandboxRequestException(
                SandboxErrorCodes.CapabilityUnsupported,
                $"'{Path.Combine(folder, missing)}' is missing, without which there can be no sandbox. It comes with the package; in this repository eng/build-sandbox-helper.sh builds it.");
        if (!OperatingSystem.IsWindows())
        {
            foreach (string program in Names)
                LinuxSandboxInit.AllowRunning(Path.Combine(folder, program));
        }

        return folder;
    }
}

using System.Runtime.InteropServices;
using HPD.Environment.Contracts;

namespace HPD.Agent.ToolHarness.Computer;

/// <summary>
/// Where hpd-computer-helper is, as a desktop's processes see it, when the application does not say (<see cref="ComputerHostOptions.HelperPath"/>):
/// <list type="bullet">
/// <item>In a container: the desktop image has it (<see cref="ImagePath"/>).</item>
/// <item>For an agent account: the copy <c>hpd-session-launcher setup --grant</c> installed (<see cref="SessionInstalledPath"/>); the account
/// cannot read anyone's home, and on macOS its permissions name that path.</item>
/// <item>On this machine: <c>HPD_COMPUTER_HELPER</c>, then next to the app, then the package's copy for this platform
/// (<c>runtimes/&lt;rid&gt;/native</c>), then the <c>PATH</c>.</item>
/// </list>
/// A virtual machine's guest has no known place: name it.
/// </summary>
internal static class HelperLocator
{
    /// <summary>The variable that names the helper on this machine, before any other place.</summary>
    public const string EnvironmentVariable = "HPD_COMPUTER_HELPER";

    /// <summary>Where a desktop image has it.</summary>
    public const string ImagePath = "/opt/hpd/bin/hpd-computer-helper";

    /// <summary>Where <c>hpd-session-launcher setup --grant</c> installs the helper on macOS.</summary>
    public const string MacInstalledPath = "/usr/local/libexec/hpd/hpd-computer-helper";

    /// <summary>Where <c>hpd-session-launcher setup --grant</c> installs the helper on Windows Server.</summary>
    public const string WindowsInstalledPath = @"C:\Program Files\HPD\hpd-computer-helper.exe";

    /// <summary>Where setup installs the helper for an agent account on this OS.</summary>
    public static string SessionInstalledPath => OperatingSystem.IsWindows() ? WindowsInstalledPath : MacInstalledPath;

    /// <summary>The helper's file name on this OS.</summary>
    public static string FileName => OperatingSystem.IsWindows() ? "hpd-computer-helper.exe" : "hpd-computer-helper";

    /// <summary>The helper for a desktop, or an exception that lists where it looked and what to do.</summary>
    public static string Find(IOpenDesktop desktop)
    {
        ArgumentNullException.ThrowIfNull(desktop);
        switch (desktop.EnforcementLocation)
        {
            case SandboxEnforcementLocation.Container:
                return ImagePath;
            case SandboxEnforcementLocation.Guest or SandboxEnforcementLocation.Hypervisor:
                throw new InvalidOperationException(
                    "The desktop is in a virtual machine, and the helper has no known place there: name it (ComputerHostOptions.HelperPath).");
        }

        if (desktop.Account is { } account)
            return File.Exists(SessionInstalledPath)
                ? SessionInstalledPath
                : throw new InvalidOperationException(
                    $"The helper is not installed for the agent account {account} ({SessionInstalledPath}): run hpd-session-launcher setup --account {account} --grant <path to hpd-computer-helper>.");

        var tried = new List<string>();
        foreach (var candidate in HostCandidates())
        {
            tried.Add(candidate);
            if (File.Exists(candidate)) return Executable(Path.GetFullPath(candidate));
        }
        throw new InvalidOperationException(
            $"hpd-computer-helper was not found. Looked at: {string.Join(", ", tried)}. Set {EnvironmentVariable}, put the helper next to the app, or name it (ComputerHostOptions.HelperPath).");
    }

    /// <summary>The places a host desktop's helper is looked for, in order.</summary>
    public static IEnumerable<string> HostCandidates()
    {
        if (System.Environment.GetEnvironmentVariable(EnvironmentVariable) is { Length: > 0 } named)
            yield return named;
        yield return Path.Combine(AppContext.BaseDirectory, FileName);
        yield return Path.Combine(AppContext.BaseDirectory, "runtimes", RuntimeInformation.RuntimeIdentifier, "native", FileName);
        yield return Path.Combine(AppContext.BaseDirectory, "runtimes", PortableRid(), "native", FileName);
        if (OperatingSystem.IsMacOS()) yield return MacInstalledPath;
        foreach (var dir in (System.Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            yield return Path.Combine(dir, FileName);
    }

    /// <summary>A package's copy can arrive without its execute bit (NuGet does not always keep it): set it back when ours to set.</summary>
    private static string Executable(string path)
    {
        if (OperatingSystem.IsWindows()) return path;
        try
        {
            var mode = File.GetUnixFileMode(path);
            if ((mode & UnixFileMode.UserExecute) == 0)
                File.SetUnixFileMode(path, mode | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException) { }
        return path;
    }

    private static string PortableRid() =>
        $"{(OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : "linux")}-{RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant()}";
}

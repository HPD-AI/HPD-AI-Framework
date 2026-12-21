using System.Runtime.InteropServices;
using HPD.Agent.Sandbox;
using HPD.Agent.Sandbox.Desktop;
using HPD.Environment.Contracts;

namespace HPD.Agent.ToolHarness.Computer.Sandbox;

/// <summary>
/// Where hpd-computer-helper is, as a sandbox's processes see it, when the host does not say
/// (<see cref="HPD.Agent.ToolHarness.Computer.ComputerBindingOptions.HelperPath"/> null). The helper must be reachable from inside the sandbox:
/// <list type="bullet">
/// <item>A container desktop: the desktop image carries it (<see cref="SandboxDesktop.HelperPath"/>).</item>
/// <item>An agent account (<see cref="ProcessInteractivePolicy.SessionAccount"/>): the copy
/// <c>hpd-session-launcher setup --grant</c> installed (<see cref="SessionInstalledPath"/>); the account cannot read
/// anyone's home (on macOS its permission grants also name that path).</item>
/// <item>A host desktop: <c>HPD_COMPUTER_HELPER</c>, then next to the app, then the package's copy for this
/// platform (<c>runtimes/&lt;rid&gt;/native</c>), then the <c>PATH</c>.</item>
/// </list>
/// A virtual machine's guest has no known place: name it.
/// </summary>
public static class HelperLocator
{
    /// <summary>The variable that names the helper on this machine, before any other place.</summary>
    public const string EnvironmentVariable = "HPD_COMPUTER_HELPER";

    /// <summary>Where <c>hpd-session-launcher setup --grant</c> installs the helper on macOS.</summary>
    public const string MacInstalledPath = "/usr/local/libexec/hpd/hpd-computer-helper";

    /// <summary>Where <c>hpd-session-launcher setup --grant</c> installs the helper on Windows Server.</summary>
    public const string WindowsInstalledPath = @"C:\Program Files\HPD\hpd-computer-helper.exe";

    /// <summary>Where setup installs the helper for an agent account on this OS.</summary>
    public static string SessionInstalledPath => OperatingSystem.IsWindows() ? WindowsInstalledPath : MacInstalledPath;

    /// <summary>The helper's file name on this OS.</summary>
    public static string FileName => OperatingSystem.IsWindows() ? "hpd-computer-helper.exe" : "hpd-computer-helper";

    /// <summary>The helper for this session's desktop, or an exception that lists where it looked and what to do.</summary>
    public static string Find(ISandboxSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        switch (session.EnforcementLocation)
        {
            case SandboxEnforcementLocation.Container:
                return SandboxDesktop.HelperPath;
            case SandboxEnforcementLocation.Guest or SandboxEnforcementLocation.Hypervisor:
                throw new InvalidOperationException(
                    "The sandbox is a virtual machine, and the helper has no known place in its guest: name it (WithSandboxComputer(\"<path in the guest>\")).");
        }

        if (session.Execution.Isolation.Interactive.SessionAccount is { } account)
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
            $"hpd-computer-helper was not found. Looked at: {string.Join(", ", tried)}. Set {EnvironmentVariable}, put the helper next to the app, or name it (WithSandboxComputer(\"<path>\")).");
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

    /// <summary>
    /// The helper's own policy: a desktop client's (<see cref="SandboxDesktop.ClientIsolation(ISandboxSession)"/>),
    /// and, where it stays confined (a Linux host desktop shows the sandbox only the system directories and the paths
    /// the request lists), its own directory readable by it alone, so that hosts need not list the helper.
    /// </summary>
    public static ProcessIsolationPolicy IsolationFor(ISandboxSession session, string helperPath)
    {
        var isolation = SandboxDesktop.ClientIsolation(session);
        if (isolation.Mode is ProcessIsolationMode.Disabled || session.EnforcementLocation is not SandboxEnforcementLocation.Host)
            return isolation;
        var directory = Path.GetDirectoryName(Path.GetFullPath(helperPath))!;
        return isolation with
        {
            Filesystem = isolation.Filesystem with
            {
                Rules =
                [
                    .. isolation.Filesystem.Rules,
                    new PathAccessRule { Kind = PathAccessRuleKind.AllowRead, Path = new HostPath(directory), Reason = "the computer helper's own program" },
                ],
            },
        };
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

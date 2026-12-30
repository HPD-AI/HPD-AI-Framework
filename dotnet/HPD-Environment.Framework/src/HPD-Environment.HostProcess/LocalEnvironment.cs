namespace HPD.Environment.HostProcess;

using HPD.Environment.Contracts;
using HPD.Environment.Runtime;
using Microsoft.Extensions.Logging;

/// <summary>
/// This machine. Commands run as confined processes of the current user: they can write only to granted folders, and
/// they can read the rest of the machine except folders of this environment their agent was not granted.
/// </summary>
public sealed class LocalEnvironment(string? folder = null, ILogger<HostProcessProviderModule>? logger = null)
    : ProvisionedEnvironment(folder)
{
    /// <summary>
    /// Whether a client may approve a command that needs more than its agent was granted. On by default, because the
    /// user of this environment is usually the machine's owner. Turn it off when the client is someone else.
    /// </summary>
    public bool AllowEscape { get; init; } = true;

    protected override bool EscapeOffered => AllowEscape;

    protected override IReadOnlyList<NetworkEgressMode> InternetModes { get; } = OperatingSystem.IsWindows()
        ? [NetworkEgressMode.Blocked]
        : [NetworkEgressMode.Blocked, NetworkEgressMode.Filtered, NetworkEgressMode.Unrestricted];

    protected override ProcessIsolationPolicy BaseIsolation { get; } =
        ProcessIsolationPolicy.Default with { Mode = ProcessIsolationMode.Isolated };

    protected override string? RejectUnixSockets(SandboxInternet internet) =>
        !OperatingSystem.IsLinux() ? "on this system that is only possible in an environment that is a container or a virtual machine."
        : internet.Mode == NetworkEgressMode.Unrestricted ? "with all of the internet they could reach those of this machine. Name the domains instead."
        : null;

    // The network of its own covers the sockets that are not files, and the view those that are: it has no /run, no /var and no homes.
    protected override ProcessIsolationPolicy AllowUnixSockets(ProcessIsolationPolicy isolation) => base.AllowUnixSockets(isolation) with
    {
        Filesystem = isolation.Filesystem with { RootView = FilesystemRootView.SystemOnly },
    };

    // Windows lets nothing outside an AppContainer connect to a port inside.
    protected override bool PortsOffered => !OperatingSystem.IsWindows();

    protected override string? SharesPorts(SandboxInternet internet) => OperatingSystem.IsMacOS()
        ? "a sandbox on macOS has no network of its own" : base.SharesPorts(internet);

    protected override ProcessIsolationPolicy SharePorts(ProcessIsolationPolicy isolation) => OperatingSystem.IsMacOS()
        ? isolation with { Interactive = isolation.Interactive with { AllowLocalBinding = true } } : isolation;

    protected override string? RejectFolder(string name, FolderDefinition folder) =>
        folder.Copy ? "this machine's folders are used directly, so it cannot be copied." : null;

    protected override string? RejectDesktop(string name, DesktopDefinition desktop) => LocalDesktops.Reject(desktop);

    protected override string? RejectDesktopFolder(string name, FolderDefinition folder) => OperatingSystem.IsMacOS()
        ? "on macOS a desktop belongs to another account, which cannot open this one's folders."
        : null;

    // An accessibility client works neither from inside an AppContainer nor under Seatbelt; from outside it can drive apps that are inside.
    protected override bool DesktopClientsConfined => OperatingSystem.IsLinux();

    protected override DesktopPlan PlanDesktop(DesktopDefinition desktop, SandboxSessionRequest request) => LocalDesktops.Plan(desktop, request);

    protected override ISandboxProvisioningProvider CreateProvider() =>
        new HostProcessProviderModule(logger);

    protected override string ExecutionPath(string name, FolderDefinition folder) => folder.Path;

    // On Windows an AppContainer sees only what it was granted.
    protected override ProcessIsolationPolicy Hide(
        ProcessIsolationPolicy isolation, IReadOnlyList<FolderDefinition> notGranted) =>
        OperatingSystem.IsWindows() || notGranted.Count == 0 ? isolation : isolation with
        {
            Filesystem = isolation.Filesystem with
            {
                Rules =
                [
                    .. isolation.Filesystem.Rules,
                    .. notGranted.SelectMany(static folder => new[]
                    {
                        new PathAccessRule { Kind = PathAccessRuleKind.DenyRead, Path = new HostPath(folder.Path) },
                        new PathAccessRule { Kind = PathAccessRuleKind.DenyWrite, Path = new HostPath(folder.Path) },
                    }),
                ],
            },
        };
}

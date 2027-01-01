namespace HPD.Environment.HostProcess;

using System.Collections.ObjectModel;
using HPD.Environment.Contracts;
using HPD.Environment.Runtime;
using HPD.Environment.Sandboxing.Platforms.Windows;
using HPD.Environment.Search.Ripgrep;
using Microsoft.Extensions.Logging;

/// <summary>
/// This machine. Commands run as confined processes of the current user: they can write only to granted folders, and
/// they can read the rest of the machine except folders of this environment their agent was not granted.
/// </summary>
public sealed class LocalEnvironment : ProvisionedEnvironment
{
    private readonly ILogger<HostProcessProviderModule>? _logger;
    private readonly VariableNames _variables = [];
    private ProcessIsolationPolicy? _isolation;

    /// <param name="folder">The only folder; name several in <see cref="ProvisionedEnvironment.Folders"/> instead.</param>
    public LocalEnvironment(string? folder = null, ILogger<HostProcessProviderModule>? logger = null)
        : base(folder)
    {
        _logger = logger;
        RipgrepProgram.AddTo(Programs);
    }

    protected override IReadOnlyList<string> Systems { get; } = [ProgramFiles.ThisSystem];

    protected override bool RunsHere => true;

    protected override string? RejectDesktopPrograms => OperatingSystem.IsMacOS() ? "on macOS it belongs to another account." : null;

    /// <summary>
    /// Whether a client may approve a command that needs more than its agent was granted. On by default, because the
    /// user of this environment is usually the machine's owner. Turn it off when the client is someone else.
    /// </summary>
    public bool AllowEscape { get; init; } = true;

    /// <summary>
    /// More of the application's variables for what runs in this environment, by name: <c>Variables = { "JAVA_HOME" }</c>. Commands, services,
    /// desktops and tool servers have only the ones every program needs, such as <c>PATH</c> and <c>HOME</c>, because the others often hold keys.
    /// </summary>
    public ICollection<string> Variables => _variables;

    protected override bool EscapeOffered => AllowEscape;

    protected override IReadOnlyList<NetworkEgressMode> InternetModes { get; } = OperatingSystem.IsWindows()
        ? [NetworkEgressMode.Blocked, NetworkEgressMode.Filtered]
        : [NetworkEgressMode.Blocked, NetworkEgressMode.Filtered, NetworkEgressMode.Unrestricted];

    // Kept, because policies are compared by their lists.
    protected override ProcessIsolationPolicy BaseIsolation => LazyInitializer.EnsureInitialized(ref _isolation, () => ProcessIsolationPolicy.Default with
    {
        Mode = ProcessIsolationMode.Isolated,
        Environment = EnvironmentAccessPolicy.Default with { AllowedVariables = _variables.Close() },
    });

    protected override string? RejectUnixSockets(SandboxInternet internet) =>
        !OperatingSystem.IsLinux() ? "on this system that is only possible in an environment that is a container or a virtual machine."
        : internet.Mode == NetworkEgressMode.Unrestricted ? "with all of the internet they could reach those of this machine. Name the domains instead."
        : null;

    // The network of its own covers the sockets that are not files, and the view those that are: it has no /run, no /var and no homes.
    protected override ProcessIsolationPolicy AllowUnixSockets(ProcessIsolationPolicy isolation) => base.AllowUnixSockets(isolation) with
    {
        Filesystem = isolation.Filesystem with { RootView = FilesystemRootView.SystemOnly },
    };

    protected override string? RejectPorts(SandboxInternet internet) =>
        !OperatingSystem.IsMacOS() ? base.RejectPorts(internet)
        : "on this system a sandbox has no network of its own that can be reached. Use " + nameof(SandboxProcessRequest.Pipe) +
            ", or an environment that is a container or a virtual machine.";

    protected override string? RejectPipeNames(SandboxApps apps) =>
        !OperatingSystem.IsWindows() ? null
        : apps != SandboxApps.None ? "on Windows an app with windows gets an AppContainer, which refuses them."
        : WindowsContainer.IsAvailable ? null
        : "this Windows has no containers that are complete enough. Windows 11 24H2 and later have them, once it is up to date.";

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
        new HostProcessProviderModule(_logger);

    protected override string ExecutionPath(string name, FolderDefinition folder) => folder.Path;

    // Windows starts a batch file only through cmd.exe. Everything else is found inside the sandbox, which can have programs of its own.
    protected override IReadOnlyList<string> PrepareCompanion(IReadOnlyList<string> command)
    {
        if (!OperatingSystem.IsWindows())
            return command;
        try { return HostCommand.Resolve(command) is { Count: > 4 } batch && batch[3] == "call" ? batch : command; }
        catch (FileNotFoundException) { return command; }
    }

    // On Windows a sandbox sees only what it was granted.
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

    private sealed class VariableNames : Collection<string>
    {
        private bool _closed;

        public IReadOnlyList<string> Close()
        {
            _closed = true;
            return [.. this];
        }

        protected override void InsertItem(int index, string item)
        {
            RequireUnused();
            base.InsertItem(index, Validate(item));
        }

        protected override void SetItem(int index, string item)
        {
            RequireUnused();
            base.SetItem(index, Validate(item));
        }

        protected override void RemoveItem(int index)
        {
            RequireUnused();
            base.RemoveItem(index);
        }

        protected override void ClearItems()
        {
            RequireUnused();
            base.ClearItems();
        }

        private void RequireUnused()
        {
            if (_closed)
                throw new InvalidOperationException("The environment is in use; its variables can no longer change.");
        }

        private static string Validate(string name) =>
            !string.IsNullOrWhiteSpace(name) && name.IndexOfAny(['=', '\0', '*']) < 0 ? name
            : throw new ArgumentException($"'{name}' is not the name of a variable. Give only the name, such as JAVA_HOME; its value is the application's.");
    }
}

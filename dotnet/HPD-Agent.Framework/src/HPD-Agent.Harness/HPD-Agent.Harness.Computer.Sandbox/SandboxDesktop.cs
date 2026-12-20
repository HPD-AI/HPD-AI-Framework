using HPD.Agent.Sandbox;
using HPD.Environment.Contracts;

namespace HPD.Agent.ToolHarness.Computer.Sandbox;

/// <summary>Options for a headless Linux desktop unit built from the image in <c>Desktop/</c>.</summary>
/// <param name="WindowManager">Run Openbox. Without one, windows cannot be raised, moved by the user or decorated.</param>
/// <param name="Applications">More services started after the desktop is ready (the apps the agent works in).</param>
/// <param name="SharedMemory">Size of /dev/shm; browsers need far more than the engine default.</param>
/// <param name="HomeSize">Size of the private home directory. It is scratch: it disappears with the unit.</param>
/// <param name="SecurityProfile">
/// <see cref="SandboxSecurityProfile.BrowserSandbox"/> when a browser should keep its own sandbox. Providers that
/// cannot honour it refuse the request instead of running the browser unsandboxed.
/// </param>
public sealed record LinuxDesktopOptions(
    bool WindowManager = true,
    IReadOnlyList<SandboxServiceRequest>? Applications = null,
    ByteSize? SharedMemory = null,
    ByteSize? HomeSize = null,
    SandboxSecurityProfile SecurityProfile = SandboxSecurityProfile.Default);

/// <summary>
/// The unit settings and services that make an HPD Environment unit into a desktop the computer harness can drive.
/// Environment sees only services and commands (sandbox-unit proposal, decision 8): the desktop's meaning lives in the
/// image (<c>Desktop/Dockerfile</c>, <c>hpd-desktop</c>) and here. The helper is not a service: it is started by
/// <see cref="SandboxComputer"/>, which holds its standard input and output (proposal §4.6).
/// </summary>
public static class SandboxDesktop
{
    /// <summary>Where the image puts hpd-computer-helper.</summary>
    public const string HelperPath = "/opt/hpd/bin/hpd-computer-helper";

    /// <summary>Home directory of the image's agent account (uid 1000).</summary>
    public const string Home = "/home/agent";

    private const string Desktop = "/opt/hpd/bin/hpd-desktop";

    /// <summary>The desktop parts, in start order.</summary>
    public static IReadOnlyList<string> Parts(bool windowManager) =>
        windowManager
            ? ["display", "session-bus", "a11y-bus", "a11y-registry", "window-manager"]
            : ["display", "session-bus", "a11y-bus", "a11y-registry"];

    /// <summary>Unit settings: read-only root, private /tmp and home, sized /dev/shm, the desktop services.</summary>
    public static SandboxUnitRequest LinuxUnit(LinuxDesktopOptions? options = null)
    {
        options ??= new LinuxDesktopOptions();
        var services = Parts(options.WindowManager)
            .Select(part => new SandboxServiceRequest
            {
                Name = part,
                Command = [Desktop, part],
                ReadinessCommand = [Desktop, "ready", part],
                ReadinessTimeout = TimeSpan.FromSeconds(30),
                Restart = SandboxServiceRestart.OnFailure,
                MaxRestarts = 3,
            })
            .Concat(options.Applications ?? [])
            .ToArray();
        return new SandboxUnitRequest
        {
            ReadOnlyRootFilesystem = true,
            ScratchMounts =
            [
                new SandboxScratchMount("/tmp"),
                new SandboxScratchMount(Home, options.HomeSize ?? new ByteSize(512L << 20)),
            ],
            SharedMemory = options.SharedMemory ?? new ByteSize(256L << 20),
            SecurityProfile = options.SecurityProfile,
            Services = services,
        };
    }

    /// <summary>
    /// The request with a desktop image and unit. Desktop processes talk over Unix sockets in the unit's private
    /// /tmp, so the desktop itself needs no network: the request's network policy is left as it is.
    /// </summary>
    public static SandboxSessionRequest WithLinuxDesktop(
        this SandboxSessionRequest request, SandboxImageRequest image, LinuxDesktopOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(image);
        return request with { Image = image, Unit = LinuxUnit(options) };
    }

    /// <summary>The script that starts the desktop's parts, next to this assembly (Host Process units run it from there).</summary>
    public static string HostScriptPath => Path.Combine(AppContext.BaseDirectory, "Desktop", "hpd-desktop");

    /// <summary>Where a Host Process desktop's app writes its process id, inside the unit's private /tmp.</summary>
    public static string HostAppPidFile(string app) => $"/tmp/hpd-apps/{app}.pid";

    /// <summary>
    /// A desktop on this machine for an agent, in a Host Process unit under its OS sandbox: on Linux a headless
    /// desktop of its own (<see cref="WithLinuxHostDesktop"/>), on Windows a desktop of the unit's own that is never
    /// shown (<see cref="WithWindowsHostDesktop"/>), on macOS the desktop of an agent account logged in behind the
    /// console (<see cref="WithMacHostDesktop"/>).
    /// </summary>
    public static SandboxSessionRequest WithHostDesktop(this SandboxSessionRequest request, HostDesktopOptions options) =>
        OperatingSystem.IsWindows() ? WithWindowsHostDesktop(request, options)
        : OperatingSystem.IsLinux() ? WithLinuxHostDesktop(request, options)
        : OperatingSystem.IsMacOS() ? WithMacHostDesktop(request, options)
        : throw new PlatformNotSupportedException("A host desktop needs Linux, Windows or macOS.");

    /// <summary>
    /// The helper's process policy on a Windows desktop unit and on a macOS agent session: no confinement, on the
    /// unit's desktop or in the account's session. A UI Automation client does not work from inside an AppContainer,
    /// and an accessibility client under Seatbelt cannot reach the apps it drives; an ordinary process can read and
    /// drive sandboxed apps (as screen readers do). The helper is the harness's own code and only carries out harness
    /// operations; it is the one process of the unit outside the sandbox (on macOS still the agent account's, kept
    /// out of other homes by their ACLs). Elsewhere the helper shares the unit's policy.
    /// </summary>
    public static ProcessIsolationPolicy HostHelperIsolation(ISandboxSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        return HostHelperIsolation(session.Execution.Isolation);
    }

    /// <summary>The helper's process policy for a unit with this policy; see <see cref="HostHelperIsolation(ISandboxSession)"/>.</summary>
    public static ProcessIsolationPolicy HostHelperIsolation(ProcessIsolationPolicy isolation)
    {
        ArgumentNullException.ThrowIfNull(isolation);
        return (OperatingSystem.IsWindows() && isolation.Interactive.PrivateDesktop) || isolation.Interactive.SessionAccount is not null
            ? isolation with { Mode = ProcessIsolationMode.Disabled }
            : isolation;
    }

    /// <summary>
    /// macOS: the desktop of an agent account logged in behind the console, so the agent's windows and input never
    /// touch the user's screen (<see cref="ProcessInteractivePolicy.SessionAccount"/>; the account's session launcher
    /// starts the unit's processes there, as that account). The apps run under Seatbelt, one service each: nothing
    /// under /Users is readable but the account's home and the readable paths, they write only to that home and the
    /// account's temp area, and they have no network. The account itself is set up once, outside this: created,
    /// other homes closed to it by ACL, the launcher installed, logged in, and its Accessibility and Screen Recording
    /// approved for the helper.
    /// </summary>
    public static SandboxSessionRequest WithMacHostDesktop(this SandboxSessionRequest request, HostDesktopOptions options)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.Account))
            throw new ArgumentException("A macOS host desktop needs the agent account (HostDesktopOptions.Account).", nameof(options));
        var home = options.AccountHome ?? $"/Users/{options.Account}";
        var readable = (options.ReadablePaths ?? []).Select(Path.GetFullPath).Distinct(StringComparer.Ordinal);
        PathAccessRule Rule(PathAccessRuleKind kind, string path, string reason) => new() { Kind = kind, Path = new HostPath(path), Reason = reason };
        return request with
        {
            Isolation = request.Isolation with
            {
                Mode = ProcessIsolationMode.Isolated,
                Network = request.Isolation.Network with { Mode = NetworkEgressMode.Blocked },
                Interactive = request.Isolation.Interactive with { SessionAccount = options.Account },
                Filesystem = request.Isolation.Filesystem with
                {
                    Rules =
                    [
                        .. request.Isolation.Filesystem.Rules,
                        Rule(PathAccessRuleKind.DenyRead, "/Users", "other accounts' homes and shared files"),
                        Rule(PathAccessRuleKind.AllowRead, home, "the agent account's own home"),
                        Rule(PathAccessRuleKind.AllowWrite, home, "the agent account's own home"),
                        .. readable.Select(path => Rule(PathAccessRuleKind.AllowRead, path, "the desktop needs it")),
                    ],
                },
            },
            Unit = new SandboxUnitRequest
            {
                Services = (options.Apps ?? [])
                    .Select(app => new SandboxServiceRequest { Name = app.Name, Command = app.Command, Restart = SandboxServiceRestart.Never })
                    .ToArray(),
            },
        };
    }

    /// <summary>
    /// Windows: the unit's processes share a desktop of their own in the window station that is never shown
    /// (<see cref="ProcessInteractivePolicy.PrivateDesktop"/>); the apps run in the AppContainer sandbox on it, one
    /// service each. Windows draws and runs the desktop itself, so there is nothing else to start. Readable paths
    /// (an app's own files) become read-only workspaces, the way an AppContainer is given files. Foreground input
    /// cannot reach a desktop that is never shown, and it has no screen to copy: the harness uses the background
    /// routes and window captures there, and refuses the rest.
    /// </summary>
    public static SandboxSessionRequest WithWindowsHostDesktop(this SandboxSessionRequest request, HostDesktopOptions options)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(options);
        var readable = (options.ReadablePaths ?? []).Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return request with
        {
            Isolation = request.Isolation with
            {
                Mode = ProcessIsolationMode.Isolated,
                Network = request.Isolation.Network with { Mode = NetworkEgressMode.Blocked },
                Interactive = request.Isolation.Interactive with { PrivateDesktop = true },
                Violations = request.Isolation.Violations with { Action = ProcessViolationAction.ObserveOnly },
            },
            Workspaces =
            [
                .. request.Workspaces,
                .. readable.Select((path, i) => SandboxWorkspaceRequest.HostDirectory(path, AccessMode.ReadOnly, $"desktop-readable-{i}")),
            ],
            Unit = new SandboxUnitRequest
            {
                Services = (options.Apps ?? [])
                    .Select(app => new SandboxServiceRequest { Name = app.Name, Command = app.Command, Restart = SandboxServiceRestart.Never })
                    .ToArray(),
            },
        };
    }

    /// <summary>
    /// A headless desktop on this machine, in a Host Process unit under its OS sandbox (Linux, with Xvfb, D-Bus,
    /// AT-SPI and, for the window manager, Openbox installed). The unit's processes do not share a PID namespace there,
    /// so the whole desktop and its apps are one service (<c>hpd-desktop session</c>): the process ids D-Bus reports and
    /// the ids X11 windows carry then come from one namespace and match.
    /// <para>
    /// X11 and D-Bus are Unix sockets, which the sandbox otherwise forbids creating. So sockets are allowed, and only
    /// with nothing of the host to reach: the network is blocked (abstract sockets are per network namespace) and the
    /// filesystem view is <see cref="FilesystemRootView.SystemOnly"/>, the host's system directories and the paths this
    /// desktop needs. Home, /run, /var, the host's /tmp and /mnt do not exist for it, and the provider refuses the view
    /// if a socket sits in the system directories. The display and buses live in the unit's private /tmp.
    /// </para>
    /// </summary>
    public static SandboxSessionRequest WithLinuxHostDesktop(this SandboxSessionRequest request, HostDesktopOptions options)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.HelperPath);
        if (!File.Exists(HostScriptPath))
            throw new FileNotFoundException("The desktop script is not next to the assembly.", HostScriptPath);

        IReadOnlyList<string> session =
        [
            "/bin/sh", HostScriptPath, "session",
            .. options.WindowManager ? Array.Empty<string>() : ["--no-window-manager"],
            .. (options.Apps ?? []).SelectMany(app => new[] { "--app", $"{app.Name}={string.Join(" ", app.Command.Select(ShellQuote))}" }),
        ];
        var readable = new[] { Path.GetDirectoryName(Path.GetFullPath(options.HelperPath))!, Path.GetDirectoryName(HostScriptPath)! }
            .Concat(options.ReadablePaths ?? [])
            .Select(Path.GetFullPath)
            .Distinct(StringComparer.Ordinal);
        var isolation = request.Isolation with
        {
            Mode = ProcessIsolationMode.Isolated,
            Network = request.Isolation.Network with { Mode = NetworkEgressMode.Blocked },
            UnixSockets = new UnixSocketAccessPolicy { AllowAll = true },
            Filesystem = request.Isolation.Filesystem with
            {
                RootView = FilesystemRootView.SystemOnly,
                Rules =
                [
                    .. request.Isolation.Filesystem.Rules,
                    .. readable.Select(path => new PathAccessRule { Kind = PathAccessRuleKind.AllowRead, Path = new HostPath(path), Reason = "the desktop needs it" }),
                ],
            },
            Environment = request.Isolation.Environment with
            {
                InjectedVariables = new Dictionary<string, string>(request.Isolation.Environment.InjectedVariables, StringComparer.Ordinal)
                {
                    ["DISPLAY"] = options.Display,
                    ["HOME"] = "/tmp/home",
                    ["XDG_RUNTIME_DIR"] = "/tmp/xdg",
                    ["DBUS_SESSION_BUS_ADDRESS"] = "unix:path=/tmp/xdg/bus",
                    ["NO_AT_BRIDGE"] = "0",
                    ["GTK_MODULES"] = "gail:atk-bridge",
                    ["HPD_APP_PIDS"] = "/tmp/hpd-apps",
                },
            },
        };
        return request with
        {
            Isolation = isolation,
            Unit = new SandboxUnitRequest
            {
                Services =
                [
                    new SandboxServiceRequest
                    {
                        Name = "desktop",
                        Command = session,
                        ReadinessCommand = ["/bin/sh", HostScriptPath, "ready", "session"],
                        ReadinessTimeout = TimeSpan.FromSeconds(60),
                        Restart = SandboxServiceRestart.Never,
                    },
                ],
            },
        };
    }

    private static string ShellQuote(string argument) => "'" + argument.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    /// <summary>A desktop application run as a service, started once the desktop is ready.</summary>
    /// <param name="pidFile">When set, the service writes its process id there (the unit's PID namespace).</param>
    public static SandboxServiceRequest Application(string name, IReadOnlyList<string> command, string? pidFile = null)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.Count == 0) throw new ArgumentException("An application needs a command.", nameof(command));
        IReadOnlyList<string> run = pidFile is null
            ? command
            : ["/bin/sh", "-c", "echo $$ > \"$0\"; exec \"$@\"", pidFile, .. command];
        return new SandboxServiceRequest { Name = name, Command = run, Restart = SandboxServiceRestart.Never };
    }
}

/// <summary>An app on a host desktop: a name and the command that starts it.</summary>
public sealed record HostDesktopApp(string Name, IReadOnlyList<string> Command);

/// <summary>Options for a desktop in a Host Process unit, on this machine, under its OS sandbox.</summary>
/// <param name="HelperPath">hpd-computer-helper on this machine.</param>
/// <param name="Apps">Apps started once the desktop is ready (on Linux their process ids go to <see cref="SandboxDesktop.HostAppPidFile"/>).</param>
/// <param name="ReadablePaths">
/// Host paths the desktop's processes may read beyond the system directories: an app's own files, say. Nothing else
/// of the host exists for them; see <see cref="SandboxDesktop.WithHostDesktop"/>.
/// </param>
/// <param name="WindowManager">Linux: run Openbox (Windows draws its own frames).</param>
/// <param name="Display">Linux: the X display number the desktop's server takes; private to the unit.</param>
/// <param name="Account">macOS: the agent account whose GUI session, behind the console, is the desktop.</param>
/// <param name="AccountHome">macOS: that account's home, when it is not /Users/&lt;account&gt;.</param>
public sealed record HostDesktopOptions(
    string HelperPath,
    IReadOnlyList<HostDesktopApp>? Apps = null,
    IReadOnlyList<string>? ReadablePaths = null,
    bool WindowManager = true,
    string Display = ":99",
    string? Account = null,
    string? AccountHome = null);


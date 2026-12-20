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
    /// A headless desktop on this machine, in a Host Process unit under its OS sandbox (Linux, with Xvfb, D-Bus,
    /// AT-SPI and, for the window manager, Openbox installed). The unit's processes do not share a PID namespace there,
    /// so the whole desktop and its apps are one service (<c>hpd-desktop session</c>): the process ids D-Bus reports and
    /// the ids X11 windows carry then come from one namespace and match.
    /// <para>
    /// X11 and D-Bus are Unix sockets, which the sandbox otherwise forbids creating. They live in the unit's private
    /// /tmp. So sockets are allowed, the network stays blocked (abstract sockets are per network namespace), and the
    /// places host sockets live are hidden: home, /run and /var/run, /root, /mnt, /media and /srv. A host socket kept
    /// anywhere else would still be reachable; that is the limit of this isolation, and a container unit has no such
    /// limit.
    /// </para>
    /// </summary>
    public static SandboxSessionRequest WithHostDesktop(this SandboxSessionRequest request, LinuxHostDesktopOptions options)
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
            .. (options.Apps ?? []).SelectMany(app => new[] { "--app", $"{app.Name}={app.Command}" }),
        ];
        var hidden = new[] { "/run", "/var/run", "/root", "/mnt", "/media", "/srv", System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile) }
            .Where(path => !string.IsNullOrEmpty(path) && Directory.Exists(path))
            .Distinct(StringComparer.Ordinal);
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
                Rules =
                [
                    .. request.Isolation.Filesystem.Rules,
                    .. hidden.Select(path => new PathAccessRule { Kind = PathAccessRuleKind.DenyRead, Path = new HostPath(path), Reason = "host sockets live here" }),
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

/// <summary>Options for a headless Linux desktop in a Host Process unit, on this machine, under its OS sandbox.</summary>
/// <param name="HelperPath">hpd-computer-helper on this machine.</param>
/// <param name="Apps">Apps started once the desktop is ready, by name (their process ids go to <see cref="SandboxDesktop.HostAppPidFile"/>).</param>
/// <param name="ReadablePaths">
/// Host paths the desktop's processes may read beyond the system: an app's own files, say. The places host sockets
/// live (home, /run, /root, /mnt, /media, /srv) are hidden from the desktop; see <see cref="SandboxDesktop.WithHostDesktop"/>.
/// </param>
/// <param name="Display">The X display number the desktop's server takes; private to the unit, so any free-looking number will do.</param>
public sealed record LinuxHostDesktopOptions(
    string HelperPath,
    IReadOnlyList<(string Name, string Command)>? Apps = null,
    IReadOnlyList<string>? ReadablePaths = null,
    bool WindowManager = true,
    string Display = ":99");


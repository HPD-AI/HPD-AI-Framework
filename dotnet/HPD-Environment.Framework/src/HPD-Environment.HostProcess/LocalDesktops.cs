namespace HPD.Environment.HostProcess;

using HPD.Environment.Contracts;
using HPD.Environment.Runtime;

/// <summary>
/// Desktops on this machine that never touch the user's screen: on Linux a headless one, on Windows a desktop of the unit's own that is never
/// shown, on macOS the session of an agent account logged in behind the console. Their apps have no network.
/// </summary>
internal static class LocalDesktops
{
    /// <summary>The script that starts a Linux desktop's parts; it is copied next to the application.</summary>
    internal static string ScriptPath => Path.Combine(AppContext.BaseDirectory, "Desktop", "hpd-desktop");

    // Private to each unit, like the /tmp these are in.
    private const string LinuxHome = "/tmp/home", LinuxRuntime = "/tmp/xdg", LinuxAppPids = "/tmp/hpd-apps", LinuxDisplay = ":99";

    /// <summary>Where a Linux desktop writes the process id of an app that starts with it.</summary>
    internal static string LinuxPidFile(string app) => $"{LinuxAppPids}/{app}.pid";

    internal static string? Reject(DesktopDefinition desktop)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS())
            return "a desktop on this machine needs Linux, Windows or macOS.";
        string? extra =
            desktop.Image is not null ? nameof(desktop.Image)
            : desktop.HomeSize is not null ? nameof(desktop.HomeSize)
            : desktop.SharedMemory is not null ? nameof(desktop.SharedMemory)
            : desktop.SecurityProfile is not null ? nameof(desktop.SecurityProfile)
            : desktop.Screen is not null && !OperatingSystem.IsLinux() ? nameof(desktop.Screen)
            : desktop.WindowManager is not null && !OperatingSystem.IsLinux() ? nameof(desktop.WindowManager)
            : (desktop.Account ?? desktop.AccountHome) is not null && !OperatingSystem.IsMacOS() ? nameof(desktop.Account)
            : null;
        if (extra is not null)
            return $"{extra} does not apply to a desktop on this machine.";
        return OperatingSystem.IsMacOS() && string.IsNullOrWhiteSpace(desktop.Account)
            ? "on macOS it is the session of an agent account, so set Account."
            : null;
    }

    internal static DesktopPlan Plan(DesktopDefinition desktop, SandboxSessionRequest request) =>
        OperatingSystem.IsWindows() ? Windows(desktop, request)
        : OperatingSystem.IsMacOS() ? Mac(desktop, request)
        : Linux(desktop, request);

    /// <remarks>
    /// The unit's processes do not share a PID namespace, so the desktop and the apps that start with it are one service: the process ids D-Bus
    /// reports and the ones X11 windows carry then match. X11 and D-Bus are Unix sockets, which the sandbox otherwise forbids. They are allowed
    /// only because nothing of the host can be reached with them: the network is blocked, which covers abstract sockets, and the unit sees the
    /// system directories and its own paths, not /run, /var, or the host's /tmp and homes.
    /// </remarks>
    internal static DesktopPlan Linux(DesktopDefinition desktop, SandboxSessionRequest request)
    {
        if (!File.Exists(ScriptPath))
            throw new FileNotFoundException("The script that starts a desktop is not next to the application.", ScriptPath);
        IReadOnlyList<string> session =
        [
            "/bin/sh", ScriptPath, "session",
            .. desktop.WindowManager == false ? ["--no-window-manager"] : Array.Empty<string>(),
            .. desktop.Apps.Where(app => app.StartWithDesktop)
                .SelectMany(app => new[] { "--app", $"{app.Name}={string.Join(' ', app.Command.Select(ShellQuote))}" }),
        ];
        var isolation = request.Isolation;
        var variables = new Dictionary<string, string>(isolation.Environment.InjectedVariables, StringComparer.Ordinal)
        {
            ["DISPLAY"] = LinuxDisplay,
            ["HOME"] = LinuxHome,
            ["XDG_RUNTIME_DIR"] = LinuxRuntime,
            ["DBUS_SESSION_BUS_ADDRESS"] = $"unix:path={LinuxRuntime}/bus",
            ["NO_AT_BRIDGE"] = "0",
            ["GTK_MODULES"] = "gail:atk-bridge",
            ["HPD_APP_PIDS"] = LinuxAppPids,
        };
        if (desktop.Screen is { } screen)
            variables["HPD_SCREEN"] = $"{screen.Width}x{screen.Height}x24";
        return new DesktopPlan(request with
        {
            Isolation = isolation with
            {
                UnixSockets = new UnixSocketAccessPolicy { AllowAll = true },
                Filesystem = isolation.Filesystem with
                {
                    RootView = FilesystemRootView.SystemOnly,
                    Rules =
                    [
                        .. isolation.Filesystem.Rules,
                        .. desktop.ReadablePaths.Prepend(Path.GetDirectoryName(ScriptPath)!).Select(Path.GetFullPath).Distinct(StringComparer.Ordinal)
                            .Select(path => Rule(PathAccessRuleKind.AllowRead, path, "the desktop needs it")),
                    ],
                },
                Environment = isolation.Environment with { InjectedVariables = variables },
            },
            Unit = new SandboxUnitRequest
            {
                Services =
                [
                    new SandboxServiceRequest
                    {
                        Name = "desktop",
                        Command = session,
                        ReadinessCommand = ["/bin/sh", ScriptPath, "ready", "session"],
                        ReadinessTimeout = TimeSpan.FromSeconds(60),
                        Restart = SandboxServiceRestart.Never,
                    },
                ],
            },
        }, LinuxHome)
        {
            Essential = ["desktop"],
        };
    }

    /// <remarks>
    /// Windows draws and runs the desktop itself. A path the apps may read becomes a read-only folder of the unit, which is how an AppContainer
    /// is given files, and it can save nowhere in the user's own profile. Foreground input cannot reach a desktop that is never shown, and there is no screen to copy; windows can be captured.
    /// </remarks>
    internal static DesktopPlan Windows(DesktopDefinition desktop, SandboxSessionRequest request) => new(request with
    {
        Isolation = request.Isolation with
        {
            Interactive = request.Isolation.Interactive with { PrivateDesktop = true },
            Violations = request.Isolation.Violations with { Action = ProcessViolationAction.ObserveOnly },
        },
        Workspaces =
        [
            .. request.Workspaces,
            // A dot cannot be in the name of a folder an application declared.
            .. desktop.ReadablePaths.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase)
                .Select((path, index) => SandboxWorkspaceRequest.HostDirectory(path, AccessMode.ReadOnly, $"desktop.readable.{index}")),
        ],
        Unit = new SandboxUnitRequest { Services = AppServices(desktop) },
    }, Home: null);

    /// <remarks>
    /// The account's session launcher starts the processes there, as that account. Its apps read nothing under /Users but the account's home and
    /// the readable paths. An administrator sets the account up once with <c>hpd-session-launcher setup</c>.
    /// </remarks>
    internal static DesktopPlan Mac(DesktopDefinition desktop, SandboxSessionRequest request)
    {
        string account = desktop.Account!;
        string home = desktop.AccountHome ?? $"/Users/{account}";
        return new DesktopPlan(request with
        {
            Isolation = request.Isolation with
            {
                Interactive = request.Isolation.Interactive with { SessionAccount = account },
                Filesystem = request.Isolation.Filesystem with
                {
                    Rules =
                    [
                        .. request.Isolation.Filesystem.Rules,
                        Rule(PathAccessRuleKind.DenyRead, "/Users", "other accounts' homes and shared files"),
                        Rule(PathAccessRuleKind.AllowRead, home, "the agent account's own home"),
                        Rule(PathAccessRuleKind.AllowWrite, home, "the agent account's own home"),
                        .. desktop.ReadablePaths.Select(Path.GetFullPath).Distinct(StringComparer.Ordinal)
                            .Select(path => Rule(PathAccessRuleKind.AllowRead, path, "the desktop needs it")),
                    ],
                },
            },
            Unit = new SandboxUnitRequest { Services = AppServices(desktop) },
        }, home)
        {
            Claim = () => ClaimAccount(account),
        };
    }

    /// <summary>
    /// Holds an account for one desktop, across processes: two would type over each other in the same session. The system lets go of the file
    /// when the process ends, so nothing stale is left.
    /// </summary>
    internal static IDisposable ClaimAccount(string account, string? directory = null)
    {
        directory ??= Path.Combine(
            System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData, System.Environment.SpecialFolderOption.Create),
            "HPD-Environment", "desktops");
        Directory.CreateDirectory(directory);
        try
        {
            return new FileStream(
                Path.Combine(directory, Uri.EscapeDataString(account) + ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException error)
        {
            throw new AgentEnvironmentException(
                EnvironmentErrorCodes.DesktopInUse, $"Another desktop already uses account '{account}'. Close it, or set up another account.", error);
        }
    }

    private static SandboxServiceRequest[] AppServices(DesktopDefinition desktop) => desktop.Apps
        .Where(app => app.StartWithDesktop)
        .Select(app => new SandboxServiceRequest { Name = app.Name, Command = app.Command, Restart = SandboxServiceRestart.Never })
        .ToArray();

    private static PathAccessRule Rule(PathAccessRuleKind kind, string path, string reason) =>
        new() { Kind = kind, Path = new HostPath(path), Reason = reason };

    private static string ShellQuote(string argument) => "'" + argument.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
}

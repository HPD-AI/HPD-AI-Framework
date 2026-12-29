namespace HPD.Environment.Runtime;

using HPD.Environment.Contracts;

/// <summary>
/// A headless Linux desktop in a sandbox, on this machine and in a container alike. The script <c>hpd-desktop</c> starts its parts.
/// </summary>
/// <remarks>
/// A sandbox's commands do not share a PID namespace, so the desktop and the apps that start with it are one service: the process ids D-Bus
/// reports and the ones X11 windows carry then match. X11 and D-Bus are Unix sockets, which a sandbox otherwise forbids. Its own are in its
/// private <c>/tmp</c>, and the script has them listen nowhere else.
/// </remarks>
internal static class LinuxDesktop
{
    // Private to each unit, like the /tmp these are in.
    private const string Home = "/tmp/home", RuntimeFolder = "/tmp/xdg", AppPids = "/tmp/hpd-apps", Display = ":99";

    /// <summary>Where the desktop writes the process id of an app that starts with it.</summary>
    internal static string PidFile(string app) => $"{AppPids}/{app}.pid";

    /// <param name="script">The path of <c>hpd-desktop</c> in the sandbox.</param>
    internal static DesktopPlan Plan(DesktopDefinition desktop, SandboxSessionRequest request, string script)
    {
        var isolation = request.Isolation;
        var variables = new Dictionary<string, string>(isolation.Environment.InjectedVariables, StringComparer.Ordinal)
        {
            ["DISPLAY"] = Display,
            ["HOME"] = Home,
            ["XDG_RUNTIME_DIR"] = RuntimeFolder,
            ["DBUS_SESSION_BUS_ADDRESS"] = $"unix:path={RuntimeFolder}/bus",
            ["NO_AT_BRIDGE"] = "0",
            ["GTK_MODULES"] = "gail:atk-bridge",
            ["HPD_APP_PIDS"] = AppPids,
        };
        if (desktop.Screen is { } screen)
            variables["HPD_SCREEN"] = $"{screen.Width}x{screen.Height}x24";
        return new DesktopPlan(request with
        {
            Isolation = isolation with
            {
                UnixSockets = new UnixSocketAccessPolicy { AllowAll = true },
                Environment = isolation.Environment with { InjectedVariables = variables },
            },
            Unit = new SandboxUnitRequest
            {
                Services =
                [
                    new SandboxServiceRequest
                    {
                        Name = "desktop",
                        Command =
                        [
                            "/bin/sh", script, "session",
                            .. desktop.WindowManager == false ? ["--no-window-manager"] : Array.Empty<string>(),
                            .. desktop.Apps.Where(app => app.StartWithDesktop)
                                .SelectMany(app => new[] { "--app", $"{app.Name}={string.Join(' ', app.Command.Select(Quote))}" }),
                        ],
                        ReadinessCommand = ["/bin/sh", script, "ready", "session"],
                        ReadinessTimeout = TimeSpan.FromSeconds(60),
                        Restart = SandboxServiceRestart.Never,
                    },
                ],
            },
        }, Home)
        {
            Essential = ["desktop"],
        };
    }

    private static string Quote(string argument) => "'" + argument.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
}

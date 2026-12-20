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

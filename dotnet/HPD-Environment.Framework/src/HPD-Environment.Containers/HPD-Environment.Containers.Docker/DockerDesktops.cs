namespace HPD.Environment.Containers.Docker;

using HPD.Environment.Contracts;
using HPD.Environment.Runtime;

/// <summary>
/// A headless Linux desktop in a container. The image holds its parts and the account its apps run as (<c>Desktop/Dockerfile</c>); each part
/// is a service that starts when the one before it is ready.
/// </summary>
internal static class DockerDesktops
{
    /// <summary>The home directory of the image's account.</summary>
    internal const string Home = "/home/agent";

    private const string Script = "/opt/hpd/bin/hpd-desktop";

    internal static string? Reject(DesktopDefinition desktop) =>
        desktop.ReadablePaths.Count > 0 ? "ReadablePaths does not apply to a container; put the files in its image or in a folder."
        : (desktop.Account ?? desktop.AccountHome) is not null ? "Account does not apply to a container."
        : null;

    internal static DesktopPlan Plan(DesktopDefinition desktop, SandboxSessionRequest request)
    {
        string[] parts = ["display", "session-bus", "a11y-bus", "a11y-registry", .. desktop.WindowManager == false ? [] : new[] { "window-manager" }];
        return new DesktopPlan(request with
        {
            // Its container is its limit.
            Isolation = request.Isolation with { Mode = ProcessIsolationMode.ProviderDefault },
            Unit = new SandboxUnitRequest
            {
                ReadOnlyRootFilesystem = true,
                ScratchMounts = [new("/tmp"), new(Home, desktop.HomeSize ?? new ByteSize(512L << 20))],
                SharedMemory = desktop.SharedMemory ?? new ByteSize(256L << 20),
                SecurityProfile = desktop.SecurityProfile ?? SandboxSecurityProfile.Default,
                Services =
                [
                    .. parts.Select(part => new SandboxServiceRequest
                    {
                        // A dot cannot be in the name of an app.
                        Name = $"desktop.{part}",
                        Command = [Script, part],
                        Environment = part == "display" && desktop.Screen is { } screen
                            ? new Dictionary<string, string> { ["HPD_SCREEN"] = $"{screen.Width}x{screen.Height}x24" }
                            : new Dictionary<string, string>(),
                        ReadinessCommand = [Script, "ready", part],
                        ReadinessTimeout = TimeSpan.FromSeconds(30),
                        // Apps that are open survive these two. Without the display they are gone, and without either bus
                        // their accessibility tree is, for good: then the desktop has ended, and is replaced.
                        Restart = part is "a11y-registry" or "window-manager" ? SandboxServiceRestart.OnFailure : SandboxServiceRestart.Never,
                        MaxRestarts = 3,
                    }),
                    .. desktop.Apps.Where(app => app.StartWithDesktop)
                        .Select(app => new SandboxServiceRequest { Name = app.Name, Command = app.Command, Restart = SandboxServiceRestart.Never }),
                ],
            },
        }, Home)
        {
            Essential = parts.Select(part => $"desktop.{part}").ToArray(),
        };
    }
}

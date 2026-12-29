namespace HPD.Environment.Containers.Docker;

using HPD.Environment.Contracts;
using HPD.Environment.Runtime;

/// <summary>A headless Linux desktop in a sandbox of the environment's container. The image holds its parts (<c>Desktop/Dockerfile</c>).</summary>
internal static class DockerDesktops
{
    internal static string? Reject(DesktopDefinition desktop) =>
        desktop.ReadablePaths.Count > 0 ? "ReadablePaths does not apply to a container; put the files in its image or in a folder."
        : (desktop.Account ?? desktop.AccountHome) is not null ? "Account does not apply to a container."
        : null;

    internal static DesktopPlan Plan(DesktopDefinition desktop, SandboxSessionRequest request) => LinuxDesktop.Plan(desktop, request, SandboxHelperFiles.Desktop);
}

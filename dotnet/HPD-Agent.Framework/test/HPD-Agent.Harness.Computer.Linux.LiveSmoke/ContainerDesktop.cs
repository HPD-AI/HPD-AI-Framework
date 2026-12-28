using HPD.Environment.Containers.Docker;

namespace HPD.Agent.ToolHarness.Computer.LiveSmoke;

/// <summary>
/// A desktop in a container, from the smoke image, which has the GTK fixture in it. Network blocked, read-only root, uid 1000. Nothing touches
/// the host's display.
/// </summary>
internal static class ContainerDesktop
{
    public static Task<LiveDesktop> StartAsync(string image, bool windowManager) => LiveDesktop.OpenAsync(new DockerEnvironment(image)
    {
        Engine = new DockerContainersProviderOptions
        {
            EngineSocketPath = System.Environment.GetEnvironmentVariable("HPD_CONTAINER_ENGINE_SOCKET") ?? "/var/run/docker.sock",
            // The image was built on this host a moment ago and has no registry digest; trusting a local tag is this host's decision.
            AllowUnpinnedImages = true,
        },
        Desktops =
        {
            [LiveDesktop.Name] = new()
            {
                Apps = [new(OpenCheck.App, LiveDesktop.WithPid("python3", "/opt/hpd/fixture/gtk_fixture.py")) { StartWithDesktop = true }],
                WindowManager = windowManager,
            },
        },
    });
}

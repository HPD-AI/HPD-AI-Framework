using System.Text;
using HPD.Agent.Sandbox;
using HPD.Agent.Sandbox.Desktop;
using HPD.Agent.ToolHarness.Computer.Sandbox;
using HPD.Environment.Contracts;
using HPD.Environment.Containers.Docker;

namespace HPD.Agent.ToolHarness.Computer.LiveSmoke;

/// <summary>
/// A desktop in a Docker Containers sandbox unit, made the way an agent's workspace would make it: the Agent's sandbox
/// middleware, a <see cref="SandboxSessionRequest"/> with <see cref="SandboxDesktop.WithLinuxDesktop"/>, and the GTK
/// fixture as an application service. Network blocked, read-only root, uid 1000. Nothing touches the host's display.
/// </summary>
internal sealed class ContainerDesktop : IAsyncDisposable
{
    private const string FixturePidFile = "/tmp/fixture.pid";
    private readonly EnvironmentSandboxMiddleware _middleware;
    private readonly string _state;

    private ContainerDesktop(EnvironmentSandboxMiddleware middleware, string state, ISandboxSession session, int fixturePid)
    {
        _middleware = middleware;
        _state = state;
        Session = session;
        FixtureProcessId = fixturePid;
    }

    public ISandboxSession Session { get; }

    /// <summary>The fixture's process id in the unit's PID namespace, which is the one AT-SPI reports.</summary>
    public int FixtureProcessId { get; }

    public static async Task<ContainerDesktop> StartAsync(string image, bool windowManager, Action<string> diagnostics)
    {
        string state = Path.Combine(Path.GetTempPath(), "hpd-desktop-smoke-" + Guid.NewGuid().ToString("N"));
        var request = new SandboxSessionRequest
        {
            Isolation = ProcessIsolationPolicy.Default with
            {
                Mode = ProcessIsolationMode.Isolated,
                Network = ProcessIsolationPolicy.Default.Network with { Mode = NetworkEgressMode.Blocked },
                Degradation = ProcessIsolationDegradationPolicy.FailClosed with
                {
                    Mode = ProcessIsolationDegradationMode.AllowProviderDegraded,
                    AllowDegradedFeatures = [StandardSandboxEnvironmentCapabilities.SymlinkHandling.Value],
                },
            },
            Workspaces =
            [
                SandboxWorkspaceRequest.HostDirectory("/tmp/workspace", executionPath: "/tmp/workspace") with
                {
                    Source = new ContentSelector
                    {
                        Kind = ContentSelectorKind.ProviderSource,
                        ProviderSource = new ProviderSourceSelection(DockerContainersProviderDescriptor.ProviderId, "desktop-smoke"),
                    },
                },
            ],
        }.WithLinuxDesktop(
            new SandboxImageRequest { Reference = image, Pull = SandboxImagePullPolicy.Never },
            new LinuxDesktopOptions(WindowManager: windowManager, Applications:
            [
                SandboxDesktop.Application("fixture", ["python3", "/opt/hpd/fixture/gtk_fixture.py"], FixturePidFile),
            ]));

        var middleware = new EnvironmentSandboxMiddleware(
            new DockerContainersProviderModule(new DockerContainersProviderOptions
            {
                EngineSocketPath = System.Environment.GetEnvironmentVariable("HPD_CONTAINER_ENGINE_SOCKET") ?? "/var/run/docker.sock",
                WorkloadStateRoot = state,
                // The image was built on this host a moment ago and has no registry digest; trusting a local tag is
                // this host's decision (a request is held to digests unless the host says otherwise).
                AllowUnpinnedImages = true,
            }),
            request);
        try
        {
            await middleware.InitializeAsync();
            var session = middleware.Session!;
            foreach (var service in session.Services!.Services)
                diagnostics($"  (service {service.Name}: {service.State})\n");
            session.Services.ServiceChanged += s => diagnostics($"  (service {s.Name}: {s.State}{(s.Message is { } m ? " - " + m : "")})\n");
            return new ContainerDesktop(middleware, state, session, await ReadPidAsync(session));
        }
        catch
        {
            await middleware.DisposeAsync();
            throw;
        }
    }

    private static async Task<int> ReadPidAsync(ISandboxSession session)
    {
        var until = DateTime.UtcNow.AddSeconds(15);
        while (true)
        {
            var result = await session.Execution.EnvironmentRuntime!.RunProcessAsync(new ProcessInvocationSpec
            {
                Target = session.Execution.ExecutionTarget,
                Command = new ProcessCommandSpec { FileName = "/bin/cat", Arguments = [FixturePidFile] },
                Isolation = session.Execution.Isolation,
            });
            if (result.ExitCode == 0 && int.TryParse(Encoding.UTF8.GetString(result.Output.Stdout.CapturedBytes.Span).Trim(), out int pid))
                return pid;
            if (DateTime.UtcNow > until) throw new InvalidOperationException("the fixture service never wrote its process id");
            await Task.Delay(100);
        }
    }

    public async ValueTask DisposeAsync()
    {
        try { await _middleware.DisposeAsync(); }
        finally
        {
            try { Directory.Delete(_state, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}

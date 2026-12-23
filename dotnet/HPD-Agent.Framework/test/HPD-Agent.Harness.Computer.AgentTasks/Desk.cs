using HPD.Agent.Sandbox;
using HPD.Agent.Sandbox.Desktop;
using HPD.Environment.Contracts;
using HPD.Environment.HostProcess;

namespace HPD.Agent.ToolHarness.Computer.AgentTasks;

/// <summary>A task's desktop, made for one run and gone with it: the sandboxed unit, and the directory the run may write to.</summary>
internal sealed class Desk : IAsyncDisposable
{
    private readonly string _dir;

    private Desk(string dir, DesktopRun run, EnvironmentSandboxMiddleware unit) => (_dir, Run, Unit) = (dir, run, unit);

    public DesktopRun Run { get; }
    public EnvironmentSandboxMiddleware Unit { get; }

    /// <summary>Starts the desktop and has the run open what it needs. <paramref name="mcp"/>: a manifest whose server runs beside the app.</summary>
    public static async Task<Desk> OpenAsync(DesktopTask task, string? mcp, CancellationToken ct)
    {
        // Outside /tmp, which every unit has its own of.
        var dir = Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile), ".cache", "hpd-agent-tasks", Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        var run = task.Begin(dir);
        var desk = new Desk(dir, run, new EnvironmentSandboxMiddleware(new HostProcessProviderModule(), Request(run, dir, mcp)));
        try
        {
            await desk.Unit.InitializeAsync(ct).ConfigureAwait(false);
            await run.OpenAsync(ct).ConfigureAwait(false);
            return desk;
        }
        catch
        {
            await desk.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static SandboxSessionRequest Request(DesktopRun run, string dir, string? mcp)
    {
        var request = new SandboxSessionRequest
        {
            Isolation = ProcessIsolationPolicy.Default with
            {
                Mode = ProcessIsolationMode.Isolated,
                Violations = ProcessViolationPolicy.Default with { Action = ProcessViolationAction.ObserveOnly },
                Environment = EnvironmentAccessPolicy.Default with { InjectedVariables = new Dictionary<string, string> { ["HPD_SCREEN"] = run.Screen } },
                Filesystem = FilesystemAccessPolicy.Default with { Rules = [new PathAccessRule { Kind = PathAccessRuleKind.AllowWrite, Path = new HostPath(dir), Reason = "the app's state" }] },
            },
        }.WithHostDesktop(new HostDesktopOptions(
            Apps: [run.App, .. mcp is null ? [] : new[] { McpDesktop.Server(mcp) }],
            ReadablePaths: [.. run.ReadablePaths, .. mcp is null ? [] : new[] { McpDesktop.ReadablePath(mcp) }]));
        return request with
        {
            Unit = request.Unit! with
            {
                Services =
                [
                    .. request.Unit.Services,
                    new SandboxServiceRequest
                    {
                        Name = "ready", Command = ["/bin/sleep", "infinity"], Restart = SandboxServiceRestart.Never,
                        ReadinessCommand = ["/bin/sh", "-c", run.Ready], ReadinessTimeout = TimeSpan.FromSeconds(60),
                    },
                ],
            },
        };
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await Run.DisposeAsync().ConfigureAwait(false);
            await Unit.DisposeAsync().ConfigureAwait(false);
        }
        finally { Directory.Delete(_dir, recursive: true); }
    }
}

using HPD.Environment.Contracts;
using HPD.Environment.HostProcess;

namespace HPD.Agent.ToolHarness.Computer.AgentTasks;

/// <summary>A task's desktop, made for one run and gone with it: the sandboxed unit, and the directory the run may write to.</summary>
internal sealed class Desk : IAsyncDisposable
{
    /// <summary>The name the desktop has in its environment.</summary>
    public const string Name = "task";

    private readonly string _dir;
    private readonly OpenedEnvironment _environment;

    private Desk(string dir, DesktopRun run, OpenedEnvironment environment, IOpenDesktop desktop) =>
        (_dir, Run, _environment, Desktop) = (dir, run, environment, desktop);

    public DesktopRun Run { get; }

    public IOpenDesktop Desktop { get; }

    /// <summary>What a runtime is given: this desktop's environment, already open.</summary>
    public IAgentEnvironment Environment => _environment;

    /// <summary>Starts the desktop and has the run open what it needs. <paramref name="mcp"/>: a manifest whose server runs beside the app.</summary>
    public static async Task<Desk> OpenAsync(DesktopTask task, string? mcp, CancellationToken ct)
    {
        // Outside /tmp, which every desktop has its own of.
        var dir = Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile), ".cache", "hpd-agent-tasks", Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        DesktopRun? run = null;
        IEnvironmentSession? session = null;
        try
        {
            run = task.Begin(dir);
            DesktopApp[] apps = [run.App, .. mcp is null ? [] : new[] { McpDesktop.Server(mcp) }];
            var environment = new LocalEnvironment(dir)
            {
                Desktops =
                {
                    [Name] = new()
                    {
                        Apps = [.. apps.Select(app => app with { StartWithDesktop = true })],
                        ReadablePaths = [.. run.ReadablePaths, .. mcp is null ? [] : new[] { McpDesktop.ReadablePath(mcp) }],
                        Screen = run.Screen,
                    },
                },
            };
            session = await environment.OpenAsync(new EnvironmentOpenRequest { RuntimeId = "agent-tasks" }, ct).ConfigureAwait(false);
            var access = await session.ForAgentAsync(new AgentEnvironmentSettings { Commands = false, Desktop = AgentDesktopChoice.Named(Name) }, ct).ConfigureAwait(false);
            var desktop = await access.Desktop!.OpenAsync(ct).ConfigureAwait(false);
            await ReadyAsync(desktop, run.Ready, ct).ConfigureAwait(false);
            await run.OpenAsync(ct).ConfigureAwait(false);
            return new Desk(dir, run, new OpenedEnvironment(environment, session, desktop), desktop);
        }
        catch
        {
            await CloseAsync(run, session, dir).ConfigureAwait(false);
            throw;
        }
    }

    private static async Task ReadyAsync(IOpenDesktop desktop, string script, CancellationToken ct)
    {
        for (var until = DateTime.UtcNow.AddSeconds(60); ; await Task.Delay(250, ct).ConfigureAwait(false))
        {
            await using var process = await desktop.StartClientAsync(new DesktopClient("/bin/sh") { Arguments = ["-c", script] }, ct).ConfigureAwait(false);
            await process.CloseStdinAsync(ct).ConfigureAwait(false);
            if ((await process.WaitAsync(ct).ConfigureAwait(false)).ExitCode == 0) return;
            if (DateTime.UtcNow > until) throw new TimeoutException($"The desktop was not ready in time: {script}");
        }
    }

    public ValueTask DisposeAsync() => CloseAsync(Run, _environment.Session, _dir);

    private static async ValueTask CloseAsync(DesktopRun? run, IEnvironmentSession? session, string dir)
    {
        try
        {
            if (run is not null) await run.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            try
            {
                if (session is not null) await session.DisposeAsync().ConfigureAwait(false);
            }
            finally { Directory.Delete(dir, recursive: true); }
        }
    }

    /// <summary>An environment that is open already, because the task prepares it before the agent starts and judges it after; closing a runtime does not close it.</summary>
    private sealed class OpenedEnvironment(IAgentEnvironment environment, IEnvironmentSession session, IOpenDesktop desktop) : IAgentEnvironment, IEnvironmentSession, IAgentCompanionHost
    {
        public IEnvironmentSession Session => session;
        public EnvironmentFeatures Features => environment.Features;
        public string Id => session.Id;
        public EnvironmentHealth Health => session.Health;
        public ValueTask<IEnvironmentSession> OpenAsync(EnvironmentOpenRequest request, CancellationToken cancellationToken = default) => new(this);
        public ValueTask<IAgentEnvironmentAccess> ForAgentAsync(AgentEnvironmentSettings settings, CancellationToken cancellationToken = default) => session.ForAgentAsync(settings, cancellationToken);
        public ValueTask<IAgentCompanion> StartCompanionAsync(AgentEnvironmentSettings settings, AgentCompanionRequest request, CancellationToken cancellationToken = default) => McpDesktop.ConnectAsync(desktop, cancellationToken);
        public ValueTask DisposeAsync() => default;
    }
}

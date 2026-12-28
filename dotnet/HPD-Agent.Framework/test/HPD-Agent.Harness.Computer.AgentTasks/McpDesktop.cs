using System.Text.Json;
using HPD.Agent;
using HPD.Agent.MCP;
using HPD.Agent.Sandbox;
using HPD.Agent.Sandbox.Desktop;
using HPD.Environment.Contracts;

namespace HPD.Agent.ToolHarness.Computer.AgentTasks;

/// <summary>
/// An MCP server driving the task's desktop in place of the computer harness, so other tools meet the same tasks, model,
/// turns and judges. The server runs in the desktop's own session, beside the apps, as on a real desktop: a process of its
/// own in the unit would not see the apps' processes, which such servers expect to. A socket in the unit carries its stdio.
/// </summary>
internal static class McpDesktop
{
    private const string Socket = "/tmp/mcp.sock";

    /// <summary>The manifest's one server, as an app of the desktop.</summary>
    public static HostDesktopApp Server(string manifest)
    {
        var server = Read(manifest);
        string[] environment = [.. (server.Environment ?? []).Select(e => $"{e.Key}={e.Value}")];
        return new HostDesktopApp("mcp", ["socat", $"UNIX-LISTEN:{Socket}", $"EXEC:{string.Join(' ', ["env", .. environment, server.Command!, .. server.Arguments])}"]);
    }

    /// <summary>The directory of the server's program, which the unit must be able to read.</summary>
    public static string ReadablePath(string manifest) => Path.GetDirectoryName(Read(manifest).Command)!;

    private static McpServerConfig Read(string manifest)
    {
        using var json = JsonDocument.Parse(File.ReadAllText(manifest));
        var server = json.RootElement.GetProperty("servers").EnumerateArray().Single();
        return new McpServerConfig
        {
            Command = server.GetProperty("command").GetString(),
            Arguments = [.. server.GetProperty("arguments").EnumerateArray().Select(a => a.GetString()!)],
            Environment = server.TryGetProperty("environment", out var e) ? e.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString()) : null,
        };
    }

    public static AgentConfig WithMcpDesktop(this AgentConfig agent, string manifest, ISandboxSession desktop) =>
        agent.WithMcp(manifest, o =>
        {
            o.ProcessProvider = new UnitProcesses(desktop.Execution);
            o.Protocol.DiscoveryTimeout = TimeSpan.FromSeconds(60);
        });

    /// <summary>Connects to the server the desktop runs, whatever command the caller names.</summary>
    private sealed class UnitProcesses(HPD.Agent.Middleware.RuntimeProcessExecutionBinding unit) : IProcessProvider
    {
        private readonly IProcessProvider _inner = unit.ProcessProvider;

        private ProcessInvocationSpec InUnit(ProcessInvocationSpec spec) => spec with
        {
            Target = unit.ExecutionTarget,
            Command = new ProcessCommandSpec { FileName = "socat", Arguments = ["-", $"UNIX-CONNECT:{Socket},retry=100,interval=0.2"] },
            Isolation = unit.Isolation,
            PersistResource = false,
            ObservationRetention = ObservationRetentionPolicy.None,
        };

        public ProviderId ProviderId => _inner.ProviderId;
        public ValueTask<IProcessInvocationHandle> StartAsync(ProcessInvocationSpec spec, IProcessOutputSink? output = null, CancellationToken cancellationToken = default) => _inner.StartAsync(InUnit(spec), output, cancellationToken);
        public ValueTask<ProcessInvocationResult> RunAsync(ProcessInvocationSpec spec, IProcessOutputSink? output = null, CancellationToken cancellationToken = default) => _inner.RunAsync(InUnit(spec), output, cancellationToken);
        public ValueTask SignalAsync(TargetHandle<ProcessInvocation> process, ProcessSignal signal, CancellationToken cancellationToken = default) => _inner.SignalAsync(process, signal, cancellationToken);
        public ValueTask ResizeTerminalAsync(TargetHandle<ProcessInvocation> process, TerminalSpec size, CancellationToken cancellationToken = default) => _inner.ResizeTerminalAsync(process, size, cancellationToken);
        public ValueTask<ProcessInvocationResult> WaitAsync(TargetHandle<ProcessInvocation> process, CancellationToken cancellationToken = default) => _inner.WaitAsync(process, cancellationToken);
        public IAsyncEnumerable<ProcessOutputChunk> ReadOutputAsync(TargetHandle<ProcessInvocation> process, CancellationToken cancellationToken = default) => _inner.ReadOutputAsync(process, cancellationToken);
    }
}

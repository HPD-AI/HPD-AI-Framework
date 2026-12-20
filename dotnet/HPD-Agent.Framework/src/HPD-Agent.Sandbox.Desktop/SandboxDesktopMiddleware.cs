using HPD.Agent.Middleware;
using HPD.Environment.Contracts;

namespace HPD.Agent.Sandbox.Desktop;

/// <summary>
/// The desktop of the run's sandbox, as a runtime capability: a harness or middleware takes it from
/// <c>RuntimeCapabilities.TryGet&lt;RuntimeDesktopBinding&gt;(...)</c>, the way the coding tools take the process
/// binding, and starts its apps there (a browser, the app under test) or connects a client to it (the computer
/// harness, a recorder). The desktop itself comes from the sandbox request (<see cref="SandboxDesktop"/>); this says
/// how to use it. The sandbox session is looked up when the binding is used, so it does not matter whether
/// <see cref="SandboxDesktopMiddleware"/> runs before or after the sandbox's own middleware.
/// </summary>
public sealed class RuntimeDesktopBinding
{
    private readonly IRuntimeCapabilityRegistry _capabilities;

    internal RuntimeDesktopBinding(IRuntimeCapabilityRegistry capabilities) => _capabilities = capabilities;

    /// <summary>The run's sandbox session, when the run has one.</summary>
    public ISandboxSession? Session => _capabilities.TryGet<ISandboxSession>(out var session) ? session : null;

    /// <summary>The run's sandbox session, or why the run has no desktop.</summary>
    public ISandboxSession RequireSession() => Session ?? throw new InvalidOperationException(
        "The run has no sandbox session, so it has no desktop: configure WithSandbox(...) with a desktop request (SandboxDesktop.WithHostDesktop or WithLinuxDesktop).");

    /// <summary>The policy of an app on the desktop: the unit's own (sandboxed).</summary>
    public ProcessIsolationPolicy AppIsolation => RequireSession().Execution.Isolation;

    /// <summary>The policy of a desktop client, a trusted process that reads and drives the apps (<see cref="SandboxDesktop.ClientIsolation(ISandboxSession)"/>).</summary>
    public ProcessIsolationPolicy ClientIsolation => SandboxDesktop.ClientIsolation(RequireSession());

    /// <summary>
    /// Starts an app on the desktop, in the sandbox's unit under the app policy, in the background; its output is
    /// streamed. The caller owns the handle (disposing it stops the app); the unit's end stops it too.
    /// </summary>
    public ValueTask<IProcessInvocationHandle> StartAppAsync(IReadOnlyList<string> command,
        IReadOnlyDictionary<string, string?>? environment = null, CancellationToken cancellationToken = default) =>
        StartAsync(command, environment, AppIsolation, cancellationToken);

    /// <summary>Starts a desktop client (under <see cref="ClientIsolation"/>): code the host trusts, nothing the model chose.</summary>
    public ValueTask<IProcessInvocationHandle> StartClientAsync(IReadOnlyList<string> command,
        IReadOnlyDictionary<string, string?>? environment = null, CancellationToken cancellationToken = default) =>
        StartAsync(command, environment, ClientIsolation, cancellationToken);

    private ValueTask<IProcessInvocationHandle> StartAsync(IReadOnlyList<string> command,
        IReadOnlyDictionary<string, string?>? environment, ProcessIsolationPolicy isolation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.Count == 0) throw new ArgumentException("An app needs a command.", nameof(command));
        var execution = RequireSession().Execution;
        return execution.ProcessProvider.StartAsync(new ProcessInvocationSpec
        {
            Target = execution.ExecutionTarget,
            Role = ProcessRole.Sidecar,
            Command = new ProcessCommandSpec
            {
                FileName = command[0],
                Arguments = command.Skip(1).ToArray(),
                Environment = environment ?? new Dictionary<string, string?>(),
            },
            // Streamed, not captured: an app runs for as long as the desktop and its output is nobody's record.
            Io = new ProcessIoSpec
            {
                StandardOutput = new ProcessOutputSpec { Capture = false, Stream = true },
                StandardError = new ProcessOutputSpec { Capture = false, Stream = true },
            },
            Policy = new ProcessInvocationPolicy { AllowBackground = true, StopProcessTree = true, StopOnRunCancellation = false },
            Isolation = isolation,
            PersistResource = false,
            ObservationRetention = ObservationRetentionPolicy.None,
        }, cancellationToken: cancellationToken);
    }
}

/// <summary>
/// Publishes the run's sandbox desktop (<see cref="RuntimeDesktopBinding"/>) before every turn, next to the process
/// and workspace bindings <see cref="EnvironmentSandboxMiddleware"/> publishes. It starts nothing: the desktop is the
/// sandbox's, and what runs on it is its users' business. Add it with <c>AgentRuntimeBuilder.WithSandboxDesktop()</c>.
/// </summary>
public sealed class SandboxDesktopMiddleware : IAgentMiddleware
{
    public Task BeforeMessageTurnAsync(BeforeMessageTurnContext context, CancellationToken cancellationToken)
    {
        Publish(context.RuntimeCapabilities);
        return Task.CompletedTask;
    }

    /// <summary>Publishes the binding into a run's capabilities (what the turn hook does).</summary>
    public static RuntimeDesktopBinding Publish(IRuntimeCapabilityRegistry capabilities)
    {
        ArgumentNullException.ThrowIfNull(capabilities);
        var binding = new RuntimeDesktopBinding(capabilities);
        capabilities.Set(binding);
        return binding;
    }
}

/// <summary>Adds the sandbox desktop to every agent of a runtime.</summary>
public static class AgentRuntimeBuilderSandboxDesktopExtensions
{
    /// <summary>
    /// Publishes the run's sandbox desktop (<see cref="RuntimeDesktopBinding"/>) for every agent. The sandbox comes
    /// from <c>WithSandbox(...)</c> with a desktop request (<see cref="SandboxDesktop"/>).
    /// </summary>
    public static AgentRuntimeBuilder WithSandboxDesktop(this AgentRuntimeBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.ReplaceMiddleware<SandboxDesktopMiddleware>(new SandboxDesktopMiddleware());
    }
}

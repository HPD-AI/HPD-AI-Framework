using HPD.Environment.Contracts;

namespace HPD.Agent.Middleware;

/// <summary>
/// Runtime-selected process capability and execution target for one agent runtime.
/// Long-lived subsystems capture this value instead of inventing a target route.
/// </summary>
public sealed record RuntimeProcessExecutionBinding
{
    /// <summary>Identifies the lifetime of this execution binding.</summary>
    public Guid BindingId { get; } = Guid.NewGuid();
    /// <summary>Identifies the opened environment. It is another one each time the environment opens.</summary>
    public required string EnvironmentId { get; init; }
    /// <summary>The name the application knows the environment by. It stays the same when the environment opens again.</summary>
    public string? EnvironmentName { get; init; }
    /// <summary>The name of the sandbox the processes run in.</summary>
    public string? SandboxName { get; init; }
    public required long EnvironmentRevision { get; init; }
    /// <summary>Platform of the selected execution environment.</summary>
    public PlatformSpec? Platform { get; init; }
    /// <summary>The commands that the application put into the sandbox, sorted. Others may be there as well.</summary>
    public IReadOnlyList<string> Programs { get; init; } = [];
    public SandboxEnforcementLocation? EnforcementLocation { get; init; }
    public required IProcessProvider ProcessProvider { get; init; }
    public required TargetHandle<ExecutionUnit> ExecutionTarget { get; init; }
    /// <summary>
    /// Workspace content instance shared with model-facing file tools. The
    /// composition layer sets this value; independently constructed bindings
    /// may omit it when they do not expose a workspace.
    /// </summary>
    public EnvironmentContentIdentity? WorkspaceContent { get; init; }
    /// <summary>Sandbox policy applied to tool-owned processes in this session.</summary>
    public ProcessIsolationPolicy Isolation { get; init; } =
        ProcessIsolationPolicy.Default;
}

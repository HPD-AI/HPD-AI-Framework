#nullable enable

namespace HPD.Environment.Contracts;

public sealed record SandboxExecutionContext
{
    public required PlatformSpec HostPlatform { get; init; }
    public required PlatformSpec ExecutionPlatform { get; init; }
    public required SandboxEnforcementLocation EnforcementLocation { get; init; }
    public ResourceScope? Scope { get; init; }
}

public enum SandboxEnforcementLocation
{
    Host,
    Guest,
    Container,
    Hypervisor,
    Provider,
    Remote,
}

public sealed record SandboxPlanEnvelope
{
    public static SchemaId DefaultSchemaId { get; } = new("hpd.agent.sandbox.plan");

    public required SchemaId SchemaId { get; init; } = DefaultSchemaId;
    public required PlatformSpec ExecutionPlatform { get; init; }
    public required SandboxEnforcementLocation EnforcementLocation { get; init; }
    public required SandboxIsolationPlan Plan { get; init; }

    /// <summary>The sandbox the process belongs to. What enforces its rules, such as an internet filter, is kept until that sandbox closes.</summary>
    public string? Sandbox { get; init; }
    public IReadOnlyList<Diagnostic> Diagnostics { get; init; } = [];
    public IReadOnlyList<ProviderExtensionData> ProviderExtensions { get; init; } = [];
}

public interface ISandboxPlanner
{
    ValueTask<SandboxPlanEnvelope> PlanAsync(
        ProcessInvocationSpec invocation,
        SandboxExecutionContext context,
        CancellationToken cancellationToken = default);
}

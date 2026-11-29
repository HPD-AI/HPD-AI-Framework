namespace HPD.Agent.AspNetCore.DependencyInjection;

/// <summary>One hosted agent profile: its default agent, its runtime recipe, and transport options.</summary>
internal sealed record HPDAgentHostRegistration(
    string Name,
    Func<IServiceProvider, CancellationToken, Task<AgentConfig>> Definition,
    Action<AgentRuntimeBuilder>? Configure,
    HPD.Agent.Hosting.Lifecycle.HPDAgentHostTransportOptions Transport);

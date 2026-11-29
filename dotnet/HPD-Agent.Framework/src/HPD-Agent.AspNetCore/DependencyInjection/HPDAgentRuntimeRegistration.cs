namespace HPD.Agent.AspNetCore.DependencyInjection;

/// <summary>One hosted runtime: its name, its runtime recipe, and its transport options.</summary>
/// <param name="Name">The runtime's name: the key endpoint mapping and keyed services select it by. It is not an agent id.</param>
/// <param name="Configure">The runtime recipe, given the application's services and the runtime builder.</param>
/// <param name="Transport">The host transport options.</param>
internal sealed record HPDAgentRuntimeRegistration(
    string Name,
    Action<IServiceProvider, AgentRuntimeBuilder> Configure,
    HPD.Agent.Hosting.Lifecycle.HPDAgentHostTransportOptions Transport);

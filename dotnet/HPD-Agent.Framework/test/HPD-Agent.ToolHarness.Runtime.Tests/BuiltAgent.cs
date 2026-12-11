using HPD.Agent.Middleware;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests;

/// <summary>
/// A runtime whose only agent is one definition, built eagerly, for tests that inspect the built agent's
/// per-agent internals (its tools, middleware, and captured run configuration). Disposing it disposes the runtime.
/// </summary>
internal sealed class BuiltAgent : IAsyncDisposable
{
    private BuiltAgent(AgentRuntime runtime, Agent agent)
    {
        Runtime = runtime;
        Agent = agent;
    }

    public AgentRuntime Runtime { get; }

    public Agent Agent { get; }

    public static implicit operator Agent(BuiltAgent built) => built.Agent;

    public ChatOptions? DefaultOptions => Agent.DefaultOptions;

    public HPD.Agent.Providers.ProviderComposition? ProviderComposition => Runtime.ProviderComposition;

    public IReadOnlyList<IAgentMiddleware> Middlewares => Agent.Middlewares;

    public AgentRunConfig CaptureRunConfig(AgentRunConfig? runConfig) => Agent.CaptureRunConfig(runConfig);

    public ValueTask<AgentCapabilityInspectionSnapshot> InspectCapabilitiesAsync(CancellationToken cancellationToken = default) =>
        Runtime.InspectCapabilitiesAsync(Agent.AgentId, cancellationToken);

    public ValueTask<AgentCapabilityRefreshResult> RefreshCapabilitiesAsync(CancellationToken cancellationToken = default) =>
        Runtime.RefreshCapabilitiesAsync(Agent.AgentId, cancellationToken);

    public Task<ThreadHandle> CreateSessionAsync(string? sessionId = null, CancellationToken cancellationToken = default) =>
        Runtime.CreateSessionAsync(sessionId, cancellationToken: cancellationToken);

    public AgentRun RunAsync(AgentInputEvent input, CancellationToken cancellationToken = default) =>
        Runtime.RunAsync(input with { AgentId = input.AgentId ?? Agent.AgentId }, cancellationToken);

    public Task<AgentTurnResult> RunAsync(string message, string? sessionId = null, string? threadId = null,
        AgentRunConfig? runConfig = null, CancellationToken cancellationToken = default) =>
        Runtime.RunAsync(message, sessionId, threadId, Agent.AgentId, runConfig, cancellationToken: cancellationToken);

    /// <summary>Builds a runtime with <paramref name="definition"/> as its default agent and builds that agent.</summary>
    /// <param name="definition">The agent definition.</param>
    /// <param name="configureRuntime">Runtime-wide configuration (services, stores, shared middleware).</param>
    public static async Task<BuiltAgent> BuildAsync(AgentConfig definition, Action<AgentRuntimeBuilder>? configureRuntime = null)
    {
        var builder = new AgentRuntimeBuilder()
            .WithEventComposition(Infrastructure.TestEventComposition.Current);
        configureRuntime?.Invoke(builder);
        var runtime = await builder.AddAgent("test-agent", definition).BuildAsync();
        try
        {
            return new BuiltAgent(runtime, await runtime.GetAgentAsync("test-agent"));
        }
        catch
        {
            await runtime.DisposeAsync();
            throw;
        }
    }

    /// <summary>Wraps a built runtime and its default agent, built now.</summary>
    public static async Task<BuiltAgent> ForDefaultAgentAsync(AgentRuntime runtime)
    {
        try
        {
            return new BuiltAgent(runtime, await runtime.GetAgentAsync(null));
        }
        catch
        {
            await runtime.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// The harness factories the build of <paramref name="definition"/> selects from its harness references,
    /// read from the internal agent build without building the agent.
    /// </summary>
    public static async Task<List<ToolHarnessFactory>> SelectedHarnessesAsync(AgentConfig definition)
    {
        await using var runtime = await new AgentRuntimeBuilder()
            .WithEventComposition(Infrastructure.TestEventComposition.Current)
            .BuildAsync();
        var build = new AgentInstanceBuilder(definition.Clone(), runtime, "test-agent", sourceDirectory: null);
        build.ResolveConfigToolHarnesses();
        return build._selectedToolHarnessFactories;
    }

    public ValueTask DisposeAsync() => Runtime.DisposeAsync();
}

internal static class BuiltAgentDefinitionExtensions
{
    /// <summary>Builds the runtime's default agent and wraps both for per-agent inspection.</summary>
    public static async Task<BuiltAgent> ForDefaultAgentAsync(this Task<AgentRuntime> runtime) =>
        await BuiltAgent.ForDefaultAgentAsync(await runtime);

    /// <summary>Builds <paramref name="definition"/> as the only agent of a test runtime.</summary>
    public static Task<BuiltAgent> BuildAgentAsync(this AgentConfig definition, Action<AgentRuntimeBuilder>? configureRuntime = null) =>
        BuiltAgent.BuildAsync(definition, configureRuntime);
}

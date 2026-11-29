namespace HPD.Agent.Tests.Infrastructure;

/// <summary>Runs individual stages of one agent's build against a throwaway runtime, for tests of build internals.</summary>
internal static class TestInstanceBuilds
{
    /// <summary>
    /// Builds the runtime and then its default agent, so a mistake in the agent's definition that surfaces only when the
    /// agent is built is thrown here. The runtime is disposed when the agent build fails.
    /// </summary>
    internal static async Task<AgentRuntime> BuildWithDefaultAgentAsync(this AgentRuntimeBuilder builder)
    {
        var runtime = await builder.BuildAsync();
        try
        {
            await runtime.GetAgentAsync();
            return runtime;
        }
        catch
        {
            await runtime.DisposeAsync();
            throw;
        }
    }

    /// <summary>The harness factories the build selects for <paramref name="config"/>.</summary>
    internal static List<ToolHarnessFactory> SelectedHarnesses(AgentConfig config)
    {
        var runtime = new AgentRuntimeBuilder()
            .WithEventComposition(TestEventApplication.Composition)
            .BuildAsync().GetAwaiter().GetResult();
        try
        {
            var build = new AgentInstanceBuilder(config.Clone(), runtime, config.Name, sourceDirectory: null);
            build.ResolveConfigToolHarnesses();
            return build._selectedToolHarnessFactories;
        }
        finally
        {
            runtime.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    /// <summary>The harness factories the build selects for <paramref name="config"/> and its function filters.</summary>
    internal static (List<ToolHarnessFactory> Selected, Dictionary<string, string[]> Filters) ResolveHarnesses(AgentConfig config)
    {
        var runtime = new AgentRuntimeBuilder()
            .WithEventComposition(TestEventApplication.Composition)
            .BuildAsync().GetAwaiter().GetResult();
        try
        {
            var build = new AgentInstanceBuilder(config.Clone(), runtime, config.Name, sourceDirectory: null);
            build.ResolveConfigToolHarnesses();
            return (build._selectedToolHarnessFactories, build._toolFunctionFilters);
        }
        finally
        {
            runtime.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }
}

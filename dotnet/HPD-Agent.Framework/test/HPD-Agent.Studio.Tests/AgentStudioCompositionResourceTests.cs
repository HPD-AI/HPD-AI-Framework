using System.Security.Claims;
using HPD.AI.Platform.Studio;
using HPD.Agent.Hosting.Lifecycle;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HPD.Agent.Studio.Tests;

/// <summary>
/// Harness and function pages resolve against the runtime's composition; their contents are read with the public
/// agent client, so Studio serves no harness or function operation of its own.
/// </summary>
public sealed class AgentStudioCompositionResourceTests
{
    private const string ApplicationId = "studio.tests";
    private const string ContentHarness = "HPD-Agent:HPD.Agent:ContentToolHarness";

    [Fact]
    public async Task Harness_and_function_resources_exist_when_the_runtime_composition_declares_them()
    {
        await using ServiceProvider provider = await HostAsync();
        var authority = new DefaultAgentStudioInspectionAuthority(provider);

        Assert.True(await authority.ExistsAsync(
            new StudioToolHarnessResource(ApplicationId, ContentHarness), CancellationToken.None));
        Assert.True(await authority.ExistsAsync(
            new StudioAIFunctionResource(ApplicationId, ContentHarness, "Content"), CancellationToken.None));

        // Exact identities only: a short name, an undeclared function, or an unknown harness does not resolve.
        Assert.False(await authority.ExistsAsync(
            new StudioToolHarnessResource(ApplicationId, "ContentToolHarness"), CancellationToken.None));
        Assert.False(await authority.ExistsAsync(
            new StudioAIFunctionResource(ApplicationId, ContentHarness, "Missing"), CancellationToken.None));
        Assert.False(await authority.ExistsAsync(
            new StudioToolHarnessResource(ApplicationId, "Example:Missing:Harness"), CancellationToken.None));
    }

    [Fact]
    public async Task Harness_resources_do_not_resolve_before_the_runtime_starts()
    {
        var host = new HPDAgentHost("unstarted", _ => throw new InvalidOperationException("not started"));
        var services = new ServiceCollection();
        services.AddSingleton(host);
        services.AddSingleton<IAgentCompositionService>(new AgentCompositionService(host));
        await using ServiceProvider provider = services.BuildServiceProvider();
        var authority = new DefaultAgentStudioInspectionAuthority(provider);

        Assert.False(await authority.ExistsAsync(
            new StudioToolHarnessResource(ApplicationId, ContentHarness), CancellationToken.None));
    }

    [Theory]
    [InlineData("agent.list", "agents")]
    [InlineData("agent.get", "agents/assistant")]
    [InlineData("harness.list", "harnesses")]
    [InlineData("harness.get", "harnesses/" + ContentHarness)]
    [InlineData("function.get", "harnesses/" + ContentHarness + "/functions/Content")]
    [InlineData("function.action.get", "harnesses/" + ContentHarness + "/functions/Content/actions/list")]
    public async Task Agent_and_composition_reads_are_not_Studio_operations(string operationId, string path)
    {
        await using ServiceProvider provider = await HostAsync();
        var authority = new DefaultAgentStudioInspectionAuthority(provider);

        Assert.Null(await authority.ObserveAsync(
            operationId, path, "", ApplicationId, new ClaimsPrincipal(new ClaimsIdentity()), CancellationToken.None));
        Assert.DoesNotContain(AgentStudioEndpointSurface.CreateOperations(), value => value.OperationId == operationId);
    }

    private static async Task<ServiceProvider> HostAsync()
    {
        AgentRuntime runtime = await new AgentRuntimeBuilder()
            .AddAgent("assistant", new AgentConfig { Name = "assistant" })
            .BuildAsync();
        var host = new HPDAgentHost(runtime);
        var services = new ServiceCollection();
        services.AddSingleton(host);
        services.AddSingleton<IAgentDefinitionService>(new AgentDefinitionService(host));
        services.AddSingleton<IAgentCompositionService>(new AgentCompositionService(host));
        return services.BuildServiceProvider();
    }
}

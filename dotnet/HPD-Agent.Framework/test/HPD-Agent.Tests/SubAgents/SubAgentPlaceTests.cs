using System.Collections.Concurrent;
using HPD.Agent.Tests.Infrastructure;
using HPD.Environment.Contracts;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.SubAgents;

/// <summary>Where a subagent works: where its run configuration says, then its definition, then with its caller.</summary>
public sealed class SubAgentPlaceTests
{
    [Theory]
    [InlineData("follower", "docs", null, null, "docs")]
    [InlineData("follower", "docs", "gpu", null, "gpu")]
    [InlineData("follower", "docs", null, "closed", "docs/closed")]
    [InlineData("settled", null, null, null, "docs")]
    [InlineData("settled", "gpu", null, null, "docs")]
    [InlineData("settled", null, "gpu", null, "gpu")]
    [InlineData("settled", null, null, "closed", "docs/closed")]
    // The place in the definition of a copy is its parent's, here "gpu".
    [InlineData("copy", null, null, null, "gpu")]
    [InlineData("copy", "docs", null, null, "docs")]
    [InlineData("copy", "docs", "default", null, "default")]
    [InlineData("copy", "docs", null, "closed", "docs/closed")]
    public async Task ItsConfigComesFirst_ThenItsDefinition_ThenItsCaller(
        string role, string? run, string? configName, string? configSandbox, string expected)
    {
        var client = new FakeChatClient();
        client.EnqueueToolCall("SubAgents", "start", new Dictionary<string, object?>
        {
            ["arguments"] = new Dictionary<string, object?>
            {
                ["request"] = new Dictionary<string, object?> { ["action"] = role, ["input"] = "Work." }
            }
        });
        client.EnqueueToolCall("Parent", "report", new Dictionary<string, object?>
        {
            ["request"] = new Dictionary<string, object?> { ["action"] = "complete", ["report"] = "done" }
        });
        client.EnqueueTextResponse("done");
        ConcurrentQueue<RunPlace> places = [];
        await using var runtime = await new AgentRuntimeBuilder(TestChatProviderComposition.Create(client))
            .WithEventComposition(TestEventApplication.Composition)
            .WithPermissions()
            .WithEnvironment(new NamesOnly())
            .AddEnvironment("docs", new NamesOnly())
            .AddEnvironment("gpu", new NamesOnly())
            .AddAgent("parent", new AgentConfig { Name = "parent", Clients = new ClientsSettings { Chat = TestChatProviderComposition.Chat() }, Security = new() { Approval = AgentApprovalPolicy.AutoApprove } }.WithToolHarness<PlacedSubAgents>().UseEnvironment(e => e.On("gpu")))
            .BuildAsync();
        using var started = runtime.Subscribe<MessageTurnStartedEvent>(turn => places.Enqueue(turn.Place ?? RunPlace.Default));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await runtime.RunAsync("Go.", cancellationToken: timeout.Token,
            runConfig: run is null ? null : new() { Environment = new() { Name = run } },
            subAgentRunConfigs: configName is null && configSandbox is null
                ? null
                : [new() { Target = SubAgentTarget.All, Environment = new() { Name = configName, Sandbox = configSandbox } }]);
        while (places.Count < 2)
            await Task.Delay(10, timeout.Token);

        Assert.Equal([run ?? "gpu", expected], places.Select(place => place.Sandbox is null ? place.Environment : $"{place.Environment}/{place.Sandbox}"));
    }

    /// <summary>No agent here uses files or commands, so nothing is opened.</summary>
    private sealed class NamesOnly : IAgentEnvironment
    {
        public EnvironmentFeatures Features { get; } = new([new EnvironmentFeature(EnvironmentFeatureIds.Files)
        {
            Parts = [new EnvironmentFeaturePart("default"), new EnvironmentFeaturePart("closed")],
        }]);

        public ValueTask<IEnvironmentSession> OpenAsync(EnvironmentOpenRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}

public sealed class PlacedSubAgents
{
    [SubAgent]
    public static SubAgent Follower() => SubAgent.FromConfig("place/follower", "follower", "Names no place.", new AgentConfig { Name = "follower" });

    [SubAgent]
    public static SubAgent Settled() => SubAgent.FromConfig("place/settled", "settled", "Has its own place.",
        new AgentConfig { Name = "settled" }.UseEnvironment(e => e.On("docs")));

    [SubAgent]
    public static SubAgent Copy() => SubAgent.FromParent("place/copy", "copy", "A copy of its parent.", SubAgentContextPolicy.Fresh);
}

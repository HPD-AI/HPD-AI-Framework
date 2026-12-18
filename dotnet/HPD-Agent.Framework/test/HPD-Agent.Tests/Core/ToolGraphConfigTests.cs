using HPD.Agent.Serialization;
using HPD.Agent.Tests.Infrastructure;
using HPD.Agent.Validation;

namespace HPD.Agent.Tests.Core;

/// <summary>How ToolGraph settings and the result-shape setting are written, resolved and checked.</summary>
public sealed class ToolGraphConfigTests
{
    private const string ResultShapesMessage =
        "ToolOutputs.ShowResultShape is false, but ToolGraph needs result shapes: a plan references fields of results before those tools run. Remove the setting or set it to true.";

    private static ToolGraphSettings Resolved(ToolGraphSettings agent, ToolGraphSettings run) =>
        RunSections.ToolGraph.Resolve(agent, new AgentRunConfig { ToolGraph = run });

    // ── Effective value ──────────────────────────────────────────────────────

    [Theory]
    [InlineData(null, false, false)]
    [InlineData(null, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    public void ResultShapesOn_FollowsTheAgentSetting_AndToolGraph(bool? setting, bool toolGraph, bool expected)
    {
        var agent = Agent(setting, toolGraph);

        Assert.Equal(expected, ResultShapeSetting.ResultShapesOn(agent, run: null));
        Assert.Equal(expected, ResultShapeSetting.ResultShapesOn(agent, new AgentRunConfig()));
        Assert.Equal(expected, ResultShapeSetting.ResultShapesOn(agent, new AgentRunConfig { ToolOutputs = new ToolOutputSettings() }));
    }

    [Theory]
    [InlineData(null, false, true, true)]
    [InlineData(false, false, true, true)]
    [InlineData(true, false, false, false)]
    [InlineData(null, true, false, false)]
    [InlineData(true, true, false, false)]
    public void ResultShapesOn_TheRunSettingWins(bool? agentSetting, bool toolGraph, bool runSetting, bool expected)
    {
        var run = new AgentRunConfig { ToolOutputs = new ToolOutputSettings { ShowResultShape = runSetting } };

        Assert.Equal(expected, ResultShapeSetting.ResultShapesOn(Agent(agentSetting, toolGraph), run));
    }

    [Fact]
    public void ResultShapesOn_WithNoAgent_IsOff_UnlessTheRunTurnsItOn()
    {
        Assert.False(ResultShapeSetting.ResultShapesOn(null, null));
        Assert.True(ResultShapeSetting.ResultShapesOn(null,
            new AgentRunConfig { ToolOutputs = new ToolOutputSettings { ShowResultShape = true } }));
    }

    [Fact]
    public void ToolOutputSettings_Resolve_CarriesShowResultShape()
    {
        var agent = new ToolOutputSettings { ShowResultShape = true };

        Assert.True(ToolOutputResolution.Resolve(agent, new AgentRunConfig()).ShowResultShape);
        Assert.True(ToolOutputResolution.Resolve(agent, new AgentRunConfig { ToolOutputs = new ToolOutputSettings() }).ShowResultShape);
        Assert.False(ToolOutputResolution.Resolve(agent, new AgentRunConfig { ToolOutputs = new ToolOutputSettings { ShowResultShape = false } }).ShowResultShape);
        Assert.Null(ToolOutputResolution.Resolve(new ToolOutputSettings(), new AgentRunConfig { ToolOutputs = new ToolOutputSettings() }).ShowResultShape);
    }

    // ── WithToolGraph ────────────────────────────────────────────────────────

    [Fact]
    public void ToolGraph_IsUnsetByDefault_AndHasItsDefaultsWhenAdded()
    {
        Assert.Null(new AgentConfig().ToolGraph);
        Assert.Null(new AgentRunConfig().ToolGraph);

        var toolGraph = new AgentConfig().WithToolGraph().ToolGraph!;

        Assert.Equal(64, toolGraph.MaxSteps);
        Assert.Equal(4, toolGraph.MaxConcurrency);
        Assert.Equal(TimeSpan.FromMinutes(30), toolGraph.Timeout);
    }

    [Fact]
    public void WithToolGraph_ChangesTheCurrentSettings()
    {
        var config = new AgentConfig()
            .WithToolGraph(g => g with { MaxSteps = 32 })
            .WithToolGraph(g => g with { MaxConcurrency = 2 });

        Assert.Equal(new ToolGraphSettings { MaxSteps = 32, MaxConcurrency = 2 }, config.ToolGraph);
        Assert.Equal(config.ToolGraph, config.WithToolGraph().ToolGraph);
        var refused = Assert.Throws<InvalidOperationException>(() => new AgentConfig().WithToolGraph(_ => null!));
        Assert.Equal(
            "The WithToolGraph callback returned null. Return the settings to use, such as g => g with { ... }.",
            refused.Message);
    }

    // ── JSON ─────────────────────────────────────────────────────────────────

    [Fact]
    public void Json_RoundTripsToolGraphAndShowResultShape()
    {
        var config = new AgentConfig
        {
            Name = "a",
            ToolOutputs = new ToolOutputSettings { ShowResultShape = true }
        }.WithToolGraph(g => g with { MaxSteps = 8, Timeout = TimeSpan.FromSeconds(30) });

        var json = HpdAgentConfigSerializer.Serialize(config);
        var read = HpdAgentConfigSerializer.Deserialize(json)!;

        Assert.Contains("\"toolGraph\"", json, StringComparison.Ordinal);
        Assert.Contains("\"showResultShape\"", json, StringComparison.Ordinal);
        Assert.Equal(config.ToolGraph, read.ToolGraph);
        Assert.True(read.ToolOutputs.ShowResultShape);

        var written = HpdAgentConfigSerializer.Deserialize(
            """{ "name": "a", "toolGraph": { "maxSteps": 16, "timeout": "00:01:00" }, "toolOutputs": { "showResultShape": false } }""")!;
        Assert.Equal(new ToolGraphSettings { MaxSteps = 16, Timeout = TimeSpan.FromMinutes(1) }, written.ToolGraph);
        Assert.False(written.ToolOutputs.ShowResultShape);
        Assert.Null(HpdAgentConfigSerializer.Deserialize("""{ "name": "a" }""")!.ToolOutputs.ShowResultShape);
    }

    [Fact]
    public void AllowBackground_DefaultsToTrue_RoundTripsThroughJson_AndSurvivesARunOverride()
    {
        Assert.True(new ToolGraphSettings().AllowBackground);

        var off = new AgentConfig { Name = "a" }.WithToolGraph(g => g with { AllowBackground = false });
        var json = HpdAgentConfigSerializer.Serialize(off);
        Assert.Contains("\"allowBackground\": false", json.Replace("\"allowBackground\":false", "\"allowBackground\": false"), StringComparison.Ordinal);
        Assert.False(HpdAgentConfigSerializer.Deserialize(json)!.ToolGraph!.AllowBackground);
        Assert.True(HpdAgentConfigSerializer.Deserialize("""{ "name": "a", "toolGraph": { } }""")!.ToolGraph!.AllowBackground);
        Assert.False(HpdAgentConfigSerializer.Deserialize("""{ "name": "a", "toolGraph": { "allowBackground": false } }""")!.ToolGraph!.AllowBackground);

        // A run overrides limits only; the tool's definition (background or not) is the agent's.
        Assert.False(Resolved(off.ToolGraph!, new ToolGraphSettings { MaxSteps = 2 }).AllowBackground);
        Assert.True(Resolved(new ToolGraphSettings(), new ToolGraphSettings { MaxSteps = 2 }).AllowBackground);
    }

    [Fact]
    public void Json_RoundTripsTheRunOverride()
    {
        var run = new AgentRunConfig
        {
            ToolGraph = new ToolGraphSettings { MaxConcurrency = 1 },
            ToolOutputs = new ToolOutputSettings { ShowResultShape = true }
        };

        var read = HpdAgentConfigSerializer.DeserializeRunConfig(HpdAgentConfigSerializer.Serialize(run))!;

        Assert.Equal(run.ToolGraph, read.ToolGraph);
        Assert.True(read.ToolOutputs!.ShowResultShape);
    }

    // ── Run overrides ────────────────────────────────────────────────────────

    [Fact]
    public void RunOverride_LayersAndIsCaptured_AndResolvesOverTheAgentSettings()
    {
        var layered = AgentRunConfig.Layer(
            new AgentRunConfig { ToolGraph = new ToolGraphSettings { MaxSteps = 10 } },
            new AgentRunConfig(),
            new AgentRunConfig { ToolGraph = new ToolGraphSettings { MaxConcurrency = 1 } });

        // Layering is per member: the later layer sets MaxConcurrency, the earlier MaxSteps stays.
        Assert.Equal(new ToolGraphSettings { MaxSteps = 10, MaxConcurrency = 1 }, layered.ToolGraph);
        Assert.Equal(new ToolGraphSettings { MaxSteps = 10 },
            AgentRunConfig.Layer(new AgentRunConfig { ToolGraph = new ToolGraphSettings { MaxSteps = 10 } }, new AgentRunConfig()).ToolGraph);

        var snapshot = AgentRunConfigSnapshot.Capture(layered, composition: null)!;
        Assert.Equal(layered.ToolGraph, snapshot.ToolGraph);
        Assert.Equal(layered.ToolGraph, AgentRunConfigSnapshot.Promote(snapshot).ToolGraph);

        var resolved = Resolved(new ToolGraphSettings(), layered.ToolGraph!);
        Assert.Equal(10, resolved.MaxSteps);
        Assert.Equal(1, resolved.MaxConcurrency);
        Assert.Equal(TimeSpan.FromMinutes(30), resolved.Timeout);
    }

    [Fact]
    public void RunOverride_WithANonPositiveValue_IsRefusedAtCapture()
    {
        var refused = Assert.Throws<InvalidOperationException>(() => AgentRunConfigSnapshot.Capture(
            new AgentRunConfig { ToolGraph = new ToolGraphSettings { MaxSteps = 0, Timeout = TimeSpan.Zero } },
            composition: null));

        Assert.Contains("ToolGraph.MaxSteps must be positive.", refused.Message, StringComparison.Ordinal);
        Assert.Contains("ToolGraph.Timeout must be positive.", refused.Message, StringComparison.Ordinal);
    }

    // ── Definition validation ────────────────────────────────────────────────

    [Fact]
    public void Validator_NamesEachBadToolGraphSetting()
    {
        var config = new AgentConfig { Name = "a" }.WithToolGraph(g => g with
        {
            MaxSteps = 0,
            MaxConcurrency = -1,
            Timeout = TimeSpan.Zero
        });

        var errors = AgentConfigValidator.Validate(config);

        Assert.Contains("ToolGraph.MaxSteps must be positive.", errors);
        Assert.Contains("ToolGraph.MaxConcurrency must be positive.", errors);
        Assert.Contains("ToolGraph.Timeout must be positive.", errors);
        Assert.Empty(AgentConfigValidator.Validate(new AgentConfig { Name = "a" }.WithToolGraph()));
    }

    [Fact]
    public void Validator_RefusesResultShapesOff_OnlyWithToolGraph()
    {
        var off = new ToolOutputSettings { ShowResultShape = false };

        Assert.Equal(
            [ResultShapesMessage],
            AgentConfigValidator.Validate(new AgentConfig { Name = "a", ToolOutputs = off }.WithToolGraph()));
        Assert.Empty(AgentConfigValidator.Validate(new AgentConfig { Name = "a", ToolOutputs = off }));
        Assert.Empty(AgentConfigValidator.Validate(
            new AgentConfig { Name = "a", ToolOutputs = new ToolOutputSettings { ShowResultShape = true } }.WithToolGraph()));
    }

    [Theory]
    [InlineData("google-ai", true, true)]
    [InlineData("google-ai", false, false)]
    [InlineData("openai", true, false)]
    [InlineData("anthropic", true, false)]
    public void Validator_RefusesTheFullSchema_OnlyForGoogleAi(string provider, bool fullSchema, bool refused)
    {
        var config = new AgentConfig { Name = "a" }.WithToolGraph(g => g with { FullSchema = fullSchema });
        config.Clients = config.Clients with { Chat = new ChatClientSettings { Provider = new HPD.Agent.Providers.ProviderReference { Key = provider } } };

        var errors = AgentConfigValidator.Validate(config);

        Assert.Equal(refused, errors.Any(static e => e.Contains("google-ai provider cannot process the full plan schema", StringComparison.Ordinal)));
        if (refused)
            Assert.Contains("Set ToolGraph.FullSchema to false", Assert.Single(errors), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AGoogleAiAgentWithTheFullSchema_FailsToBuild_AndTheMinimalSchemaBuilds()
    {
        var client = new FakeChatClient();
        AgentConfig Google(bool full)
        {
            var config = Definition().WithToolGraph(g => g with { FullSchema = full });
            config.Clients = config.Clients with { Chat = config.Clients.Chat with { Provider = new HPD.Agent.Providers.ProviderReference { Key = "google-ai" } } };
            return TestAgentFactory.CreateDefinition(config, client);
        }

        var failure = await Assert.ThrowsAnyAsync<Exception>(async () => await Builder(client).AddAgent("assistant", Google(true)).BuildAsync());
        Assert.Contains("google-ai provider cannot process the full plan schema", failure.Message, StringComparison.Ordinal);

        await using var runtime = await Builder(client).AddAgent("assistant", Google(false)).BuildAsync();
        Assert.NotNull(runtime);
    }

    // ── Composition ──────────────────────────────────────────────────────────

    [Fact]
    public async Task ToolGraphAgent_Builds_WithoutAnyFeature()
    {
        // ToolGraph is in core (048): no runtime feature is needed to build or validate a ToolGraph agent.
        var client = new FakeChatClient();
        client.EnqueueTextResponse("done");

        await using var runtime = await Builder(client)
            .AddAgent("assistant", TestAgentFactory.CreateDefinition(Definition().WithToolGraph(), client))
            .BuildAsync();

        Assert.Empty(runtime.Agents.Validate(Definition().WithToolGraph()));
        await runtime.RunAsync("plan");
        Assert.Single(client.CapturedRequestSnapshots);
    }

    // ── Run validation ───────────────────────────────────────────────────────

    [Fact]
    public async Task RunWithResultShapesOff_OnAToolGraphAgent_IsRefusedBeforeAModelCall()
    {
        var client = new FakeChatClient();
        client.EnqueueTextResponse("done");
        var builder = Builder(client).AddAgent("assistant", TestAgentFactory.CreateDefinition(Definition().WithToolGraph(), client));
        await using var runtime = await builder.BuildAsync();

        var refused = await Assert.ThrowsAsync<AgentRunConfigurationException>(() =>
            runtime.RunAsync("plan", runConfig: ResultShapesOff()));

        Assert.Equal("result_shapes_required", refused.Code);
        Assert.Equal("RunConfig.ToolOutputs.ShowResultShape", refused.Path);
        Assert.Contains("RunConfig." + ResultShapesMessage, refused.Message, StringComparison.Ordinal);
        Assert.Empty(client.CapturedRequestSnapshots);
    }

    [Fact]
    public async Task RunWithResultShapesOff_OnAnAgentWithoutToolGraph_Runs()
    {
        var client = new FakeChatClient();
        client.EnqueueTextResponse("done");
        await using var runtime = TestAgentFactory.Create(Definition(), client);

        await runtime.RunAsync("hello", runConfig: ResultShapesOff());

        Assert.Single(client.CapturedRequestSnapshots);
    }

    [Fact]
    public async Task RunSettingToolGraph_OnAnAgentWithoutToolGraph_IsRefusedBeforeAModelCall()
    {
        var client = new FakeChatClient();
        client.EnqueueTextResponse("done");
        await using var runtime = TestAgentFactory.Create(Definition(), client);

        var refused = await Assert.ThrowsAsync<AgentRunConfigurationException>(() =>
            runtime.RunAsync("hello", runConfig: new AgentRunConfig { ToolGraph = new ToolGraphSettings { MaxSteps = 8 } }));

        Assert.Equal("toolgraph_not_configured", refused.Code);
        Assert.Equal("RunConfig.ToolGraph", refused.Path);
        Assert.Contains(
            "RunConfig.ToolGraph is set, but the agent does not use ToolGraph. Configure ToolGraph on the agent with WithToolGraph, or remove the run setting.",
            refused.Message,
            StringComparison.Ordinal);
        Assert.Empty(client.CapturedRequestSnapshots);
    }

    [Fact]
    public async Task RunSettingToolGraph_OnAToolGraphAgent_Runs()
    {
        var client = new FakeChatClient();
        client.EnqueueTextResponse("done");
        var builder = Builder(client).AddAgent("assistant", TestAgentFactory.CreateDefinition(Definition().WithToolGraph(), client));
        await using var runtime = await builder.BuildAsync();

        await runtime.RunAsync("plan", runConfig: new AgentRunConfig { ToolGraph = new ToolGraphSettings { MaxSteps = 8 } });

        Assert.Single(client.CapturedRequestSnapshots);
    }

    private static AgentRunConfig ResultShapesOff() =>
        new() { ToolOutputs = new ToolOutputSettings { ShowResultShape = false } };

    private static AgentConfig Agent(bool? showResultShape, bool toolGraph)
    {
        var config = new AgentConfig { ToolOutputs = new ToolOutputSettings { ShowResultShape = showResultShape } };
        return toolGraph ? config.WithToolGraph() : config;
    }

    private static AgentConfig Definition() => new()
    {
        Name = "assistant",
        MaxAgenticIterations = 5,
        Clients = new ClientsSettings
        {
            Chat = new ChatClientSettings
            {
                Provider = new HPD.Agent.Providers.ProviderReference { Key = "test" },
                ModelName = "test-model"
            }
        }
    };

    private static AgentRuntimeBuilder Builder(FakeChatClient client) =>
        new AgentRuntimeBuilder()
            .WithProviderRegistry(new TestProviderRegistry(client))
            .WithEventComposition(TestEventApplication.Composition);
}

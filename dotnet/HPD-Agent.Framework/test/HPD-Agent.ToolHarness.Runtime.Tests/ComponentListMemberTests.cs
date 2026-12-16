using System.Collections.Immutable;
using System.Text.Json;
using HPD.Agent.Middleware;
using HPD.Agent.Serialization;
using HPD.Agent.Tests.Infrastructure;
using HPD.Agent.Tests.Middleware.V2;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests;

/// <summary>Component (harness, harness middleware, global middleware) list members honor their Combine rule per run.</summary>
public sealed class ComponentListMemberTests
{
    private static ImmutableArray<string> Items(params string[] items) => [.. items];

    private static async Task<Agent> BuildAsync() => await (new AgentConfig()
        .WithChatClient(new MiddlewareTestHelpers.TestChatClient())
        .WithMiddleware<ListGlobalMiddleware>(new ListGlobalSettings { Tags = Items("g0"), Deny = Items("rm", "sudo") })
        .WithToolHarness<ListHarness>(options => options
            .Configure(new ListHarnessSettings { Tags = Items("h0"), Deny = Items("rm", "sudo") })
            .ConfigureMiddleware<ListHarnessMiddleware>(new ListMiddlewareSettings { Tags = Items("m0"), Deny = Items("rm", "sudo") })))
        .BuildAgentAsync();

    private static HarnessRunOverride Layer(ListHarnessSettingsOverrides config, params string[] resets)
    {
        var list = new List<HarnessRunOverride>();
        list.For<ListHarness>().Override(config, resets);
        return list.Single();
    }

    private static string Read(Agent agent, AgentRunConfig run) =>
        ListReader.Read(agent, ListReader.Context(agent, agent.CaptureRunConfig(run)));

    private static AgentRunConfigurationException Fails(Agent agent, AgentRunConfig run) =>
        Assert.Throws<AgentRunConfigurationException>(() => agent.CaptureRunConfig(run));

    [Fact]
    public async Task Harness_Append_ExtendsTheDefinition_AndLayersInOrder()
    {
        await using var agent = await BuildAsync();
        var run = new AgentRunConfig { HarnessOverrideLayers = [[Layer(new() { Tags = Items("a") })]] };
        run.Harnesses.For<ListHarness>().Override(new ListHarnessSettingsOverrides { Tags = Items("b") });
        Assert.Equal("h0,a,b", Read(agent, run).Split('|')[0]);
    }

    [Fact]
    public async Task Harness_Reset_RestoresTheDefinitionOfAnAppendedList()
    {
        await using var agent = await BuildAsync();
        var run = new AgentRunConfig { HarnessOverrideLayers = [[Layer(new() { Tags = Items("a") })]] };
        run.Harnesses.For<ListHarness>().Override(new ListHarnessSettingsOverrides(), "/tags");
        Assert.Equal("h0", Read(agent, run).Split('|')[0]);
    }

    [Fact]
    public async Task Harness_Narrow_KeepsEveryItemOfTheDefinitionAndOfLowerLayers()
    {
        await using var agent = await BuildAsync();
        var keep = new AgentRunConfig();
        keep.Harnesses.For<ListHarness>().Override(new ListHarnessSettingsOverrides { Deny = Items("rm", "sudo", "dd") });
        Assert.Equal("rm,sudo,dd", Read(agent, keep).Split('|')[1]);

        var drop = new AgentRunConfig();
        drop.Harnesses.For<ListHarness>().Override(new ListHarnessSettingsOverrides { Deny = Items("rm") });
        var fromDefinition = Fails(agent, drop);
        Assert.Equal("override_narrow_violation", fromDefinition.Code);
        Assert.Contains("\"sudo\"", fromDefinition.Message);
        Assert.Equal("harnesses[0].config.deny", fromDefinition.Path);

        var layered = new AgentRunConfig { HarnessOverrideLayers = [[Layer(new() { Deny = Items("rm", "sudo", "dd") })]] };
        layered.Harnesses.For<ListHarness>().Override(new ListHarnessSettingsOverrides { Deny = Items("rm", "sudo") });
        var fromLayer = Fails(agent, layered);
        Assert.Equal("override_narrow_violation", fromLayer.Code);
        Assert.Contains("\"dd\" set by harnessOverrideLayers[0].harnesses[0]; harnesses[0] must keep it", fromLayer.Message);
    }

    [Fact]
    public async Task Harness_Subset_AllowsOnlyWhatTheLowerLayerAllows()
    {
        await using var agent = await BuildAsync();
        var narrower = new AgentRunConfig { HarnessOverrideLayers = [[Layer(new() { Allow = Items("a") })]] };
        narrower.Harnesses.For<ListHarness>().Override(new ListHarnessSettingsOverrides { Allow = Items("a") });
        Assert.Equal("a", Read(agent, narrower).Split('|')[2]);

        var wider = new AgentRunConfig { HarnessOverrideLayers = [[Layer(new() { Allow = Items("a") })]] };
        wider.Harnesses.For<ListHarness>().Override(new ListHarnessSettingsOverrides { Allow = Items("a", "b") });
        var error = Fails(agent, wider);
        Assert.Equal("override_subset_violation", error.Code);
        Assert.Contains("\"b\"", error.Message);
        Assert.Contains("harnessOverrideLayers[0].harnesses[0]", error.Message);

        var outside = new AgentRunConfig();
        outside.Harnesses.For<ListHarness>().Override(new ListHarnessSettingsOverrides { Allow = Items("z") });
        Assert.Equal("override_subset_violation", Fails(agent, outside).Code);
    }

    [Fact]
    public async Task Harness_ResetOfAMemberThatOnlyTightens_IsRefusedAfterALowerLayerTightenedIt()
    {
        await using var agent = await BuildAsync();
        var run = new AgentRunConfig { HarnessOverrideLayers = [[Layer(new() { Deny = Items("rm", "sudo", "dd") })]] };
        run.Harnesses.For<ListHarness>().Override(new ListHarnessSettingsOverrides(), "/deny");
        Assert.Equal("override_narrow_violation", Fails(agent, run).Code);
    }

    [Theory]
    [InlineData("""{"locked":"x"}""", "HarnessRunOverrideNotSupported")]
    [InlineData("""{"Tags":["x"]}""", "HarnessConfigUnknownProperty")]
    [InlineData("""{"tags":"x"}""", "HarnessConfigInvalidValue")]
    public async Task Harness_DefinitionOnlyAndMalformedMembers_KeepTheirCodes(string config, string code)
    {
        await using var agent = await BuildAsync();
        var run = new AgentRunConfig { Harnesses = [new() { Name = nameof(ListHarness), Config = JsonDocument.Parse(config).RootElement.Clone() }] };
        Assert.Equal(code, Fails(agent, run).Code);
    }

    [Fact]
    public async Task HarnessMiddleware_ListMembersCombineInsideTheHarnessEntry()
    {
        await using var agent = await BuildAsync();
        var run = new AgentRunConfig
        {
            HarnessOverrideLayers = [[new HarnessRunOverride
            {
                Name = nameof(ListHarness),
                Config = JsonDocument.Parse("""{"middlewares":[{"name":"listHarnessMw","config":{"tags":["a"],"deny":["rm","sudo","dd"]}}]}""").RootElement.Clone()
            }]]
        };
        run.Harnesses.For<ListHarness>().Middleware<ListHarnessMiddleware>().Override(new ListMiddlewareSettingsOverrides { Tags = Items("b") });
        var parts = Read(agent, run).Split('|');
        Assert.Equal("m0,a,b", parts[3]);
        Assert.Equal("rm,sudo,dd", parts[4]);
        Assert.Equal("h0", parts[0]);

        var drop = new AgentRunConfig
        {
            HarnessOverrideLayers = [[new HarnessRunOverride
            {
                Name = nameof(ListHarness),
                Config = JsonDocument.Parse("""{"middlewares":[{"name":"listHarnessMw","config":{"deny":["rm","sudo","dd"]}}]}""").RootElement.Clone()
            }]]
        };
        drop.Harnesses.For<ListHarness>().Middleware<ListHarnessMiddleware>().Override(new ListMiddlewareSettingsOverrides { Deny = Items("rm") });
        var error = Fails(agent, drop);
        Assert.Equal("override_narrow_violation", error.Code);
        Assert.Contains("\"sudo\"", error.Message);

        var reset = new AgentRunConfig();
        reset.Harnesses.For<ListHarness>().Middleware<ListHarnessMiddleware>().Override(new ListMiddlewareSettingsOverrides { Tags = Items("zzz") }, "/tags");
        Assert.Equal("HarnessResetConflict", Fails(agent, reset).Code);
        var restored = new AgentRunConfig { HarnessOverrideLayers = [[new HarnessRunOverride
        {
            Name = nameof(ListHarness),
            Config = JsonDocument.Parse("""{"middlewares":[{"name":"listHarnessMw","config":{"tags":["a"]}}]}""").RootElement.Clone()
        }]] };
        restored.Harnesses.For<ListHarness>().Middleware<ListHarnessMiddleware>().Override(new ListMiddlewareSettingsOverrides(), "/tags");
        Assert.Equal("m0", Read(agent, restored).Split('|')[3]);
    }

    [Fact]
    public async Task HarnessMiddleware_DefinitionOnlyMember_IsRefused()
    {
        await using var agent = await BuildAsync();
        var run = HpdAgentConfigSerializer.DeserializeRunConfig(
            """{"harnesses":[{"name":"ListHarness","config":{"middlewares":[{"name":"listHarnessMw","config":{"locked":"x"}}]}}]}""")!;
        Assert.Equal("HarnessRunOverrideNotSupported", Fails(agent, run).Code);
    }

    [Fact]
    public async Task GlobalMiddleware_AppendNarrowAndReset()
    {
        await using var agent = await BuildAsync();
        var middleware = agent.Middlewares.OfType<ListGlobalMiddleware>().Single();
        var context = (AgentRunConfig run) => ListReader.Context(agent, agent.CaptureRunConfig(run));

        var append = new AgentRunConfig();
        append.Middlewares.For<ListGlobalMiddleware>().Override(new ListGlobalSettingsOverrides { Tags = Items("a"), Deny = Items("rm", "sudo", "dd") });
        var effective = middleware.Config.For(context(append));
        Assert.Equal(new[] { "g0", "a" }, effective.Tags.ToArray());
        Assert.Equal(new[] { "rm", "sudo", "dd" }, effective.Deny.ToArray());

        var drop = new AgentRunConfig();
        drop.Middlewares.For<ListGlobalMiddleware>().Override(new ListGlobalSettingsOverrides { Deny = Items("rm") });
        var error = Fails(agent, drop);
        Assert.Equal("override_narrow_violation", error.Code);
        Assert.Contains("\"sudo\"", error.Message);
        Assert.Equal("middlewares[0].config.deny", error.Path);

        var reset = new AgentRunConfig();
        reset.Middlewares.For<ListGlobalMiddleware>().Override(new ListGlobalSettingsOverrides(), "/tags", "/deny");
        Assert.Equal(new[] { "g0" }, middleware.Config.For(context(reset)).Tags.ToArray());

        var locked = HpdAgentConfigSerializer.DeserializeRunConfig("""{"middlewares":[{"name":"listGlobal","config":{"locked":"x"}}]}""")!;
        Assert.Equal("HarnessRunOverrideNotSupported", Fails(agent, locked).Code);
    }
}

public sealed record ListHarnessSettings
{
    [RunOverridable(Combine.Append)] public ImmutableArray<string> Tags { get; init; } = [];
    [RunOverridable(Combine.Narrow)] public ImmutableArray<string> Deny { get; init; } = [];
    [RunOverridable(Combine.Subset)] public ImmutableArray<string> Allow { get; init; } = ["a", "b"];
    public string Locked { get; init; } = "locked";
}

public sealed record ListMiddlewareSettings
{
    [RunOverridable(Combine.Append)] public ImmutableArray<string> Tags { get; init; } = [];
    [RunOverridable(Combine.Narrow)] public ImmutableArray<string> Deny { get; init; } = [];
    [RunOverridable(Combine.Subset)] public ImmutableArray<string> Allow { get; init; } = ["a", "b"];
    public string Locked { get; init; } = "locked";
}

public sealed record ListGlobalSettings
{
    [RunOverridable(Combine.Append)] public ImmutableArray<string> Tags { get; init; } = [];
    [RunOverridable(Combine.Narrow)] public ImmutableArray<string> Deny { get; init; } = [];
    public string Locked { get; init; } = "locked";
}

[Middleware("listHarnessMw")]
public sealed class ListHarnessMiddleware(IConfig<ListMiddlewareSettings> config) : IToolHarnessMiddleware
{
    public IConfig<ListMiddlewareSettings> Config { get; } = config;
}

[Middleware("listGlobal")]
public sealed class ListGlobalMiddleware(IConfig<ListGlobalSettings> config) : IAgentMiddleware
{
    public IConfig<ListGlobalSettings> Config { get; } = config;
}

[ToolHarnessMiddleware(typeof(ListHarnessMiddleware))]
public sealed class ListHarness(IConfig<ListHarnessSettings> settings)
{
    /// <summary>The harness members, then the harness middleware's, each as tags|deny|allow.</summary>
    [AIFunction]
    public string ReadList(FunctionExecutionContext context)
    {
        var owner = settings.For(context);
        var middleware = settings.Middleware<ListMiddlewareSettings>(context, "listHarnessMw");
        return string.Join('|', string.Join(',', owner.Tags), string.Join(',', owner.Deny), string.Join(',', owner.Allow),
            string.Join(',', middleware.Tags), string.Join(',', middleware.Deny), string.Join(',', middleware.Allow));
    }
}

internal static class ListReader
{
    public static string Read(Agent agent, FunctionExecutionContext context)
    {
        var tool = Assert.IsType<HPDAIFunctionFactory.HPDAIFunction>(Assert.Single(
            agent.DefaultOptions!.Tools!.OfType<AIFunction>(), tool => tool.Name == "ReadList"));
        var arguments = new AIFunctionArguments();
        using var json = JsonDocument.Parse("{}");
        arguments.SetJson(json.RootElement.Clone());
        return (string)tool.InvokeAsync(arguments, context).AsTask().GetAwaiter().GetResult()!;
    }

    public static FunctionExecutionContext Context(Agent agent, AgentRunConfig config)
    {
        var tool = Assert.Single(agent.DefaultOptions!.Tools!.OfType<AIFunction>(), tool => tool.Name == "ReadList");
        var request = MiddlewareTestHelpers.CreateFunctionRequest(tool) with { RunConfig = config };
        return FunctionExecutionContext.CreateChild(MiddlewareTestHelpers.CreateBeforeIterationContext(), request);
    }
}

using System.Collections.Immutable;
using System.Text.Json;
using HPD.Agent;

namespace HPD.Agent.Tests;

[AgentConfig]
public sealed partial record MergeOwnerSettings
{
    [RunConfig(Combine.Replace)] public partial int Count { get; init; } = 10;
}

[AgentConfig]
public sealed partial record MergeMiddlewareSettings
{
    [RunConfig(Combine.Replace)] public partial int Limit { get; init; } = 20;
    public partial int FixedValue { get; init; } = 1;
}

[AgentConfig]
public sealed partial record MergeReservedSettings
{
    public partial int Middlewares { get; init; }
}

/// <summary>The composed harness contract: a harness's own settings and its declared middleware settings, each read, layered and reset by its own record.</summary>
public sealed class MiddlewareConfigMergeTests
{
    private sealed class TestMiddleware;

    private static readonly ConfigContract<MergeOwnerSettings> Owner = new();
    private static readonly ConfigContract<MergeMiddlewareSettings> Middleware = new();

    private static ComposedHarnessConfigurationContract Composed(bool withOwner = true) => new(withOwner ? Owner : null,
        [new ConfigDefinition("rateLimit", typeof(TestMiddleware), Middleware),
         new ConfigDefinition("a/b~x", typeof(TestMiddleware), Middleware)]);

    private static JsonElement Json(string value) => JsonDocument.Parse(value).RootElement.Clone();

    private static ComposedHarnessConfig Agent(ComposedHarnessConfigurationContract contract, string json) =>
        (ComposedHarnessConfig)contract.Decode(Json(json));

    private static ComposedHarnessConfig Resolve(ComposedHarnessConfigurationContract contract, ComposedHarnessConfig definition,
        string? config, params string[] resets)
    {
        var patch = contract.ReadPatch(config is null ? null : Json(config), resets, "harnesses[0].config", "harnesses[0].resets");
        return (ComposedHarnessConfig)contract.Resolve(definition,
            [new ComponentLayer(patch, "harnesses[0].config", "", "harnesses[0].resets")]);
    }

    [Fact]
    public void Decode_ReadsOwnerAndMiddlewareMembers_AndUnsetMembersKeepTheirDefaults()
    {
        var contract = Composed();
        var agent = Agent(contract, """{"count":15,"middlewares":[{"name":"rateLimit","config":{"limit":30}}]}""");

        Assert.Equal(15, ((MergeOwnerSettings)agent.OwnerConfig!).Count);
        Assert.Equal(30, ((MergeMiddlewareSettings)agent.MiddlewareConfigs["rateLimit"]).Limit);
        Assert.Equal(20, ((MergeMiddlewareSettings)agent.MiddlewareConfigs["a/b~x"]).Limit);
        Assert.Equal("""{"count":15,"middlewares":[{"name":"rateLimit","config":{"limit":30}}]}""", contract.Encode(agent).GetRawText());
    }

    private static ComposedHarnessConfig ResolveLayers(ComposedHarnessConfigurationContract contract, ComposedHarnessConfig definition,
        params (string? Config, string[] Resets)[] layers) => (ComposedHarnessConfig)contract.Resolve(definition,
        [.. layers.Select((layer, index) => new ComponentLayer(
            contract.ReadPatch(layer.Config is null ? null : Json(layer.Config), layer.Resets, $"layers[{index}].config", $"layers[{index}].resets"),
            $"layers[{index}].config", "", $"layers[{index}].resets"))]);

    [Fact]
    public void Run_ResetReturnsTheMemberToTheDefinitionValue_NotTheLibraryDefault()
    {
        var contract = Composed();
        var agent = Agent(contract, """{"count":15,"middlewares":[{"name":"rateLimit","config":{"limit":30}}]}""");

        var result = ResolveLayers(contract, agent,
            ("""{"count":5,"middlewares":[{"name":"rateLimit","config":{"limit":99}}]}""", []),
            ("""{"count":40}""", ["/middlewares/rateLimit/limit"]));

        Assert.Equal(40, ((MergeOwnerSettings)result.OwnerConfig!).Count);
        Assert.Equal(30, ((MergeMiddlewareSettings)result.MiddlewareConfigs["rateLimit"]).Limit);
    }

    [Fact]
    public void Run_ResetAndValueForTheSameMemberInOneLayerIsRejected()
    {
        var contract = Composed();
        var agent = Agent(contract, "{}");

        var error = Assert.Throws<AgentRunConfigurationException>(() => Resolve(contract, agent,
            """{"middlewares":[{"name":"rateLimit","config":{"limit":99}}]}""", "/middlewares/rateLimit/limit"));

        Assert.Contains("middlewares[rateLimit].limit", error.Message);
    }

    [Fact]
    public void Run_ResetOfAnOwnerMemberIsRelativeToTheConfig()
    {
        var contract = Composed();
        var agent = Agent(contract, """{"count":15}""");

        var result = ResolveLayers(contract, agent, ("""{"count":1}""", []), (null, ["/count"]));

        Assert.Equal(15, ((MergeOwnerSettings)result.OwnerConfig!).Count);
    }

    [Fact]
    public void Run_SetsOneMiddlewareWithoutTouchingTheOthers()
    {
        var contract = Composed();
        var agent = Agent(contract, """{"middlewares":[{"name":"a/b~x","config":{"limit":7}}]}""");

        var result = Resolve(contract, agent, """{"middlewares":[{"name":"rateLimit","config":{"limit":99}}]}""");

        Assert.Equal(99, ((MergeMiddlewareSettings)result.MiddlewareConfigs["rateLimit"]).Limit);
        Assert.Equal(7, ((MergeMiddlewareSettings)result.MiddlewareConfigs["a/b~x"]).Limit);
    }

    [Fact]
    public void Reset_EscapesIdentitySegments()
    {
        var contract = Composed();
        var agent = Agent(contract, """{"middlewares":[{"name":"a/b~x","config":{"limit":7}}]}""");

        var result = ResolveLayers(contract, agent,
            ("""{"middlewares":[{"name":"a/b~x","config":{"limit":99}}]}""", []),
            (null, ["/middlewares/a~1b~0x/limit"]));

        Assert.Equal(7, ((MergeMiddlewareSettings)result.MiddlewareConfigs["a/b~x"]).Limit);
    }

    [Fact]
    public void Compose_LaterRunWinsPerMember_AndItsResetClearsEarlierValues()
    {
        var contract = Composed();
        var lower = contract.ReadPatch(Json("""{"count":1,"middlewares":[{"name":"rateLimit","config":{"limit":2}}]}"""), null, "a.config", "a.resets");
        var higher = contract.ReadPatch(Json("""{"middlewares":[{"name":"a/b~x","config":{"limit":3}}]}"""), ["/count", "/middlewares/rateLimit/limit"], "b.config", "b.resets");

        var composed = contract.Compose(lower, higher, "b.config", "b.resets");
        var (config, resets) = contract.WritePatch(composed);

        Assert.Equal("""{"middlewares":[{"name":"a/b~x","config":{"limit":3}}]}""", config!.Value.GetRawText());
        Assert.Equivalent(new[] { "/count", "/middlewares/rateLimit/limit" }, resets);
    }

    [Fact]
    public void Binding_UnwrapsOwnerSettingsAndReadsMiddlewareSettingsByIdentity()
    {
        var composed = new ComposedHarnessConfig(new MergeOwnerSettings { Count = 3 },
            ImmutableDictionary<string, object>.Empty.Add("rateLimit", new MergeMiddlewareSettings { Limit = 7 }));
        var binding = new HarnessExecutionConfiguration(new object(),
            ImmutableDictionary<string, object>.Empty.Add("Harness", composed)).ForOwner("Harness");

        Assert.Equal(3, binding.GetOwnerConfig<MergeOwnerSettings>()!.Count);
        Assert.Equal(7, binding.GetMiddlewareConfig<MergeMiddlewareSettings>("rateLimit").Limit);
        var missing = Assert.Throws<AgentRunConfigurationException>(() => binding.GetMiddlewareConfig<MergeMiddlewareSettings>("RateLimit"));
        Assert.Equal("MiddlewareNotDeclared", missing.Code);
    }

    [Fact]
    public void ComposedContract_WorksWithoutAnOwnerSettingsType()
    {
        var contract = Composed(withOwner: false);
        var agent = Agent(contract, """{"middlewares":[{"name":"rateLimit","config":{"limit":8}}]}""");

        Assert.Equal(8, ((MergeMiddlewareSettings)agent.MiddlewareConfigs["rateLimit"]).Limit);
        Assert.Null(agent.OwnerConfig);
    }

    [Fact]
    public void ComposedContract_RejectsOwnerPropertyNamedMiddlewares()
    {
        var error = Assert.Throws<InvalidOperationException>(() => new ComposedHarnessConfigurationContract(
            new ConfigContract<MergeReservedSettings>(), [new ConfigDefinition("rateLimit", typeof(TestMiddleware), Middleware)]));
        Assert.Contains("reserved", error.Message);
    }

    [Theory]
    [InlineData("""{"middlewares":[{"name":"missing","config":{"limit":1}}]}""", "MiddlewareNotDeclared", "config.middlewares[0].name")]
    [InlineData("""{"middlewares":[{"name":"rateLimit"},{"name":"rateLimit"}]}""", "DuplicateMiddleware", "config.middlewares[1].name")]
    [InlineData("""{"middlewares":[{"name":"rateLimit","unexpected":1}]}""", "override_unknown_member", "config.middlewares[0].unexpected")]
    [InlineData("""{"middlewares":[{"config":{}}]}""", "override_invalid_value", "config.middlewares[0].name")]
    [InlineData("""{"middlewares":[{"name":"rateLimit","config":{"limt":1}}]}""", "override_unknown_member", "config.middlewares[0].config.limt")]
    public void Decode_RejectsInvalidMiddlewareEntries_WithTheFullPath(string json, string code, string path)
    {
        var error = Assert.Throws<AgentRunConfigurationException>(() => Composed().Decode(Json(json)));
        Assert.Equal(code, error.Code);
        Assert.Equal(path, error.Path);
    }

    [Theory]
    [InlineData("""{"middlewares":[{"name":"rateLimit","config":{"fixedValue":1}}]}""", "override_not_overridable")]
    [InlineData("""{"count":1,"middlewares":[{"name":"missing"}]}""", "MiddlewareNotDeclared")]
    public void ReadPatch_RejectsMembersARunMayNotSet(string json, string code)
    {
        var error = Assert.Throws<AgentRunConfigurationException>(() =>
            Composed().ReadPatch(Json(json), null, "harnesses[0].config", "harnesses[0].resets"));
        Assert.Equal(code, error.Code);
    }

    [Theory]
    [InlineData("/middlewares/rateLimit", "override_reset_invalid")]
    [InlineData("/middlewares/missing/limit", "override_reset_unknown")]
    [InlineData("/middlewares/rateLimit/fixedValue", "override_not_overridable")]
    public void Resets_AreValidatedAgainstTheComponentsMembers(string pointer, string code)
    {
        var contract = Composed();
        var agent = Agent(contract, "{}");
        var error = Assert.Throws<AgentRunConfigurationException>(() => Resolve(contract, agent, config: null, pointer));
        Assert.Equal(code, error.Code);
    }
}

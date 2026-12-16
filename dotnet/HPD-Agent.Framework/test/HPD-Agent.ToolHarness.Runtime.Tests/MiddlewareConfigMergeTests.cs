using System.Text.Json;
using HPD.Agent;

namespace HPD.Agent.Tests;

public sealed class MiddlewareConfigMergeTests
{
    private static readonly ConfigSchema Settings = new(ConfigKind.Object, false, false,
        new Dictionary<string, ConfigSchema>
        {
            ["limit"] = new(ConfigKind.Scalar, true, false),
            ["fixedValue"] = new(ConfigKind.Scalar, false, false)
        });
    private static readonly ConfigContract<object> Contract = new(
        () => new object(), _ => new object(), _ => default,
        new(ConfigKind.Object, false, false, new Dictionary<string, ConfigSchema>
        {
            ["middlewares"] = new(ConfigKind.MiddlewareList, false, false,
                new Dictionary<string, ConfigSchema> { ["rateLimit"] = Settings, ["audit"] = Settings, ["a/b~x"] = Settings })
        }));
    private const string Baseline = """{"middlewares":[{"name":"rateLimit","config":{"limit":10,"fixedValue":1}},{"name":"audit","config":{"limit":20,"fixedValue":2}}]}""";

    private static JsonElement Json(string value) => JsonDocument.Parse(value).RootElement.Clone();

    private sealed record OwnerConfig(int Count);
    private sealed record MiddlewareConfigs(int Limit);
    private sealed class TestMiddleware;

    [Fact]
    public void ComposedContract_MergesOwnerAndMiddlewareDefaultsAndRunOverrides()
    {
        var owner = new ConfigContract<OwnerConfig>(
            () => new(10), json => new(json.GetProperty("count").GetInt32()),
            value => Json($"{{\"count\":{value.Count}}}"),
            new(ConfigKind.Object, false, false, new Dictionary<string, ConfigSchema>
            {
                ["count"] = new(ConfigKind.Scalar, true, false)
            }));
        var settings = new ConfigContract<MiddlewareConfigs>(
            () => new(20), json => new(json.GetProperty("limit").GetInt32()),
            value => Json($"{{\"limit\":{value.Limit}}}"), Settings);
        var contract = new ComposedHarnessConfigurationContract(owner,
            [new ConfigDefinition("rateLimit", typeof(TestMiddleware), settings)]);
        var defaults = contract.Encode(contract.CreateDefaults());
        var agent = contract.Merge(defaults, Json("""{"count":15,"middlewares":[{"name":"rateLimit","config":{"limit":30}}]}"""), false, "config");
        var decoded = contract.Decode(agent);
        contract.Validate(decoded);
        Assert.Equal(15, agent.GetProperty("count").GetInt32());
        Assert.Equal(30, agent.GetProperty("middlewares")[0].GetProperty("config").GetProperty("limit").GetInt32());
        // A reset restores the definition (the agent's 30), not the library default (20).
        var result = contract.ApplyRun(agent, agent,
            new HarnessRunOverride { Resets = ["/middlewares/rateLimit/limit"] }, "harnesses[0]");
        Assert.Equal(15, result.GetProperty("count").GetInt32());
        Assert.Equal(30, result.GetProperty("middlewares")[0].GetProperty("config").GetProperty("limit").GetInt32());
        // After an earlier layer changed the value, a reset still restores the definition.
        var layered = contract.ApplyRun(agent, agent,
            new HarnessRunOverride { Config = Json("""{"middlewares":[{"name":"rateLimit","config":{"limit":99}}]}""") }, "harnesses[0]");
        var restored = contract.ApplyRun(layered, agent,
            new HarnessRunOverride { Resets = ["/middlewares/rateLimit/limit"] }, "harnesses[1]");
        Assert.Equal(99, layered.GetProperty("middlewares")[0].GetProperty("config").GetProperty("limit").GetInt32());
        Assert.Equal(30, restored.GetProperty("middlewares")[0].GetProperty("config").GetProperty("limit").GetInt32());
    }

    [Fact]
    public void ComposedContract_WorksWithoutAnOwnerSettingsType()
    {
        var settings = new ConfigContract<MiddlewareConfigs>(
            () => new(20), json => new(json.GetProperty("limit").GetInt32()),
            value => Json($"{{\"limit\":{value.Limit}}}"), Settings);
        var contract = new ComposedHarnessConfigurationContract(null,
            [new ConfigDefinition("rateLimit", typeof(TestMiddleware), settings)]);
        var defaults = contract.Encode(contract.CreateDefaults());
        var configured = contract.Merge(defaults, Json("""{"middlewares":[{"name":"rateLimit","config":{"limit":8}}]}"""), false, "config");
        Assert.NotNull(contract.Decode(configured));
        Assert.Equal(8, configured.GetProperty("middlewares")[0].GetProperty("config").GetProperty("limit").GetInt32());
    }

    [Fact]
    public void MiddlewareEntries_MergeByIdentityWithoutReorderingOrReplacingOtherEntries()
    {
        var first = Contract.Merge(Json(Baseline), Json("""{"middlewares":[{"name":"audit","config":{"limit":30}}]}"""), true, "config");
        var second = Contract.Merge(first, Json("""{"middlewares":[{"name":"rateLimit","config":{"limit":5}}]}"""), true, "config");
        Assert.Equal("rateLimit", second.GetProperty("middlewares")[0].GetProperty("name").GetString());
        Assert.Equal(5, second.GetProperty("middlewares")[0].GetProperty("config").GetProperty("limit").GetInt32());
        Assert.Equal(30, second.GetProperty("middlewares")[1].GetProperty("config").GetProperty("limit").GetInt32());
        Assert.Equal(2, second.GetProperty("middlewares")[1].GetProperty("config").GetProperty("fixedValue").GetInt32());
    }

    [Fact]
    public void Reset_UsesMiddlewareIdentityAndCanCoexistWithAnotherMiddlewarePatch()
    {
        const string changed = """{"middlewares":[{"name":"rateLimit","config":{"limit":99,"fixedValue":1}},{"name":"audit","config":{"limit":20,"fixedValue":2}}]}""";
        var run = new HarnessRunOverride
        {
            Config = Json("""{"middlewares":[{"name":"audit","config":{"limit":30}}]}"""),
            Resets = ["/middlewares/rateLimit/limit"]
        };
        var result = Contract.ApplyRun(Json(changed), Json(Baseline), run, "harnesses[0]");
        Assert.Equal(10, result.GetProperty("middlewares")[0].GetProperty("config").GetProperty("limit").GetInt32());
        Assert.Equal(30, result.GetProperty("middlewares")[1].GetProperty("config").GetProperty("limit").GetInt32());
    }

    [Fact]
    public void Reset_EscapesIdentitySegmentsAndRejectsOverlap()
    {
        const string defaults = """{"middlewares":[{"name":"a/b~x","config":{"limit":10,"fixedValue":1}}]}""";
        const string changed = """{"middlewares":[{"name":"a/b~x","config":{"limit":99,"fixedValue":1}}]}""";
        var reset = new HarnessRunOverride { Resets = ["/middlewares/a~1b~0x/limit"] };
        var result = Contract.ApplyRun(Json(changed), Json(defaults), reset, "harnesses[0]");
        Assert.Equal(10, result.GetProperty("middlewares")[0].GetProperty("config").GetProperty("limit").GetInt32());
        reset.Config = Json("""{"middlewares":[{"name":"a/b~x","config":{"limit":5}}]}""");
        var error = Assert.Throws<AgentRunConfigurationException>(() => Contract.ApplyRun(Json(changed), Json(defaults), reset, "harnesses[0]"));
        Assert.Equal("HarnessResetConflict", error.Code);
    }

    [Fact]
    public void Binding_UnwrapsOwnerSettingsAndReadsMiddlewareSettingsByIdentity()
    {
        var composed = new ComposedHarnessConfig(new OwnerConfig(3),
            System.Collections.Immutable.ImmutableDictionary<string, object>.Empty.Add("rateLimit", new MiddlewareConfigs(7)));
        var binding = new HarnessExecutionConfiguration(new object(),
            System.Collections.Immutable.ImmutableDictionary<string, object>.Empty.Add("Harness", composed)).ForOwner("Harness");

        // Owner settings stay readable when the harness also declares middleware settings.
        Assert.Equal(3, binding.GetOwnerConfig<OwnerConfig>()!.Count);
        Assert.Equal(7, binding.GetMiddlewareConfig<MiddlewareConfigs>("rateLimit").Limit);
        var missing = Assert.Throws<AgentRunConfigurationException>(() => binding.GetMiddlewareConfig<MiddlewareConfigs>("RateLimit"));
        Assert.Equal("MiddlewareNotDeclared", missing.Code);
    }

    [Fact]
    public void ComposedContract_RejectsOwnerPropertyNamedMiddlewares()
    {
        var owner = new ConfigContract<OwnerConfig>(
            () => new(1), _ => new(1), _ => Json("""{"middlewares":1}"""),
            new(ConfigKind.Object, false, false, new Dictionary<string, ConfigSchema>
            {
                ["middlewares"] = new(ConfigKind.Scalar, false, false)
            }));
        var settings = new ConfigContract<MiddlewareConfigs>(
            () => new(20), json => new(json.GetProperty("limit").GetInt32()),
            value => Json($"{{\"limit\":{value.Limit}}}"), Settings);
        var error = Assert.Throws<InvalidOperationException>(() => new ComposedHarnessConfigurationContract(owner,
            [new ConfigDefinition("rateLimit", typeof(TestMiddleware), settings)]));
        Assert.Contains("reserved", error.Message);
    }

    [Fact]
    public void Reset_IsNotOverlappedByAnEmptyEntryForTheSameMiddleware()
    {
        const string changed = """{"middlewares":[{"name":"rateLimit","config":{"limit":99,"fixedValue":1}},{"name":"audit","config":{"limit":20,"fixedValue":2}}]}""";
        var run = new HarnessRunOverride
        {
            Config = Json("""{"middlewares":[{"name":"rateLimit","config":{}}]}"""),
            Resets = ["/middlewares/rateLimit/limit"]
        };
        var result = Contract.ApplyRun(Json(changed), Json(Baseline), run, "harnesses[0]");
        Assert.Equal(10, result.GetProperty("middlewares")[0].GetProperty("config").GetProperty("limit").GetInt32());
    }

    [Theory]
    [InlineData("""{"middlewares":[{"name":"missing","config":{"limit":1}}]}""", "MiddlewareNotDeclared")]
    [InlineData("""{"middlewares":[{"name":"audit"},{"name":"audit"}]}""", "DuplicateMiddleware")]
    [InlineData("""{"middlewares":[{"name":"audit","unexpected":1}]}""", "HarnessConfigUnknownProperty")]
    [InlineData("""{"middlewares":[{"name":"audit","config":{"fixedValue":1}}]}""", "HarnessRunOverrideNotSupported")]
    public void MiddlewareEntries_RejectInvalidRunPatches(string patch, string expectedCode)
    {
        var error = Assert.Throws<AgentRunConfigurationException>(() => Contract.Merge(Json(Baseline), Json(patch), true, "config"));
        Assert.Equal(expectedCode, error.Code);
    }
}

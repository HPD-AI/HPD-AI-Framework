using System.Text.Json;
using HPD.Agent;
using HPD.Agent.Generated;

namespace HPD.Agent.Tests;

public sealed class MiddlewareConfigMergeTests
{
    private static readonly ConfigSchema Settings = new(ConfigKind.Object, false,
        new Dictionary<string, ConfigSchema>
        {
            ["limit"] = new(ConfigKind.Scalar, false),
            ["fixedValue"] = new(ConfigKind.Scalar, false)
        });
    private static readonly ConfigContract<object> Contract = new(
        () => new object(), _ => new object(), _ => default,
        new(ConfigKind.Object, false, new Dictionary<string, ConfigSchema>
        {
            ["middlewares"] = new(ConfigKind.MiddlewareList, false,
                new Dictionary<string, ConfigSchema> { ["rateLimit"] = Settings, ["audit"] = Settings, ["a/b~x"] = Settings })
        }));
    private const string Baseline = """{"middlewares":[{"name":"rateLimit","config":{"limit":10,"fixedValue":1}},{"name":"audit","config":{"limit":20,"fixedValue":2}}]}""";

    private static JsonElement Json(string value) => JsonDocument.Parse(value).RootElement.Clone();

    private sealed class TestMiddleware;

    private static ComposedHarnessConfigurationContract Composed(bool owner = true) => new(
        owner ? HarnessSettings_HPD_Agent_Tests_ComposedOwnerSettings.Contract : null,
        [new ConfigDefinition("rateLimit", typeof(TestMiddleware), HarnessSettings_HPD_Agent_Tests_ComposedLimitSettings.Contract),
         new ConfigDefinition("a/b~x", typeof(TestMiddleware), HarnessSettings_HPD_Agent_Tests_ComposedLimitSettings.Contract)]);

    private static ComposedHarnessConfig Definition(ComposedHarnessConfigurationContract contract, bool hasOwner = true)
    {
        var defaults = contract.Encode(contract.CreateDefaults());
        var owner = hasOwner ? "\"maxItems\":15," : "";
        return (ComposedHarnessConfig)contract.Decode(contract.Merge(defaults,
            Json("{" + owner + "\"middlewares\":[{\"name\":\"rateLimit\",\"config\":{\"limit\":30}}]}"), "config"));
    }

    private static ComposedHarnessConfig Run(ComposedHarnessConfigurationContract contract, ComposedHarnessConfig definition, string? config, params string[] resets)
        => (ComposedHarnessConfig)contract.ApplyRun(
            contract.ReadRun(config is null ? null : Json(config), resets, "harnesses[0].config"), definition, "harnesses[0].config");

    private static int Limit(ComposedHarnessConfig value, string identity = "rateLimit") => ((ComposedLimitSettings)value.MiddlewareConfigs[identity]).Limit;

    [Fact]
    public void ComposedContract_MergesOwnerAndMiddlewareDefaultsAndRunOverrides()
    {
        var contract = Composed();
        var definition = Definition(contract);
        contract.Validate(definition);
        Assert.Equal(15, ((ComposedOwnerSettings)definition.OwnerConfig!).MaxItems);
        Assert.Equal(30, Limit(definition));
        Assert.True(contract.SupportsRunOverrides);

        var changed = Run(contract, definition, """{"maxItems":4,"middlewares":[{"name":"rateLimit","config":{"limit":99}}]}""");
        Assert.Equal(4, ((ComposedOwnerSettings)changed.OwnerConfig!).MaxItems);
        Assert.Equal(99, Limit(changed));

        // A reset restores the definition (the agent's 30), not the library default (5).
        var reset = Run(contract, definition, null, "/middlewares/rateLimit/limit");
        Assert.Equal(15, ((ComposedOwnerSettings)reset.OwnerConfig!).MaxItems);
        Assert.Equal(30, Limit(reset));
    }

    [Fact]
    public void ComposedContract_LayersRunsAndResetsRestoreTheDefinition()
    {
        var contract = Composed();
        var definition = Definition(contract);
        var first = contract.ReadRun(Json("""{"middlewares":[{"name":"rateLimit","config":{"limit":99}}]}"""), null, "harnesses[0].config");
        var second = contract.ReadRun(null, ["/middlewares/rateLimit/limit"], "harnesses[1].config");
        var third = contract.ReadRun(Json("""{"maxItems":2}"""), null, "harnesses[2].config");
        var layered = contract.LayerRun(contract.LayerRun(first, second, "harnesses[0]", "harnesses[1]", "harnesses"), third, "harnesses[0], harnesses[1]", "harnesses[2]", "harnesses");
        var result = (ComposedHarnessConfig)contract.ApplyRun(layered, definition, "harnesses[2].config");
        Assert.Equal(30, Limit(result));
        Assert.Equal(2, ((ComposedOwnerSettings)result.OwnerConfig!).MaxItems);
        Assert.Equal(99, Limit((ComposedHarnessConfig)contract.ApplyRun(first, definition, "harnesses[0].config")));
    }

    [Fact]
    public void ComposedContract_WorksWithoutAnOwnerSettingsType()
    {
        var contract = Composed(owner: false);
        var definition = Definition(contract, hasOwner: false);
        Assert.Equal(8, Limit(Run(contract, definition, """{"middlewares":[{"name":"rateLimit","config":{"limit":8}}]}""")));
        var error = Assert.Throws<AgentRunConfigurationException>(() => Run(contract, definition, """{"maxItems":1}"""));
        Assert.Equal("HarnessConfigUnknownProperty", error.Code);
    }

    [Fact]
    public void MiddlewareEntries_MergeByIdentityWithoutReorderingOrReplacingOtherEntries()
    {
        var first = Contract.Merge(Json(Baseline), Json("""{"middlewares":[{"name":"audit","config":{"limit":30}}]}"""), "config");
        var second = Contract.Merge(first, Json("""{"middlewares":[{"name":"rateLimit","config":{"limit":5}}]}"""), "config");
        Assert.Equal("rateLimit", second.GetProperty("middlewares")[0].GetProperty("name").GetString());
        Assert.Equal(5, second.GetProperty("middlewares")[0].GetProperty("config").GetProperty("limit").GetInt32());
        Assert.Equal(30, second.GetProperty("middlewares")[1].GetProperty("config").GetProperty("limit").GetInt32());
        Assert.Equal(2, second.GetProperty("middlewares")[1].GetProperty("config").GetProperty("fixedValue").GetInt32());
    }

    [Fact]
    public void Reset_UsesMiddlewareIdentityAndCanCoexistWithAnotherMiddlewarePatch()
    {
        var contract = Composed();
        var definition = Definition(contract);
        var changed = Run(contract, definition, """{"middlewares":[{"name":"rateLimit","config":{"limit":99}}]}""");
        Assert.Equal(99, Limit(changed));
        var result = Run(contract, definition, """{"middlewares":[{"name":"a/b~x","config":{"limit":3}}]}""", "/middlewares/rateLimit/limit");
        Assert.Equal(30, Limit(result));
        Assert.Equal(3, Limit(result, "a/b~x"));
    }

    [Fact]
    public void Reset_EscapesIdentitySegmentsAndRejectsOverlap()
    {
        var contract = Composed();
        var definition = Definition(contract);
        var result = Run(contract, definition, null, "/middlewares/a~1b~0x/limit");
        Assert.Equal(5, Limit(result, "a/b~x"));
        var error = Assert.Throws<AgentRunConfigurationException>(() =>
            Run(contract, definition, """{"middlewares":[{"name":"a/b~x","config":{"limit":5}}]}""", "/middlewares/a~1b~0x/limit"));
        Assert.Equal("HarnessResetConflict", error.Code);
    }

    [Fact]
    public void Binding_UnwrapsOwnerSettingsAndReadsMiddlewareSettingsByIdentity()
    {
        var composed = new ComposedHarnessConfig(new ComposedOwnerSettings { MaxItems = 3 },
            System.Collections.Immutable.ImmutableDictionary<string, object>.Empty.Add("rateLimit", new ComposedLimitSettings { Limit = 7 }));
        var binding = new HarnessExecutionConfiguration(new object(),
            System.Collections.Immutable.ImmutableDictionary<string, object>.Empty.Add("Harness", composed)).ForOwner("Harness");

        // Owner settings stay readable when the harness also declares middleware settings.
        Assert.Equal(3, binding.GetOwnerConfig<ComposedOwnerSettings>()!.MaxItems);
        Assert.Equal(7, binding.GetMiddlewareConfig<ComposedLimitSettings>("rateLimit").Limit);
        var missing = Assert.Throws<AgentRunConfigurationException>(() => binding.GetMiddlewareConfig<ComposedLimitSettings>("RateLimit"));
        Assert.Equal("MiddlewareNotDeclared", missing.Code);
    }

    [Fact]
    public void ComposedContract_RejectsOwnerPropertyNamedMiddlewares()
    {
        var owner = new ConfigContract<ComposedOwnerSettings>(
            () => new(), _ => new(), _ => Json("""{"middlewares":1}"""),
            new(ConfigKind.Object, false, new Dictionary<string, ConfigSchema>
            {
                ["middlewares"] = new(ConfigKind.Scalar, false)
            }));
        var error = Assert.Throws<InvalidOperationException>(() => new ComposedHarnessConfigurationContract(owner,
            [new ConfigDefinition("rateLimit", typeof(TestMiddleware), HarnessSettings_HPD_Agent_Tests_ComposedLimitSettings.Contract)]));
        Assert.Contains("reserved", error.Message);
    }

    [Fact]
    public void Reset_IsNotOverlappedByAnEmptyEntryForTheSameMiddleware()
    {
        var contract = Composed();
        var definition = Definition(contract);
        var result = Run(contract, definition, """{"middlewares":[{"name":"rateLimit","config":{}}]}""", "/middlewares/rateLimit/limit");
        Assert.Equal(30, Limit(result));
    }

    [Theory]
    [InlineData("""{"middlewares":[{"name":"missing","config":{"limit":1}}]}""", "MiddlewareNotDeclared")]
    [InlineData("""{"middlewares":[{"name":"rateLimit"},{"name":"rateLimit"}]}""", "DuplicateMiddleware")]
    [InlineData("""{"middlewares":[{"name":"rateLimit","unexpected":1}]}""", "HarnessConfigUnknownProperty")]
    [InlineData("""{"middlewares":[{"name":"rateLimit","config":{"fixedMode":"x"}}]}""", "HarnessRunOverrideNotSupported")]
    [InlineData("""{"middlewares":[{"name":"rateLimit","config":{"Limit":1}}]}""", "HarnessConfigUnknownProperty")]
    [InlineData("""{"middlewares":[{"name":"rateLimit","config":{"limit":"x"}}]}""", "HarnessConfigInvalidValue")]
    [InlineData("""{"middlewares":{}}""", "HarnessConfigInvalidType")]
    [InlineData("""{"middlewares":[],"middlewares":[]}""", "HarnessConfigDuplicateProperty")]
    public void MiddlewareEntries_RejectInvalidRunPatches(string patch, string expectedCode)
    {
        var contract = Composed();
        var error = Assert.Throws<AgentRunConfigurationException>(() => Run(contract, Definition(contract), patch));
        Assert.Equal(expectedCode, error.Code);
    }

    [Theory]
    [InlineData("/middlewares/rateLimit")]
    [InlineData("/middlewares/unknown/limit")]
    [InlineData("/middlewares/rateLimit/fixedMode")]
    [InlineData("middlewares")]
    public void Reset_RefusesWholeMiddlewaresUnknownIdentitiesAndLockedSettings(string pointer)
    {
        var contract = Composed();
        var error = Assert.Throws<AgentRunConfigurationException>(() => Run(contract, Definition(contract), null, pointer));
        Assert.Equal("HarnessResetInvalid", error.Code);
    }
}

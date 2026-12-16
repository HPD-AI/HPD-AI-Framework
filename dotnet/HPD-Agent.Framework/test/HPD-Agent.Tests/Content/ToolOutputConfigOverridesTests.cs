using System.Text.Json;
using HPD.Agent.Serialization;

namespace HPD.Agent.Tests.Content;

/// <summary>The generated run-time overrides of <see cref="ToolOutputConfig"/>: reading, layering, applying and validating.</summary>
public sealed class ToolOutputConfigOverridesTests
{
    private static ToolOutputConfigOverrides Read(string json)
    {
        using var document = JsonDocument.Parse(json);
        return ToolOutputConfigOverrides.FromJson(document.RootElement, "ToolOutputs");
    }

    private static AgentRunConfigurationException Refused(string json)
        => Assert.Throws<AgentRunConfigurationException>(() => Read(json));

    [Fact]
    public void FromJson_ReadsEveryMember_AndAcceptsNumericOrNamedEnum()
    {
        var layer = Read("""
            { "enabled": false, "maxInlineResultBytes": 2048, "failureMode": "PreserveInline", "contentRetrievalEnabled": false,
              "retrievalLimits": { "maxReadBytesPerCall": 10 }, "showResultShape": true }
            """);
        var effective = layer.Apply(new ToolOutputConfig());

        Assert.False(effective.Enabled);
        Assert.Equal(2048, effective.MaxInlineResultBytes);
        Assert.Equal(ToolOutputFailureMode.PreserveInline, effective.FailureMode);
        Assert.False(effective.ContentRetrievalEnabled);
        Assert.Equal(10, effective.RetrievalLimits.MaxReadBytesPerCall);
        Assert.Equal(new ContentRetrievalLimits().MaxReadBytesPerTurn, effective.RetrievalLimits.MaxReadBytesPerTurn);
        Assert.True(effective.ShowResultShape);
        Assert.Equal(ToolOutputFailureMode.PreserveInline, Read("""{ "failureMode": 1 }""").Apply(new ToolOutputConfig()).FailureMode);
    }

    [Theory]
    [InlineData("""{ "maxInlineBytes": 1 }""", "override_unknown_member", "ToolOutputs.maxInlineBytes")]
    [InlineData("""{ "MaxInlineResultBytes": 1 }""", "override_unknown_member", "ToolOutputs.MaxInlineResultBytes")]
    [InlineData("""{ "retrievalLimits": { "maxList": 1 } }""", "override_unknown_member", "ToolOutputs.retrievalLimits.maxList")]
    [InlineData("""{ "enabled": "yes" }""", "override_invalid_value", "ToolOutputs.enabled")]
    [InlineData("""{ "maxInlineResultBytes": "big" }""", "override_invalid_value", "ToolOutputs.maxInlineResultBytes")]
    [InlineData("""{ "failureMode": 9 }""", "override_invalid_value", "ToolOutputs.failureMode")]
    [InlineData("""{ "enabled": true, "enabled": false }""", "override_duplicate_member", "ToolOutputs.enabled")]
    [InlineData("""[]""", "override_invalid_type", "ToolOutputs")]
    public void FromJson_RefusesBadInput_WithTheFullPath(string json, string code, string path)
    {
        var error = Refused(json);

        Assert.Equal(code, error.Code);
        Assert.Equal(path, error.Path);
        Assert.Contains(path, error.Message);
    }

    [Fact]
    public void FromJson_AllowsExplicitNullOnlyOnNullableMembers()
    {
        var cleared = Read("""{ "maxInlineResultBytes": null, "showResultShape": null }""");
        var agent = new ToolOutputConfig { MaxInlineResultBytes = 100, ShowResultShape = true };
        var effective = cleared.Apply(agent);

        Assert.Null(effective.MaxInlineResultBytes);
        Assert.Null(effective.ShowResultShape);
        Assert.Equal("override_null_not_allowed", Refused("""{ "enabled": null }""").Code);
        Assert.Equal("override_null_not_allowed", Refused("""{ "failureMode": null }""").Code);
        Assert.Equal("override_null_not_allowed", Refused("""{ "retrievalLimits": null }""").Code);
    }

    [Fact]
    public void FromJson_ReadsAndValidatesResets()
    {
        var layer = Read("""{ "resets": ["/maxInlineResultBytes", "/retrievalLimits/maxReadCallsPerTurn"] }""");
        var agent = new ToolOutputConfig
        {
            MaxInlineResultBytes = 100,
            RetrievalLimits = new ContentRetrievalLimits { MaxReadCallsPerTurn = 1 }
        };
        var effective = layer.Apply(agent);

        // A reset gives the setting back to the definition below the layer; against the agent that is the agent's own value.
        Assert.Equal(100, effective.MaxInlineResultBytes);
        Assert.Equal(1, effective.RetrievalLimits.MaxReadCallsPerTurn);
        Assert.Equal("override_reset_unknown", Refused("""{ "resets": ["/nope"] }""").Code);
        Assert.Equal("override_reset_invalid", Refused("""{ "resets": ["enabled"] }""").Code);
        Assert.Equal("override_reset_conflict", Refused("""{ "enabled": false, "resets": ["/enabled"] }""").Code);
        Assert.Equal("override_invalid_type", Refused("""{ "resets": "/enabled" }""").Code);
    }

    [Fact]
    public void Layer_HigherWinsMemberByMember_IncludingNestedLimits_AndKeepsExplicitNull()
    {
        var lower = Read("""{ "enabled": false, "maxInlineResultBytes": 100, "retrievalLimits": { "maxReadBytesPerCall": 10, "maxListCallsPerTurn": 3 } }""");
        var higher = Read("""{ "maxInlineResultBytes": null, "retrievalLimits": { "maxReadBytesPerCall": 20 }, "showResultShape": true }""");

        var layered = ToolOutputConfigOverrides.Layer(lower, higher);
        var effective = layered.Apply(new ToolOutputConfig { MaxInlineResultBytes = 5 });

        Assert.False(effective.Enabled);
        Assert.Null(effective.MaxInlineResultBytes);
        Assert.Equal(20, effective.RetrievalLimits.MaxReadBytesPerCall);
        Assert.Equal(3, effective.RetrievalLimits.MaxListCallsPerTurn);
        Assert.True(effective.ShowResultShape);
    }

    [Fact]
    public void Layer_AResetInTheHigherLayerDropsTheLowerValue_SoTheDefinitionShowsThrough()
    {
        var lower = Read("""{ "maxInlineResultBytes": 100 }""");
        var higher = Read("""{ "resets": ["/maxInlineResultBytes"] }""");

        var effective = ToolOutputConfigOverrides.Layer(lower, higher).Apply(new ToolOutputConfig { MaxInlineResultBytes = 5 });

        Assert.Equal(5, effective.MaxInlineResultBytes);
    }

    [Fact]
    public void Apply_LeavesUnsetMembersToTheDefinition()
    {
        var agent = new ToolOutputConfig { MaxInlineResultBytes = 7, ShowResultShape = true, FailureMode = ToolOutputFailureMode.PreserveInline };

        var effective = new ToolOutputConfigOverrides { Enabled = false }.Apply(agent);

        Assert.Equal(agent with { Enabled = false }, effective);
    }

    [Fact]
    public void Validation_RunsOnTheEffectiveValue_WithTheMessagesOfTheRecord()
    {
        var zero = new ToolOutputConfigOverrides { MaxInlineResultBytes = 0L };
        var capture = Assert.Throws<InvalidOperationException>(() =>
            AgentRunConfigSnapshot.Capture(new AgentRunConfig { ToolOutputs = zero }, composition: null));
        Assert.Equal("ToolOutputs.MaxInlineResultBytes must be positive.", capture.Message);

        var limits = Assert.Throws<InvalidOperationException>(() =>
            AgentRunConfigSnapshot.Capture(new AgentRunConfig
            {
                ToolOutputs = new ToolOutputConfigOverrides { RetrievalLimits = new ContentRetrievalLimitsOverrides { MaxListResultsPerCall = 0 } }
            }, composition: null));
        Assert.Equal("ToolOutputs.RetrievalLimits.MaxListResultsPerCall must be positive.", limits.Message);

        var badShape = Assert.Throws<AgentRunConfigurationException>(() =>
            AgentRunConfigSnapshot.Capture(new AgentRunConfig
            {
                ToolOutputs = new ToolOutputConfigOverrides { Resets = ["/nope"] }
            }, composition: null));
        Assert.Equal("override_reset_unknown", badShape.Code);
    }

    [Fact]
    public void Validation_ChecksRelatedLimitsAgainstTheAgentThatSuppliesTheOtherHalf()
    {
        var layer = new ToolOutputConfigOverrides
        {
            RetrievalLimits = new ContentRetrievalLimitsOverrides { MaxReadBytesPerCall = 1024 * 1024 }
        };
        var roomy = new ToolOutputConfig { RetrievalLimits = new ContentRetrievalLimits { MaxReadBytesPerTurn = 8 * 1024 * 1024 } };

        // Alone, the layer is fine: the per-turn limit it is related to belongs to the agent.
        Assert.Empty(ToolOutputSettings.ValidateLayer(layer, "ToolOutputs"));
        Assert.Empty(ToolOutputSettings.ValidateAgainst(layer, roomy, "ToolOutputs"));
        Assert.Equal(
            ["ToolOutputs.RetrievalLimits.MaxReadBytesPerTurn must be at least MaxReadBytesPerCall."],
            ToolOutputSettings.ValidateAgainst(layer, new ToolOutputConfig(), "ToolOutputs"));
    }

    [Fact]
    public void AgentConfigValidation_StillRejectsInvalidAgentValues()
    {
        var errors = new ToolOutputConfig
        {
            MaxInlineResultBytes = 0,
            RetrievalLimits = new ContentRetrievalLimits { MaxReadBytesPerCall = 100, MaxReadBytesPerTurn = 50 }
        }.Validate("ToolOutputs");

        Assert.Contains("ToolOutputs.MaxInlineResultBytes must be positive.", errors);
        Assert.Contains("ToolOutputs.RetrievalLimits.MaxReadBytesPerTurn must be at least MaxReadBytesPerCall.", errors);
    }

    [Fact]
    public void SystemTextJson_ReadsAndWritesTheRunConfigThroughTheSourceGeneratedContexts()
    {
        const string json = """{"toolOutputs":{"maxInlineResultBytes":null,"failureMode":1,"retrievalLimits":{"maxReadBytesPerCall":10},"resets":["/showResultShape"]}}""";

        var run = JsonSerializer.Deserialize(json, AgentEventJsonContext.Default.AgentRunConfig)!;
        var effective = run.ToolOutputs!.Apply(new ToolOutputConfig { MaxInlineResultBytes = 100, ShowResultShape = true });

        Assert.Null(effective.MaxInlineResultBytes);
        Assert.Equal(ToolOutputFailureMode.PreserveInline, effective.FailureMode);
        Assert.Equal(10, effective.RetrievalLimits.MaxReadBytesPerCall);
        Assert.True(effective.ShowResultShape);
        var written = JsonSerializer.Serialize(run, AgentEventJsonContext.Default.AgentRunConfig);
        Assert.Contains("\"toolOutputs\":{\"maxInlineResultBytes\":null,\"failureMode\":\"PreserveInline\",\"retrievalLimits\":{\"maxReadBytesPerCall\":10},\"resets\":[\"/showResultShape\"]}", written);

        var again = JsonSerializer.Deserialize(written, AgentEventJsonContext.Default.AgentRunConfig)!;
        Assert.Equal(written, JsonSerializer.Serialize(again, AgentEventJsonContext.Default.AgentRunConfig));
        Assert.Throws<AgentRunConfigurationException>(() => JsonSerializer.Deserialize(
            """{"toolOutputs":{"surprise":1}}""", HPDJsonContext.Default.AgentRunConfig));
    }

    [Fact]
    public void ConfigSerializer_ReadsRunConfigToolOutputs_AndRefusesUnknownMembers()
    {
        var run = HpdAgentConfigSerializer.DeserializeRunConfig("""{ "toolOutputs": { "maxInlineResultBytes": 0 } }""")!;
        Assert.Equal(0L, run.ToolOutputs!.MaxInlineResultBytes.Value);
        var error = Assert.Throws<AgentRunConfigurationException>(() =>
            HpdAgentConfigSerializer.DeserializeRunConfig("""{ "toolOutputs": { "maxInline": 1 } }"""));
        Assert.Equal("override_unknown_member", error.Code);
    }

    [Fact]
    public void SubAgentDefaults_SurviveTheirSnapshotRoundTrip()
    {
        var defaults = new SubAgentRunDefaults
        {
            ToolOutputs = new ToolOutputConfigOverrides { MaxInlineResultBytes = 64L, ShowResultShape = (bool?)null }
        };

        var copy = defaults.Snapshot();

        var effective = copy.ToolOutputs!.Apply(new ToolOutputConfig { ShowResultShape = true });
        Assert.Equal(64, effective.MaxInlineResultBytes);
        Assert.Null(effective.ShowResultShape);
    }

    [Fact]
    public void AgentRunConfigLayer_CombinesToolOutputsMemberByMember()
    {
        var layered = AgentRunConfig.Layer(
            new AgentRunConfig { ToolOutputs = new ToolOutputConfigOverrides { Enabled = false, MaxInlineResultBytes = 10L } },
            new AgentRunConfig { ToolOutputs = new ToolOutputConfigOverrides { MaxInlineResultBytes = 20L } });

        var effective = layered.ToolOutputs!.Apply(new ToolOutputConfig());
        Assert.False(effective.Enabled);
        Assert.Equal(20, effective.MaxInlineResultBytes);
    }
}

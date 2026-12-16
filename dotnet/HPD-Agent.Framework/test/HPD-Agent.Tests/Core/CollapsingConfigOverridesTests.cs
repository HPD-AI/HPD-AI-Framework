using System.Text.Json;
using HPD.Agent.Serialization;

namespace HPD.Agent.Tests.Core;

/// <summary>The generated run-time overrides of <see cref="CollapsingConfig"/>: reading, layering, applying and validating.</summary>
public sealed class CollapsingConfigOverridesTests
{
    private static CollapsingConfigOverrides Read(string json)
    {
        using var document = JsonDocument.Parse(json);
        return CollapsingConfigOverrides.FromJson(document.RootElement, "Collapsing");
    }

    private static AgentRunConfigurationException Refused(string json)
        => Assert.Throws<AgentRunConfigurationException>(() => Read(json));

    [Fact]
    public void FromJson_ReadsEveryRunOverridableMember()
    {
        var layer = Read("""
            { "persistSystemPromptInjections": true, "enableErrorRecovery": false, "recoveryHistoryMode": "Preserve",
              "hideToolHarnessInteractionsWithinTurn": false, "mcpServerInstructions": { "files": "Use absolute paths." },
              "clientToolsInstructions": "Ask first.", "neverCollapseFunctions": ["Math.Add"] }
            """);
        var effective = layer.Apply(new CollapsingConfig { Enabled = false, MaxFunctionNamesInDescription = 3 });

        Assert.True(effective.PersistSystemPromptInjections);
        Assert.False(effective.EnableErrorRecovery);
        Assert.Equal(ContainerRecoveryHistoryMode.Preserve, effective.RecoveryHistoryMode);
        Assert.False(effective.HideToolHarnessInteractionsWithinTurn);
        Assert.Equal("Use absolute paths.", effective.McpServerInstructions!["files"]);
        Assert.Equal("Ask first.", effective.ClientToolsInstructions);
        Assert.Equal(["Math.Add"], effective.NeverCollapseFunctions.ToArray());
        Assert.False(effective.Enabled);
        Assert.Equal(3, effective.MaxFunctionNamesInDescription);
    }

    [Theory]
    [InlineData("""{ "enabled": false }""", "override_not_overridable", "Collapsing.enabled")]
    [InlineData("""{ "collapseClientTools": true }""", "override_not_overridable", "Collapsing.collapseClientTools")]
    [InlineData("""{ "maxFunctionNamesInDescription": 1 }""", "override_not_overridable", "Collapsing.maxFunctionNamesInDescription")]
    [InlineData("""{ "neverCollapse": ["A"] }""", "override_not_overridable", "Collapsing.neverCollapse")]
    [InlineData("""{ "neverCollapseFunction": ["A"] }""", "override_unknown_member", "Collapsing.neverCollapseFunction")]
    [InlineData("""{ "EnableErrorRecovery": true }""", "override_unknown_member", "Collapsing.EnableErrorRecovery")]
    [InlineData("""{ "enableErrorRecovery": "yes" }""", "override_invalid_value", "Collapsing.enableErrorRecovery")]
    [InlineData("""{ "recoveryHistoryMode": 7 }""", "override_invalid_value", "Collapsing.recoveryHistoryMode")]
    [InlineData("""{ "neverCollapseFunctions": "A" }""", "override_invalid_value", "Collapsing.neverCollapseFunctions")]
    [InlineData("""{ "enableErrorRecovery": true, "enableErrorRecovery": false }""", "override_duplicate_member", "Collapsing.enableErrorRecovery")]
    [InlineData("""[]""", "override_invalid_type", "Collapsing")]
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
        var agent = new CollapsingConfig { ClientToolsInstructions = "x" };
        var effective = Read("""{ "clientToolsInstructions": null, "mcpServerInstructions": null }""").Apply(agent);

        Assert.Null(effective.ClientToolsInstructions);
        Assert.Null(effective.McpServerInstructions);
        Assert.Equal("override_null_not_allowed", Refused("""{ "enableErrorRecovery": null }""").Code);
        Assert.Equal("override_null_not_allowed", Refused("""{ "neverCollapseFunctions": null }""").Code);
        Assert.Equal("override_null_not_allowed", Refused("""{ "recoveryHistoryMode": null }""").Code);
    }

    [Fact]
    public void Resets_GiveTheAgentsValueBack_AndLayersMergeMemberByMember()
    {
        var agent = new CollapsingConfig { EnableErrorRecovery = false, NeverCollapseFunctions = ["A.B"] };
        Assert.Equal(agent, Read("""{ "resets": ["/enableErrorRecovery", "/neverCollapseFunctions"] }""").Apply(agent));
        Assert.Equal("override_reset_unknown", Refused("""{ "resets": ["/enabled"] }""").Code);
        Assert.Equal("override_reset_conflict", Refused("""{ "enableErrorRecovery": true, "resets": ["/enableErrorRecovery"] }""").Code);

        var lower = Read("""{ "enableErrorRecovery": true, "persistSystemPromptInjections": true, "neverCollapseFunctions": ["X.Y"] }""");
        var higher = Read("""{ "persistSystemPromptInjections": false, "neverCollapseFunctions": ["Z.W"], "resets": ["/enableErrorRecovery"] }""");
        var effective = CollapsingConfigOverrides.Layer(lower, higher).Apply(agent);

        Assert.False(effective.EnableErrorRecovery);
        Assert.False(effective.PersistSystemPromptInjections);
        Assert.Equal(["Z.W"], effective.NeverCollapseFunctions.ToArray());
    }

    [Fact]
    public void AgentRunConfigLayer_AndSubAgentMerge_CombineCollapsingTheSameWay()
    {
        var shared = new SubAgentRunConfig { Collapsing = new CollapsingConfigOverrides { EnableErrorRecovery = false, PersistSystemPromptInjections = true } };
        var exact = new SubAgentRunConfig { Collapsing = new CollapsingConfigOverrides { PersistSystemPromptInjections = false } };

        var viaLayer = AgentRunConfig.Layer(shared, exact).Collapsing!.Apply(new CollapsingConfig());
        var viaMerge = SubAgentRunConfigurations.Merge(shared, exact, null).Collapsing!.Apply(new CollapsingConfig());

        Assert.Equal(viaLayer, viaMerge);
        Assert.False(viaMerge.EnableErrorRecovery);
        Assert.False(viaMerge.PersistSystemPromptInjections);
    }

    [Fact]
    public void TheRecordIsImmutable_AndEqualBySettings()
    {
        var first = new CollapsingConfig { NeverCollapse = ["A"] };
        var second = first with { Enabled = false };

        Assert.True(first.Enabled);
        Assert.False(second.Enabled);
        Assert.Equal(first.NeverCollapse.ToArray(), second.NeverCollapse.ToArray());
        Assert.Equal(new CollapsingConfig(), new CollapsingConfig());
    }

    [Fact]
    public void SystemTextJson_ReadsAndWritesTheRunConfigThroughTheSourceGeneratedContexts()
    {
        const string json = """{"collapsing":{"enableErrorRecovery":false,"neverCollapseFunctions":["A.B"],"resets":["/recoveryHistoryMode"]}}""";

        var run = JsonSerializer.Deserialize(json, AgentEventJsonContext.Default.AgentRunConfig)!;
        var written = JsonSerializer.Serialize(run, AgentEventJsonContext.Default.AgentRunConfig);

        Assert.Contains("\"collapsing\":{\"enableErrorRecovery\":false,\"neverCollapseFunctions\":[\"A.B\"],\"resets\":[\"/recoveryHistoryMode\"]}", written);
        Assert.Throws<AgentRunConfigurationException>(() => JsonSerializer.Deserialize(
            """{"collapsing":{"enabled":false}}""", HPDJsonContext.Default.AgentRunConfig));
    }

    [Fact]
    public void AgentConfigJson_RoundTripsTheImmutableSection()
    {
        var config = new AgentConfig
        {
            Name = "a",
            Collapsing = new CollapsingConfig
            {
                CollapseClientTools = true,
                NeverCollapse = ["Core"],
                NeverCollapseFunctions = ["Core.Echo"],
                McpServerInstructions = System.Collections.Immutable.ImmutableDictionary<string, string>.Empty.Add("files", "abs")
            }
        };

        var read = HpdAgentConfigSerializer.Deserialize(HpdAgentConfigSerializer.Serialize(config))!;

        Assert.Equal(config.Collapsing.NeverCollapse.ToArray(), read.Collapsing.NeverCollapse.ToArray());
        Assert.Equal(config.Collapsing.NeverCollapseFunctions.ToArray(), read.Collapsing.NeverCollapseFunctions.ToArray());
        Assert.Equal("abs", read.Collapsing.McpServerInstructions!["files"]);
        Assert.True(read.Collapsing.CollapseClientTools);
    }

    [Fact]
    public void JsonSchema_ListsOnlyTheRunOverridableMembers()
    {
        var properties = CollapsingConfigOverrides.JsonSchema()["properties"]!.AsObject().Select(static pair => pair.Key).Order().ToArray();

        Assert.Equal(["clientToolsInstructions", "enableErrorRecovery", "hideToolHarnessInteractionsWithinTurn", "mcpServerInstructions",
            "neverCollapseFunctions", "persistSystemPromptInjections", "recoveryHistoryMode", "resets"], properties);
    }
}

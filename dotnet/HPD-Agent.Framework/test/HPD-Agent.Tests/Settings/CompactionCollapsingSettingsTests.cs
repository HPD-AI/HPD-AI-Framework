using System.Collections.Immutable;
using System.Text.Json.Nodes;
using HPD.Agent;
using HPD.Agent.Serialization;
using HPD.Serialization;
using Xunit;

namespace HPD.Agent.Tests.AgentConfigSettings;

/// <summary>The one compaction settings type and the one collapsing settings type, as definition and as run.</summary>
public class CompactionCollapsingSettingsTests
{
    private static List<string> R(params string[] items) => [.. items];
    private static AgentRunConfigurationException Fails(Action action) => Assert.Throws<AgentRunConfigurationException>(action);

    private static AutomaticCompactionPolicy Policy(int turns) => new()
    {
        Trigger = new TurnCountCompactionTrigger(turns),
        Compaction = new CompactionSpecification { Point = new CompactAtCurrentHead(), Strategy = new RemovalCompaction() }
    };

    // --- compaction ----------------------------------------------------------------------------------------------------------------

    [Fact]
    public void Compaction_Members_AreOneRunSettableAutomaticPolicyAndADefinitionOnlyForkCompaction()
    {
        Assert.Equal("compaction", CompactionSettings.Section);
        var automatic = CompactionSettings.Members.Single(static member => member.Name == "automatic");
        Assert.True(automatic.RunSettable);
        Assert.Equal(Combine.Replace, automatic.Combine);
        Assert.False(CompactionSettings.Members.Single(static member => member.Name == "forkCompaction").RunSettable);
        Assert.Null(new CompactionSettings().Automatic);
        Assert.Null(new CompactionSettings().ForkCompaction);
    }

    [Fact]
    public void Compaction_ARunThatLeavesAutomaticUnset_KeepsTheAgentsPolicy_AndASetOneReplacesItWhole()
    {
        var agent = new CompactionSettings { Automatic = Policy(10) };
        Assert.Same(agent.Automatic, RunSections.Compaction.Resolve(agent, new AgentRunConfig()).Automatic);
        Assert.Same(agent.Automatic, RunSections.Compaction.Resolve(agent, new AgentRunConfig { Compaction = new CompactionSettings() }).Automatic);

        var replacement = Policy(3);
        var effective = RunSections.Compaction.Resolve(agent, new AgentRunConfig { Compaction = new CompactionSettings { Automatic = replacement } });
        Assert.Same(replacement, effective.Automatic);
    }

    [Fact]
    public void Compaction_ARunThatSetsAutomaticToNull_TurnsItOffForThatRun()
    {
        var agent = new CompactionSettings { Automatic = Policy(10) };
        var run = new AgentRunConfig { Compaction = new CompactionSettings { Automatic = null } };
        Assert.True(Settings.IsSet(run.Compaction!, "automatic"));

        Assert.Null(RunSections.Compaction.Resolve(agent, run).Automatic);
        Assert.NotNull(agent.Automatic);                     // the agent itself is not changed
        Assert.NotEqual(new CompactionSettings(), new CompactionSettings { Automatic = null });   // an explicit null is not "unset"
    }

    [Fact]
    public void Compaction_AResetReturnsAutomaticToTheAgentsPolicy_AndRefusesTheRest()
    {
        var agent = new CompactionSettings { Automatic = Policy(10) };
        var below = new AgentRunConfig { Compaction = new CompactionSettings { Automatic = null } };
        var layered = AgentRunConfig.Layer(below, new AgentRunConfig { Resets = R("/compaction/automatic") });

        Assert.Same(agent.Automatic, RunSections.Compaction.Resolve(agent, layered).Automatic);
        Assert.Equal(new[] { "/compaction/automatic" }, layered.Resets!);
        Assert.False(layered.Compaction is { } kept && Settings.IsSet(kept, "automatic"));

        Assert.Equal("override_not_overridable", Fails(() => RunSections.Compaction.Resolve(agent, new AgentRunConfig { Resets = R("/compaction/forkCompaction") })).Code);
        Assert.Equal("override_reset_unknown", Fails(() => RunSections.Compaction.Resolve(agent, new AgentRunConfig { Resets = R("/compaction/nope") })).Code);
        Assert.Equal("override_reset_conflict", Fails(() => RunSections.Compaction.Resolve(agent, new AgentRunConfig
        {
            Compaction = new CompactionSettings { Automatic = Policy(2) },
            Resets = R("/compaction/automatic")
        })).Code);
    }

    [Fact]
    public void Compaction_ARunRefusesTheForkCompaction_WithItsPath()
    {
        var run = new AgentRunConfig { Compaction = new CompactionSettings { ForkCompaction = new CompactionSpecification { Point = new CompactAtCurrentHead(), Strategy = new RemovalCompaction() } } };
        var error = Fails(() => RunSections.Compaction.Resolve(new CompactionSettings(), run));
        Assert.Equal(("override_not_overridable", "run.compaction.forkCompaction"), (error.Code, error.Path));
    }

    [Fact]
    public void Compaction_RunLayers_LaterWinsAndNullIsAValue()
    {
        var first = new AgentRunConfig { Compaction = new CompactionSettings { Automatic = Policy(5) } };
        var second = new AgentRunConfig { Compaction = new CompactionSettings { Automatic = null } };
        Assert.Null(RunSections.Compaction.Resolve(null, AgentRunConfig.Layer(first, second)).Automatic);
        var back = AgentRunConfig.Layer(second, first);
        Assert.Equal(new TurnCountCompactionTrigger(5), RunSections.Compaction.Resolve(null, back).Automatic!.Trigger);
    }

    [Fact]
    public void Compaction_Json_RoundTripsThePolicyAndNull_AndRefusesBadInput()
    {
        var run = new AgentRunConfig { Compaction = new CompactionSettings { Automatic = Policy(7) } };
        var json = HpdAgentConfigSerializer.Serialize(run);
        Assert.Contains("\"turnCount\"", json, StringComparison.Ordinal);
        var back = HpdAgentConfigSerializer.DeserializeRunConfig(json)!;
        Assert.Equal(new TurnCountCompactionTrigger(7), back.Compaction!.Automatic!.Trigger);

        var off = HpdAgentConfigSerializer.DeserializeRunConfig("""{ "compaction": { "automatic": null } }""")!;
        Assert.True(Settings.IsSet(off.Compaction!, "automatic"));
        Assert.Null(off.Compaction!.Automatic);
        Assert.Contains("\"automatic\": null", HpdAgentConfigSerializer.Serialize(off).Replace("\":null", "\": null"), StringComparison.Ordinal);

        var unknown = Fails(() => HpdAgentConfigSerializer.DeserializeRunConfig("""{ "compaction": { "automatics": null } }"""));
        Assert.Equal(("override_unknown_member", "compaction.automatics"), (unknown.Code, unknown.Path));
        var invalid = Fails(() => HpdAgentConfigSerializer.DeserializeRunConfig("""{ "compaction": { "automatic": 3 } }"""));
        Assert.Equal(("override_invalid_value", "compaction.automatic"), (invalid.Code, invalid.Path));
        var definitionOnly = Fails(() => HpdAgentConfigSerializer.DeserializeRunConfig("""{ "compaction": { "forkCompaction": null } }"""));
        Assert.Equal(("override_not_overridable", "compaction.forkCompaction"), (definitionOnly.Code, definitionOnly.Path));
    }

    [Fact]
    public void Compaction_Agent_RoundTripsInJsonAndYaml()
    {
        var config = new AgentConfig { Name = "a", Compaction = new CompactionSettings { Automatic = Policy(4) } };
        foreach (var format in new[] { HpdConfigFormat.Json, HpdConfigFormat.Yaml })
        {
            var restored = HpdAgentConfigSerializer.Deserialize(HpdAgentConfigSerializer.Serialize(config, format), format)!;
            Assert.Equal(new TurnCountCompactionTrigger(4), restored.Compaction!.Automatic!.Trigger);
            Assert.Equal(config.Compaction.Automatic!.Compaction, restored.Compaction.Automatic!.Compaction);
        }
    }

    // --- collapsing ----------------------------------------------------------------------------------------------------------------

    [Fact]
    public void Collapsing_Members_AreTheFourRunSettableOnes_AllReplace()
    {
        Assert.Equal("collapsing", CollapsingSettings.Section);
        var runSettable = CollapsingSettings.Members.Where(static member => member.RunSettable).Select(static member => member.Name).Order().ToArray();
        Assert.Equal(new[] { "enableErrorRecovery", "hideToolHarnessInteractionsWithinTurn", "neverCollapseFunctions", "recoveryHistoryMode" }, runSettable);
        Assert.All(CollapsingSettings.Members.Where(static member => member.RunSettable), static member => Assert.Equal(Combine.Replace, member.Combine));
        Assert.Equal(new[] { "clientToolsInstructions", "collapseClientTools", "enabled", "maxFunctionNamesInDescription", "mcpServerInstructions", "neverCollapse", "persistSystemPromptInjections" },
            CollapsingSettings.Members.Where(static member => !member.RunSettable).Select(static member => member.Name).Order().ToArray());
    }

    [Fact]
    public void Collapsing_Defaults_MatchTheFormerConfig()
    {
        var collapsing = new CollapsingSettings();
        Assert.True(collapsing.Enabled); Assert.False(collapsing.CollapseClientTools); Assert.Equal(10, collapsing.MaxFunctionNamesInDescription);
        Assert.False(collapsing.PersistSystemPromptInjections); Assert.True(collapsing.EnableErrorRecovery);
        Assert.Equal(ContainerRecoveryHistoryMode.Rewrite, collapsing.RecoveryHistoryMode); Assert.True(collapsing.HideToolHarnessInteractionsWithinTurn);
        Assert.Null(collapsing.McpServerInstructions); Assert.Null(collapsing.ClientToolsInstructions);
        Assert.Empty(collapsing.NeverCollapse); Assert.Empty(collapsing.NeverCollapseFunctions);
    }

    [Fact]
    public void Collapsing_ARunChangesOnlyWhatItSets()
    {
        var agent = new CollapsingSettings { EnableErrorRecovery = false, NeverCollapseFunctions = ["A.b"], NeverCollapse = ["X"], MaxFunctionNamesInDescription = 4 };
        var effective = RunSections.Collapsing.Resolve(agent, new AgentRunConfig
        {
            Collapsing = new CollapsingSettings { RecoveryHistoryMode = ContainerRecoveryHistoryMode.Preserve, HideToolHarnessInteractionsWithinTurn = false }
        });

        Assert.Equal(ContainerRecoveryHistoryMode.Preserve, effective.RecoveryHistoryMode);
        Assert.False(effective.HideToolHarnessInteractionsWithinTurn);
        Assert.False(effective.EnableErrorRecovery);                          // the agent's value, not the default true
        Assert.Equal(new[] { "A.b" }, effective.NeverCollapseFunctions.ToArray());
        Assert.Equal(new[] { "X" }, effective.NeverCollapse.ToArray());
        Assert.Equal(4, effective.MaxFunctionNamesInDescription);
    }

    [Fact]
    public void Collapsing_ARunListReplacesTheAgentsList_AndAnEmptyListLeavesNothingPinned()
    {
        var agent = new CollapsingSettings { NeverCollapseFunctions = ["A.b", "C.d"] };
        Assert.Equal(new[] { "E.f" }, RunSections.Collapsing.Resolve(agent, new AgentRunConfig { Collapsing = new CollapsingSettings { NeverCollapseFunctions = ["E.f"] } }).NeverCollapseFunctions.ToArray());
        Assert.Empty(RunSections.Collapsing.Resolve(agent, new AgentRunConfig { Collapsing = new CollapsingSettings { NeverCollapseFunctions = [] } }).NeverCollapseFunctions);
        Assert.Equal(new[] { "A.b", "C.d" }, RunSections.Collapsing.Resolve(agent, new AgentRunConfig { Collapsing = new CollapsingSettings() }).NeverCollapseFunctions.ToArray());
    }

    [Theory]
    [InlineData("enabled")]
    [InlineData("collapseClientTools")]
    [InlineData("maxFunctionNamesInDescription")]
    [InlineData("persistSystemPromptInjections")]
    [InlineData("mcpServerInstructions")]
    [InlineData("clientToolsInstructions")]
    [InlineData("neverCollapse")]
    public void Collapsing_ARunRefusesEveryDefinitionOnlyMember(string member)
    {
        var error = Fails(() => RunSections.Collapsing.Resolve(null, new AgentRunConfig { Resets = R($"/collapsing/{member}") }));
        Assert.Equal(("override_not_overridable", $"run.collapsing.{member}"), (error.Code, error.Path));

        var read = Fails(() => HpdAgentConfigSerializer.DeserializeRunConfig($$"""{ "collapsing": { "{{member}}": null } }"""));
        Assert.Equal(("override_not_overridable", $"collapsing.{member}"), (read.Code, read.Path));
    }

    [Fact]
    public void Collapsing_Resets_ReturnAMemberOrTheWholeSectionToTheAgentsValue()
    {
        var agent = new CollapsingSettings { EnableErrorRecovery = false, RecoveryHistoryMode = ContainerRecoveryHistoryMode.Preserve };
        var run = new AgentRunConfig { Collapsing = new CollapsingSettings { EnableErrorRecovery = true, HideToolHarnessInteractionsWithinTurn = false } };

        var one = AgentRunConfig.Layer(run, new AgentRunConfig { Resets = R("/collapsing/enableErrorRecovery") });
        var oneEffective = RunSections.Collapsing.Resolve(agent, one);
        Assert.False(oneEffective.EnableErrorRecovery);
        Assert.False(oneEffective.HideToolHarnessInteractionsWithinTurn);

        // A whole section cannot be reset: a reset names a member (the 1B rule), so a section is reset member by member.
        Assert.Equal("override_reset_invalid", Fails(() => RunSections.Collapsing.Resolve(agent, new AgentRunConfig { Resets = R("/collapsing") })).Code);
        var both = AgentRunConfig.Layer(run, new AgentRunConfig { Resets = R("/collapsing/enableErrorRecovery", "/collapsing/hideToolHarnessInteractionsWithinTurn") });
        Assert.Equal(agent, RunSections.Collapsing.Resolve(agent, both));
        Assert.Equal("override_reset_conflict", Fails(() => RunSections.Collapsing.Resolve(agent, new AgentRunConfig { Collapsing = run.Collapsing, Resets = R("/collapsing/enableErrorRecovery") })).Code);
    }

    [Fact]
    public void Collapsing_Json_UsesNamesNotNumbers_AndRefusesUnknownMembers()
    {
        var run = new AgentRunConfig { Collapsing = new CollapsingSettings { RecoveryHistoryMode = ContainerRecoveryHistoryMode.Preserve, NeverCollapseFunctions = ["A.b"] } };
        var json = HpdAgentConfigSerializer.Serialize(run);
        Assert.Contains("\"recoveryHistoryMode\": \"preserve\"", json.Replace("\":\"", "\": \""), StringComparison.Ordinal);
        Assert.DoesNotContain("enableErrorRecovery", json, StringComparison.Ordinal);
        var back = HpdAgentConfigSerializer.DeserializeRunConfig(json)!.Collapsing!;
        Assert.Equal(ContainerRecoveryHistoryMode.Preserve, back.RecoveryHistoryMode);
        Assert.Equal(new[] { "A.b" }, back.NeverCollapseFunctions.ToArray());
        Assert.False(Settings.IsSet(back, "enableErrorRecovery"));

        var number = Fails(() => HpdAgentConfigSerializer.DeserializeRunConfig("""{ "collapsing": { "recoveryHistoryMode": 0 } }"""));
        Assert.Equal(("override_invalid_value", "collapsing.recoveryHistoryMode"), (number.Code, number.Path));
        var unknown = Fails(() => HpdAgentConfigSerializer.DeserializeRunConfig("""{ "collapsing": { "bogus": true } }"""));
        Assert.Equal(("override_unknown_member", "collapsing.bogus"), (unknown.Code, unknown.Path));
    }

    [Fact]
    public void Collapsing_Agent_RoundTripsEveryMemberIncludingTheServerInstructionsMap()
    {
        var config = new AgentConfig
        {
            Name = "a",
            Collapsing = new CollapsingSettings
            {
                Enabled = false, CollapseClientTools = true, MaxFunctionNamesInDescription = 3, PersistSystemPromptInjections = true,
                EnableErrorRecovery = false, RecoveryHistoryMode = ContainerRecoveryHistoryMode.Preserve, HideToolHarnessInteractionsWithinTurn = false,
                McpServerInstructions = ImmutableDictionary<string, string>.Empty.Add("github", "Use for repos."),
                ClientToolsInstructions = "Client tools.", NeverCollapse = ["X", "Y"], NeverCollapseFunctions = ["A.b"]
            }
        };
        foreach (var format in new[] { HpdConfigFormat.Json, HpdConfigFormat.Yaml })
        {
            var restored = HpdAgentConfigSerializer.Deserialize(HpdAgentConfigSerializer.Serialize(config, format), format)!.Collapsing!;
            Assert.Equal(config.Collapsing, restored);
            Assert.Equal("Use for repos.", restored.McpServerInstructions!["github"]);
        }
    }

    [Fact]
    public void Collapsing_Json_RefusesANonStringServerInstruction_WithItsPath()
    {
        var error = Fails(() => HpdAgentConfigSerializer.Deserialize("""{ "name": "a", "collapsing": { "mcpServerInstructions": { "github": 1 } } }"""));
        Assert.Equal("override_invalid_value", error.Code);
        Assert.StartsWith("collapsing.mcpServerInstructions", error.Path, StringComparison.Ordinal);
    }

    // --- sub-agent defaults ------------------------------------------------------------------------------------------------------

    [Fact]
    public void SubAgentDefaults_LayerCollapsingAndCompactionMemberWise()
    {
        var shared = new SubAgentRunConfig
        {
            Collapsing = new CollapsingSettings { EnableErrorRecovery = false },
            Compaction = new CompactionSettings { Automatic = Policy(5) }
        };
        var exact = new SubAgentRunConfig
        {
            Collapsing = new CollapsingSettings { RecoveryHistoryMode = ContainerRecoveryHistoryMode.Preserve },
            Compaction = new CompactionSettings { Automatic = null }
        };

        var merged = SubAgentRunConfigurations.Merge(shared, exact, composition: null);

        Assert.False(merged.Collapsing!.EnableErrorRecovery);
        Assert.Equal(ContainerRecoveryHistoryMode.Preserve, merged.Collapsing.RecoveryHistoryMode);
        Assert.True(Settings.IsSet(merged.Compaction!, "automatic"));
        Assert.Null(merged.Compaction!.Automatic);
    }
}

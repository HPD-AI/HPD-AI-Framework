using System.Collections.Immutable;
using System.Text.Json;
using HPD.Agent;
using HPD.Agent.Serialization;
using HPD.Serialization;
using Xunit;

namespace HPD.Agent.Tests.AgentConfigSettings;

/// <summary>The one tool-output settings type: defaults, run layering, resets, sub-agent defaults, strict JSON and config documents.</summary>
public class ToolOutputSettingsTests
{
    private static List<string> R(params string[] items) => [.. items];
    private static AgentRunConfigurationException Fails(Action action) => Assert.Throws<AgentRunConfigurationException>(action);
    private static ToolOutputSettings Resolve(ToolOutputSettings? agent, AgentRunConfig? run) => ToolOutputResolution.Resolve(agent, run);

    [Fact]
    public void Defaults_MatchTheFormerAgentConfig()
    {
        var defaults = new ToolOutputSettings();
        Assert.True(defaults.Enabled);
        Assert.Null(defaults.MaxInlineResultBytes);
        Assert.Equal(ToolOutputFailureMode.FailClosed, defaults.FailureMode);
        Assert.True(defaults.ContentRetrievalEnabled);
        Assert.Null(defaults.ShowResultShape);
        Assert.Equal(3, defaults.MaxModelMedia);
        Assert.Equal(new ContentRetrievalLimits { MaxListResultsPerCall = 50, MaxReadBytesPerCall = 64 * 1024, MaxReadBytesPerTurn = 256 * 1024, MaxReadCallsPerTurn = 8, MaxListCallsPerTurn = 8 }, defaults.RetrievalLimits);
        Assert.Empty(defaults.Validate("ToolOutputs"));
        Assert.All(ToolOutputSettings.Members, static member => Assert.True(member.RunSettable));
        Assert.All(ToolOutputSettings.Members, static member => Assert.Equal(Combine.Replace, member.Combine));
        Assert.Equal(new[] { "enabled", "maxInlineResultBytes", "failureMode", "contentRetrievalEnabled", "retrievalLimits", "maxModelMedia", "showResultShape" },
            ToolOutputSettings.Members.Select(static member => member.Name).ToArray());
    }

    [Fact]
    public void Validate_KeepsTheFormerRulesAndText()
    {
        var errors = new ToolOutputSettings
        {
            MaxInlineResultBytes = 0,
            FailureMode = (ToolOutputFailureMode)9,
            RetrievalLimits = new ContentRetrievalLimits { MaxListResultsPerCall = 0, MaxReadBytesPerCall = 0, MaxReadBytesPerTurn = -1, MaxReadCallsPerTurn = 0, MaxListCallsPerTurn = 0 }
        }.Validate("ToolOutputs");
        Assert.Equal(new[]
        {
            "ToolOutputs.MaxInlineResultBytes must be positive.", "ToolOutputs.FailureMode is invalid.",
            "ToolOutputs.RetrievalLimits.MaxListResultsPerCall must be positive.", "ToolOutputs.RetrievalLimits.MaxReadBytesPerCall must be positive.",
            "ToolOutputs.RetrievalLimits.MaxReadBytesPerTurn must be at least MaxReadBytesPerCall.",
            "ToolOutputs.RetrievalLimits.MaxReadCallsPerTurn must be positive.", "ToolOutputs.RetrievalLimits.MaxListCallsPerTurn must be positive.",
        }, errors);
        Assert.Equal(new[] { "ToolOutputs.RetrievalLimits is required." }, new ToolOutputSettings { RetrievalLimits = null! }.Validate("ToolOutputs"));
    }

    // --- run layered over the definition: every run-settable member -------------------------------------------------------------------

    [Fact]
    public void Run_OverridesEachMemberItSets_AndKeepsTheRest()
    {
        var agent = new ToolOutputSettings
        {
            Enabled = true, MaxInlineResultBytes = 1000, FailureMode = ToolOutputFailureMode.FailClosed, ContentRetrievalEnabled = true,
            RetrievalLimits = new ContentRetrievalLimits { MaxReadCallsPerTurn = 2 }, ShowResultShape = true,
        };
        Assert.Equal(false, Resolve(agent, Run(new() { Enabled = false })).Enabled);
        Assert.Equal(5L, Resolve(agent, Run(new() { MaxInlineResultBytes = 5 })).MaxInlineResultBytes);
        Assert.Equal(ToolOutputFailureMode.PreserveInline, Resolve(agent, Run(new() { FailureMode = ToolOutputFailureMode.PreserveInline })).FailureMode);
        Assert.False(Resolve(agent, Run(new() { ContentRetrievalEnabled = false })).ContentRetrievalEnabled);
        Assert.Equal(new ContentRetrievalLimits { MaxListCallsPerTurn = 1 }, Resolve(agent, Run(new() { RetrievalLimits = new ContentRetrievalLimits { MaxListCallsPerTurn = 1 } })).RetrievalLimits);
        Assert.False(Resolve(agent, Run(new() { ShowResultShape = false })).ShowResultShape);

        var onlyOne = Resolve(agent, Run(new() { Enabled = false }));
        Assert.Equal(agent with { Enabled = false }, onlyOne);
        Assert.Equal(1000, onlyOne.MaxInlineResultBytes);
        Assert.Equal(2, onlyOne.RetrievalLimits.MaxReadCallsPerTurn);
        Assert.True(onlyOne.ShowResultShape);
    }

    [Fact]
    public void Run_RetrievalLimits_ReplaceTheWholeRecord()
    {
        var agent = new ToolOutputSettings { RetrievalLimits = new ContentRetrievalLimits { MaxListResultsPerCall = 9, MaxReadCallsPerTurn = 2 } };
        var effective = Resolve(agent, Run(new() { RetrievalLimits = new ContentRetrievalLimits { MaxReadCallsPerTurn = 1 } }));
        Assert.Equal(1, effective.RetrievalLimits.MaxReadCallsPerTurn);
        Assert.Equal(50, effective.RetrievalLimits.MaxListResultsPerCall);   // the agent's 9 is gone: the record is one value
    }

    [Fact]
    public void ExplicitNull_IsDifferentFromUnset_ForMaxInlineResultBytes()
    {
        var agent = new ToolOutputSettings { MaxInlineResultBytes = 4096 };
        Assert.Equal(4096, Resolve(agent, Run(new())).MaxInlineResultBytes);                                // unset: inherits the agent's cap
        Assert.Null(Resolve(agent, Run(new() { MaxInlineResultBytes = null })).MaxInlineResultBytes);         // explicit null: no cap for this run
        Assert.Equal(7, Resolve(agent, Run(new() { MaxInlineResultBytes = 7 })).MaxInlineResultBytes);
        Assert.NotEqual(new ToolOutputSettings(), new ToolOutputSettings { MaxInlineResultBytes = null });
    }

    [Fact]
    public void ExplicitNull_IsDifferentFromUnset_ForShowResultShape()
    {
        var agent = new ToolOutputSettings { ShowResultShape = true };
        var toolGraphAgent = new AgentConfig { Name = "a", ToolOutputs = agent }.WithToolGraph();
        Assert.True(ResultShapeSetting.ResultShapesOn(new AgentConfig { Name = "a", ToolOutputs = agent }, Run(new())));
        // Explicit null in the run: "use the default rule", which is off without ToolGraph even though the agent said on.
        Assert.False(ResultShapeSetting.ResultShapesOn(new AgentConfig { Name = "a", ToolOutputs = agent }, Run(new() { ShowResultShape = null })));
        Assert.True(ResultShapeSetting.ResultShapesOn(toolGraphAgent, Run(new() { ShowResultShape = null })));
        Assert.Null(Resolve(agent, Run(new() { ShowResultShape = null })).ShowResultShape);
        Assert.True(Resolve(agent, Run(new())).ShowResultShape);
    }

    [Fact]
    public void Run_SettingADefinitionOnlyMember_IsRefused_WhenTheTypeHasOne()
    {
        // ToolOutputSettings has no definition-only member; the table-driven check is exercised by TestSettings. Confirm none is missing here.
        Assert.Empty(ToolOutputSettings.Members.Where(static member => !member.RunSettable));
        Settings.ValidateRun(new ToolOutputSettings { Enabled = false, ShowResultShape = null }, "run.toolOutputs");
    }

    // --- resets through AgentRunConfig.Resets -----------------------------------------------------------------------------------------

    [Fact]
    public void Reset_RestoresTheAgentsValue_NotTheLibraryDefault()
    {
        var agent = new ToolOutputSettings { MaxInlineResultBytes = 4096, ShowResultShape = true };
        var run = new AgentRunConfig { Resets = R("/toolOutputs/maxInlineResultBytes", "/toolOutputs/showResultShape") };
        var effective = Resolve(agent, run);
        Assert.Equal(4096, effective.MaxInlineResultBytes);
        Assert.True(effective.ShowResultShape);
        // The agent that left a member unset: the reset returns it to unset.
        var resetUnset = Resolve(new ToolOutputSettings(), new AgentRunConfig { Resets = R("/toolOutputs/maxInlineResultBytes") });
        Assert.False(Settings.IsSet(resetUnset, "maxInlineResultBytes"));
    }

    [Fact]
    public void Reset_UndoesALowerRunLayer_WhenRunConfigsAreLayered()
    {
        var agent = new ToolOutputSettings { MaxInlineResultBytes = 4096, Enabled = true };
        var lower = new AgentRunConfig { ToolOutputs = new ToolOutputSettings { MaxInlineResultBytes = 1, Enabled = false } };
        var higher = new AgentRunConfig { Resets = R("/toolOutputs/maxInlineResultBytes") };

        var layered = AgentRunConfig.Layer(lower, higher);

        Assert.Equal(new[] { "/toolOutputs/maxInlineResultBytes" }, layered.Resets!);
        Assert.False(Settings.IsSet(layered.ToolOutputs!, "maxInlineResultBytes"));   // the lower value is gone
        var effective = Resolve(agent, layered);
        Assert.Equal(4096, effective.MaxInlineResultBytes);   // back to the agent's value
        Assert.False(effective.Enabled);                      // the rest of the lower layer survives
    }

    [Fact]
    public void ALaterValue_SupersedesAnEarlierReset_WhenLayered()
    {
        var agent = new ToolOutputSettings { MaxInlineResultBytes = 4096 };
        var layered = AgentRunConfig.Layer(
            new AgentRunConfig { Resets = R("/toolOutputs/maxInlineResultBytes") },
            new AgentRunConfig { ToolOutputs = new ToolOutputSettings { MaxInlineResultBytes = 9 } });
        Assert.Null(layered.Resets);
        Assert.Equal(9, Resolve(agent, layered).MaxInlineResultBytes);
    }

    [Fact]
    public void Layering_IsMemberWise_AcrossRunConfigs()
    {
        var layered = AgentRunConfig.Layer(
            new AgentRunConfig { ToolOutputs = new ToolOutputSettings { MaxInlineResultBytes = 1 } },
            new AgentRunConfig { ToolOutputs = new ToolOutputSettings { Enabled = false } });
        Assert.Equal(1, layered.ToolOutputs!.MaxInlineResultBytes);
        Assert.False(layered.ToolOutputs.Enabled);
        Assert.Equal(new ToolOutputSettings { MaxInlineResultBytes = 1, Enabled = false }, layered.ToolOutputs);
    }

    [Fact]
    public void Reset_Errors_NameTheFullPath()
    {
        var agent = new ToolOutputSettings();
        var unknownSection = Fails(() => Resolve(agent, new AgentRunConfig { Resets = R("/nonexistent/deniedTools") }));
        Assert.Equal("override_reset_unknown", unknownSection.Code); Assert.Equal("run.resets", unknownSection.Path);
        Assert.Contains("'/nonexistent/deniedTools'", unknownSection.Message);
        Assert.Contains("toolOutputs", unknownSection.Message);

        var unknownMember = Fails(() => Resolve(agent, new AgentRunConfig { Resets = R("/toolOutputs/nope") }));
        Assert.Equal("override_reset_unknown", unknownMember.Code); Assert.Contains("'/toolOutputs/nope'", unknownMember.Message);

        Assert.Equal("override_reset_invalid", Fails(() => Resolve(agent, new AgentRunConfig { Resets = R("toolOutputs/enabled") })).Code);
        Assert.Equal("override_reset_invalid", Fails(() => Resolve(agent, new AgentRunConfig { Resets = R("/toolOutputs") })).Code);
        Assert.Equal("override_reset_invalid", Fails(() => Resolve(agent, new AgentRunConfig { Resets = R("/toolOutputs/") })).Code);
        Assert.Equal("override_reset_invalid", Fails(() => Resolve(agent, new AgentRunConfig { Resets = R("") })).Code);

        var conflict = Fails(() => Resolve(agent, new AgentRunConfig { ToolOutputs = new ToolOutputSettings { Enabled = false }, Resets = R("/toolOutputs/enabled") }));
        Assert.Equal("override_reset_conflict", conflict.Code); Assert.Equal("run.toolOutputs.enabled", conflict.Path);
    }

    [Fact]
    public void Capture_ValidatesResets_AndPreservesThem()
    {
        var run = new AgentRunConfig { Resets = R("/toolOutputs/enabled") };
        var captured = AgentRunConfigSnapshot.Capture(run, composition: null)!;
        Assert.Equal(run.Resets, captured.Resets);
        Assert.Contains(nameof(AgentRunConfig.Resets), AgentRunConfigSnapshot.CapturedPropertyNames);
        Assert.Equal("override_reset_unknown", Fails(() => AgentRunConfigSnapshot.Capture(new AgentRunConfig { Resets = R("/nope/x") }, null)).Code);
        Assert.Throws<InvalidOperationException>(() => AgentRunConfigSnapshot.Capture(new AgentRunConfig { ToolOutputs = new ToolOutputSettings { MaxInlineResultBytes = 0 } }, null));
    }

    // --- sub-agent defaults ----------------------------------------------------------------------------------------------------------

    [Fact]
    public void SubAgentDefaults_FlowIntoTheChildRun_AndMergeMemberWise()
    {
        var shared = new SubAgentRunDefaults { ToolOutputs = new ToolOutputSettings { MaxInlineResultBytes = 100, Enabled = false } };
        var exact = new SubAgentRunDefaults { ToolOutputs = new ToolOutputSettings { MaxInlineResultBytes = 200 } };

        var run = shared.CreateRun();
        Assert.Equal(100, run.ToolOutputs!.MaxInlineResultBytes);
        Assert.False(run.ToolOutputs.Enabled);

        var merged = SubAgentRunConfigurations.Merge(
            new SubAgentRunConfig { DescendantDefaults = shared },
            new SubAgentRunConfig { DescendantDefaults = exact }, composition: null).DescendantDefaults!;
        Assert.Equal(200, merged.ToolOutputs!.MaxInlineResultBytes);   // exact wins for what it sets
        Assert.False(merged.ToolOutputs.Enabled);                      // shared's other member survives
        Assert.Null(SubAgentRunConfigurations.Merge(new SubAgentRunConfig { DescendantDefaults = new SubAgentRunDefaults() }, new SubAgentRunConfig { DescendantDefaults = new SubAgentRunDefaults() }, null).DescendantDefaults!.ToolOutputs);
        Assert.Equal(shared.ToolOutputs, SubAgentRunConfigurations.Merge(new SubAgentRunConfig { DescendantDefaults = shared }, new SubAgentRunConfig { DescendantDefaults = new SubAgentRunDefaults() }, null).DescendantDefaults!.ToolOutputs);
    }

    [Fact]
    public void SubAgentDefaults_SurviveTheirSnapshot_KeepingPresence()
    {
        var defaults = new SubAgentRunDefaults { ToolOutputs = new ToolOutputSettings { MaxInlineResultBytes = null, ShowResultShape = false } };
        var copy = defaults.CreateRun().DescendantDefaults!.ToolOutputs!;
        Assert.True(Settings.IsSet(copy, "maxInlineResultBytes"));
        Assert.Null(copy.MaxInlineResultBytes);
        Assert.False(copy.ShowResultShape);
        Assert.False(Settings.IsSet(copy, "enabled"));
    }

    [Fact]
    public void SubAgentRunConfigs_Merge_ComposeToolOutputsAndResets()
    {
        var shared = new SubAgentRunConfig { ToolOutputs = new ToolOutputSettings { MaxInlineResultBytes = 1, Enabled = false } };
        var exact = new SubAgentRunConfig { ToolOutputs = new ToolOutputSettings { ShowResultShape = true }, Resets = R("/toolOutputs/maxInlineResultBytes") };
        var merged = SubAgentRunConfigurations.Merge(shared, exact, composition: null);
        Assert.False(merged.ToolOutputs!.Enabled);
        Assert.True(merged.ToolOutputs.ShowResultShape);
        Assert.False(Settings.IsSet(merged.ToolOutputs, "maxInlineResultBytes"));
        Assert.Equal(new[] { "/toolOutputs/maxInlineResultBytes" }, merged.Resets!);
    }

    // --- strict JSON and documents --------------------------------------------------------------------------------------------------

    [Fact]
    public void Json_StrictReader_ReportsFullPaths()
    {
        static JsonElement J(string text) { using var doc = JsonDocument.Parse(text); return doc.RootElement.Clone(); }
        var read = Settings.FromJson<ToolOutputSettings>(J("""{"maxInlineResultBytes":null,"failureMode":"preserveInline","retrievalLimits":{"maxReadCallsPerTurn":3}}"""), "toolOutputs", run: true);
        Assert.True(Settings.IsSet(read, "maxInlineResultBytes")); Assert.Null(read.MaxInlineResultBytes);
        Assert.Equal(ToolOutputFailureMode.PreserveInline, read.FailureMode);
        Assert.Equal(3, read.RetrievalLimits.MaxReadCallsPerTurn); Assert.Equal(50, read.RetrievalLimits.MaxListResultsPerCall);
        Assert.False(Settings.IsSet(read, "enabled"));

        var unknown = Fails(() => Settings.FromJson<ToolOutputSettings>(J("""{"enable":true}"""), "toolOutputs"));
        Assert.Equal("override_unknown_member", unknown.Code); Assert.Equal("toolOutputs.enable", unknown.Path);
        var duplicate = Fails(() => Settings.FromJson<ToolOutputSettings>(J("""{"enabled":true,"enabled":false}"""), "toolOutputs"));
        Assert.Equal("override_duplicate_member", duplicate.Code);
        var mistyped = Fails(() => Settings.FromJson<ToolOutputSettings>(J("""{"maxInlineResultBytes":"big"}"""), "toolOutputs"));
        Assert.Equal("override_invalid_value", mistyped.Code); Assert.Equal("toolOutputs.maxInlineResultBytes", mistyped.Path);
        Assert.Equal("toolOutputs.failureMode", Fails(() => Settings.FromJson<ToolOutputSettings>(J("""{"failureMode":1}"""), "toolOutputs")).Path);
        Assert.Equal("override_null_not_allowed", Fails(() => Settings.FromJson<ToolOutputSettings>(J("""{"enabled":null}"""), "toolOutputs")).Code);
        var nested = Fails(() => Settings.FromJson<ToolOutputSettings>(J("""{"retrievalLimits":{"maxReadCallsPerTurn":"x"}}"""), "toolOutputs"));
        Assert.Equal("toolOutputs.retrievalLimits.maxReadCallsPerTurn", nested.Path);
        Assert.Equal("toolOutputs.retrievalLimits.nope", Fails(() => Settings.FromJson<ToolOutputSettings>(J("""{"retrievalLimits":{"nope":1}}"""), "toolOutputs")).Path);
    }

    [Fact]
    public void ConfigDocuments_CarryPresence_AndStrictErrorsSurface()
    {
        var config = new AgentConfig { Name = "a", ToolOutputs = new ToolOutputSettings { MaxInlineResultBytes = null, ShowResultShape = false } };
        foreach (var format in new[] { HpdConfigFormat.Json, HpdConfigFormat.Yaml })
        {
            var restored = HpdAgentConfigSerializer.Deserialize(HpdAgentConfigSerializer.Serialize(config, format), format)!;
            Assert.Equal(config.ToolOutputs, restored.ToolOutputs);
            Assert.True(Settings.IsSet(restored.ToolOutputs, "maxInlineResultBytes"));
            Assert.False(Settings.IsSet(restored.ToolOutputs, "enabled"));
        }
        Assert.Equal(new ToolOutputSettings(), HpdAgentConfigSerializer.Deserialize("""{ "name": "a" }""")!.ToolOutputs);

        var run = new AgentRunConfig { ToolOutputs = new ToolOutputSettings { Enabled = false }, Resets = R("/toolOutputs/showResultShape") };
        var json = HpdAgentConfigSerializer.Serialize(run);
        Assert.Contains("\"resets\"", json);
        var back = HpdAgentConfigSerializer.DeserializeRunConfig(json)!;
        Assert.Equal(run.ToolOutputs, back.ToolOutputs);
        Assert.Equal(run.Resets, back.Resets);

        var error = Assert.Throws<AgentRunConfigurationException>(() => HpdAgentConfigSerializer.Deserialize("""{ "name": "a", "toolOutputs": { "enable": true } }"""));
        Assert.Equal("override_unknown_member", error.Code);
        Assert.Equal("toolOutputs.enable", error.Path);
        var runError = Assert.Throws<AgentRunConfigurationException>(() => HpdAgentConfigSerializer.DeserializeRunConfig("""{ "toolOutputs": { "maxInlineResultBytes": "x" } }"""));
        Assert.Equal("toolOutputs.maxInlineResultBytes", runError.Path);
        Assert.Equal("toolOutputs", ToolOutputSettings.Section);
    }

    private static AgentRunConfig Run(ToolOutputSettings settings) => new() { ToolOutputs = settings };
}

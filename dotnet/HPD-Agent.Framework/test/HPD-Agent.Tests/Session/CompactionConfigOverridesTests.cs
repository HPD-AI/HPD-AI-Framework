using System.Text.Json;
using HPD.Agent.Serialization;

namespace HPD.Agent.Tests.Session;

/// <summary>The generated run-time overrides of <see cref="CompactionConfig"/>: reading, layering, applying and validating.</summary>
public sealed class CompactionConfigOverridesTests
{
    private const string PolicyJson = """
        { "trigger": { "$type": "turnCount", "turns": 3 },
          "compaction": { "point": { "$type": "currentHead" }, "strategy": { "$type": "removal" } } }
        """;

    private static AutomaticCompactionPolicy Policy(int turns) => new()
    {
        Trigger = new TurnCountCompactionTrigger(turns),
        Compaction = new CompactionSpecification { Point = new CompactAtCurrentHead(), Strategy = new RemovalCompaction() }
    };

    private static CompactionConfigOverrides Read(string json)
    {
        using var document = JsonDocument.Parse(json);
        return CompactionConfigOverrides.FromJson(document.RootElement, "Compaction");
    }

    private static AgentRunConfigurationException Refused(string json)
        => Assert.Throws<AgentRunConfigurationException>(() => Read(json));

    [Fact]
    public void FromJson_ReadsTheAutomaticPolicyAsAWholeValue()
    {
        var agent = new CompactionConfig { Automatic = Policy(9), ForkCompaction = Policy(1).Compaction };
        var effective = Read($$"""{ "automatic": {{PolicyJson}} }""").Apply(agent);

        Assert.Equal(new TurnCountCompactionTrigger(3), effective.Automatic!.Trigger);
        Assert.Equal(agent.ForkCompaction, effective.ForkCompaction);
    }

    [Theory]
    [InlineData("""{ "forkCompaction": {} }""", "override_not_overridable", "Compaction.forkCompaction")]
    [InlineData("""{ "auto": null }""", "override_unknown_member", "Compaction.auto")]
    [InlineData("""{ "Automatic": null }""", "override_unknown_member", "Compaction.Automatic")]
    [InlineData("""{ "automatic": 5 }""", "override_invalid_value", "Compaction.automatic")]
    [InlineData("""{ "automatic": { "trigger": { "$type": "nope" } } }""", "override_invalid_value", "Compaction.automatic")]
    [InlineData("""{ "automatic": null, "automatic": null }""", "override_duplicate_member", "Compaction.automatic")]
    [InlineData("""[]""", "override_invalid_type", "Compaction")]
    public void FromJson_RefusesBadInput_WithTheFullPath(string json, string code, string path)
    {
        var error = Refused(json);

        Assert.Equal(code, error.Code);
        Assert.Equal(path, error.Path);
        Assert.Contains(path, error.Message);
    }

    [Fact]
    public void ExplicitNull_TurnsAutomaticCompactionOffForTheRun_AndResetRestoresTheAgents()
    {
        var agent = new CompactionConfig { Automatic = Policy(9) };

        Assert.Null(Read("""{ "automatic": null }""").Apply(agent).Automatic);
        Assert.Equal(agent, Read("""{ "resets": ["/automatic"] }""").Apply(agent));
        Assert.Equal("override_reset_conflict", Refused("""{ "automatic": null, "resets": ["/automatic"] }""").Code);
        Assert.Equal("override_reset_unknown", Refused("""{ "resets": ["/forkCompaction"] }""").Code);
    }

    [Fact]
    public void Layer_TheHigherPolicyReplacesTheLowerOneAsAWhole_AndKeepsExplicitNull()
    {
        var lower = new CompactionConfigOverrides { Automatic = Policy(2) };
        var higher = new CompactionConfigOverrides { Automatic = Policy(5) };

        Assert.Equal(new TurnCountCompactionTrigger(5),
            CompactionConfigOverrides.Layer(lower, higher).Apply(new CompactionConfig()).Automatic!.Trigger);
        Assert.Null(CompactionConfigOverrides.Layer(lower, new CompactionConfigOverrides { Automatic = null }).Apply(new CompactionConfig { Automatic = Policy(9) }).Automatic);
        Assert.Equal(new TurnCountCompactionTrigger(2),
            CompactionConfigOverrides.Layer(lower, new CompactionConfigOverrides()).Apply(new CompactionConfig()).Automatic!.Trigger);
        Assert.Equal(new TurnCountCompactionTrigger(9),
            CompactionConfigOverrides.Layer(lower, new CompactionConfigOverrides { Resets = ["/automatic"] }).Apply(new CompactionConfig { Automatic = Policy(9) }).Automatic!.Trigger);
    }

    [Fact]
    public void AgentRunConfigLayer_AndSubAgentMerge_CombineCompactionTheSameWay()
    {
        var shared = new SubAgentRunConfig { Compaction = new CompactionConfigOverrides { Automatic = Policy(2) } };
        var exact = new SubAgentRunConfig { Compaction = new CompactionConfigOverrides { Resets = ["/automatic"] } };

        var viaLayer = AgentRunConfig.Layer(shared, exact).Compaction!.Apply(new CompactionConfig { Automatic = Policy(9) });
        var viaMerge = SubAgentRunConfigurations.Merge(shared, exact, null).Compaction!.Apply(new CompactionConfig { Automatic = Policy(9) });

        Assert.Equal(viaLayer, viaMerge);
        Assert.Equal(new TurnCountCompactionTrigger(9), viaMerge.Automatic!.Trigger);
    }

    [Fact]
    public void Validation_RefusesAnInvalidPolicy_WithTheStableCode()
    {
        var run = new AgentRunConfig
        {
            Compaction = new CompactionConfigOverrides { Automatic = Policy(1) with { Trigger = new ContextPercentageCompactionTrigger(0.7) } }
        };

        var error = Assert.Throws<AgentRunConfigurationException>(() => AgentRunConfigSnapshot.Capture(run, composition: null));

        Assert.Equal("compaction_limits_fallback_required", error.Code);
        Assert.Equal("Compaction.Automatic", error.Path);
        Assert.Equal("override_reset_unknown", Assert.Throws<AgentRunConfigurationException>(() =>
            AgentRunConfigSnapshot.Capture(new AgentRunConfig { Compaction = new CompactionConfigOverrides { Resets = ["/nope"] } }, composition: null)).Code);
    }

    [Fact]
    public void SystemTextJson_ReadsAndWritesTheRunConfigThroughTheSourceGeneratedContexts()
    {
        var json = "{\"compaction\":{\"automatic\":" + PolicyJson + "}}";

        var run = JsonSerializer.Deserialize(json, AgentEventJsonContext.Default.AgentRunConfig)!;
        var written = JsonSerializer.Serialize(run, AgentEventJsonContext.Default.AgentRunConfig);
        var again = JsonSerializer.Deserialize(written, AgentEventJsonContext.Default.AgentRunConfig)!;

        Assert.Equal(new TurnCountCompactionTrigger(3), again.Compaction!.Apply(new CompactionConfig()).Automatic!.Trigger);
        Assert.Contains("\"$type\":\"turnCount\"", written);
        Assert.Throws<AgentRunConfigurationException>(() => JsonSerializer.Deserialize(
            """{"compaction":{"forkCompaction":{}}}""", HPDJsonContext.Default.AgentRunConfig));
        Assert.Null(JsonSerializer.Deserialize("""{"compaction":{"automatic":null}}""", AgentEventJsonContext.Default.AgentRunConfig)!
            .Compaction!.Apply(new CompactionConfig { Automatic = Policy(4) }).Automatic);
    }

    [Fact]
    public void TheRecordIsImmutable_AndTheBuilderReturnsTheConfigWithTheNewSettings()
    {
        var config = new AgentConfig { Name = "a" }.WithCompaction(compaction => compaction with { Automatic = Policy(4) });

        Assert.Equal(new TurnCountCompactionTrigger(4), config.Compaction!.Automatic!.Trigger);
        Assert.Null(config.Compaction.ForkCompaction);
        Assert.Throws<InvalidOperationException>(() => new AgentConfig().WithCompaction(_ => null!));
    }
}

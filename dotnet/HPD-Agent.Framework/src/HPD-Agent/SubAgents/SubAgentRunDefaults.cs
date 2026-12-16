using System.Text.Json;
using HPD.Agent.Serialization;

namespace HPD.Agent;

/// <summary>Explicit portable application defaults for every further descendant, independent of model propagation.</summary>
public sealed record SubAgentRunDefaults
{
    public bool AllowUserQuestions { get; init; }
    public List<HarnessRunOverride> Harnesses { get; init; } = [];
    public ToolOutputConfigOverrides? ToolOutputs { get; init; }
    public AgentContextSettingsOverrides? Context { get; init; }
    public CollapsingConfigOverrides? Collapsing { get; init; }
    public ToolGraphConfigOverrides? ToolGraph { get; init; }
    public CompactionConfigOverrides? Compaction { get; init; }
    public CompactionSpecification? HandoffCompaction { get; init; }
    public AgentSecuritySettingsOverrides? Security { get; init; }

    internal SubAgentRunDefaults Snapshot()
    {
        SubAgentCompactionConfiguration.Validate(HandoffCompaction);
        SubAgentCompactionConfiguration.Validate(CompactionSettings.Automatic(Compaction)?.Compaction);
        return JsonSerializer.Deserialize(JsonSerializer.Serialize(this,
            AgentEventJsonContext.Default.SubAgentRunDefaults), AgentEventJsonContext.Default.SubAgentRunDefaults)!;
    }

    internal SubAgentRunConfig CreateRun()
    {
        var copy = Snapshot();
        var run = new SubAgentRunConfig
        {
            AllowUserQuestions = copy.AllowUserQuestions,
            Harnesses = copy.Harnesses.Select(static value => value.Capture()).ToList(),
            ToolOutputs = copy.ToolOutputs,
            Context = copy.Context, Collapsing = copy.Collapsing, ToolGraph = copy.ToolGraph,
            Compaction = copy.Compaction, HandoffCompaction = copy.HandoffCompaction,
            DescendantDefaults = copy
        };
        // Defaults that chose no security must not stop a descendant inheriting its parent's: a layer chose security by giving it.
        if (copy.Security is not null)
            run.Security = copy.Security;
        return run;
    }
}

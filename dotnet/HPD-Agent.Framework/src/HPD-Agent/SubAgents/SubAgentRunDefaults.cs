using System.Text.Json.Serialization;

namespace HPD.Agent;

/// <summary>
/// Explicit portable application defaults for every further descendant, independent of model propagation. Its members are
/// generated from the run members marked <see cref="DescendantDefaultAttribute"/>: a member a parent may pass to descendants is
/// declared once, on the run member, and appears here with the same layering rule, JSON reader and writer, and schema.
/// </summary>
/// <remarks>Two layers of defaults combine with <see cref="Layer"/>, so a more specific layer can turn a default off.</remarks>
[JsonConverter(typeof(ConfigOverridesJsonConverter<SubAgentRunDefaults>))]
public sealed partial record SubAgentRunDefaults
{
    /// <summary>Checks what defaults carry that a subagent cannot take, and returns an independent copy.</summary>
    internal SubAgentRunDefaults Snapshot()
    {
        SubAgentCompactionConfiguration.Validate(HandoffCompaction);
        SubAgentCompactionConfiguration.Validate(CompactionSettings.Automatic(Compaction)?.Compaction);
        return Captured();
    }
}

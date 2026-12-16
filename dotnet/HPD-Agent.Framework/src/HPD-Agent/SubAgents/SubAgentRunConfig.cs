using System.Text.Json.Serialization;
using HPD.Agent.Providers;

namespace HPD.Agent;

/// <summary>
/// Configures the direct subagent declarations selected by <see cref="Target"/>.
/// </summary>
/// <remarks>
/// Entries are supplied as one collection. One optional <see cref="SubAgentTarget.All"/> entry supplies a shared baseline,
/// and exact targets overlay that baseline without affecting sibling declarations.
/// </remarks>
public sealed class SubAgentRunConfig : AgentRunConfig
{
    /// <summary>Gets or sets the shared or exact declaration target.</summary>
    public SubAgentTarget Target { get; set; } = SubAgentTarget.All;

    /// <summary>Explicit additional compaction of the initial parent text handoff. Null disables it.</summary>
    [DescendantDefault]
    public CompactionSpecification? HandoffCompaction { get; set; }

    /// <summary>Explicit settings for further descendants; independent of client-selection depth.</summary>
    public SubAgentRunDefaults? DescendantDefaults { get; set; }

    /// <summary>Gets or sets how far an explicit Chat selection propagates through descendants.</summary>
    public SubAgentClientPropagation ClientPropagation { get; set; } =
        SubAgentClientPropagation.DirectChildren;

    /// <summary>Gets or sets ordinary parent-family inheritance controls for this target.</summary>
    public AgentClientInheritance ClientInheritance { get; set; } = new();

    /// <summary>Gets overlapping explicit Chat propagation scopes, ordered outermost to nearest.</summary>
    public List<SubAgentClientPropagationScope> PropagationScopes { get; set; } = [];

    internal override IReadOnlyList<string> ExtraResettableMembers { get; } =
        ["handoffCompaction", "clientPropagation", "clientInheritance", "descendantDefaults"];

    internal override bool GivesExtraValue(string json) => json switch
    {
        "handoffCompaction" => HandoffCompaction is not null,
        "clientPropagation" => ClientPropagation is not DirectSubAgentClientPropagation,
        "clientInheritance" => Enum.GetValues<ProviderClientFamily>().Any(ClientInheritance.Gives),
        "descendantDefaults" => DescendantDefaults is not null,
        _ => false
    };
}

/// <summary>One explicit Chat selection propagating through descendants and how far it still reaches.</summary>
public sealed record SubAgentClientPropagationScope
{
    /// <summary>Gets the selected Chat client configuration.</summary>
    public required ChatClientConfig Client { get; init; }

    /// <summary>Gets how many further descendant levels the selection reaches, counted from the next child.</summary>
    public required SubAgentClientPropagation Remaining { get; init; }
}

/// <summary>Controls descendant propagation of an explicit subagent Chat selection.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(DirectSubAgentClientPropagation), "direct")]
[JsonDerivedType(typeof(BoundedSubAgentClientPropagation), "bounded")]
[JsonDerivedType(typeof(UnboundedSubAgentClientPropagation), "unbounded")]
public abstract record SubAgentClientPropagation
{
    /// <summary>Applies the selection only to direct children.</summary>
    public static SubAgentClientPropagation DirectChildren { get; } = new DirectSubAgentClientPropagation();

    /// <summary>Applies the selection through the supplied positive number of descendant levels.</summary>
    public static SubAgentClientPropagation ThroughDepth(int depth)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(depth, 1);
        return depth == 1 ? DirectChildren : new BoundedSubAgentClientPropagation(depth);
    }

    /// <summary>Applies the selection to the complete descendant tree.</summary>
    public static SubAgentClientPropagation EntireTree { get; } = new UnboundedSubAgentClientPropagation();
}

/// <summary>Applies an explicit selection to direct children only.</summary>
public sealed record DirectSubAgentClientPropagation : SubAgentClientPropagation;

/// <summary>Applies an explicit selection through a positive number of descendant levels.</summary>
/// <param name="Depth">Number of levels including direct children.</param>
public sealed record BoundedSubAgentClientPropagation(int Depth) : SubAgentClientPropagation;

/// <summary>Applies an explicit selection to every descendant level.</summary>
public sealed record UnboundedSubAgentClientPropagation : SubAgentClientPropagation;

/// <summary>
/// Controls client inheritance for subagents, workflow nodes and specialized roles: how each client family is borrowed from the
/// controlling parent. It is generated from <see cref="Providers.ProviderClientFamily"/>: one <see cref="OverrideValue{T}"/> per
/// family, with its JSON, schema and layering. A layer can set a family to <see cref="ClientFamilyInheritanceMode.UseOwn"/> and
/// back to <see cref="ClientFamilyInheritanceMode.FallbackToParent"/>; a family no layer gives holds its own default (see
/// <see cref="For"/>), which is <see cref="ClientFamilyInheritanceMode.FallbackToParent"/> except where the family says otherwise.
/// A new family is one enum member.
/// </summary>
[PerFamilyOverrides(typeof(Providers.ProviderClientFamily), typeof(ClientFamilyInheritanceMode), ClientFamilyInheritanceMode.FallbackToParent)]
[JsonConverter(typeof(ConfigOverridesJsonConverter<AgentClientInheritance>))]
public sealed partial record AgentClientInheritance;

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

/// <summary>Client-configuration helpers shared by subagent and workflow run resolution.</summary>
internal static class SubAgentClientSelections
{
    internal static AgentClientsConfig CloneClients(AgentClientsConfig source)
    {
        var clone = new AgentClientsConfig { Transport = source.Transport };
        foreach (var family in Enum.GetValues<ProviderClientFamily>())
            if (source.GetFamilyConfig(family) is { } config)
            {
                var snapshot = ProviderClientConfigSnapshot.Clone(config);
                snapshot.CustomHeaders = snapshot.CustomHeaders is null
                    ? null
                    : snapshot.CustomHeaders.OrderBy(static pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                        .ToDictionary(static pair => pair.Key, static pair => pair.Value, StringComparer.OrdinalIgnoreCase);
                clone.SetFamilyConfig(family, snapshot);
            }
        return clone;
    }

    internal static bool HasRuntimeOverride(ProviderClientConfig config) => config switch
    {
        ChatClientConfig value => value.Override is not null,
        RealtimeClientConfig value => value.Override is not null,
        ImageGenerationClientConfig value => value.Override is not null,
        EmbeddingsClientConfig value => value.Override is not null,
        TextToSpeechClientConfig value => value.Override is not null,
        SpeechToTextClientConfig value => value.Override is not null,
        HostedFilesClientConfig value => value.Override is not null,
        DecisionClientConfig value => value.Override is not null,
        ModelCatalogClientConfig value => value.Override is not null,
        VoiceActivityClientConfig => false,
        EndOfTurnClientConfig => false,
        _ => true
    };

    internal static bool HasProviderPayload(ProviderClientConfig config) =>
        config.ProviderConfig is not null || config switch
        {
            ChatClientConfig value => value.ProviderOptions is not null,
            RealtimeClientConfig value => value.ProviderOptions is not null,
            ImageGenerationClientConfig value => value.ProviderOptions is not null,
            EmbeddingsClientConfig value => value.ProviderOptions is not null,
            TextToSpeechClientConfig value => value.ProviderOptions is not null,
            SpeechToTextClientConfig value => value.ProviderOptions is not null,
            HostedFilesClientConfig value => value.ProviderOptions is not null,
            DecisionClientConfig value => value.ProviderOptions is not null,
            _ => false
        };
}

/// <summary>Controls client inheritance for workflow nodes and specialized roles.</summary>
public sealed record AgentClientInheritance
{
    public ClientFamilyInheritanceMode Chat { get; init; } = ClientFamilyInheritanceMode.FallbackToParent;
    public ClientFamilyInheritanceMode Realtime { get; init; } = ClientFamilyInheritanceMode.FallbackToParent;
    public ClientFamilyInheritanceMode ImageGeneration { get; init; } = ClientFamilyInheritanceMode.FallbackToParent;
    public ClientFamilyInheritanceMode Embeddings { get; init; } = ClientFamilyInheritanceMode.FallbackToParent;
    public ClientFamilyInheritanceMode TextToSpeech { get; init; } = ClientFamilyInheritanceMode.FallbackToParent;
    public ClientFamilyInheritanceMode SpeechToText { get; init; } = ClientFamilyInheritanceMode.FallbackToParent;
    public ClientFamilyInheritanceMode HostedFiles { get; init; } = ClientFamilyInheritanceMode.FallbackToParent;
    public ClientFamilyInheritanceMode VoiceActivityDetection { get; init; } = ClientFamilyInheritanceMode.UseOwn;
    public ClientFamilyInheritanceMode EndOfTurnDetection { get; init; } = ClientFamilyInheritanceMode.UseOwn;
    public ClientFamilyInheritanceMode Decision { get; init; } = ClientFamilyInheritanceMode.FallbackToParent;
    public ClientFamilyInheritanceMode ModelCatalog { get; init; } = ClientFamilyInheritanceMode.FallbackToParent;
}

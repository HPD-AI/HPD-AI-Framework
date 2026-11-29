using System.Text.Json;
using HPD.Agent.Providers;

namespace HPD.Agent;

/// <summary>One process-local member that is set on a definition.</summary>
/// <param name="Path">The member's configuration path, for example <c>clients.Chat.override</c>.</param>
/// <param name="Kind">What the member holds, for diagnostics.</param>
internal readonly record struct ProcessLocalMember(string Path, string Kind);

/// <summary>
/// Copies agent definitions and finds their process-local members.
/// </summary>
/// <remarks>
/// <para>
/// Definition data is copied through the source-generated JSON contract, so a data member added to the
/// definition is copied without changes here. Members marked <see cref="ProcessLocalAttribute"/> are not part
/// of that contract; this walker visits each one explicitly (Native AOT rules out discovering them by
/// reflection). A test enumerates every <see cref="ProcessLocalAttribute"/> member reachable from
/// <see cref="AgentConfig"/> and fails when one is missing here.
/// </para>
/// <para>
/// Provider client family configurations are copied with <see cref="ProviderClientConfigSnapshot"/>, which keeps
/// typed provider payloads and process-local members by reference.
/// </para>
/// </remarks>
internal static class AgentConfigCopies
{
    internal const string RuntimeOnlyCode = "RuntimeOnlyProviderConfiguration";

    private static readonly ProviderClientFamily[] Families =
    [
        ProviderClientFamily.Chat,
        ProviderClientFamily.Realtime,
        ProviderClientFamily.ImageGeneration,
        ProviderClientFamily.Embeddings,
        ProviderClientFamily.TextToSpeech,
        ProviderClientFamily.SpeechToText,
        ProviderClientFamily.HostedFiles,
        ProviderClientFamily.VoiceActivityDetection,
        ProviderClientFamily.EndOfTurnDetection
    ];

    /// <summary>Copies data deeply and keeps process-local members by reference.</summary>
    internal static AgentConfig Clone(AgentConfig source)
    {
        ArgumentNullException.ThrowIfNull(source);

        // Members outside the JSON contract (client families with their typed payloads and process-local
        // members, compaction summarizers, functions) are detached from the JSON copy and copied by type.
        var detached = source.MemberwiseCopy();
        detached.Clients = new AgentClientsConfig();
        detached.ProviderProfiles = [];
        detached.Compaction = null;
        detached.Functions = [];
        detached.CapabilitySources = [];
        var json = JsonSerializer.Serialize(detached, HPDJsonContext.Default.AgentConfig);
        var copy = JsonSerializer.Deserialize(json, HPDJsonContext.Default.AgentConfig)
            ?? throw new InvalidOperationException("Failed to copy the agent definition.");

        copy.Clients = CloneClients(source.Clients);
        copy.ProviderProfiles = (source.ProviderProfiles ?? [])
            .Select(profile => profile with { Clients = CloneClients(profile.Clients) })
            .ToList();
        copy.Compaction = CloneCompaction(source.Compaction);
        copy.Functions = [.. source.Functions ?? []];
        copy.CapabilitySources = [.. source.CapabilitySources ?? []];
        copy.McpOptions = source.McpOptions;
        copy.AudioRuntimeParts = source.AudioRuntimeParts;

        if (source.Resilience is { } resilience && copy.Resilience is { } resilienceCopy)
        {
            resilienceCopy.FunctionRetryStrategy = resilience.FunctionRetryStrategy;
            resilienceCopy.ModelRetryStrategy = resilience.ModelRetryStrategy;
            resilienceCopy.ErrorDetector = resilience.ErrorDetector;
        }
        if (source.Privacy is { } privacy && copy.Privacy is { } privacyCopy)
            privacyCopy.ExternalPIIDetector = privacy.ExternalPIIDetector;
        if (source.ImageHandling is { } imageHandling && copy.ImageHandling is { } imageHandlingCopy)
            imageHandlingCopy.Strategy = imageHandling.Strategy;

        var harnesses = source.ToolHarnesses ?? [];
        for (var index = 0; index < harnesses.Count && index < copy.ToolHarnesses.Count; index++)
        {
            var reference = harnesses[index];
            var referenceCopy = copy.ToolHarnesses[index];
            referenceCopy.Instance = reference.Instance;
            referenceCopy.Context = reference.Context;
            referenceCopy.Dependencies = reference.Dependencies;
            referenceCopy.MiddlewareOverrides = reference.MiddlewareOverrides;
            referenceCopy.SkillSources = reference.SkillSources;
            referenceCopy.SkillStores = reference.SkillStores;
            referenceCopy.SourcePath = reference.SourcePath;
            referenceCopy.SourceLocations = reference.SourceLocations;
        }

        if (source.Mcp is { } mcp && copy.Mcp is { } mcpCopy)
        {
            for (var index = 0; index < mcp.Servers.Count && index < mcpCopy.Servers.Count; index++)
            {
                mcpCopy.Servers[index].SourcePath = mcp.Servers[index].SourcePath;
                mcpCopy.Servers[index].SourceLocations = mcp.Servers[index].SourceLocations;
            }
            for (var index = 0; index < mcp.Manifests.Count && index < mcpCopy.Manifests.Count; index++)
            {
                mcpCopy.Manifests[index].SourcePath = mcp.Manifests[index].SourcePath;
                mcpCopy.Manifests[index].SourceLocations = mcp.Manifests[index].SourceLocations;
            }
        }

        return copy;
    }

    /// <summary>
    /// Copies the portable part of a definition: everything except its process-local members, which the copy
    /// leaves unset.
    /// </summary>
    internal static AgentConfig PortablePart(AgentConfig source)
    {
        var copy = Clone(source);
        ClearClients(copy.Clients);
        foreach (var profile in copy.ProviderProfiles)
            ClearClients(profile.Clients);
        foreach (var summarizer in Summarizers(copy.Compaction))
            ClearFamily(summarizer.Config);
        copy.Functions = [];
        copy.CapabilitySources = [];
        copy.McpOptions = null;
        copy.AudioRuntimeParts = null;
        foreach (var reference in copy.ToolHarnesses)
        {
            reference.Instance = null;
            reference.Context = null;
            reference.Dependencies = null;
            reference.MiddlewareOverrides = null;
            reference.SkillSources = null;
            reference.SkillStores = null;
        }
        if (copy.Resilience is { } resilience)
        {
            resilience.FunctionRetryStrategy = null;
            resilience.ModelRetryStrategy = null;
            resilience.ErrorDetector = null;
        }
        if (copy.Privacy is { } privacy)
            privacy.ExternalPIIDetector = null;
        if (copy.ImageHandling is { } imageHandling)
            imageHandling.Strategy = null;
        return copy;
    }

    /// <summary>Throws when any process-local member of <paramref name="config"/> is set.</summary>
    internal static void ThrowIfProcessLocal(AgentConfig config)
    {
        foreach (var member in ProcessLocalMembers(config))
            throw RuntimeOnly(member);
    }

    /// <summary>Throws when any process-local member of a client-family set is set.</summary>
    internal static void ThrowIfProcessLocal(string path, AgentClientsConfig clients)
    {
        foreach (var member in ProcessLocalMembers(path, clients))
            throw RuntimeOnly(member);
    }

    internal static AgentRunConfigurationException RuntimeOnly(ProcessLocalMember member) =>
        new(RuntimeOnlyCode,
            member.Path,
            $"The {member.Kind} at '{member.Path}' is process-local and cannot be serialized.");

    /// <summary>Lists every process-local member that is set on <paramref name="config"/>.</summary>
    internal static IEnumerable<ProcessLocalMember> ProcessLocalMembers(AgentConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        foreach (var member in ProcessLocalMembers("clients", config.Clients))
            yield return member;
        var profiles = config.ProviderProfiles ?? [];
        for (var index = 0; index < profiles.Count; index++)
            foreach (var member in ProcessLocalMembers($"providerProfiles[{index}].clients", profiles[index].Clients))
                yield return member;
        foreach (var (path, summarizer) in Summarizers(config.Compaction))
            foreach (var member in FamilyMembers(path, summarizer))
                yield return member;
        if (config.Functions is { Count: > 0 })
            yield return new("functions", "function");
        if (config.CapabilitySources is { Count: > 0 })
            yield return new("capabilitySources", "capability source");
        if (config.McpOptions is not null)
            yield return new("mcpOptions", "MCP runtime policy");
        if (config.AudioRuntimeParts is not null)
            yield return new("audioRuntimeParts", "Audio runtime parts");
        var harnesses = config.ToolHarnesses ?? [];
        for (var index = 0; index < harnesses.Count; index++)
        {
            var reference = harnesses[index];
            var path = $"toolHarnesses[{index}]";
            if (reference.Instance is not null)
                yield return new($"{path}.instance", "harness instance");
            if (reference.Context is not null)
                yield return new($"{path}.context", "harness metadata object");
            if (reference.Dependencies is { Count: > 0 })
                yield return new($"{path}.dependencies", "harness dependency");
            if (reference.MiddlewareOverrides is { Count: > 0 })
                yield return new($"{path}.middlewareOverrides", "harness middleware override");
            if (reference.SkillSources is { Count: > 0 })
                yield return new($"{path}.skillSources", "skill source");
            if (reference.SkillStores is { Count: > 0 })
                yield return new($"{path}.skillStores", "skill store");
        }
        if (config.Resilience is { } resilience)
        {
            if (resilience.FunctionRetryStrategy is not null)
                yield return new("resilience.functionRetryStrategy", "retry strategy");
            if (resilience.ModelRetryStrategy is not null)
                yield return new("resilience.modelRetryStrategy", "retry strategy");
            if (resilience.ErrorDetector is not null)
                yield return new("resilience.errorDetector", "error detector");
        }
        if (config.Privacy?.ExternalPIIDetector is not null)
            yield return new("privacy.externalPIIDetector", "PII detector");
        if (config.ImageHandling?.Strategy is not null)
            yield return new("imageHandling.strategy", "image strategy");
    }

    /// <summary>Lists every literal credential a definition's client families carry.</summary>
    internal static IEnumerable<ExplicitApiKeyProviderAuthentication> LiteralCredentials(AgentConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        IEnumerable<ProviderClientConfig> Families(AgentClientsConfig? clients) =>
            clients is null
                ? []
                : AgentConfigCopies.Families.Select(clients.GetFamilyConfig).OfType<ProviderClientConfig>();
        var configs = Families(config.Clients)
            .Concat((config.ProviderProfiles ?? []).SelectMany(profile => Families(profile.Clients)))
            .Concat(Summarizers(config.Compaction).Select(static summarizer => summarizer.Config));
        foreach (var family in configs)
            if (family.Provider?.Authentication is ExplicitApiKeyProviderAuthentication { Literal.IsEmpty: false } literal)
                yield return literal;
    }

    /// <summary>Lists every process-local member that is set on a client-family set.</summary>
    internal static IEnumerable<ProcessLocalMember> ProcessLocalMembers(string path, AgentClientsConfig? clients)
    {
        if (clients is null)
            yield break;
        foreach (var family in Families)
        {
            if (clients.GetFamilyConfig(family) is not { } config)
                continue;
            foreach (var member in FamilyMembers($"{path}.{family}", config))
                yield return member;
        }
    }

    private static IEnumerable<ProcessLocalMember> FamilyMembers(string path, ProviderClientConfig config)
    {
        if (config.Provider?.Authentication is ExplicitApiKeyProviderAuthentication)
            yield return new($"{path}.provider.authentication", "explicit literal credential registration");
        if (HasOverride(config))
            yield return new($"{path}.override", "client override");
        if (MiddlewareCount(config) > 0)
            yield return new($"{path}.middleware", "client middleware");
        if (config is ChatClientConfig { ConfigureOptions: not null })
            yield return new($"{path}.configureOptions", "chat options delegate");
    }

    private static bool HasOverride(ProviderClientConfig config) => config switch
    {
        ChatClientConfig value => value.Override is not null,
        RealtimeClientConfig value => value.Override is not null,
        ImageGenerationClientConfig value => value.Override is not null,
        EmbeddingsClientConfig value => value.Override is not null,
        TextToSpeechClientConfig value => value.Override is not null,
        SpeechToTextClientConfig value => value.Override is not null,
        HostedFilesClientConfig value => value.Override is not null,
        _ => false
    };

    private static int MiddlewareCount(ProviderClientConfig config) => config switch
    {
        ChatClientConfig value => value.Middleware?.Count ?? 0,
        RealtimeClientConfig value => value.Middleware?.Count ?? 0,
        ImageGenerationClientConfig value => value.Middleware?.Count ?? 0,
        EmbeddingsClientConfig value => value.Middleware?.Count ?? 0,
        TextToSpeechClientConfig value => value.Middleware?.Count ?? 0,
        SpeechToTextClientConfig value => value.Middleware?.Count ?? 0,
        HostedFilesClientConfig value => value.Middleware?.Count ?? 0,
        _ => 0
    };

    private static void ClearClients(AgentClientsConfig clients)
    {
        foreach (var family in Families)
            if (clients.GetFamilyConfig(family) is { } config)
                ClearFamily(config);
    }

    private static void ClearFamily(ProviderClientConfig config)
    {
        if (config.Provider?.Authentication is ExplicitApiKeyProviderAuthentication)
            config.Provider = config.Provider with { Authentication = null };
        switch (config)
        {
            case ChatClientConfig value:
                value.Override = null;
                value.Middleware = [];
                value.ConfigureOptions = null;
                break;
            case RealtimeClientConfig value:
                value.Override = null;
                value.Middleware = [];
                break;
            case ImageGenerationClientConfig value:
                value.Override = null;
                value.Middleware = [];
                break;
            case EmbeddingsClientConfig value:
                value.Override = null;
                value.Middleware = [];
                break;
            case TextToSpeechClientConfig value:
                value.Override = null;
                value.Middleware = [];
                break;
            case SpeechToTextClientConfig value:
                value.Override = null;
                value.Middleware = [];
                break;
            case HostedFilesClientConfig value:
                value.Override = null;
                value.Middleware = [];
                break;
        }
    }

    private static AgentClientsConfig CloneClients(AgentClientsConfig? source)
    {
        var copy = new AgentClientsConfig();
        if (source is null)
            return copy;
        copy.Transport = source.Transport;
        foreach (var family in Families)
            if (source.GetFamilyConfig(family) is { } config)
                copy.SetFamilyConfig(family, ProviderClientConfigSnapshot.Clone(config));
        return copy;
    }

    private static CompactionConfig? CloneCompaction(CompactionConfig? source)
    {
        if (source is null)
            return null;
        return new CompactionConfig
        {
            Automatic = source.Automatic is { } automatic
                ? automatic with { Compaction = CloneSpecification(automatic.Compaction) }
                : null,
            ForkCompaction = source.ForkCompaction is { } fork ? CloneSpecification(fork) : null
        };
    }

    private static CompactionSpecification CloneSpecification(CompactionSpecification source) =>
        source with
        {
            Strategy = source.Strategy is SummarizingCompaction summarizing
                ? summarizing with
                {
                    Summarizer = summarizing.Summarizer is null
                        ? null
                        : (ChatClientConfig)ProviderClientConfigSnapshot.Clone(summarizing.Summarizer)
                }
                : source.Strategy
        };

    private static IEnumerable<(string Path, ChatClientConfig Config)> Summarizers(CompactionConfig? compaction)
    {
        if (compaction?.Automatic?.Compaction.Strategy is SummarizingCompaction { Summarizer: { } automatic })
            yield return ("compaction.automatic.compaction.strategy.summarizer", automatic);
        if (compaction?.ForkCompaction?.Strategy is SummarizingCompaction { Summarizer: { } fork })
            yield return ("compaction.forkCompaction.strategy.summarizer", fork);
    }
}

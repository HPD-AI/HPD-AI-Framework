using System.Text.Json;
using HPD.Agent.Providers;

namespace HPD.Agent;

/// <summary>
/// Copies agent definitions and finds and describes their process-local members.
/// </summary>
/// <remarks>
/// <para>
/// Definition data is copied through the source-generated JSON contract, so a data member added to the
/// definition is copied without changes here. Members marked <see cref="ProcessLocalAttribute"/> are not part
/// of that contract; this walker visits each one explicitly (Native AOT rules out discovering them by
/// reflection). The one walk (<see cref="ProcessLocalParts(AgentConfig)"/>) drives serialization refusal and the
/// definition read's descriptions, and <see cref="PortablePart"/> clears the same members. A test enumerates every
/// <see cref="ProcessLocalAttribute"/> member reachable from <see cref="AgentConfig"/>, sets it, and fails when the
/// walk does not describe it or the portable part keeps it.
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
        ProviderClientFamily.EndOfTurnDetection,
        ProviderClientFamily.Decision,
        ProviderClientFamily.ModelCatalog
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

        if (source.Resilience is { } resilience && copy.Resilience is { } resilienceCopy)
        {
            resilienceCopy.FunctionRetryStrategy = resilience.FunctionRetryStrategy;
            resilienceCopy.ModelRetryStrategy = resilience.ModelRetryStrategy;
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
        foreach (var part in ProcessLocalParts(config))
            throw RuntimeOnly(part.Path, part.Description);
    }

    /// <summary>Throws when any process-local member of a client-family set is set.</summary>
    internal static void ThrowIfProcessLocal(string path, AgentClientsConfig clients)
    {
        foreach (var part in ProcessLocalParts(path, clients))
            throw RuntimeOnly(part.Path, part.Description);
    }

    internal static AgentRunConfigurationException RuntimeOnly(string path, string description) =>
        new(RuntimeOnlyCode,
            path,
            $"'{path}' is process-local and cannot be serialized: {description}.");

    /// <summary>
    /// Describes every process-local member that is set on <paramref name="config"/>, one part per live instance
    /// or delegate, in definition order. The same walk refuses serialization and clears the portable part, so every
    /// member it refuses is also described.
    /// </summary>
    /// <remarks>
    /// No user code runs: clients are read through <c>GetService</c> of their family's metadata type, delegates
    /// through <see cref="Delegate.Method"/>, functions through their name and description, and everything else
    /// through its type. No secret value is read.
    /// </remarks>
    internal static IEnumerable<ProcessLocalPart> ProcessLocalParts(AgentConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        foreach (var part in ProcessLocalParts("clients", config.Clients))
            yield return part;
        var profiles = config.ProviderProfiles ?? [];
        for (var index = 0; index < profiles.Count; index++)
            foreach (var part in ProcessLocalParts($"providerProfiles[{index}].clients", profiles[index].Clients))
                yield return part;
        foreach (var (path, summarizer) in Summarizers(config.Compaction))
            foreach (var part in FamilyParts(path, ProviderClientFamily.Chat, summarizer))
                yield return part;

        var functions = config.Functions ?? [];
        for (var index = 0; index < functions.Count; index++)
            yield return ProcessLocalDescriptions.Function($"functions[{index}]", functions[index]);
        var sources = config.CapabilitySources ?? [];
        for (var index = 0; index < sources.Count; index++)
            yield return ProcessLocalDescriptions.CapabilitySource($"capabilitySources[{index}]", sources[index]);
        if (config.McpOptions is { } mcpOptions)
            yield return ProcessLocalDescriptions.PackageValue(
                "mcpOptions", ProcessLocalPartKinds.McpOptions, "MCP runtime policy", mcpOptions);

        var harnesses = config.ToolHarnesses ?? [];
        for (var index = 0; index < harnesses.Count; index++)
            foreach (var part in HarnessParts($"toolHarnesses[{index}]", harnesses[index]))
                yield return part;

        if (config.Resilience is { } resilience)
        {
            if (resilience.FunctionRetryStrategy is { } functionRetry)
                yield return ProcessLocalDescriptions.DelegatePart(
                    "resilience.functionRetryStrategy", ProcessLocalPartKinds.RetryStrategy,
                    "Function retry strategy", functionRetry, ("appliesTo", "function"));
            if (resilience.ModelRetryStrategy is { } modelRetry)
                yield return ProcessLocalDescriptions.DelegatePart(
                    "resilience.modelRetryStrategy", ProcessLocalPartKinds.RetryStrategy,
                    "Model retry strategy", modelRetry, ("appliesTo", "model"));
        }
        if (config.Privacy?.ExternalPIIDetector is { } piiDetector)
            yield return ProcessLocalDescriptions.DelegatePart(
                "privacy.externalPIIDetector", ProcessLocalPartKinds.PiiDetector, "External PII detector", piiDetector);
        if (config.ImageHandling?.Strategy is { } imageStrategy)
            yield return ProcessLocalDescriptions.Instance(
                "imageHandling.strategy", ProcessLocalPartKinds.ImageStrategy, "Image handling strategy", imageStrategy);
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

    /// <summary>Describes every process-local member that is set on a client-family set.</summary>
    internal static IEnumerable<ProcessLocalPart> ProcessLocalParts(string path, AgentClientsConfig? clients)
    {
        if (clients is null)
            yield break;
        foreach (var family in Families)
        {
            if (clients.GetFamilyConfig(family) is not { } config)
                continue;
            foreach (var part in FamilyParts($"{path}.{family}", family, config))
                yield return part;
        }
    }

    private static IEnumerable<ProcessLocalPart> FamilyParts(
        string path,
        ProviderClientFamily family,
        ProviderClientConfig config)
    {
        if (config.Provider is { Authentication: ExplicitApiKeyProviderAuthentication credential } provider)
            yield return ProcessLocalDescriptions.Credential($"{path}.provider.authentication", family, provider, credential);
        if (ProcessLocalDescriptions.Client($"{path}.override", family, config) is { } client)
            yield return client;
        var middleware = Middleware(config);
        for (var index = 0; index < middleware.Count; index++)
            yield return ProcessLocalDescriptions.DelegatePart(
                $"{path}.middleware[{index}]", ProcessLocalPartKinds.ClientMiddleware,
                $"{family} client middleware", middleware[index], ("family", family.ToString()));
        if (config is ChatClientConfig { ConfigureOptions: { } configureOptions })
            yield return ProcessLocalDescriptions.DelegatePart(
                $"{path}.configureOptions", ProcessLocalPartKinds.ChatOptions, "Chat options delegate", configureOptions);
    }

    private static IEnumerable<ProcessLocalPart> HarnessParts(string path, ToolHarnessReference reference)
    {
        var harness = ("harness", reference.Name);
        if (reference.Instance is { } instance)
            yield return ProcessLocalDescriptions.Instance(
                $"{path}.instance", ProcessLocalPartKinds.HarnessInstance, $"Instance of harness '{reference.Name}'",
                instance, harness);
        if (reference.Context is { } context)
            yield return ProcessLocalDescriptions.Instance(
                $"{path}.context", ProcessLocalPartKinds.HarnessContext, $"Metadata object of harness '{reference.Name}'",
                context, harness);
        var dependencies = (reference.Dependencies ?? new Dictionary<Type, object>())
            .OrderBy(static entry => ProcessLocalDescriptions.TypeName(entry.Key), StringComparer.Ordinal)
            .ToList();
        for (var index = 0; index < dependencies.Count; index++)
            yield return ProcessLocalDescriptions.Instance(
                $"{path}.dependencies[{index}]", ProcessLocalPartKinds.HarnessDependency,
                $"Dependency of harness '{reference.Name}'", dependencies[index].Value, harness,
                ("serviceType", ProcessLocalDescriptions.TypeName(dependencies[index].Key)));
        var overrides = (reference.MiddlewareOverrides ?? new Dictionary<Type, ToolHarnessMiddlewareFactory>())
            .OrderBy(static entry => ProcessLocalDescriptions.TypeName(entry.Key), StringComparer.Ordinal)
            .ToList();
        for (var index = 0; index < overrides.Count; index++)
            yield return ProcessLocalDescriptions.DelegatePart(
                $"{path}.middlewareOverrides[{index}]", ProcessLocalPartKinds.HarnessMiddlewareOverride,
                $"Middleware activation override of harness '{reference.Name}'", overrides[index].Value, harness,
                ("middlewareType", ProcessLocalDescriptions.TypeName(overrides[index].Key)));
        var skillSources = reference.SkillSources ?? [];
        for (var index = 0; index < skillSources.Count; index++)
            yield return ProcessLocalDescriptions.Instance(
                $"{path}.skillSources[{index}]", ProcessLocalPartKinds.SkillSource,
                $"Skill source of harness '{reference.Name}'", skillSources[index], harness);
        var skillStores = reference.SkillStores ?? [];
        for (var index = 0; index < skillStores.Count; index++)
            yield return ProcessLocalDescriptions.SkillStore(
                $"{path}.skillStores[{index}]", reference.Name, skillStores[index]);
    }

    /// <summary>Whether a family configuration carries a code-supplied client used instead of a provider client.</summary>
    internal static bool HasClientOverride(ProviderClientConfig config) => config switch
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
        _ => false
    };

    private static IReadOnlyList<Delegate> Middleware(ProviderClientConfig config) => config switch
    {
        ChatClientConfig value => value.Middleware ?? [],
        RealtimeClientConfig value => value.Middleware ?? [],
        ImageGenerationClientConfig value => value.Middleware ?? [],
        EmbeddingsClientConfig value => value.Middleware ?? [],
        TextToSpeechClientConfig value => value.Middleware ?? [],
        SpeechToTextClientConfig value => value.Middleware ?? [],
        HostedFilesClientConfig value => value.Middleware ?? [],
        DecisionClientConfig value => value.Middleware ?? [],
        ModelCatalogClientConfig value => value.Middleware ?? [],
        _ => []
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
            case DecisionClientConfig value:
                value.Override = null;
                value.Middleware = [];
                break;
            case ModelCatalogClientConfig value:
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

    private static CompactionSettings? CloneCompaction(CompactionSettings? source)
    {
        if (source is null)
            return null;
        // Only members that hold a policy are rewritten, so presence (unset versus explicit null) is kept.
        var copy = source;
        if (source.Automatic is { } automatic)
            copy = copy with { Automatic = automatic with { Compaction = CloneSpecification(automatic.Compaction) } };
        if (source.ForkCompaction is { } fork)
            copy = copy with { ForkCompaction = CloneSpecification(fork) };
        return copy;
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

    private static IEnumerable<(string Path, ChatClientConfig Config)> Summarizers(CompactionSettings? compaction)
    {
        if (compaction?.Automatic?.Compaction.Strategy is SummarizingCompaction { Summarizer: { } automatic })
            yield return ("compaction.automatic.compaction.strategy.summarizer", automatic);
        if (compaction?.ForkCompaction?.Strategy is SummarizingCompaction { Summarizer: { } fork })
            yield return ("compaction.forkCompaction.strategy.summarizer", fork);
    }
}

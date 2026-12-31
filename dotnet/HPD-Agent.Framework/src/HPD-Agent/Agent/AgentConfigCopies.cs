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

    /// <summary>
    /// The settings sections of a definition. Each is a settings record, so the process-local members it declares are found by the settings
    /// runtime and not by a list here: one walk describes them, one clears them for a portable copy, one restores them after the JSON copy.
    /// </summary>
    private static readonly SectionAccess[] Sections =
    [
        new SectionAccess<AgentSecuritySettings>("security", static c => c.Security, static (c, v) => c.Security = v!),
        new SectionAccess<SystemInstructionsSettings>("systemInstructions", static c => c.SystemInstructions, static (c, v) => c.SystemInstructions = v!),
        new SectionAccess<ToolGraphSettings>("toolGraph", static c => c.ToolGraph, static (c, v) => c.ToolGraph = v),
        new SectionAccess<EnvironmentSettings>("environment", static c => c.Environment, static (c, v) => c.Environment = v),
        new SectionAccess<Goals.GoalSettings>("goals", static c => c.Goals, static (c, v) => c.Goals = v),
        new SectionAccess<AgentToolsSettings>("tools", static c => c.Tools, static (c, v) => c.Tools = v!),
        new SectionAccess<ToolInputSettings>("toolInputs", static c => c.ToolInputs, static (c, v) => c.ToolInputs = v!),
        new SectionAccess<ToolOutputSettings>("toolOutputs", static c => c.ToolOutputs, static (c, v) => c.ToolOutputs = v!),
        new SectionAccess<VoiceSettings>("voice", static c => c.Voice, static (c, v) => c.Voice = v),
        new SectionAccess<StreamingSettings>("streaming", static c => c.Streaming, static (c, v) => c.Streaming = v!),
    ];

    private abstract class SectionAccess
    {
        internal abstract IEnumerable<ProcessLocalValue> Local(AgentConfig config);
        internal abstract void Restore(AgentConfig copy, AgentConfig source);
        internal abstract void Clear(AgentConfig copy);
    }

    private sealed class SectionAccess<T>(string name, Func<AgentConfig, T?> get, Action<AgentConfig, T?> set) : SectionAccess
        where T : class, ISettings<T>
    {
        internal override IEnumerable<ProcessLocalValue> Local(AgentConfig config) =>
            get(config) is { } value ? Settings.ProcessLocalValues(value, name) : [];

        internal override void Restore(AgentConfig copy, AgentConfig source)
        {
            if (get(source) is { } from && get(copy) is { } to) set(copy, Settings.CopyOffWire(to, from));
        }

        internal override void Clear(AgentConfig copy)
        {
            if (get(copy) is { } value) set(copy, Settings.ClearProcessLocal(value));
        }
    }

    /// <summary>Copies data deeply and keeps process-local members by reference.</summary>
    internal static AgentConfig Clone(AgentConfig source)
    {
        ArgumentNullException.ThrowIfNull(source);

        // Members outside the JSON contract (client families with their typed payloads and process-local
        // members, compaction summarizers, functions) are detached from the JSON copy and copied by type.
        var detached = source.MemberwiseCopy();
        detached.Clients = new ClientsSettings();
        detached.ProviderProfiles = [];
        detached.Compaction = null;
        detached.Functions = [];
        detached.CapabilitySources = [];
        detached.ExtensionSettings = SettingsEntries.Empty;
        var json = JsonSerializer.Serialize(detached, HPDJsonContext.Default.AgentConfig);
        var copy = JsonSerializer.Deserialize(json, HPDJsonContext.Default.AgentConfig)
            ?? throw new InvalidOperationException("Failed to copy the agent definition.");

        foreach (var section in Sections)
            section.Restore(copy, source);
        // Sections declared outside core are immutable records, so the copy holds the same instances: process-local members included.
        copy.ExtensionSettings = source.ExtensionSettings;
        copy.Clients = SubAgentClientSelections.CloneClients(source.Clients);
        copy.ProviderProfiles = (source.ProviderProfiles ?? [])
            .Select(profile => profile with { Clients = SubAgentClientSelections.CloneClients(profile.Clients) })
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
        copy.Clients = ClearClients(copy.Clients);
        copy.ProviderProfiles = copy.ProviderProfiles.Select(profile => profile with { Clients = ClearClients(profile.Clients) }).ToList();
        copy.Compaction = ClearSummarizers(copy.Compaction);
        copy.Functions = [];
        copy.CapabilitySources = [];
        copy.McpOptions = null;
        foreach (var section in Sections)
            section.Clear(copy);
        copy.ExtensionSettings = copy.ExtensionSettings.Map(static (name, value) => ExtensionSections.Get(name).ClearLocal(value));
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
    internal static void ThrowIfProcessLocal(string path, ClientsSettings clients)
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

        foreach (var section in Sections)
            foreach (var local in section.Local(config))
                foreach (var part in ProcessLocalDescriptions.SettingsMember(local))
                    yield return part;

        foreach (var (name, value) in config.ExtensionSettings.Ordered())
            foreach (var local in ExtensionSections.Get(name).Local(value))
                foreach (var part in ProcessLocalDescriptions.SettingsMember(local))
                    yield return part;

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
        IEnumerable<IProviderClientSettings> Families(ClientsSettings? clients) =>
            clients is null
                ? []
                : AgentConfigCopies.Families.Select(clients.GetFamilyConfig).OfType<IProviderClientSettings>();
        var configs = Families(config.Clients)
            .Concat((config.ProviderProfiles ?? []).SelectMany(profile => Families(profile.Clients)))
            .Concat(Summarizers(config.Compaction).Select(static summarizer => summarizer.Config));
        foreach (var family in configs)
            if (family.Provider?.Authentication is ExplicitApiKeyProviderAuthentication { Literal.IsEmpty: false } literal)
                yield return literal;
    }

    /// <summary>Describes every process-local member that is set on a client-family set.</summary>
    internal static IEnumerable<ProcessLocalPart> ProcessLocalParts(string path, ClientsSettings? clients)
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
        IProviderClientSettings config)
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
        if (config is ChatClientSettings { ConfigureOptions: { } configureOptions })
            yield return ProcessLocalDescriptions.DelegatePart(
                $"{path}.configureOptions", ProcessLocalPartKinds.ChatOptions, "Chat options delegate", configureOptions);
        if (config is ChatClientSettings { RuntimeResponseFormat: { } responseFormat })
            yield return ProcessLocalDescriptions.Instance(
                $"{path}.runtimeResponseFormat", ProcessLocalPartKinds.SettingsMember, "Response format of one structured-output run", responseFormat);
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
    internal static bool HasClientOverride(IProviderClientSettings config) => ProviderClientSettings.HasRuntimeOverride(config);

    private static IReadOnlyList<Delegate> Middleware(IProviderClientSettings config) => config switch
    {
        ChatClientSettings value => [.. value.Middleware],
        RealtimeClientSettings value => [.. value.Middleware],
        ImageGenerationClientSettings value => [.. value.Middleware],
        EmbeddingsClientSettings value => [.. value.Middleware],
        TextToSpeechClientSettings value => [.. value.Middleware],
        SpeechToTextClientSettings value => [.. value.Middleware],
        HostedFilesClientSettings value => [.. value.Middleware],
        DecisionClientSettings value => [.. value.Middleware],
        ModelCatalogClientSettings value => [.. value.Middleware],
        _ => []
    };

    private static ClientsSettings ClearClients(ClientsSettings clients)
    {
        foreach (var family in Families)
            if (clients.GetFamilyConfig(family) is { } config)
                clients = clients.WithFamilyConfig(family, ClearFamily(config));
        return clients;
    }

    /// <summary>The family configuration without its process-local members (they return to unset, not explicit null).</summary>
    internal static IProviderClientSettings ClearFamily(IProviderClientSettings config)
    {
        if (config.Provider?.Authentication is ExplicitApiKeyProviderAuthentication)
            config = ProviderClientSettings.WithProvider(config, config.Provider with { Authentication = null });
        return config switch
        {
            ChatClientSettings value => Settings.Unset(value, nameof(value.Override), nameof(value.Middleware), nameof(value.ConfigureOptions), nameof(value.RuntimeResponseFormat)),
            RealtimeClientSettings value => Settings.Unset(value, nameof(value.Override), nameof(value.Middleware)),
            ImageGenerationClientSettings value => Settings.Unset(value, nameof(value.Override), nameof(value.Middleware)),
            EmbeddingsClientSettings value => Settings.Unset(value, nameof(value.Override), nameof(value.Middleware)),
            TextToSpeechClientSettings value => Settings.Unset(value, nameof(value.Override), nameof(value.Middleware)),
            SpeechToTextClientSettings value => Settings.Unset(value, nameof(value.Override), nameof(value.Middleware)),
            HostedFilesClientSettings value => Settings.Unset(value, nameof(value.Override), nameof(value.Middleware)),
            DecisionClientSettings value => Settings.Unset(value, nameof(value.Override), nameof(value.Middleware)),
            ModelCatalogClientSettings value => Settings.Unset(value, nameof(value.Override), nameof(value.Middleware)),
            _ => config
        };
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
                        : (ChatClientSettings)ProviderClientConfigSnapshot.Clone(summarizing.Summarizer)
                }
                : source.Strategy
        };

    private static CompactionSettings? ClearSummarizers(CompactionSettings? compaction)
    {
        if (compaction is null)
            return null;
        var copy = compaction;
        if (compaction.Automatic is { } automatic)
            copy = copy with { Automatic = automatic with { Compaction = ClearSummarizer(automatic.Compaction) } };
        if (compaction.ForkCompaction is { } fork)
            copy = copy with { ForkCompaction = ClearSummarizer(fork) };
        return copy;
    }

    private static CompactionSpecification ClearSummarizer(CompactionSpecification specification) =>
        specification.Strategy is SummarizingCompaction { Summarizer: { } summarizer } summarizing
            ? specification with { Strategy = summarizing with { Summarizer = (ChatClientSettings)ClearFamily(summarizer) } }
            : specification;

    private static IEnumerable<(string Path, ChatClientSettings Config)> Summarizers(CompactionSettings? compaction)
    {
        if (compaction?.Automatic?.Compaction.Strategy is SummarizingCompaction { Summarizer: { } automatic })
            yield return ("compaction.automatic.compaction.strategy.summarizer", automatic);
        if (compaction?.ForkCompaction?.Strategy is SummarizingCompaction { Summarizer: { } fork })
            yield return ("compaction.forkCompaction.strategy.summarizer", fork);
    }
}

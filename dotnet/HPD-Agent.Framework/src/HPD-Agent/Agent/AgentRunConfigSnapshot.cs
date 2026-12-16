// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

using HPD.Agent.Providers;
using HPD.Agent.StructuredOutput;

namespace HPD.Agent;

/// <summary>Captures independent per-invocation configuration before asynchronous execution begins.</summary>
internal static class AgentRunConfigSnapshot
{
    internal static IReadOnlySet<string> CapturedPropertyNames { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        nameof(AgentRunConfig.Harnesses),
        nameof(AgentRunConfig.Middlewares),
        nameof(AgentRunConfig.ToolOutputs),
        nameof(AgentRunConfig.HarnessOverrideLayers),
        nameof(AgentRunConfig.HarnessOverridePath),
        nameof(AgentRunConfig.HarnessConfiguration),
        nameof(AgentRunConfig.Security),
        nameof(AgentRunConfig.Clients),
        nameof(AgentRunConfig.SystemInstructions),
        nameof(AgentRunConfig.Tools),
        nameof(AgentRunConfig.Context),
        nameof(AgentRunConfig.Workspace),
        nameof(AgentRunConfig.Streaming),
        nameof(AgentRunConfig.RuntimeMiddleware),
        nameof(AgentRunConfig.FeatureRunConfigs),
        nameof(AgentRunConfig.UploadStrategy),
        nameof(AgentRunConfig.Voice),
        nameof(AgentRunConfig.Compaction),
        nameof(AgentRunConfig.Goals),
        nameof(AgentRunConfig.AllowUserQuestions),
        nameof(AgentRunConfig.EnableParentCommunication),
        nameof(AgentRunConfig.SubAgentCatalogPin),
        nameof(AgentRunConfig.Collapsing),
        nameof(AgentRunConfig.ToolGraph),
        nameof(AgentRunConfig.StructuredOutput),
        nameof(AgentRunConfig.RuntimeTools),
        nameof(AgentRunConfig.RuntimeToolMode),
        nameof(AgentRunConfig.Evaluations)
    };

    internal static AgentRunConfig? Capture(AgentRunConfig? source, ProviderComposition? composition)
    {
        if (source is null)
            return null;

        var toolOutputErrors = source.ToolOutputs is { } toolOutputs ? ToolOutputSettings.ValidateLayer(toolOutputs, "ToolOutputs").ToArray() : [];
        if (toolOutputErrors.Length > 0)
            throw new InvalidOperationException(string.Join(" ", toolOutputErrors));
        var voiceErrors = source.Voice is { } voice ? VoiceSettings.ValidateLayer(voice, "Voice").ToArray() : [];
        if (voiceErrors.Length > 0)
            throw new InvalidOperationException(string.Join(" ", voiceErrors));
        ValidateConcerns(source);
        var snapshot = CloneCore(source, composition);
        snapshot.Clients = SnapshotClients(source.Clients, composition);
        snapshot.Evaluations = SnapshotEvaluations(source.Evaluations);
        return snapshot;
    }

    /// <summary>
    /// Checks the run-only concerns of one layer: each layer's shape, then the effective value of each concern over its library
    /// defaults. A relation to the agent that will run it waits for the agent (see <c>Agent.CaptureInput</c>).
    /// </summary>
    private static void ValidateConcerns(AgentRunConfig source)
    {
        source.SystemInstructions?.Validate(nameof(AgentRunConfig.SystemInstructions));
        source.Tools?.Validate(nameof(AgentRunConfig.Tools));
        source.Context?.Validate(nameof(AgentRunConfig.Context));
        source.Streaming?.Validate(nameof(AgentRunConfig.Streaming));
        source.Goals?.Validate(nameof(AgentRunConfig.Goals));
        if (source.Security is { } security)
        {
            security.Validate(nameof(AgentRunConfig.Security));
            var errors = RunSecurityRules.Validate(security.Apply(new AgentSecuritySettings(), nameof(AgentRunConfig.Security)), nameof(AgentRunConfig.Security));
            if (errors.Count > 0)
                throw new AgentRunConfigurationException("security_invalid", nameof(AgentRunConfig.Security), string.Join(" ", errors));
        }
        if (source.ToolGraph is { } toolGraph)
        {
            toolGraph.Validate(nameof(AgentRunConfig.ToolGraph));
            var errors = toolGraph.Apply(new ToolGraphConfig(), nameof(AgentRunConfig.ToolGraph)).Validate(nameof(AgentRunConfig.ToolGraph)).ToArray();
            if (errors.Length > 0)
                throw new InvalidOperationException(string.Join(" ", errors));
        }
    }

    internal static SubAgentRunConfig? Capture(SubAgentRunConfig? source, ProviderComposition? composition)
    {
        if (source is null) return null;
        var core = Capture((AgentRunConfig)source, composition)!;
        var result = Promote(
            core,
            source.ClientPropagation,
            source.Target,
            source.ClientInheritance);
        result.PropagationScopes = [.. source.PropagationScopes];
        result.DescendantDefaults = source.DescendantDefaults?.Snapshot();
        result.HandoffCompaction = source.HandoffCompaction is null ? null : CloneSpecification(source.HandoffCompaction, composition);
        return result;
    }

    internal static SubAgentRunConfig Promote(
        AgentRunConfig core,
        SubAgentClientPropagation? propagation = null,
        SubAgentTarget? target = null,
        AgentClientInheritance? clientInheritance = null)
    {
        ArgumentNullException.ThrowIfNull(core);
        return new SubAgentRunConfig
        {
            Target = target ?? SubAgentTarget.All,
            ClientInheritance = clientInheritance ?? new AgentClientInheritance(),
            Harnesses = core.Harnesses.Select(static value => value.Capture()).ToList(),
            Middlewares = core.Middlewares.Select(static value => value.Capture()).ToList(),
            ToolOutputs = core.ToolOutputs,
            HarnessOverrideLayers = CloneHarnessOverrideLayers(core.HarnessOverrideLayers),
            HarnessOverridePath = core.HarnessOverridePath,
            Security = core.Security,
            Clients = core.Clients,
            SystemInstructions = core.SystemInstructions,
            Tools = core.Tools,
            Context = core.Context,
            Workspace = core.Workspace,
            Streaming = core.Streaming,
            RuntimeMiddleware = core.RuntimeMiddleware,
            FeatureRunConfigs = core.FeatureRunConfigs,
            UploadStrategy = core.UploadStrategy,
            Voice = core.Voice,
            Compaction = core.Compaction,
            Goals = core.Goals,
            AllowUserQuestions = core.AllowUserQuestions,
            EnableParentCommunication = core.EnableParentCommunication,
            Collapsing = core.Collapsing,
            ToolGraph = core.ToolGraph,
            StructuredOutput = core.StructuredOutput,
            Evaluations = core.Evaluations,
            ClientPropagation = propagation ?? SubAgentClientPropagation.DirectChildren
        };
    }

    private static AgentRunConfig CloneCore(AgentRunConfig source, ProviderComposition? composition) => new()
    {
        Harnesses = source.Harnesses.Select(value => value.Capture()).ToList(),
        Middlewares = source.Middlewares.Select(value => value.Capture()).ToList(),
        ToolOutputs = source.ToolOutputs,
        HarnessOverrideLayers = CloneHarnessOverrideLayers(source.HarnessOverrideLayers),
        HarnessOverridePath = source.HarnessOverridePath,
        HarnessConfiguration = source.HarnessConfiguration,
        // The concern layers are immutable records, so a capture shares them; only context data is copied.
        Security = source.Security,
        SystemInstructions = source.SystemInstructions,
        Tools = source.Tools,
        Context = AgentContextSnapshot.Capture(source.Context),
        Workspace = source.Workspace,
        Streaming = source.Streaming,
        FeatureRunConfigs = source.FeatureRunConfigs?.ToArray(),
        RuntimeMiddleware = source.RuntimeMiddleware?.ToArray(),
        UploadStrategy = source.UploadStrategy,
        Voice = source.Voice,
        Compaction = CloneCompaction(source.Compaction, composition),
        Goals = source.Goals,
        AllowUserQuestions = source.AllowUserQuestions,
        EnableParentCommunication = source.EnableParentCommunication,
        SubAgentCatalogPin = source.SubAgentCatalogPin,
        Collapsing = CloneCollapsing(source.Collapsing),
        ToolGraph = source.ToolGraph,
        StructuredOutput = CloneStructuredOutput(source.StructuredOutput),
        RuntimeTools = source.RuntimeTools is null ? null : new(source.RuntimeTools),
        RuntimeToolMode = source.RuntimeToolMode
    };

    internal static List<List<HarnessRunOverride>>? CloneHarnessOverrideLayers(
        IReadOnlyList<List<HarnessRunOverride>>? layers)
        => layers?.Select(static layer => layer.Select(static value => value.Capture()).ToList()).ToList();

    /// <summary>The run's client layers with every provider-owned payload replaced by its snapshot; everything else is immutable and shared.</summary>
    private static AgentClientsConfigOverrides SnapshotClients(AgentClientsConfigOverrides source, ProviderComposition? composition)
    {
        var result = source;
        foreach (var family in Enum.GetValues<ProviderClientFamily>())
        {
            if (source.GetFamilyConfig(family) is not { } layer)
                continue;
            var providerKey = layer.Provider.GetValueOrDefault()?.Key;
            var snapshotted = ProviderClientConfigs.WithSnapshotPayloads(layer, (kind, payload) => SnapshotPayload(
                composition, providerKey, family, kind, payload,
                kind == ProviderPayloadKind.Configuration ? $"Clients.{family}.ProviderConfig" : $"Clients.{family}.ProviderOptions"));
            result = result.WithFamilyConfig(family, snapshotted);
        }
        return result;
    }

    private static object? SnapshotPayload(
        ProviderComposition? composition,
        string? providerKey,
        ProviderClientFamily family,
        ProviderPayloadKind kind,
        object? payload,
        string path)
    {
        if (payload is null)
            return null;
        if (composition is null)
            throw new AgentRunConfigurationException(
                "ProviderCompositionNotInstalled",
                path,
                $"A generated provider composition is required to capture '{path}'.",
                providerKey);

        composition.ValidatePayload(providerKey, family, kind, payload, path);
        var canonical = composition.Descriptors.Canonicalize(providerKey!);
        composition.Serialization.TryGet(canonical, family, kind, out var contract);
        return contract!.Snapshot(payload);
    }

    private static IAgentRunEvaluationConfig? SnapshotEvaluations(IAgentRunEvaluationConfig? evaluations)
    {
        if (evaluations is null)
            return null;
        try
        {
            return evaluations.Snapshot() ?? throw new InvalidOperationException("Snapshot returned null.");
        }
        catch (Exception exception) when (exception is not AgentRunConfigurationException)
        {
            throw new AgentRunConfigurationException(
                "EvaluationSnapshotFailed",
                nameof(AgentRunConfig.Evaluations),
                $"The evaluation configuration could not be captured: {exception.Message}");
        }
    }

    internal static CompactionConfigOverrides? CloneCompaction(
        CompactionConfigOverrides? source,
        ProviderComposition? composition)
    {
        if (source is null)
            return null;
        source.Validate(nameof(AgentRunConfig.Compaction));
        if (CompactionSettings.Automatic(source) is { } policy)
        {
            var errors = new List<string>();
            Validation.AgentConfigValidator.ValidateAutomaticCompactionPolicy(policy, errors);
            if (errors.Count > 0)
                throw new AgentRunConfigurationException(
                    errors[0].StartsWith("compaction_limits_fallback_required", StringComparison.Ordinal)
                        ? "compaction_limits_fallback_required"
                        : "compaction_policy_invalid",
                    $"{nameof(AgentRunConfig.Compaction)}.Automatic",
                    string.Join(' ', errors));
            return new CompactionConfigOverrides
            {
                Resets = source.Resets,
                Automatic = policy with { Compaction = CloneSpecification(policy.Compaction, composition) }
            };
        }
        return source;
    }

    internal static CollapsingConfigOverrides? CloneCollapsing(CollapsingConfigOverrides? source)
    {
        source?.Validate(nameof(AgentRunConfig.Collapsing));
        return source;
    }

    private static CompactionSpecification CloneSpecification(
        CompactionSpecification source,
        ProviderComposition? composition) => source with
    {
        Strategy = source.Strategy switch
        {
            SummarizingCompaction summarizing => summarizing with
            {
                Summarizer = CloneSummarizer(summarizing.Summarizer, composition)
            },
            RemovalCompaction removal => removal with { },
            _ => throw new AgentRunConfigurationException(
                "UnsupportedCompactionStrategy",
                "Compaction",
                $"Compaction strategy '{source.Strategy.GetType().Name}' cannot be captured.")
        }
    };

    private static ChatClientConfig? CloneSummarizer(ChatClientConfig? source, ProviderComposition? composition)
    {
        if (source is null)
            return null;
        var providerKey = source.Provider?.Key;
        return source with
        {
            ProviderConfig = SnapshotPayload(composition, providerKey, ProviderClientFamily.Chat,
                ProviderPayloadKind.Configuration, source.ProviderConfig,
                "Clients.Chat.ProviderConfig") as IProviderConfig,
            ProviderOptions = SnapshotPayload(composition, providerKey, ProviderClientFamily.Chat,
                ProviderPayloadKind.OperationOptions, source.ProviderOptions,
                "Clients.Chat.ProviderOptions") as IChatRequestOptions
        };
    }

    internal static StructuredOutputOptions? CloneStructuredOutput(StructuredOutputOptions? source) =>
        source is null ? null : new StructuredOutputOptions
        {
            Mode = source.Mode,
            Schema = source.Schema?.Clone(),
            SchemaName = source.SchemaName,
            SchemaDescription = source.SchemaDescription,
            ToolName = source.ToolName,
            StreamPartials = source.StreamPartials,
            PartialDebounceMs = source.PartialDebounceMs,
            SerializerOptions = source.SerializerOptions,
            UnionTypes = source.UnionTypes?.ToArray()
        };
}

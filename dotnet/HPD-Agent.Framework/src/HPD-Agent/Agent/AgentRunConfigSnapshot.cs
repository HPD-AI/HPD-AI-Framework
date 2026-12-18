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
        nameof(AgentRunConfig.Resets),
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

        RunSections.Validate(source);
        var toolOutputErrors = source.ToolOutputs?.Validate("ToolOutputs").ToArray() ?? [];
        if (toolOutputErrors.Length > 0)
            throw new InvalidOperationException(string.Join(" ", toolOutputErrors));
        var voiceErrors = source.Voice?.Validate("Voice").ToArray() ?? [];
        if (voiceErrors.Length > 0)
            throw new InvalidOperationException(string.Join(" ", voiceErrors));
        var toolGraphErrors = source.ToolGraph?.Validate("ToolGraph").ToArray() ?? [];
        if (toolGraphErrors.Length > 0)
            throw new InvalidOperationException(string.Join(" ", toolGraphErrors));
        var snapshot = CloneCore(source, composition);
        snapshot.Clients = CloneClients(source.Clients);
        SnapshotProviderPayloads(snapshot.Clients, composition);
        snapshot.Evaluations = SnapshotEvaluations(source.Evaluations);
        return snapshot;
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
        result.PropagationScopes = source.PropagationScopes.Select(static scope => scope with
        {
            Client = (ChatClientConfig)ProviderClientConfigSnapshot.Clone(scope.Client)
        }).ToList();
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
            Resets = core.Resets?.ToList(),
            HarnessOverrideLayers = CloneHarnessOverrideLayers(core.HarnessOverrideLayers),
            HarnessOverridePath = core.HarnessOverridePath,
            Security = core.Security,
            SecurityAssigned = core.SecurityAssigned,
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
        Resets = source.Resets?.ToList(),
        HarnessOverrideLayers = CloneHarnessOverrideLayers(source.HarnessOverrideLayers),
        HarnessOverridePath = source.HarnessOverridePath,
        HarnessConfiguration = source.HarnessConfiguration,
        Security = source.Security with
        {
            PermissionOverrides = source.Security.PermissionOverrides?.Select(static value => value with
            {
                Selector = value.Selector with { }
            }).ToArray()
        },
        SecurityAssigned = source.SecurityAssigned,
        SystemInstructions = source.SystemInstructions is null ? null : new SystemInstructionsRunConfig
        {
            Override = source.SystemInstructions.Override,
            Append = source.SystemInstructions.Append
        },
        Tools = source.Tools is null ? null : new AgentToolsRunConfig
        {
            ClientInput = source.Tools.ClientInput,
            ClientAppProviders = source.Tools.ClientAppProviders?.ToArray(),
            Additional = source.Tools.Additional?.ToArray(),
            Mode = source.Tools.Mode
        },
        Context = AgentContextSnapshot.Capture(source.Context),
        Workspace = source.Workspace,
        Streaming = source.Streaming is null ? null : new StreamingRunConfig
        {
            CoalesceDeltas = source.Streaming.CoalesceDeltas,
            Callback = source.Streaming.Callback
        },
        FeatureRunConfigs = source.FeatureRunConfigs?.ToArray(),
        RuntimeMiddleware = source.RuntimeMiddleware?.ToArray(),
        UploadStrategy = source.UploadStrategy,
        Voice = source.Voice,
        Compaction = CloneCompaction(source.Compaction, composition),
        Goals = source.Goals?.Snapshot(),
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

    private static AgentClientsConfig CloneClients(AgentClientsConfig source) => new()
    {
        Transport = source.Transport,
        Chat = CloneClient<ChatClientConfig>(source.Chat),
        Realtime = CloneClient<RealtimeClientConfig>(source.Realtime),
        ImageGeneration = CloneClient<ImageGenerationClientConfig>(source.ImageGeneration),
        Embeddings = CloneClient<EmbeddingsClientConfig>(source.Embeddings),
        TextToSpeech = CloneClient<TextToSpeechClientConfig>(source.TextToSpeech),
        SpeechToText = CloneClient<SpeechToTextClientConfig>(source.SpeechToText),
        HostedFiles = CloneClient<HostedFilesClientConfig>(source.HostedFiles),
        VoiceActivity = CloneClient<VoiceActivityClientConfig>(source.VoiceActivity),
        EndOfTurn = CloneClient<EndOfTurnClientConfig>(source.EndOfTurn),
        Decision = CloneClient<DecisionClientConfig>(source.Decision),
        ModelCatalog = CloneClient<ModelCatalogClientConfig>(source.ModelCatalog)
    };

    private static TConfig? CloneClient<TConfig>(TConfig? source)
        where TConfig : ProviderClientConfig
        => source is null ? null : (TConfig)ProviderClientConfigSnapshot.Clone(source);

    private static void SnapshotProviderPayloads(AgentClientsConfig clients, ProviderComposition? composition)
    {
        foreach (var family in Enum.GetValues<ProviderClientFamily>())
        {
            var config = clients.GetFamilyConfig(family);
            if (config is null)
                continue;

            config.ProviderConfig = SnapshotPayload(
                composition,
                config.Provider?.Key,
                family,
                ProviderPayloadKind.Configuration,
                config.ProviderConfig,
                $"Clients.{family}.ProviderConfig") as IProviderConfig;

            switch (config)
            {
                case ChatClientConfig chat:
                    chat.ProviderOptions = SnapshotPayload(composition, chat.Provider?.Key, family,
                        ProviderPayloadKind.OperationOptions, chat.ProviderOptions,
                        $"Clients.{family}.ProviderOptions") as IChatRequestOptions;
                    break;
                case RealtimeClientConfig realtime:
                    realtime.ProviderOptions = SnapshotPayload(composition, realtime.Provider?.Key, family,
                        ProviderPayloadKind.OperationOptions, realtime.ProviderOptions,
                        $"Clients.{family}.ProviderOptions") as IRealtimeSessionProviderOptions;
                    break;
                case ImageGenerationClientConfig image:
                    image.ProviderOptions = SnapshotPayload(composition, image.Provider?.Key, family,
                        ProviderPayloadKind.OperationOptions, image.ProviderOptions,
                        $"Clients.{family}.ProviderOptions") as IImageGenerationProviderOptions;
                    break;
                case EmbeddingsClientConfig embeddings:
                    embeddings.ProviderOptions = SnapshotPayload(composition, embeddings.Provider?.Key, family,
                        ProviderPayloadKind.OperationOptions, embeddings.ProviderOptions,
                        $"Clients.{family}.ProviderOptions") as IEmbeddingGenerationProviderOptions;
                    break;
                case TextToSpeechClientConfig tts:
                    tts.ProviderOptions = SnapshotPayload(composition, tts.Provider?.Key, family,
                        ProviderPayloadKind.OperationOptions, tts.ProviderOptions,
                        $"Clients.{family}.ProviderOptions") as ITextToSpeechProviderOptions;
                    break;
                case SpeechToTextClientConfig stt:
                    stt.ProviderOptions = SnapshotPayload(composition, stt.Provider?.Key, family,
                        ProviderPayloadKind.OperationOptions, stt.ProviderOptions,
                        $"Clients.{family}.ProviderOptions") as ISpeechToTextProviderOptions;
                    break;
                case HostedFilesClientConfig files:
                    files.ProviderOptions = SnapshotPayload(composition, files.Provider?.Key, family,
                        ProviderPayloadKind.OperationOptions, files.ProviderOptions,
                        $"Clients.{family}.ProviderOptions") as IHostedFileProviderOptions;
                    break;
                case DecisionClientConfig decision:
                    decision.ProviderOptions = SnapshotPayload(composition, decision.Provider?.Key, family,
                        ProviderPayloadKind.OperationOptions, decision.ProviderOptions,
                        $"Clients.{family}.ProviderOptions") as IDecisionProviderOptions;
                    break;
            }
        }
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

    internal static CompactionRunPolicy? CloneCompaction(
        CompactionRunPolicy? source,
        ProviderComposition? composition)
    {
        if (source is null)
            return null;
        if (source.Automatic is { } policy)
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
        }
        return source with
        {
            Automatic = source.Automatic is null ? null : source.Automatic with
            {
                Compaction = CloneSpecification(source.Automatic.Compaction, composition)
            }
        };
    }

    internal static CollapsingRunPolicy? CloneCollapsing(CollapsingRunPolicy? source)
        => source is null
            ? null
            : source with
            {
                NeverCollapseFunctions = source.NeverCollapseFunctions?.ToArray()
            };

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
        var clients = new AgentClientsConfig { Chat = (ChatClientConfig)ProviderClientConfigSnapshot.Clone(source) };
        SnapshotProviderPayloads(clients, composition);
        return clients.Chat;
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

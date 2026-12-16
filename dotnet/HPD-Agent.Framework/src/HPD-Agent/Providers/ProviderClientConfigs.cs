namespace HPD.Agent.Providers;

/// <summary>
/// Handles the client families by their enum value: the one place that maps a family to its definition record and its
/// generated overrides record, so that code written once for every family does not repeat the eleven-way switch.
/// </summary>
internal static class ProviderClientConfigs
{
    /// <summary>Creates an empty definition for one family.</summary>
    internal static ProviderClientConfig Create(ProviderClientFamily family) => family switch
    {
        ProviderClientFamily.Chat => new ChatClientConfig(),
        ProviderClientFamily.Realtime => new RealtimeClientConfig(),
        ProviderClientFamily.ImageGeneration => new ImageGenerationClientConfig(),
        ProviderClientFamily.Embeddings => new EmbeddingsClientConfig(),
        ProviderClientFamily.TextToSpeech => new TextToSpeechClientConfig(),
        ProviderClientFamily.SpeechToText => new SpeechToTextClientConfig(),
        ProviderClientFamily.HostedFiles => new HostedFilesClientConfig(),
        ProviderClientFamily.VoiceActivityDetection => new VoiceActivityClientConfig(),
        ProviderClientFamily.EndOfTurnDetection => new EndOfTurnClientConfig(),
        ProviderClientFamily.Decision => new DecisionClientConfig(),
        ProviderClientFamily.ModelCatalog => new ModelCatalogClientConfig(),
        _ => throw new ArgumentOutOfRangeException(nameof(family), family, "Unknown provider client family.")
    };

    /// <summary>The family a definition belongs to.</summary>
    internal static ProviderClientFamily FamilyOf(ProviderClientConfig config) => config switch
    {
        ChatClientConfig => ProviderClientFamily.Chat,
        RealtimeClientConfig => ProviderClientFamily.Realtime,
        ImageGenerationClientConfig => ProviderClientFamily.ImageGeneration,
        EmbeddingsClientConfig => ProviderClientFamily.Embeddings,
        TextToSpeechClientConfig => ProviderClientFamily.TextToSpeech,
        SpeechToTextClientConfig => ProviderClientFamily.SpeechToText,
        HostedFilesClientConfig => ProviderClientFamily.HostedFiles,
        VoiceActivityClientConfig => ProviderClientFamily.VoiceActivityDetection,
        EndOfTurnClientConfig => ProviderClientFamily.EndOfTurnDetection,
        DecisionClientConfig => ProviderClientFamily.Decision,
        ModelCatalogClientConfig => ProviderClientFamily.ModelCatalog,
        _ => throw new ArgumentOutOfRangeException(nameof(config))
    };

    /// <summary>Reads a definition as one run layer: every member it gives is specified.</summary>
    internal static IProviderClientConfigOverrides FromDefinition(ProviderClientConfig config) => config switch
    {
        ChatClientConfig value => ChatClientConfigOverrides.FromDefinition(value),
        RealtimeClientConfig value => RealtimeClientConfigOverrides.FromDefinition(value),
        ImageGenerationClientConfig value => ImageGenerationClientConfigOverrides.FromDefinition(value),
        EmbeddingsClientConfig value => EmbeddingsClientConfigOverrides.FromDefinition(value),
        TextToSpeechClientConfig value => TextToSpeechClientConfigOverrides.FromDefinition(value),
        SpeechToTextClientConfig value => SpeechToTextClientConfigOverrides.FromDefinition(value),
        HostedFilesClientConfig value => HostedFilesClientConfigOverrides.FromDefinition(value),
        VoiceActivityClientConfig value => VoiceActivityClientConfigOverrides.FromDefinition(value),
        EndOfTurnClientConfig value => EndOfTurnClientConfigOverrides.FromDefinition(value),
        DecisionClientConfig value => DecisionClientConfigOverrides.FromDefinition(value),
        ModelCatalogClientConfig value => ModelCatalogClientConfigOverrides.FromDefinition(value),
        _ => throw new ArgumentOutOfRangeException(nameof(config))
    };

    /// <summary>The effective family configuration: <paramref name="layer"/> applied over <paramref name="definition"/> (an empty one when null).</summary>
    internal static ProviderClientConfig Apply(
        IProviderClientConfigOverrides layer,
        ProviderClientConfig? definition,
        ProviderClientFamily family,
        string path)
    {
        definition ??= Create(family);
        return layer switch
        {
            ChatClientConfigOverrides value => value.Apply((ChatClientConfig)definition, path),
            RealtimeClientConfigOverrides value => value.Apply((RealtimeClientConfig)definition, path),
            ImageGenerationClientConfigOverrides value => value.Apply((ImageGenerationClientConfig)definition, path),
            EmbeddingsClientConfigOverrides value => value.Apply((EmbeddingsClientConfig)definition, path),
            TextToSpeechClientConfigOverrides value => value.Apply((TextToSpeechClientConfig)definition, path),
            SpeechToTextClientConfigOverrides value => value.Apply((SpeechToTextClientConfig)definition, path),
            HostedFilesClientConfigOverrides value => value.Apply((HostedFilesClientConfig)definition, path),
            VoiceActivityClientConfigOverrides value => value.Apply((VoiceActivityClientConfig)definition, path),
            EndOfTurnClientConfigOverrides value => value.Apply((EndOfTurnClientConfig)definition, path),
            DecisionClientConfigOverrides value => value.Apply((DecisionClientConfig)definition, path),
            ModelCatalogClientConfigOverrides value => value.Apply((ModelCatalogClientConfig)definition, path),
            _ => throw new ArgumentOutOfRangeException(nameof(layer))
        };
    }

    /// <summary>Combines two layers of one family; <paramref name="higher"/> wins member by member.</summary>
    internal static IProviderClientConfigOverrides Layer(
        IProviderClientConfigOverrides lower,
        IProviderClientConfigOverrides higher,
        string lowerLayer = "the lower layer",
        string higherLayer = "the higher layer",
        string path = "clients")
        => (lower, higher) switch
        {
            (ChatClientConfigOverrides a, ChatClientConfigOverrides b) => ChatClientConfigOverrides.Layer(a, b, lowerLayer, higherLayer, path),
            (RealtimeClientConfigOverrides a, RealtimeClientConfigOverrides b) => RealtimeClientConfigOverrides.Layer(a, b, lowerLayer, higherLayer, path),
            (ImageGenerationClientConfigOverrides a, ImageGenerationClientConfigOverrides b) => ImageGenerationClientConfigOverrides.Layer(a, b, lowerLayer, higherLayer, path),
            (EmbeddingsClientConfigOverrides a, EmbeddingsClientConfigOverrides b) => EmbeddingsClientConfigOverrides.Layer(a, b, lowerLayer, higherLayer, path),
            (TextToSpeechClientConfigOverrides a, TextToSpeechClientConfigOverrides b) => TextToSpeechClientConfigOverrides.Layer(a, b, lowerLayer, higherLayer, path),
            (SpeechToTextClientConfigOverrides a, SpeechToTextClientConfigOverrides b) => SpeechToTextClientConfigOverrides.Layer(a, b, lowerLayer, higherLayer, path),
            (HostedFilesClientConfigOverrides a, HostedFilesClientConfigOverrides b) => HostedFilesClientConfigOverrides.Layer(a, b, lowerLayer, higherLayer, path),
            (VoiceActivityClientConfigOverrides a, VoiceActivityClientConfigOverrides b) => VoiceActivityClientConfigOverrides.Layer(a, b, lowerLayer, higherLayer, path),
            (EndOfTurnClientConfigOverrides a, EndOfTurnClientConfigOverrides b) => EndOfTurnClientConfigOverrides.Layer(a, b, lowerLayer, higherLayer, path),
            (DecisionClientConfigOverrides a, DecisionClientConfigOverrides b) => DecisionClientConfigOverrides.Layer(a, b, lowerLayer, higherLayer, path),
            (ModelCatalogClientConfigOverrides a, ModelCatalogClientConfigOverrides b) => ModelCatalogClientConfigOverrides.Layer(a, b, lowerLayer, higherLayer, path),
            _ => throw new ArgumentException("Both layers must belong to the same client family.")
        };

    /// <summary>The provider-owned operation options of a definition, whatever the family.</summary>
    internal static object? ProviderOptions(ProviderClientConfig config) => config switch
    {
        ChatClientConfig typed => typed.ProviderOptions,
        RealtimeClientConfig typed => typed.ProviderOptions,
        ImageGenerationClientConfig typed => typed.ProviderOptions,
        EmbeddingsClientConfig typed => typed.ProviderOptions,
        TextToSpeechClientConfig typed => typed.ProviderOptions,
        SpeechToTextClientConfig typed => typed.ProviderOptions,
        HostedFilesClientConfig typed => typed.ProviderOptions,
        DecisionClientConfig typed => typed.ProviderOptions,
        _ => null
    };

    /// <summary>The provider-owned operation options a layer gives, or null.</summary>
    internal static object? ProviderOptions(IProviderClientConfigOverrides layer) => layer switch
    {
        ChatClientConfigOverrides typed => typed.ProviderOptions.GetValueOrDefault(),
        RealtimeClientConfigOverrides typed => typed.ProviderOptions.GetValueOrDefault(),
        ImageGenerationClientConfigOverrides typed => typed.ProviderOptions.GetValueOrDefault(),
        EmbeddingsClientConfigOverrides typed => typed.ProviderOptions.GetValueOrDefault(),
        TextToSpeechClientConfigOverrides typed => typed.ProviderOptions.GetValueOrDefault(),
        SpeechToTextClientConfigOverrides typed => typed.ProviderOptions.GetValueOrDefault(),
        HostedFilesClientConfigOverrides typed => typed.ProviderOptions.GetValueOrDefault(),
        DecisionClientConfigOverrides typed => typed.ProviderOptions.GetValueOrDefault(),
        _ => null
    };

    /// <summary>A copy of the definition with its provider-owned operation options replaced; families without options are returned unchanged.</summary>
    internal static ProviderClientConfig WithProviderOptions(ProviderClientConfig config, object? options) => config switch
    {
        ChatClientConfig typed => typed with { ProviderOptions = (IChatRequestOptions?)options },
        RealtimeClientConfig typed => typed with { ProviderOptions = (IRealtimeSessionProviderOptions?)options },
        ImageGenerationClientConfig typed => typed with { ProviderOptions = (IImageGenerationProviderOptions?)options },
        EmbeddingsClientConfig typed => typed with { ProviderOptions = (IEmbeddingGenerationProviderOptions?)options },
        TextToSpeechClientConfig typed => typed with { ProviderOptions = (ITextToSpeechProviderOptions?)options },
        SpeechToTextClientConfig typed => typed with { ProviderOptions = (ISpeechToTextProviderOptions?)options },
        HostedFilesClientConfig typed => typed with { ProviderOptions = (IHostedFileProviderOptions?)options },
        DecisionClientConfig typed => typed with { ProviderOptions = (IDecisionProviderOptions?)options },
        _ => config
    };

    /// <summary>Whether a definition carries a code-supplied client object, which wins over every portable member.</summary>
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
        _ => false
    };

    /// <summary>Whether a layer carries a code-supplied client object, which wins over every portable member.</summary>
    internal static bool HasRuntimeOverride(IProviderClientConfigOverrides layer) => layer switch
    {
        ChatClientConfigOverrides value => value.Override.GetValueOrDefault() is not null,
        RealtimeClientConfigOverrides value => value.Override.GetValueOrDefault() is not null,
        ImageGenerationClientConfigOverrides value => value.Override.GetValueOrDefault() is not null,
        EmbeddingsClientConfigOverrides value => value.Override.GetValueOrDefault() is not null,
        TextToSpeechClientConfigOverrides value => value.Override.GetValueOrDefault() is not null,
        SpeechToTextClientConfigOverrides value => value.Override.GetValueOrDefault() is not null,
        HostedFilesClientConfigOverrides value => value.Override.GetValueOrDefault() is not null,
        DecisionClientConfigOverrides value => value.Override.GetValueOrDefault() is not null,
        ModelCatalogClientConfigOverrides value => value.Override.GetValueOrDefault() is not null,
        _ => false
    };

    /// <summary>Whether a layer gives a provider payload or operation options.</summary>
    internal static bool HasProviderPayload(IProviderClientConfigOverrides layer) =>
        layer.ProviderConfig.GetValueOrDefault() is not null || ProviderOptions(layer) is not null;

    /// <summary>Whether a layer chooses a provider or carries a client object.</summary>
    internal static bool Chooses(IProviderClientConfigOverrides? layer) =>
        layer is not null && (layer.Provider.GetValueOrDefault() is not null || HasRuntimeOverride(layer));

    /// <summary>Whether the layer's authentication was inherited from a parent run (process-local).</summary>
    internal static bool IsAuthenticationInherited(IProviderClientConfigOverrides layer) => layer switch
    {
        ChatClientConfigOverrides value => value.AuthenticationIsInherited.GetValueOrDefault(),
        RealtimeClientConfigOverrides value => value.AuthenticationIsInherited.GetValueOrDefault(),
        ImageGenerationClientConfigOverrides value => value.AuthenticationIsInherited.GetValueOrDefault(),
        EmbeddingsClientConfigOverrides value => value.AuthenticationIsInherited.GetValueOrDefault(),
        TextToSpeechClientConfigOverrides value => value.AuthenticationIsInherited.GetValueOrDefault(),
        SpeechToTextClientConfigOverrides value => value.AuthenticationIsInherited.GetValueOrDefault(),
        HostedFilesClientConfigOverrides value => value.AuthenticationIsInherited.GetValueOrDefault(),
        VoiceActivityClientConfigOverrides value => value.AuthenticationIsInherited.GetValueOrDefault(),
        EndOfTurnClientConfigOverrides value => value.AuthenticationIsInherited.GetValueOrDefault(),
        DecisionClientConfigOverrides value => value.AuthenticationIsInherited.GetValueOrDefault(),
        ModelCatalogClientConfigOverrides value => value.AuthenticationIsInherited.GetValueOrDefault(),
        _ => false
    };

    /// <summary>Returns a copy of the layer that is (or is not) marked as carrying authentication inherited from a parent run.</summary>
    internal static IProviderClientConfigOverrides WithAuthenticationInherited(IProviderClientConfigOverrides layer, bool inherited) => layer switch
    {
        ChatClientConfigOverrides value => value with { AuthenticationIsInherited = inherited },
        RealtimeClientConfigOverrides value => value with { AuthenticationIsInherited = inherited },
        ImageGenerationClientConfigOverrides value => value with { AuthenticationIsInherited = inherited },
        EmbeddingsClientConfigOverrides value => value with { AuthenticationIsInherited = inherited },
        TextToSpeechClientConfigOverrides value => value with { AuthenticationIsInherited = inherited },
        SpeechToTextClientConfigOverrides value => value with { AuthenticationIsInherited = inherited },
        HostedFilesClientConfigOverrides value => value with { AuthenticationIsInherited = inherited },
        VoiceActivityClientConfigOverrides value => value with { AuthenticationIsInherited = inherited },
        EndOfTurnClientConfigOverrides value => value with { AuthenticationIsInherited = inherited },
        DecisionClientConfigOverrides value => value with { AuthenticationIsInherited = inherited },
        ModelCatalogClientConfigOverrides value => value with { AuthenticationIsInherited = inherited },
        _ => layer
    };

    /// <summary>Returns a copy of the layer with its provider selection replaced.</summary>
    internal static IProviderClientConfigOverrides WithProvider(IProviderClientConfigOverrides layer, ProviderReference? provider) => layer switch
    {
        ChatClientConfigOverrides value => value with { Provider = OverrideValue<ProviderReference?>.Of(provider) },
        RealtimeClientConfigOverrides value => value with { Provider = OverrideValue<ProviderReference?>.Of(provider) },
        ImageGenerationClientConfigOverrides value => value with { Provider = OverrideValue<ProviderReference?>.Of(provider) },
        EmbeddingsClientConfigOverrides value => value with { Provider = OverrideValue<ProviderReference?>.Of(provider) },
        TextToSpeechClientConfigOverrides value => value with { Provider = OverrideValue<ProviderReference?>.Of(provider) },
        SpeechToTextClientConfigOverrides value => value with { Provider = OverrideValue<ProviderReference?>.Of(provider) },
        HostedFilesClientConfigOverrides value => value with { Provider = OverrideValue<ProviderReference?>.Of(provider) },
        VoiceActivityClientConfigOverrides value => value with { Provider = OverrideValue<ProviderReference?>.Of(provider) },
        EndOfTurnClientConfigOverrides value => value with { Provider = OverrideValue<ProviderReference?>.Of(provider) },
        DecisionClientConfigOverrides value => value with { Provider = OverrideValue<ProviderReference?>.Of(provider) },
        ModelCatalogClientConfigOverrides value => value with { Provider = OverrideValue<ProviderReference?>.Of(provider) },
        _ => layer
    };

    /// <summary>
    /// Returns a copy of the layer whose provider-owned payloads (the provider configuration and the operation options) are replaced by
    /// what <paramref name="snapshot"/> returns for each one the layer gives.
    /// </summary>
    internal static IProviderClientConfigOverrides WithSnapshotPayloads(
        IProviderClientConfigOverrides layer,
        Func<ProviderPayloadKind, object?, object?> snapshot) => layer switch
    {
        ChatClientConfigOverrides value => value with
        {
            ProviderConfig = value.ProviderConfig.IsSpecified ? OverrideValue<IProviderConfig?>.Of(snapshot(ProviderPayloadKind.Configuration, value.ProviderConfig.Value) as IProviderConfig) : default,
            ProviderOptions = value.ProviderOptions.IsSpecified ? OverrideValue<IChatRequestOptions?>.Of(snapshot(ProviderPayloadKind.OperationOptions, value.ProviderOptions.Value) as IChatRequestOptions) : default
        },
        RealtimeClientConfigOverrides value => value with
        {
            ProviderConfig = value.ProviderConfig.IsSpecified ? OverrideValue<IProviderConfig?>.Of(snapshot(ProviderPayloadKind.Configuration, value.ProviderConfig.Value) as IProviderConfig) : default,
            ProviderOptions = value.ProviderOptions.IsSpecified ? OverrideValue<IRealtimeSessionProviderOptions?>.Of(snapshot(ProviderPayloadKind.OperationOptions, value.ProviderOptions.Value) as IRealtimeSessionProviderOptions) : default
        },
        ImageGenerationClientConfigOverrides value => value with
        {
            ProviderConfig = value.ProviderConfig.IsSpecified ? OverrideValue<IProviderConfig?>.Of(snapshot(ProviderPayloadKind.Configuration, value.ProviderConfig.Value) as IProviderConfig) : default,
            ProviderOptions = value.ProviderOptions.IsSpecified ? OverrideValue<IImageGenerationProviderOptions?>.Of(snapshot(ProviderPayloadKind.OperationOptions, value.ProviderOptions.Value) as IImageGenerationProviderOptions) : default
        },
        EmbeddingsClientConfigOverrides value => value with
        {
            ProviderConfig = value.ProviderConfig.IsSpecified ? OverrideValue<IProviderConfig?>.Of(snapshot(ProviderPayloadKind.Configuration, value.ProviderConfig.Value) as IProviderConfig) : default,
            ProviderOptions = value.ProviderOptions.IsSpecified ? OverrideValue<IEmbeddingGenerationProviderOptions?>.Of(snapshot(ProviderPayloadKind.OperationOptions, value.ProviderOptions.Value) as IEmbeddingGenerationProviderOptions) : default
        },
        TextToSpeechClientConfigOverrides value => value with
        {
            ProviderConfig = value.ProviderConfig.IsSpecified ? OverrideValue<IProviderConfig?>.Of(snapshot(ProviderPayloadKind.Configuration, value.ProviderConfig.Value) as IProviderConfig) : default,
            ProviderOptions = value.ProviderOptions.IsSpecified ? OverrideValue<ITextToSpeechProviderOptions?>.Of(snapshot(ProviderPayloadKind.OperationOptions, value.ProviderOptions.Value) as ITextToSpeechProviderOptions) : default
        },
        SpeechToTextClientConfigOverrides value => value with
        {
            ProviderConfig = value.ProviderConfig.IsSpecified ? OverrideValue<IProviderConfig?>.Of(snapshot(ProviderPayloadKind.Configuration, value.ProviderConfig.Value) as IProviderConfig) : default,
            ProviderOptions = value.ProviderOptions.IsSpecified ? OverrideValue<ISpeechToTextProviderOptions?>.Of(snapshot(ProviderPayloadKind.OperationOptions, value.ProviderOptions.Value) as ISpeechToTextProviderOptions) : default
        },
        HostedFilesClientConfigOverrides value => value with
        {
            ProviderConfig = value.ProviderConfig.IsSpecified ? OverrideValue<IProviderConfig?>.Of(snapshot(ProviderPayloadKind.Configuration, value.ProviderConfig.Value) as IProviderConfig) : default,
            ProviderOptions = value.ProviderOptions.IsSpecified ? OverrideValue<IHostedFileProviderOptions?>.Of(snapshot(ProviderPayloadKind.OperationOptions, value.ProviderOptions.Value) as IHostedFileProviderOptions) : default
        },
        DecisionClientConfigOverrides value => value with
        {
            ProviderConfig = value.ProviderConfig.IsSpecified ? OverrideValue<IProviderConfig?>.Of(snapshot(ProviderPayloadKind.Configuration, value.ProviderConfig.Value) as IProviderConfig) : default,
            ProviderOptions = value.ProviderOptions.IsSpecified ? OverrideValue<IDecisionProviderOptions?>.Of(snapshot(ProviderPayloadKind.OperationOptions, value.ProviderOptions.Value) as IDecisionProviderOptions) : default
        },
        VoiceActivityClientConfigOverrides value => value with
        {
            ProviderConfig = value.ProviderConfig.IsSpecified ? OverrideValue<IProviderConfig?>.Of(snapshot(ProviderPayloadKind.Configuration, value.ProviderConfig.Value) as IProviderConfig) : default
        },
        EndOfTurnClientConfigOverrides value => value with
        {
            ProviderConfig = value.ProviderConfig.IsSpecified ? OverrideValue<IProviderConfig?>.Of(snapshot(ProviderPayloadKind.Configuration, value.ProviderConfig.Value) as IProviderConfig) : default
        },
        ModelCatalogClientConfigOverrides value => value with
        {
            ProviderConfig = value.ProviderConfig.IsSpecified ? OverrideValue<IProviderConfig?>.Of(snapshot(ProviderPayloadKind.Configuration, value.ProviderConfig.Value) as IProviderConfig) : default
        },
        _ => layer
    };

    /// <summary>
    /// Returns a copy of the layer that gives the provider configuration and operation options bound out of band; a null
    /// argument leaves that member as the layer had it.
    /// </summary>
    internal static IProviderClientConfigOverrides WithBoundPayloads(
        IProviderClientConfigOverrides layer,
        IProviderConfig? providerConfig,
        object? options) => layer switch
    {
        ChatClientConfigOverrides value => value with
        {
            ProviderConfig = providerConfig is null ? value.ProviderConfig : OverrideValue<IProviderConfig?>.Of(providerConfig),
            ProviderOptions = options is null ? value.ProviderOptions : OverrideValue<IChatRequestOptions?>.Of((IChatRequestOptions)options)
        },
        RealtimeClientConfigOverrides value => value with
        {
            ProviderConfig = providerConfig is null ? value.ProviderConfig : OverrideValue<IProviderConfig?>.Of(providerConfig),
            ProviderOptions = options is null ? value.ProviderOptions : OverrideValue<IRealtimeSessionProviderOptions?>.Of((IRealtimeSessionProviderOptions)options)
        },
        ImageGenerationClientConfigOverrides value => value with
        {
            ProviderConfig = providerConfig is null ? value.ProviderConfig : OverrideValue<IProviderConfig?>.Of(providerConfig),
            ProviderOptions = options is null ? value.ProviderOptions : OverrideValue<IImageGenerationProviderOptions?>.Of((IImageGenerationProviderOptions)options)
        },
        EmbeddingsClientConfigOverrides value => value with
        {
            ProviderConfig = providerConfig is null ? value.ProviderConfig : OverrideValue<IProviderConfig?>.Of(providerConfig),
            ProviderOptions = options is null ? value.ProviderOptions : OverrideValue<IEmbeddingGenerationProviderOptions?>.Of((IEmbeddingGenerationProviderOptions)options)
        },
        TextToSpeechClientConfigOverrides value => value with
        {
            ProviderConfig = providerConfig is null ? value.ProviderConfig : OverrideValue<IProviderConfig?>.Of(providerConfig),
            ProviderOptions = options is null ? value.ProviderOptions : OverrideValue<ITextToSpeechProviderOptions?>.Of((ITextToSpeechProviderOptions)options)
        },
        SpeechToTextClientConfigOverrides value => value with
        {
            ProviderConfig = providerConfig is null ? value.ProviderConfig : OverrideValue<IProviderConfig?>.Of(providerConfig),
            ProviderOptions = options is null ? value.ProviderOptions : OverrideValue<ISpeechToTextProviderOptions?>.Of((ISpeechToTextProviderOptions)options)
        },
        HostedFilesClientConfigOverrides value => value with
        {
            ProviderConfig = providerConfig is null ? value.ProviderConfig : OverrideValue<IProviderConfig?>.Of(providerConfig),
            ProviderOptions = options is null ? value.ProviderOptions : OverrideValue<IHostedFileProviderOptions?>.Of((IHostedFileProviderOptions)options)
        },
        DecisionClientConfigOverrides value => value with
        {
            ProviderConfig = providerConfig is null ? value.ProviderConfig : OverrideValue<IProviderConfig?>.Of(providerConfig),
            ProviderOptions = options is null ? value.ProviderOptions : OverrideValue<IDecisionProviderOptions?>.Of((IDecisionProviderOptions)options)
        },
        VoiceActivityClientConfigOverrides value => value with
        {
            ProviderConfig = providerConfig is null ? value.ProviderConfig : OverrideValue<IProviderConfig?>.Of(providerConfig)
        },
        EndOfTurnClientConfigOverrides value => value with
        {
            ProviderConfig = providerConfig is null ? value.ProviderConfig : OverrideValue<IProviderConfig?>.Of(providerConfig)
        },
        ModelCatalogClientConfigOverrides value => value with
        {
            ProviderConfig = providerConfig is null ? value.ProviderConfig : OverrideValue<IProviderConfig?>.Of(providerConfig)
        },
        _ => layer
    };

    /// <summary>Returns a copy of the definition with the provider configuration and operation options bound out of band; a null argument leaves the member as it was.</summary>
    internal static ProviderClientConfig WithBoundPayloads(
        ProviderClientConfig config,
        IProviderConfig? providerConfig,
        object? options)
    {
        var bound = providerConfig is null ? config : config with { ProviderConfig = providerConfig };
        return options is null ? bound : WithProviderOptions(bound, options);
    }
}

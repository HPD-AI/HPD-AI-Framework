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
        ChatClientConfig value => ChatClientOverrides.FromDefinition(value),
        RealtimeClientConfig value => RealtimeClientOverrides.FromDefinition(value),
        ImageGenerationClientConfig value => ImageGenerationClientOverrides.FromDefinition(value),
        EmbeddingsClientConfig value => EmbeddingsClientOverrides.FromDefinition(value),
        TextToSpeechClientConfig value => TextToSpeechClientOverrides.FromDefinition(value),
        SpeechToTextClientConfig value => SpeechToTextClientOverrides.FromDefinition(value),
        HostedFilesClientConfig value => HostedFilesClientOverrides.FromDefinition(value),
        VoiceActivityClientConfig value => VoiceActivityClientOverrides.FromDefinition(value),
        EndOfTurnClientConfig value => EndOfTurnClientOverrides.FromDefinition(value),
        DecisionClientConfig value => DecisionClientOverrides.FromDefinition(value),
        ModelCatalogClientConfig value => ModelCatalogClientOverrides.FromDefinition(value),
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
            ChatClientOverrides value => value.Apply((ChatClientConfig)definition, path),
            RealtimeClientOverrides value => value.Apply((RealtimeClientConfig)definition, path),
            ImageGenerationClientOverrides value => value.Apply((ImageGenerationClientConfig)definition, path),
            EmbeddingsClientOverrides value => value.Apply((EmbeddingsClientConfig)definition, path),
            TextToSpeechClientOverrides value => value.Apply((TextToSpeechClientConfig)definition, path),
            SpeechToTextClientOverrides value => value.Apply((SpeechToTextClientConfig)definition, path),
            HostedFilesClientOverrides value => value.Apply((HostedFilesClientConfig)definition, path),
            VoiceActivityClientOverrides value => value.Apply((VoiceActivityClientConfig)definition, path),
            EndOfTurnClientOverrides value => value.Apply((EndOfTurnClientConfig)definition, path),
            DecisionClientOverrides value => value.Apply((DecisionClientConfig)definition, path),
            ModelCatalogClientOverrides value => value.Apply((ModelCatalogClientConfig)definition, path),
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
            (ChatClientOverrides a, ChatClientOverrides b) => ChatClientOverrides.Layer(a, b, lowerLayer, higherLayer, path),
            (RealtimeClientOverrides a, RealtimeClientOverrides b) => RealtimeClientOverrides.Layer(a, b, lowerLayer, higherLayer, path),
            (ImageGenerationClientOverrides a, ImageGenerationClientOverrides b) => ImageGenerationClientOverrides.Layer(a, b, lowerLayer, higherLayer, path),
            (EmbeddingsClientOverrides a, EmbeddingsClientOverrides b) => EmbeddingsClientOverrides.Layer(a, b, lowerLayer, higherLayer, path),
            (TextToSpeechClientOverrides a, TextToSpeechClientOverrides b) => TextToSpeechClientOverrides.Layer(a, b, lowerLayer, higherLayer, path),
            (SpeechToTextClientOverrides a, SpeechToTextClientOverrides b) => SpeechToTextClientOverrides.Layer(a, b, lowerLayer, higherLayer, path),
            (HostedFilesClientOverrides a, HostedFilesClientOverrides b) => HostedFilesClientOverrides.Layer(a, b, lowerLayer, higherLayer, path),
            (VoiceActivityClientOverrides a, VoiceActivityClientOverrides b) => VoiceActivityClientOverrides.Layer(a, b, lowerLayer, higherLayer, path),
            (EndOfTurnClientOverrides a, EndOfTurnClientOverrides b) => EndOfTurnClientOverrides.Layer(a, b, lowerLayer, higherLayer, path),
            (DecisionClientOverrides a, DecisionClientOverrides b) => DecisionClientOverrides.Layer(a, b, lowerLayer, higherLayer, path),
            (ModelCatalogClientOverrides a, ModelCatalogClientOverrides b) => ModelCatalogClientOverrides.Layer(a, b, lowerLayer, higherLayer, path),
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
        ChatClientOverrides typed => typed.ProviderOptions.GetValueOrDefault(),
        RealtimeClientOverrides typed => typed.ProviderOptions.GetValueOrDefault(),
        ImageGenerationClientOverrides typed => typed.ProviderOptions.GetValueOrDefault(),
        EmbeddingsClientOverrides typed => typed.ProviderOptions.GetValueOrDefault(),
        TextToSpeechClientOverrides typed => typed.ProviderOptions.GetValueOrDefault(),
        SpeechToTextClientOverrides typed => typed.ProviderOptions.GetValueOrDefault(),
        HostedFilesClientOverrides typed => typed.ProviderOptions.GetValueOrDefault(),
        DecisionClientOverrides typed => typed.ProviderOptions.GetValueOrDefault(),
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
        ChatClientOverrides value => value.Override.GetValueOrDefault() is not null,
        RealtimeClientOverrides value => value.Override.GetValueOrDefault() is not null,
        ImageGenerationClientOverrides value => value.Override.GetValueOrDefault() is not null,
        EmbeddingsClientOverrides value => value.Override.GetValueOrDefault() is not null,
        TextToSpeechClientOverrides value => value.Override.GetValueOrDefault() is not null,
        SpeechToTextClientOverrides value => value.Override.GetValueOrDefault() is not null,
        HostedFilesClientOverrides value => value.Override.GetValueOrDefault() is not null,
        DecisionClientOverrides value => value.Override.GetValueOrDefault() is not null,
        ModelCatalogClientOverrides value => value.Override.GetValueOrDefault() is not null,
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
        ChatClientOverrides value => value.AuthenticationIsInherited.GetValueOrDefault(),
        RealtimeClientOverrides value => value.AuthenticationIsInherited.GetValueOrDefault(),
        ImageGenerationClientOverrides value => value.AuthenticationIsInherited.GetValueOrDefault(),
        EmbeddingsClientOverrides value => value.AuthenticationIsInherited.GetValueOrDefault(),
        TextToSpeechClientOverrides value => value.AuthenticationIsInherited.GetValueOrDefault(),
        SpeechToTextClientOverrides value => value.AuthenticationIsInherited.GetValueOrDefault(),
        HostedFilesClientOverrides value => value.AuthenticationIsInherited.GetValueOrDefault(),
        VoiceActivityClientOverrides value => value.AuthenticationIsInherited.GetValueOrDefault(),
        EndOfTurnClientOverrides value => value.AuthenticationIsInherited.GetValueOrDefault(),
        DecisionClientOverrides value => value.AuthenticationIsInherited.GetValueOrDefault(),
        ModelCatalogClientOverrides value => value.AuthenticationIsInherited.GetValueOrDefault(),
        _ => false
    };

    /// <summary>Returns a copy of the layer that is (or is not) marked as carrying authentication inherited from a parent run.</summary>
    internal static IProviderClientConfigOverrides WithAuthenticationInherited(IProviderClientConfigOverrides layer, bool inherited) => layer switch
    {
        ChatClientOverrides value => value with { AuthenticationIsInherited = inherited },
        RealtimeClientOverrides value => value with { AuthenticationIsInherited = inherited },
        ImageGenerationClientOverrides value => value with { AuthenticationIsInherited = inherited },
        EmbeddingsClientOverrides value => value with { AuthenticationIsInherited = inherited },
        TextToSpeechClientOverrides value => value with { AuthenticationIsInherited = inherited },
        SpeechToTextClientOverrides value => value with { AuthenticationIsInherited = inherited },
        HostedFilesClientOverrides value => value with { AuthenticationIsInherited = inherited },
        VoiceActivityClientOverrides value => value with { AuthenticationIsInherited = inherited },
        EndOfTurnClientOverrides value => value with { AuthenticationIsInherited = inherited },
        DecisionClientOverrides value => value with { AuthenticationIsInherited = inherited },
        ModelCatalogClientOverrides value => value with { AuthenticationIsInherited = inherited },
        _ => layer
    };

    /// <summary>Returns a copy of the layer with its provider selection replaced.</summary>
    internal static IProviderClientConfigOverrides WithProvider(IProviderClientConfigOverrides layer, ProviderReference? provider) => layer switch
    {
        ChatClientOverrides value => value with { Provider = OverrideValue<ProviderReference?>.Of(provider) },
        RealtimeClientOverrides value => value with { Provider = OverrideValue<ProviderReference?>.Of(provider) },
        ImageGenerationClientOverrides value => value with { Provider = OverrideValue<ProviderReference?>.Of(provider) },
        EmbeddingsClientOverrides value => value with { Provider = OverrideValue<ProviderReference?>.Of(provider) },
        TextToSpeechClientOverrides value => value with { Provider = OverrideValue<ProviderReference?>.Of(provider) },
        SpeechToTextClientOverrides value => value with { Provider = OverrideValue<ProviderReference?>.Of(provider) },
        HostedFilesClientOverrides value => value with { Provider = OverrideValue<ProviderReference?>.Of(provider) },
        VoiceActivityClientOverrides value => value with { Provider = OverrideValue<ProviderReference?>.Of(provider) },
        EndOfTurnClientOverrides value => value with { Provider = OverrideValue<ProviderReference?>.Of(provider) },
        DecisionClientOverrides value => value with { Provider = OverrideValue<ProviderReference?>.Of(provider) },
        ModelCatalogClientOverrides value => value with { Provider = OverrideValue<ProviderReference?>.Of(provider) },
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
        ChatClientOverrides value => value with
        {
            ProviderConfig = value.ProviderConfig.IsSpecified ? OverrideValue<IProviderConfig?>.Of(snapshot(ProviderPayloadKind.Configuration, value.ProviderConfig.Value) as IProviderConfig) : default,
            ProviderOptions = value.ProviderOptions.IsSpecified ? OverrideValue<IChatRequestOptions?>.Of(snapshot(ProviderPayloadKind.OperationOptions, value.ProviderOptions.Value) as IChatRequestOptions) : default
        },
        RealtimeClientOverrides value => value with
        {
            ProviderConfig = value.ProviderConfig.IsSpecified ? OverrideValue<IProviderConfig?>.Of(snapshot(ProviderPayloadKind.Configuration, value.ProviderConfig.Value) as IProviderConfig) : default,
            ProviderOptions = value.ProviderOptions.IsSpecified ? OverrideValue<IRealtimeSessionProviderOptions?>.Of(snapshot(ProviderPayloadKind.OperationOptions, value.ProviderOptions.Value) as IRealtimeSessionProviderOptions) : default
        },
        ImageGenerationClientOverrides value => value with
        {
            ProviderConfig = value.ProviderConfig.IsSpecified ? OverrideValue<IProviderConfig?>.Of(snapshot(ProviderPayloadKind.Configuration, value.ProviderConfig.Value) as IProviderConfig) : default,
            ProviderOptions = value.ProviderOptions.IsSpecified ? OverrideValue<IImageGenerationProviderOptions?>.Of(snapshot(ProviderPayloadKind.OperationOptions, value.ProviderOptions.Value) as IImageGenerationProviderOptions) : default
        },
        EmbeddingsClientOverrides value => value with
        {
            ProviderConfig = value.ProviderConfig.IsSpecified ? OverrideValue<IProviderConfig?>.Of(snapshot(ProviderPayloadKind.Configuration, value.ProviderConfig.Value) as IProviderConfig) : default,
            ProviderOptions = value.ProviderOptions.IsSpecified ? OverrideValue<IEmbeddingGenerationProviderOptions?>.Of(snapshot(ProviderPayloadKind.OperationOptions, value.ProviderOptions.Value) as IEmbeddingGenerationProviderOptions) : default
        },
        TextToSpeechClientOverrides value => value with
        {
            ProviderConfig = value.ProviderConfig.IsSpecified ? OverrideValue<IProviderConfig?>.Of(snapshot(ProviderPayloadKind.Configuration, value.ProviderConfig.Value) as IProviderConfig) : default,
            ProviderOptions = value.ProviderOptions.IsSpecified ? OverrideValue<ITextToSpeechProviderOptions?>.Of(snapshot(ProviderPayloadKind.OperationOptions, value.ProviderOptions.Value) as ITextToSpeechProviderOptions) : default
        },
        SpeechToTextClientOverrides value => value with
        {
            ProviderConfig = value.ProviderConfig.IsSpecified ? OverrideValue<IProviderConfig?>.Of(snapshot(ProviderPayloadKind.Configuration, value.ProviderConfig.Value) as IProviderConfig) : default,
            ProviderOptions = value.ProviderOptions.IsSpecified ? OverrideValue<ISpeechToTextProviderOptions?>.Of(snapshot(ProviderPayloadKind.OperationOptions, value.ProviderOptions.Value) as ISpeechToTextProviderOptions) : default
        },
        HostedFilesClientOverrides value => value with
        {
            ProviderConfig = value.ProviderConfig.IsSpecified ? OverrideValue<IProviderConfig?>.Of(snapshot(ProviderPayloadKind.Configuration, value.ProviderConfig.Value) as IProviderConfig) : default,
            ProviderOptions = value.ProviderOptions.IsSpecified ? OverrideValue<IHostedFileProviderOptions?>.Of(snapshot(ProviderPayloadKind.OperationOptions, value.ProviderOptions.Value) as IHostedFileProviderOptions) : default
        },
        DecisionClientOverrides value => value with
        {
            ProviderConfig = value.ProviderConfig.IsSpecified ? OverrideValue<IProviderConfig?>.Of(snapshot(ProviderPayloadKind.Configuration, value.ProviderConfig.Value) as IProviderConfig) : default,
            ProviderOptions = value.ProviderOptions.IsSpecified ? OverrideValue<IDecisionProviderOptions?>.Of(snapshot(ProviderPayloadKind.OperationOptions, value.ProviderOptions.Value) as IDecisionProviderOptions) : default
        },
        VoiceActivityClientOverrides value => value with
        {
            ProviderConfig = value.ProviderConfig.IsSpecified ? OverrideValue<IProviderConfig?>.Of(snapshot(ProviderPayloadKind.Configuration, value.ProviderConfig.Value) as IProviderConfig) : default
        },
        EndOfTurnClientOverrides value => value with
        {
            ProviderConfig = value.ProviderConfig.IsSpecified ? OverrideValue<IProviderConfig?>.Of(snapshot(ProviderPayloadKind.Configuration, value.ProviderConfig.Value) as IProviderConfig) : default
        },
        ModelCatalogClientOverrides value => value with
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
        ChatClientOverrides value => value with
        {
            ProviderConfig = providerConfig is null ? value.ProviderConfig : OverrideValue<IProviderConfig?>.Of(providerConfig),
            ProviderOptions = options is null ? value.ProviderOptions : OverrideValue<IChatRequestOptions?>.Of((IChatRequestOptions)options)
        },
        RealtimeClientOverrides value => value with
        {
            ProviderConfig = providerConfig is null ? value.ProviderConfig : OverrideValue<IProviderConfig?>.Of(providerConfig),
            ProviderOptions = options is null ? value.ProviderOptions : OverrideValue<IRealtimeSessionProviderOptions?>.Of((IRealtimeSessionProviderOptions)options)
        },
        ImageGenerationClientOverrides value => value with
        {
            ProviderConfig = providerConfig is null ? value.ProviderConfig : OverrideValue<IProviderConfig?>.Of(providerConfig),
            ProviderOptions = options is null ? value.ProviderOptions : OverrideValue<IImageGenerationProviderOptions?>.Of((IImageGenerationProviderOptions)options)
        },
        EmbeddingsClientOverrides value => value with
        {
            ProviderConfig = providerConfig is null ? value.ProviderConfig : OverrideValue<IProviderConfig?>.Of(providerConfig),
            ProviderOptions = options is null ? value.ProviderOptions : OverrideValue<IEmbeddingGenerationProviderOptions?>.Of((IEmbeddingGenerationProviderOptions)options)
        },
        TextToSpeechClientOverrides value => value with
        {
            ProviderConfig = providerConfig is null ? value.ProviderConfig : OverrideValue<IProviderConfig?>.Of(providerConfig),
            ProviderOptions = options is null ? value.ProviderOptions : OverrideValue<ITextToSpeechProviderOptions?>.Of((ITextToSpeechProviderOptions)options)
        },
        SpeechToTextClientOverrides value => value with
        {
            ProviderConfig = providerConfig is null ? value.ProviderConfig : OverrideValue<IProviderConfig?>.Of(providerConfig),
            ProviderOptions = options is null ? value.ProviderOptions : OverrideValue<ISpeechToTextProviderOptions?>.Of((ISpeechToTextProviderOptions)options)
        },
        HostedFilesClientOverrides value => value with
        {
            ProviderConfig = providerConfig is null ? value.ProviderConfig : OverrideValue<IProviderConfig?>.Of(providerConfig),
            ProviderOptions = options is null ? value.ProviderOptions : OverrideValue<IHostedFileProviderOptions?>.Of((IHostedFileProviderOptions)options)
        },
        DecisionClientOverrides value => value with
        {
            ProviderConfig = providerConfig is null ? value.ProviderConfig : OverrideValue<IProviderConfig?>.Of(providerConfig),
            ProviderOptions = options is null ? value.ProviderOptions : OverrideValue<IDecisionProviderOptions?>.Of((IDecisionProviderOptions)options)
        },
        VoiceActivityClientOverrides value => value with
        {
            ProviderConfig = providerConfig is null ? value.ProviderConfig : OverrideValue<IProviderConfig?>.Of(providerConfig)
        },
        EndOfTurnClientOverrides value => value with
        {
            ProviderConfig = providerConfig is null ? value.ProviderConfig : OverrideValue<IProviderConfig?>.Of(providerConfig)
        },
        ModelCatalogClientOverrides value => value with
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

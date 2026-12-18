namespace HPD.Agent.Providers;

/// <summary>
/// Handles the client families by their enum value: the one place that maps a family to its settings record, so code written once for
/// every family does not repeat the eleven-way switch. Every operation that changes a family returns a copy (<c>with</c>); the records are immutable.
/// </summary>
internal static class ProviderClientSettings
{
    /// <summary>Creates an empty settings value for one family.</summary>
    internal static IProviderClientSettings Create(ProviderClientFamily family) => family switch
    {
        ProviderClientFamily.Chat => new ChatClientSettings(),
        ProviderClientFamily.Realtime => new RealtimeClientSettings(),
        ProviderClientFamily.ImageGeneration => new ImageGenerationClientSettings(),
        ProviderClientFamily.Embeddings => new EmbeddingsClientSettings(),
        ProviderClientFamily.TextToSpeech => new TextToSpeechClientSettings(),
        ProviderClientFamily.SpeechToText => new SpeechToTextClientSettings(),
        ProviderClientFamily.HostedFiles => new HostedFilesClientSettings(),
        ProviderClientFamily.VoiceActivityDetection => new VoiceActivityClientSettings(),
        ProviderClientFamily.EndOfTurnDetection => new EndOfTurnClientSettings(),
        ProviderClientFamily.Decision => new DecisionClientSettings(),
        ProviderClientFamily.ModelCatalog => new ModelCatalogClientSettings(),
        _ => throw new ArgumentOutOfRangeException(nameof(family), family, "Unknown provider client family.")
    };

    /// <summary>Gets the settings of one family from <paramref name="clients"/>; an empty value when the family sets nothing.</summary>
    internal static IProviderClientSettings Get(ClientsSettings clients, ProviderClientFamily family) => family switch
    {
        ProviderClientFamily.Chat => clients.Chat,
        ProviderClientFamily.Realtime => clients.Realtime,
        ProviderClientFamily.ImageGeneration => clients.ImageGeneration,
        ProviderClientFamily.Embeddings => clients.Embeddings,
        ProviderClientFamily.TextToSpeech => clients.TextToSpeech,
        ProviderClientFamily.SpeechToText => clients.SpeechToText,
        ProviderClientFamily.HostedFiles => clients.HostedFiles,
        ProviderClientFamily.VoiceActivityDetection => clients.VoiceActivity,
        ProviderClientFamily.EndOfTurnDetection => clients.EndOfTurn,
        ProviderClientFamily.Decision => clients.Decision,
        ProviderClientFamily.ModelCatalog => clients.ModelCatalog,
        _ => throw new ArgumentOutOfRangeException(nameof(family), family, "Unknown provider client family.")
    };

    /// <summary>The family a settings value belongs to.</summary>
    internal static ProviderClientFamily FamilyOf(IProviderClientSettings config) => config switch
    {
        ChatClientSettings => ProviderClientFamily.Chat,
        RealtimeClientSettings => ProviderClientFamily.Realtime,
        ImageGenerationClientSettings => ProviderClientFamily.ImageGeneration,
        EmbeddingsClientSettings => ProviderClientFamily.Embeddings,
        TextToSpeechClientSettings => ProviderClientFamily.TextToSpeech,
        SpeechToTextClientSettings => ProviderClientFamily.SpeechToText,
        HostedFilesClientSettings => ProviderClientFamily.HostedFiles,
        VoiceActivityClientSettings => ProviderClientFamily.VoiceActivityDetection,
        EndOfTurnClientSettings => ProviderClientFamily.EndOfTurnDetection,
        DecisionClientSettings => ProviderClientFamily.Decision,
        ModelCatalogClientSettings => ProviderClientFamily.ModelCatalog,
        _ => throw new ArgumentOutOfRangeException(nameof(config))
    };

    /// <summary>Whether the value sets any member (a family that sets nothing is treated as not configured).</summary>
    internal static bool IsSet(IProviderClientSettings config) => config switch
    {
        ChatClientSettings value => Settings.AnySet(value),
        RealtimeClientSettings value => Settings.AnySet(value),
        ImageGenerationClientSettings value => Settings.AnySet(value),
        EmbeddingsClientSettings value => Settings.AnySet(value),
        TextToSpeechClientSettings value => Settings.AnySet(value),
        SpeechToTextClientSettings value => Settings.AnySet(value),
        HostedFilesClientSettings value => Settings.AnySet(value),
        VoiceActivityClientSettings value => Settings.AnySet(value),
        EndOfTurnClientSettings value => Settings.AnySet(value),
        DecisionClientSettings value => Settings.AnySet(value),
        ModelCatalogClientSettings value => Settings.AnySet(value),
        _ => false
    };

    /// <summary>The provider-owned operation options of a value, whatever the family.</summary>
    internal static object? ProviderOptions(IProviderClientSettings config) => config switch
    {
        ChatClientSettings typed => typed.ProviderOptions,
        RealtimeClientSettings typed => typed.ProviderOptions,
        ImageGenerationClientSettings typed => typed.ProviderOptions,
        EmbeddingsClientSettings typed => typed.ProviderOptions,
        TextToSpeechClientSettings typed => typed.ProviderOptions,
        SpeechToTextClientSettings typed => typed.ProviderOptions,
        HostedFilesClientSettings typed => typed.ProviderOptions,
        DecisionClientSettings typed => typed.ProviderOptions,
        _ => null
    };

    /// <summary>A copy with its provider-owned operation options replaced; families without options are returned unchanged.</summary>
    internal static IProviderClientSettings WithProviderOptions(IProviderClientSettings config, object? options) => config switch
    {
        ChatClientSettings typed => typed with { ProviderOptions = (IChatRequestOptions?)options },
        RealtimeClientSettings typed => typed with { ProviderOptions = (IRealtimeSessionProviderOptions?)options },
        ImageGenerationClientSettings typed => typed with { ProviderOptions = (IImageGenerationProviderOptions?)options },
        EmbeddingsClientSettings typed => typed with { ProviderOptions = (IEmbeddingGenerationProviderOptions?)options },
        TextToSpeechClientSettings typed => typed with { ProviderOptions = (ITextToSpeechProviderOptions?)options },
        SpeechToTextClientSettings typed => typed with { ProviderOptions = (ISpeechToTextProviderOptions?)options },
        HostedFilesClientSettings typed => typed with { ProviderOptions = (IHostedFileProviderOptions?)options },
        DecisionClientSettings typed => typed with { ProviderOptions = (IDecisionProviderOptions?)options },
        _ => config
    };

    /// <summary>Whether a value carries a code-supplied client object, which wins over every portable member.</summary>
    internal static bool HasRuntimeOverride(IProviderClientSettings config) => config switch
    {
        ChatClientSettings value => value.Override is not null,
        RealtimeClientSettings value => value.Override is not null,
        ImageGenerationClientSettings value => value.Override is not null,
        EmbeddingsClientSettings value => value.Override is not null,
        TextToSpeechClientSettings value => value.Override is not null,
        SpeechToTextClientSettings value => value.Override is not null,
        HostedFilesClientSettings value => value.Override is not null,
        DecisionClientSettings value => value.Override is not null,
        ModelCatalogClientSettings value => value.Override is not null,
        _ => false
    };

    /// <summary>Whether the value's authentication was inherited from a parent run (process-local).</summary>
    internal static bool IsAuthenticationInherited(IProviderClientSettings config) => config switch
    {
        ChatClientSettings value => value.AuthenticationIsInherited,
        RealtimeClientSettings value => value.AuthenticationIsInherited,
        ImageGenerationClientSettings value => value.AuthenticationIsInherited,
        EmbeddingsClientSettings value => value.AuthenticationIsInherited,
        TextToSpeechClientSettings value => value.AuthenticationIsInherited,
        SpeechToTextClientSettings value => value.AuthenticationIsInherited,
        HostedFilesClientSettings value => value.AuthenticationIsInherited,
        VoiceActivityClientSettings value => value.AuthenticationIsInherited,
        EndOfTurnClientSettings value => value.AuthenticationIsInherited,
        DecisionClientSettings value => value.AuthenticationIsInherited,
        ModelCatalogClientSettings value => value.AuthenticationIsInherited,
        _ => false
    };

    /// <summary>A copy that is (or is not) marked as carrying authentication inherited from a parent run.</summary>
    internal static IProviderClientSettings WithAuthenticationInherited(IProviderClientSettings config, bool inherited) => config switch
    {
        ChatClientSettings value => value with { AuthenticationIsInherited = inherited },
        RealtimeClientSettings value => value with { AuthenticationIsInherited = inherited },
        ImageGenerationClientSettings value => value with { AuthenticationIsInherited = inherited },
        EmbeddingsClientSettings value => value with { AuthenticationIsInherited = inherited },
        TextToSpeechClientSettings value => value with { AuthenticationIsInherited = inherited },
        SpeechToTextClientSettings value => value with { AuthenticationIsInherited = inherited },
        HostedFilesClientSettings value => value with { AuthenticationIsInherited = inherited },
        VoiceActivityClientSettings value => value with { AuthenticationIsInherited = inherited },
        EndOfTurnClientSettings value => value with { AuthenticationIsInherited = inherited },
        DecisionClientSettings value => value with { AuthenticationIsInherited = inherited },
        ModelCatalogClientSettings value => value with { AuthenticationIsInherited = inherited },
        _ => config
    };

    /// <summary>A copy with the provider selection replaced.</summary>
    internal static IProviderClientSettings WithProvider(IProviderClientSettings config, ProviderReference? provider) => config switch
    {
        ChatClientSettings value => value with { Provider = provider },
        RealtimeClientSettings value => value with { Provider = provider },
        ImageGenerationClientSettings value => value with { Provider = provider },
        EmbeddingsClientSettings value => value with { Provider = provider },
        TextToSpeechClientSettings value => value with { Provider = provider },
        SpeechToTextClientSettings value => value with { Provider = provider },
        HostedFilesClientSettings value => value with { Provider = provider },
        VoiceActivityClientSettings value => value with { Provider = provider },
        EndOfTurnClientSettings value => value with { Provider = provider },
        DecisionClientSettings value => value with { Provider = provider },
        ModelCatalogClientSettings value => value with { Provider = provider },
        _ => config
    };

    /// <summary>A copy with the model name replaced.</summary>
    internal static IProviderClientSettings WithModelName(IProviderClientSettings config, string? modelName) => config switch
    {
        ChatClientSettings value => value with { ModelName = modelName },
        RealtimeClientSettings value => value with { ModelName = modelName },
        ImageGenerationClientSettings value => value with { ModelName = modelName },
        EmbeddingsClientSettings value => value with { ModelName = modelName },
        TextToSpeechClientSettings value => value with { ModelName = modelName },
        SpeechToTextClientSettings value => value with { ModelName = modelName },
        HostedFilesClientSettings value => value with { ModelName = modelName },
        VoiceActivityClientSettings value => value with { ModelName = modelName },
        EndOfTurnClientSettings value => value with { ModelName = modelName },
        DecisionClientSettings value => value with { ModelName = modelName },
        ModelCatalogClientSettings value => value with { ModelName = modelName },
        _ => config
    };

    /// <summary>A copy with the endpoint replaced.</summary>
    internal static IProviderClientSettings WithEndpoint(IProviderClientSettings config, string? endpoint) => config switch
    {
        ChatClientSettings value => value with { Endpoint = endpoint },
        RealtimeClientSettings value => value with { Endpoint = endpoint },
        ImageGenerationClientSettings value => value with { Endpoint = endpoint },
        EmbeddingsClientSettings value => value with { Endpoint = endpoint },
        TextToSpeechClientSettings value => value with { Endpoint = endpoint },
        SpeechToTextClientSettings value => value with { Endpoint = endpoint },
        HostedFilesClientSettings value => value with { Endpoint = endpoint },
        VoiceActivityClientSettings value => value with { Endpoint = endpoint },
        EndOfTurnClientSettings value => value with { Endpoint = endpoint },
        DecisionClientSettings value => value with { Endpoint = endpoint },
        ModelCatalogClientSettings value => value with { Endpoint = endpoint },
        _ => config
    };

    /// <summary>A copy with the custom headers replaced.</summary>
    internal static IProviderClientSettings WithCustomHeaders(IProviderClientSettings config, System.Collections.Immutable.ImmutableDictionary<string, string>? headers) => config switch
    {
        ChatClientSettings value => value with { CustomHeaders = headers },
        RealtimeClientSettings value => value with { CustomHeaders = headers },
        ImageGenerationClientSettings value => value with { CustomHeaders = headers },
        EmbeddingsClientSettings value => value with { CustomHeaders = headers },
        TextToSpeechClientSettings value => value with { CustomHeaders = headers },
        SpeechToTextClientSettings value => value with { CustomHeaders = headers },
        HostedFilesClientSettings value => value with { CustomHeaders = headers },
        VoiceActivityClientSettings value => value with { CustomHeaders = headers },
        EndOfTurnClientSettings value => value with { CustomHeaders = headers },
        DecisionClientSettings value => value with { CustomHeaders = headers },
        ModelCatalogClientSettings value => value with { CustomHeaders = headers },
        _ => config
    };

    /// <summary>A copy with the provider configuration payload replaced.</summary>
    internal static IProviderClientSettings WithProviderConfig(IProviderClientSettings config, IProviderConfig? providerConfig) => config switch
    {
        ChatClientSettings value => value with { ProviderConfig = providerConfig },
        RealtimeClientSettings value => value with { ProviderConfig = providerConfig },
        ImageGenerationClientSettings value => value with { ProviderConfig = providerConfig },
        EmbeddingsClientSettings value => value with { ProviderConfig = providerConfig },
        TextToSpeechClientSettings value => value with { ProviderConfig = providerConfig },
        SpeechToTextClientSettings value => value with { ProviderConfig = providerConfig },
        HostedFilesClientSettings value => value with { ProviderConfig = providerConfig },
        VoiceActivityClientSettings value => value with { ProviderConfig = providerConfig },
        EndOfTurnClientSettings value => value with { ProviderConfig = providerConfig },
        DecisionClientSettings value => value with { ProviderConfig = providerConfig },
        ModelCatalogClientSettings value => value with { ProviderConfig = providerConfig },
        _ => config
    };

    /// <summary>A copy with the provider configuration and operation options bound out of band; a null argument leaves that member as it was.</summary>
    internal static IProviderClientSettings WithBoundPayloads(IProviderClientSettings config, IProviderConfig? providerConfig, object? options)
    {
        var bound = providerConfig is null ? config : WithProviderConfig(config, providerConfig);
        return options is null ? bound : WithProviderOptions(bound, options);
    }

    /// <summary>Layers <paramref name="higher"/> over <paramref name="lower"/> with the family's own rule: a layer that names a provider starts the family fresh.</summary>
    internal static IProviderClientSettings Layer(IProviderClientSettings lower, IProviderClientSettings higher) => (lower, higher) switch
    {
        (ChatClientSettings a, ChatClientSettings b) => Settings.Layer(a, b),
        (RealtimeClientSettings a, RealtimeClientSettings b) => Settings.Layer(a, b),
        (ImageGenerationClientSettings a, ImageGenerationClientSettings b) => Settings.Layer(a, b),
        (EmbeddingsClientSettings a, EmbeddingsClientSettings b) => Settings.Layer(a, b),
        (TextToSpeechClientSettings a, TextToSpeechClientSettings b) => Settings.Layer(a, b),
        (SpeechToTextClientSettings a, SpeechToTextClientSettings b) => Settings.Layer(a, b),
        (HostedFilesClientSettings a, HostedFilesClientSettings b) => Settings.Layer(a, b),
        (VoiceActivityClientSettings a, VoiceActivityClientSettings b) => Settings.Layer(a, b),
        (EndOfTurnClientSettings a, EndOfTurnClientSettings b) => Settings.Layer(a, b),
        (DecisionClientSettings a, DecisionClientSettings b) => Settings.Layer(a, b),
        (ModelCatalogClientSettings a, ModelCatalogClientSettings b) => Settings.Layer(a, b),
        _ => throw new ArgumentException("Both layers must belong to the same client family.")
    };

    /// <summary>Layers <paramref name="higher"/> over <paramref name="lower"/> member by member, whatever the higher layer names.</summary>
    internal static IProviderClientSettings Overlay(IProviderClientSettings lower, IProviderClientSettings higher) => (lower, higher) switch
    {
        (ChatClientSettings a, ChatClientSettings b) => Settings.LayerMembers(a, b),
        (RealtimeClientSettings a, RealtimeClientSettings b) => Settings.LayerMembers(a, b),
        (ImageGenerationClientSettings a, ImageGenerationClientSettings b) => Settings.LayerMembers(a, b),
        (EmbeddingsClientSettings a, EmbeddingsClientSettings b) => Settings.LayerMembers(a, b),
        (TextToSpeechClientSettings a, TextToSpeechClientSettings b) => Settings.LayerMembers(a, b),
        (SpeechToTextClientSettings a, SpeechToTextClientSettings b) => Settings.LayerMembers(a, b),
        (HostedFilesClientSettings a, HostedFilesClientSettings b) => Settings.LayerMembers(a, b),
        (VoiceActivityClientSettings a, VoiceActivityClientSettings b) => Settings.LayerMembers(a, b),
        (EndOfTurnClientSettings a, EndOfTurnClientSettings b) => Settings.LayerMembers(a, b),
        (DecisionClientSettings a, DecisionClientSettings b) => Settings.LayerMembers(a, b),
        (ModelCatalogClientSettings a, ModelCatalogClientSettings b) => Settings.LayerMembers(a, b),
        _ => throw new ArgumentException("Both layers must belong to the same client family.")
    };

    /// <summary>Whether a member (by property name) is a code-supplied object or out-of-band payload that provenance does not report.</summary>
    internal static bool IsRuntimeOnlyMember(string property) =>
        property is "Override" or "Middleware" or "ConfigureOptions" or "AuthenticationIsInherited" or "ProviderOptions";

    /// <summary>The members a value sets, by property name, for provenance.</summary>
    internal static IEnumerable<string> SetMembers(IProviderClientSettings config) => config switch
    {
        ChatClientSettings value => SetMembers(value),
        RealtimeClientSettings value => SetMembers(value),
        ImageGenerationClientSettings value => SetMembers(value),
        EmbeddingsClientSettings value => SetMembers(value),
        TextToSpeechClientSettings value => SetMembers(value),
        SpeechToTextClientSettings value => SetMembers(value),
        HostedFilesClientSettings value => SetMembers(value),
        VoiceActivityClientSettings value => SetMembers(value),
        EndOfTurnClientSettings value => SetMembers(value),
        DecisionClientSettings value => SetMembers(value),
        ModelCatalogClientSettings value => SetMembers(value),
        _ => []
    };

    private static List<string> SetMembers<T>(T value) where T : class, ISettings<T>
    {
        var names = new List<string>();
        foreach (var member in T.Members)
            if (member.IsSet(value)) names.Add(member.PropertyName);
        return names;
    }
}

/// <summary>The layering rules a family's settings add to member-by-member combination.</summary>
internal static class ProviderClientLayering
{
    /// <summary>
    /// The value that replaces member-by-member layering, or null to combine member by member. A layer that names a provider (or, for families
    /// where a code-supplied client chooses the client, carries one) starts the family fresh: nothing of the lower layers is carried to it.
    /// A layer that names no provider keeps the lower layer's provider, so it may not move credentials the framework inherited from a parent.
    /// </summary>
    internal static T? Over<T>(T lower, T higher, bool alsoStartsFresh) where T : class, IProviderClientSettings
    {
        if (higher.Provider is not null || alsoStartsFresh)
            return higher;
        // Credentials the framework inherited from a parent were bound to the parent's destination when they were
        // inherited; nothing layered over them afterwards may move them.
        if (ProviderClientSettings.IsAuthenticationInherited(lower) &&
            lower.Provider?.Authentication is not null and not AnonymousProviderAuthentication)
        {
            var family = ProviderClientSettings.FamilyOf(lower);
            if (higher.Endpoint is not null && !EffectiveProviderClientConfigResolver.SameEndpoint(higher.Endpoint, lower.Endpoint))
                throw EffectiveProviderClientConfigResolver.RunDestinationError(family, lower.Provider.Key, "endpoint");
            if (higher.ProviderConfig is not null && !ReferenceEquals(higher.ProviderConfig, lower.ProviderConfig))
                throw EffectiveProviderClientConfigResolver.RunDestinationError(family, lower.Provider.Key, "providerConfig");
        }
        return null;
    }
}

using HPD.Agent.Audio.AgentIntegration;

namespace HPD.Agent.Audio;

/// <summary>
/// A live Audio transport a definition carries, applied to the agent's Audio runtime attachment options each time an
/// agent is built from the definition.
/// </summary>
internal interface IAudioRuntimeComposition
{
    AudioRuntimeAttachmentOptions Apply(
        AgentInstanceBuilder builder,
        AudioRuntimeAttachmentOptions options);
}

/// <summary>
/// The process-local Audio parts of one definition (<see cref="AgentConfig.AudioRuntimeParts"/>): the attachment options
/// supplied in code and the live transport composition. The runtime copies them by reference with the definition.
/// </summary>
internal sealed class AudioRuntimeParts : IDescribesProcessLocalPart
{
    public AudioRuntimeAttachmentOptions? Options { get; set; }

    public IAudioRuntimeComposition? Composition { get; set; }

    // A definition read describes the parts by the types of their live members, never by their state or credentials.
    string IDescribesProcessLocalPart.Describe(IDictionary<string, string> details)
    {
        details.Remove("type");
        if (Options is { } options)
        {
            details["attachmentOptions"] = "set";
            Add(details, "sessionControlAuthority", options.SessionControlAuthority);
            Add(details, "providerRoute", options.ProviderRoute);
            Add(details, "interactionSessionFactory", options.InteractionSessionFactory);
            Add(details, "threadProjectionSink", options.ThreadProjectionSink);
            if (options.ProviderRouteResolver is { } routeResolver)
                details["providerRouteResolver"] = Method(routeResolver);
            if (options.InteractionSessionFactoryResolver is { } factoryResolver)
                details["interactionSessionFactoryResolver"] = Method(factoryResolver);
        }
        if (Composition is { } composition)
            details["transport"] = ProcessLocalDescriptions.TypeName(composition.GetType());
        return Composition is null ? "Audio runtime attachment options" : "Audio runtime attachment options and live transport";

        static void Add(IDictionary<string, string> details, string name, object? value)
        {
            if (value is not null)
                details[name] = ProcessLocalDescriptions.TypeName(value.GetType());
        }

        static string Method(Delegate value)
        {
            var (declaringType, method) = ProcessLocalDescriptions.DelegateTarget(value);
            return $"{declaringType}.{method}";
        }
    }

    /// <summary>The definition's Audio runtime parts, created when the definition has none.</summary>
    internal static AudioRuntimeParts For(AgentConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (config.AudioRuntimeParts is AudioRuntimeParts existing)
            return existing;
        var parts = new AudioRuntimeParts();
        config.AudioRuntimeParts = parts;
        return parts;
    }

    /// <summary>Compiles one agent's attachment options from the definition's parts and Audio settings.</summary>
    internal static AudioRuntimeAttachmentOptions Compile(AgentInstanceBuilder builder)
    {
        var config = builder.Config;
        var parts = config.AudioRuntimeParts as AudioRuntimeParts;
        var options = AudioRuntimeOptionsCompiler.Compile(
            parts?.Options ?? new AudioRuntimeAttachmentOptions(),
            config.Audio,
            textToSpeech: config.ResolveClientConfig(global::HPD.Agent.Providers.ProviderClientFamily.TextToSpeech)
                as TextToSpeechClientConfig);
        return parts?.Composition is { } composition ? composition.Apply(builder, options) : options;
    }
}

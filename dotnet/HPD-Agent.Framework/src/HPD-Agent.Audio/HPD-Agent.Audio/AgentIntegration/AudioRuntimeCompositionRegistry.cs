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
internal sealed class AudioRuntimeParts
{
    public AudioRuntimeAttachmentOptions? Options { get; set; }

    public IAudioRuntimeComposition? Composition { get; set; }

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

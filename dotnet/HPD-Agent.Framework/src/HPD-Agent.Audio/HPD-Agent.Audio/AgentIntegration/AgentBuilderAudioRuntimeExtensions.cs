using HPD.Agent;
using HPD.Agent.Audio.AgentIntegration;
using HPD.Agent.Audio.AgentIntegration.Thread;
using HPD.Agent.Audio.AgentIntegration.Middleware;
using HPD.Agent.Audio.Ledger;
using HPD.Agent.Middleware;

namespace HPD.Agent.Audio;

public static class AgentBuilderAudioRuntimeExtensions
{
    /// <summary>Enables Audio with the default configuration.</summary>
    /// <param name="builder">The agent builder.</param>
    /// <returns>The same builder.</returns>
    public static AgentBuilder WithAudio(this AgentBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Config.WithAudio();
        return builder;
    }

    /// <summary>Enables Audio and updates its configuration.</summary>
    /// <param name="builder">The agent builder.</param>
    /// <param name="configure">Updates <see cref="AgentConfig.Audio"/>.</param>
    /// <returns>The same builder.</returns>
    public static AgentBuilder WithAudio(
        this AgentBuilder builder,
        Action<AudioConfig> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Config.WithAudio(configure);
        return builder;
    }

    public static AgentBuilder WithAudioRuntimeAttachment(this AgentBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.WithAudioRuntimeAttachment(
            AudioRuntimeOptionsCompiler.Compile(
                new AudioRuntimeAttachmentOptions(),
                builder.Config.Audio,
                textToSpeech: ResolveTextToSpeech(builder)));
    }

    public static AgentBuilder WithAudioRuntimeAttachment(
        this AgentBuilder builder,
        Action<AudioRuntimeAttachmentOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);

        var options = new AudioRuntimeAttachmentOptions();
        configure(options);
        return builder.WithAudioRuntimeAttachment(
            AudioRuntimeOptionsCompiler.Compile(
                options,
                builder.Config.Audio,
                textToSpeech: ResolveTextToSpeech(builder)));
    }

    public static AgentBuilder WithAudioRuntimeAttachment(
        this AgentBuilder builder,
        AudioRuntimeAttachmentOptions options)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(options);

        options = AudioRuntimeCompositionRegistry.Apply(builder, options);
        return builder.InsertMiddlewareBefore<ContentLifecycleMiddleware>(
            new AudioRuntimeAttachment(options));
    }

    public static AgentBuilder WithAudioRuntimeAttachment(
        this AgentBuilder builder,
        IThreadProjectionSink threadProjectionSink)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(threadProjectionSink);

        return builder.WithAudioRuntimeAttachment(new AudioRuntimeAttachmentOptions
        {
            ThreadProjectionSink = threadProjectionSink
        });
    }

    public static AgentBuilder WithAudioRuntimeAttachment(
        this AgentBuilder builder,
        ISessionStore sessionStore)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(sessionStore);

        return builder.WithAudioRuntimeAttachment(new SessionThreadProjectionSink(sessionStore));
    }

    private static TextToSpeechClientConfig? ResolveTextToSpeech(AgentBuilder builder) =>
        builder.Config.ResolveClientConfig(global::HPD.Agent.Providers.ProviderClientFamily.TextToSpeech)
            as TextToSpeechClientConfig;
}

/// <summary>Methods that write an agent definition's Audio configuration (<see cref="AgentConfig.Audio"/>).</summary>
/// <remarks>
/// When the agent is built, its Audio runtime attachment is derived from the definition, with the configured
/// text-to-speech client and any registered Audio runtime composition.
/// </remarks>
public static class AgentConfigAudioExtensions
{
    /// <summary>Enables Audio with the default configuration, keeping settings made earlier.</summary>
    /// <param name="config">The definition.</param>
    /// <returns>The same definition.</returns>
    public static AgentConfig WithAudio(this AgentConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return config.WithAudio(_ => { });
    }

    /// <summary>Enables Audio and updates its configuration.</summary>
    /// <param name="config">The definition.</param>
    /// <param name="configure">Updates <see cref="AgentConfig.Audio"/>.</param>
    /// <returns>The same definition.</returns>
    public static AgentConfig WithAudio(this AgentConfig config, Action<AudioConfig> configure)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(configure);
        var audio = config.Audio ?? new AudioConfig();
        configure(audio);
        config.Audio = audio;
        return config;
    }
}

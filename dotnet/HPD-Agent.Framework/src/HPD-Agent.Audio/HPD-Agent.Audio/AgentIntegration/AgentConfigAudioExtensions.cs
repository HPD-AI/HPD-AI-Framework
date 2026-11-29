using HPD.Agent;
using HPD.Agent.Audio.AgentIntegration;
using HPD.Agent.Audio.AgentIntegration.Thread;
using HPD.Agent.Audio.Ledger;

namespace HPD.Agent.Audio;

/// <summary>Methods that write an agent definition's Audio configuration (<see cref="AgentConfig.Audio"/>).</summary>
/// <remarks>
/// When the agent is built, its Audio runtime attachment is derived from the definition: its Audio settings, its
/// text-to-speech client, and the Audio runtime parts supplied in code (sinks, session control authorities, a live
/// transport). Those parts are process-local: they travel with the definition when the runtime copies it and keep
/// the definition from being stored.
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

    /// <summary>
    /// Sets the agent's Audio runtime attachment options, configured by <paramref name="configure"/>. The definition's
    /// Audio settings and text-to-speech client are applied over them when the agent is built.
    /// </summary>
    /// <param name="config">The definition.</param>
    /// <param name="configure">Sets the attachment options.</param>
    /// <returns>The same definition.</returns>
    public static AgentConfig WithAudioRuntimeAttachment(
        this AgentConfig config,
        Action<AudioRuntimeAttachmentOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        var options = new AudioRuntimeAttachmentOptions();
        configure(options);
        return config.WithAudioRuntimeAttachment(options);
    }

    /// <summary>
    /// Sets the agent's Audio runtime attachment options: process-local sinks, session control authority, and
    /// provider routes. Each agent built from the definition compiles its own copy.
    /// </summary>
    /// <param name="config">The definition.</param>
    /// <param name="options">The attachment options.</param>
    /// <returns>The same definition.</returns>
    public static AgentConfig WithAudioRuntimeAttachment(
        this AgentConfig config,
        AudioRuntimeAttachmentOptions options)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(options);
        AudioRuntimeParts.For(config).Options = options;
        return config;
    }

    /// <summary>Projects the agent's committed Audio transcripts into threads through <paramref name="threadProjectionSink"/>.</summary>
    /// <param name="config">The definition.</param>
    /// <param name="threadProjectionSink">The thread projection sink.</param>
    /// <returns>The same definition.</returns>
    public static AgentConfig WithAudioRuntimeAttachment(
        this AgentConfig config,
        IThreadProjectionSink threadProjectionSink)
    {
        ArgumentNullException.ThrowIfNull(threadProjectionSink);
        return config.WithAudioRuntimeAttachment(new AudioRuntimeAttachmentOptions
        {
            ThreadProjectionSink = threadProjectionSink
        });
    }

    /// <summary>Projects the agent's committed Audio transcripts into threads of <paramref name="sessionStore"/>.</summary>
    /// <param name="config">The definition.</param>
    /// <param name="sessionStore">The session store transcripts are projected into.</param>
    /// <returns>The same definition.</returns>
    public static AgentConfig WithAudioRuntimeAttachment(
        this AgentConfig config,
        ISessionStore sessionStore)
    {
        ArgumentNullException.ThrowIfNull(sessionStore);
        return config.WithAudioRuntimeAttachment(new SessionThreadProjectionSink(sessionStore));
    }
}

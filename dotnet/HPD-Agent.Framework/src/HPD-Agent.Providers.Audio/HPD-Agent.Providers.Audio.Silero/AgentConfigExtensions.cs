using HPD.Agent.Providers;

namespace HPD.Agent.Providers.Audio.Silero;

/// <summary>Methods that select this provider for an agent definition and set its provider options.</summary>
/// <remarks>Each method writes the <see cref="AgentConfig"/> it is called on and returns it.</remarks>
public static class AgentConfigExtensions
{
    /// <summary>Configures Silero as the voice-activity provider.</summary>
    /// <param name="config">The agent definition.</param>
    /// <param name="modelPath">The explicit local path to the pinned Silero ONNX model.</param>
    /// <param name="model">The model identifier, or the provider default when omitted.</param>
    /// <param name="modelSha256">The expected lowercase SHA-256 digest, or the official digest when omitted.</param>
    /// <param name="configure">An optional callback for provider-specific execution options.</param>
    /// <returns>The same definition.</returns>
    public static AgentConfig WithSileroVoiceActivity(
        this AgentConfig config,
        string modelPath,
        string? model = null,
        string? modelSha256 = null,
        Action<SileroVadOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentException.ThrowIfNullOrWhiteSpace(modelPath);

        var options = new SileroVadOptions
        {
            ModelPath = modelPath,
            ModelSha256 = modelSha256 ?? SileroModelArtifact.OfficialSha256
        };
        configure?.Invoke(options);

        config.SetClientConfig(
            ProviderClientFamily.VoiceActivityDetection,
            new VoiceActivityClientConfig
            {
                Provider = new ProviderReference
                {
                    Key = SileroAudioProvider.Key,
                    Authentication = new AnonymousProviderAuthentication()
                },
                ModelName = model ?? SileroAudioProvider.DefaultModel,
                ProviderConfig = options
            });
        return config;
    }


}

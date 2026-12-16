using HPD.Agent.Providers;

namespace HPD.Agent.Providers.Audio.SmartTurn;

/// <summary>Methods that select this provider for an agent definition and set its provider options.</summary>
/// <remarks>Each method returns a new <see cref="AgentConfig"/> and leaves the one it is called on unchanged.</remarks>
public static class AgentConfigExtensions
{
    /// <summary>Configures Smart Turn as the agent's end-of-turn provider.</summary>
    /// <param name="config">The agent definition.</param>
    /// <param name="modelPath">The path of the ONNX model, or null for the model the package ships.</param>
    /// <param name="model">The model identifier, or the provider default when omitted.</param>
    /// <param name="modelSha256">The expected lowercase SHA-256 digest, or the pinned digest when omitted.</param>
    /// <param name="configure">An optional callback for the other settings.</param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    public static AgentConfig WithSmartTurnEndOfTurn(
        this AgentConfig config,
        string? modelPath = null,
        string? model = null,
        string? modelSha256 = null,
        Action<SmartTurnEndOfTurnOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(config);

        var options = new SmartTurnEndOfTurnOptions { ModelPath = modelPath };
        if (modelSha256 is not null)
            options.ModelSha256 = modelSha256;
        configure?.Invoke(options);

        config = config.WithClientConfig(
            ProviderClientFamily.EndOfTurnDetection,
            new EndOfTurnClientConfig
            {
                Provider = new ProviderReference
                {
                    Key = SmartTurnAudioProvider.Key,
                    Authentication = new AnonymousProviderAuthentication()
                },
                ModelName = model ?? SmartTurnAudioProvider.DefaultModel,
                ProviderConfig = options
            });
        return config;
    }
}

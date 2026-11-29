#pragma warning disable MEAI001 // HPD-Agent intentionally wraps the experimental Microsoft.Extensions.AI audio contracts.
using HPD.Agent.Providers;

namespace HPD.Agent.Providers.Audio.ElevenLabs;

/// <summary>Methods that select this provider for an agent definition and set its provider options.</summary>
/// <remarks>Each method writes the <see cref="AgentConfig"/> it is called on and returns it.</remarks>
public static class AgentConfigExtensions
{
    /// <summary>
    /// Configures ElevenLabs as the speech-to-text provider.
    /// </summary>
    /// <returns>The same definition.</returns>
    public static AgentConfig WithElevenLabsSpeechToText(
        this AgentConfig config,
        string? model = null,
        ProviderAuthentication? authentication = null,
        string? language = null,
        Action<ElevenLabsSttConfig>? configureClient = null,
        Action<ElevenLabsSttOptions>? configureOptions = null)
    {
        ArgumentNullException.ThrowIfNull(config);

        var providerConfig = new ElevenLabsSttConfig();
        configureClient?.Invoke(providerConfig);
        var providerOptions = new ElevenLabsSttOptions();
        configureOptions?.Invoke(providerOptions);

        var clientConfig = new SpeechToTextClientConfig
        {
            Provider = new ProviderReference
            {
                Key = ElevenLabsAudioProvider.Key,
                Authentication = authentication ?? new ApiKeyProviderAuthentication { SecretKey = "elevenlabs:ApiKey" }
            },
            ModelName = model,
            SpeechLanguage = language,
            ProviderConfig = providerConfig,
            ProviderOptions = providerOptions
        };

        config.SetClientConfig(ProviderClientFamily.SpeechToText, clientConfig);
        return config;
    }

    /// <summary>
    /// Configures ElevenLabs as the text-to-speech provider.
    /// </summary>
    /// <returns>The same definition.</returns>
    public static AgentConfig WithElevenLabsTextToSpeech(
        this AgentConfig config,
        string? model = null,
        ProviderAuthentication? authentication = null,
        string? voice = null,
        string? outputFormat = null,
        float? speed = null,
        Action<ElevenLabsTtsConfig>? configureClient = null,
        Action<ElevenLabsTtsOptions>? configureOptions = null)
    {
        ArgumentNullException.ThrowIfNull(config);

        var providerConfig = new ElevenLabsTtsConfig();
        configureClient?.Invoke(providerConfig);
        var providerOptions = new ElevenLabsTtsOptions();
        configureOptions?.Invoke(providerOptions);

        var clientConfig = new TextToSpeechClientConfig
        {
            Provider = new ProviderReference
            {
                Key = ElevenLabsAudioProvider.Key,
                Authentication = authentication ?? new ApiKeyProviderAuthentication { SecretKey = "elevenlabs:ApiKey" }
            },
            ModelName = model,
            VoiceId = voice,
            AudioFormat = outputFormat,
            Speed = speed,
            ProviderConfig = providerConfig,
            ProviderOptions = providerOptions
        };

        config.SetClientConfig(ProviderClientFamily.TextToSpeech, clientConfig);
        return config;
    }
}

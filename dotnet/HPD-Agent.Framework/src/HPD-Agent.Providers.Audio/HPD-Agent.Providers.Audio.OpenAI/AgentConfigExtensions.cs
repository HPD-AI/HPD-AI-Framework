#pragma warning disable MEAI001 // HPD-Agent intentionally wraps the experimental Microsoft.Extensions.AI audio contracts.
using HPD.Agent.Providers;

namespace HPD.Agent.Providers.Audio.OpenAI;

/// <summary>Methods that select this provider for an agent definition and set its provider options.</summary>
/// <remarks>Each method writes the <see cref="AgentConfig"/> it is called on and returns it.</remarks>
public static class AgentConfigExtensions
{
    /// <summary>
    /// Configures OpenAI as the speech-to-text provider.
    /// </summary>
    /// <returns>The same definition.</returns>
    public static AgentConfig WithOpenAISpeechToText(
        this AgentConfig config,
        string? model = null,
        ProviderAuthentication? authentication = null,
        Action<OpenAISttOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(config);

        var clientConfig = new SpeechToTextClientSettings
        {
            Provider = new ProviderReference
            {
                Key = OpenAIAudioProvider.Key,
                Authentication = authentication ?? new ApiKeyProviderAuthentication { SecretKey = "openai:ApiKey" }
            },
            ModelName = model
        };

        if (configure is not null)
        {
            var providerOptions = new OpenAISttOptions();
            configure(providerOptions);
            clientConfig = clientConfig with { ProviderOptions = providerOptions };
        }
        config.SetClientConfig(ProviderClientFamily.SpeechToText, clientConfig);

        return config;
    }

    /// <summary>
    /// Configures OpenAI as the text-to-speech provider.
    /// </summary>
    /// <returns>The same definition.</returns>
    public static AgentConfig WithOpenAITextToSpeech(
        this AgentConfig config,
        string? model = null,
        ProviderAuthentication? authentication = null,
        string? voice = null,
        string? outputFormat = null,
        float? speed = null)
    {
        ArgumentNullException.ThrowIfNull(config);

        var clientConfig = new TextToSpeechClientSettings
        {
            Provider = new ProviderReference
            {
                Key = OpenAIAudioProvider.Key,
                Authentication = authentication ?? new ApiKeyProviderAuthentication { SecretKey = "openai:ApiKey" }
            },
            ModelName = model,
            VoiceId = voice,
            AudioFormat = outputFormat,
            Speed = speed
        };

        config.SetClientConfig(ProviderClientFamily.TextToSpeech, clientConfig);
        return config;
    }

    /// <summary>
    /// Configures OpenAI as the realtime audio provider. This adds the realtime client but does not select the
    /// transport: set <see cref="AgentModelTransportMode.Realtime"/> with <c>WithTransport</c>, on the run, or as the
    /// runtime default for runs to use it.
    /// </summary>
    /// <returns>The same definition.</returns>
    public static AgentConfig WithOpenAIRealtime(
        this AgentConfig config,
        string? model = null,
        ProviderAuthentication? authentication = null,
        Action<OpenAIRealtimeConfig>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(config);

        var providerConfig = new OpenAIRealtimeConfig();
        configure?.Invoke(providerConfig);

        var clientConfig = new RealtimeClientSettings
        {
            Provider = new ProviderReference
            {
                Key = OpenAIAudioProvider.Key,
                Authentication = authentication ?? new ApiKeyProviderAuthentication { SecretKey = "openai:ApiKey" }
            },
            ModelName = model
        };

        clientConfig = clientConfig with { ProviderConfig = providerConfig };
        config.SetClientConfig(ProviderClientFamily.Realtime, clientConfig);

        return config;
    }

    /// <summary>Configures OpenAI speech-to-text with a literal runtime-only API key.</summary>
    public static AgentConfig WithOpenAISpeechToText(this AgentConfig config, string? model, ReadOnlySpan<char> apiKey, Action<OpenAISttOptions>? configure = null) => config.WithOpenAISpeechToText(model, ExplicitApiKeyProviderAuthentication.FromLiteral(apiKey), configure);

    /// <summary>Configures OpenAI text-to-speech with a literal runtime-only API key.</summary>
    public static AgentConfig WithOpenAITextToSpeech(this AgentConfig config, string? model, ReadOnlySpan<char> apiKey, string? voice = null, string? outputFormat = null, float? speed = null) => config.WithOpenAITextToSpeech(model, ExplicitApiKeyProviderAuthentication.FromLiteral(apiKey), voice, outputFormat, speed);

    /// <summary>Configures OpenAI realtime with a literal runtime-only API key.</summary>
    public static AgentConfig WithOpenAIRealtime(this AgentConfig config, string? model, ReadOnlySpan<char> apiKey, Action<OpenAIRealtimeConfig>? configure = null) => config.WithOpenAIRealtime(model, ExplicitApiKeyProviderAuthentication.FromLiteral(apiKey), configure);
}

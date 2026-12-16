#pragma warning disable MEAI001 // HPD-Agent intentionally wraps the experimental Microsoft.Extensions.AI audio contracts.
using HPD.Agent.Providers;

namespace HPD.Agent.Providers.Audio.OpenAI;

/// <summary>Methods that select this provider for an agent definition and set its provider options.</summary>
/// <remarks>Each method returns a new <see cref="AgentConfig"/> and leaves the one it is called on unchanged.</remarks>
public static class AgentConfigExtensions
{
    /// <summary>
    /// Configures OpenAI as the speech-to-text provider.
    /// </summary>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    public static AgentConfig WithOpenAISpeechToText(
        this AgentConfig config,
        string? model = null,
        ProviderAuthentication? authentication = null,
        Action<OpenAISttOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(config);

        var clientConfig = new SpeechToTextClientConfig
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
        config = config.WithClientConfig(ProviderClientFamily.SpeechToText, clientConfig);

        return config;
    }

    /// <summary>
    /// Configures OpenAI as the text-to-speech provider.
    /// </summary>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    public static AgentConfig WithOpenAITextToSpeech(
        this AgentConfig config,
        string? model = null,
        ProviderAuthentication? authentication = null,
        string? voice = null,
        string? outputFormat = null,
        float? speed = null)
    {
        ArgumentNullException.ThrowIfNull(config);

        var clientConfig = new TextToSpeechClientConfig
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

        config = config.WithClientConfig(ProviderClientFamily.TextToSpeech, clientConfig);
        return config;
    }

    /// <summary>
    /// Configures OpenAI as the realtime audio provider. This adds the realtime client but does not select the
    /// transport: set <see cref="AgentModelTransportMode.Realtime"/> with <c>WithTransport</c>, on the run, or as the
    /// runtime default for runs to use it.
    /// </summary>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    public static AgentConfig WithOpenAIRealtime(
        this AgentConfig config,
        string? model = null,
        ProviderAuthentication? authentication = null,
        Action<OpenAIRealtimeConfig>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(config);

        var providerConfig = new OpenAIRealtimeConfig();
        configure?.Invoke(providerConfig);

        var clientConfig = new RealtimeClientConfig
        {
            Provider = new ProviderReference
            {
                Key = OpenAIAudioProvider.Key,
                Authentication = authentication ?? new ApiKeyProviderAuthentication { SecretKey = "openai:ApiKey" }
            },
            ModelName = model
        };

        clientConfig = clientConfig with { ProviderConfig = providerConfig };
        config = config.WithClientConfig(ProviderClientFamily.Realtime, clientConfig);

        return config;
    }

    /// <summary>Configures OpenAI speech-to-text with a literal runtime-only API key.</summary>
    public static AgentConfig WithOpenAISpeechToText(this AgentConfig config, string? model, ReadOnlySpan<char> apiKey, Action<OpenAISttOptions>? configure = null) => config.WithOpenAISpeechToText(model, ExplicitApiKeyProviderAuthentication.FromLiteral(apiKey), configure);

    /// <summary>Configures OpenAI text-to-speech with a literal runtime-only API key.</summary>
    public static AgentConfig WithOpenAITextToSpeech(this AgentConfig config, string? model, ReadOnlySpan<char> apiKey, string? voice = null, string? outputFormat = null, float? speed = null) => config.WithOpenAITextToSpeech(model, ExplicitApiKeyProviderAuthentication.FromLiteral(apiKey), voice, outputFormat, speed);

    /// <summary>Configures OpenAI realtime with a literal runtime-only API key.</summary>
    public static AgentConfig WithOpenAIRealtime(this AgentConfig config, string? model, ReadOnlySpan<char> apiKey, Action<OpenAIRealtimeConfig>? configure = null) => config.WithOpenAIRealtime(model, ExplicitApiKeyProviderAuthentication.FromLiteral(apiKey), configure);
}

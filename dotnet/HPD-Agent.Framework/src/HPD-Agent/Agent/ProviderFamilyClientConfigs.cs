#pragma warning disable MEAI001 // HPD pins Microsoft.Extensions.AI 11.1 while adopting its experimental realtime and media contracts.
using System.Text.Json.Serialization;
using HPD.Agent.Providers;
using Microsoft.Extensions.AI;

namespace HPD.Agent;

/// <summary>Marks provider-specific client-acquisition configuration.</summary>
public interface IProviderConfig;

/// <summary>Marks provider-specific Realtime session options.</summary>
public interface IRealtimeSessionProviderOptions : IProviderConfig;

/// <summary>Marks provider-specific image-generation operation options.</summary>
public interface IImageGenerationProviderOptions : IProviderConfig;

/// <summary>Marks provider-specific embedding-generation operation options.</summary>
public interface IEmbeddingGenerationProviderOptions : IProviderConfig;

/// <summary>Marks provider-specific text-to-speech operation options.</summary>
public interface ITextToSpeechProviderOptions : IProviderConfig;

/// <summary>Marks provider-specific speech-to-text operation options.</summary>
public interface ISpeechToTextProviderOptions : IProviderConfig;

/// <summary>Marks provider-specific hosted-file operation options.</summary>
public interface IHostedFileProviderOptions : IProviderConfig;

/// <summary>Marks provider-specific decision operation options.</summary>
public interface IDecisionProviderOptions : IProviderConfig;

/// <summary>Serializable audio-format defaults for a Realtime session.</summary>
public sealed class RealtimeAudioFormatRunConfig
{
    /// <summary>Gets or sets the media type.</summary>
    public string? MediaType { get; set; }

    /// <summary>Gets or sets the sample rate in hertz.</summary>
    public int? SampleRate { get; set; }
}

/// <summary>Serializable input-transcription defaults for a Realtime session.</summary>
public sealed class RealtimeTranscriptionRunConfig
{
    /// <summary>Gets or sets the transcription model name.</summary>
    public string? ModelName { get; set; }

    /// <summary>Gets or sets the spoken language.</summary>
    public string? SpeechLanguage { get; set; }

    /// <summary>Gets or sets the transcription prompt.</summary>
    public string? Prompt { get; set; }
}

/// <summary>Provider selection and portable defaults for Realtime sessions.</summary>
public sealed class RealtimeClientConfig : ProviderClientConfig
{
    /// <summary>Gets or sets the output audio format.</summary>
    public RealtimeAudioFormatRunConfig? OutputAudioFormat { get; set; }

    /// <summary>Gets or sets the voice.</summary>
    public string? Voice { get; set; }

    /// <summary>Gets or sets the maximum output-token count.</summary>
    public int? MaxOutputTokens { get; set; }

    /// <summary>Gets or sets the requested output modalities.</summary>
    public IReadOnlyList<string>? OutputModalities { get; set; }

    /// <summary>Gets or sets input-transcription defaults.</summary>
    public RealtimeTranscriptionRunConfig? Transcription { get; set; }

    /// <summary>Gets or sets provider-specific session options.</summary>
    [JsonIgnore]
    public IRealtimeSessionProviderOptions? ProviderOptions { get; set; }

    /// <summary>Gets or sets a code-supplied Realtime client used instead of one the provider creates.</summary>
    [ProcessLocal]
    [JsonIgnore]
    public ClientOverride<IRealtimeClient>? Override { get; set; }

    /// <summary>
    /// Gets the code-supplied wrappers applied, in order, to every Realtime client the agent resolves.
    /// The first wrapper is outermost. Read from the agent definition.
    /// </summary>
    [ProcessLocal]
    [JsonIgnore]
    public List<Func<IRealtimeClient, IServiceProvider?, IRealtimeClient>> Middleware { get; set; } = [];
}

/// <summary>Serializable image dimensions.</summary>
public sealed class ImageSizeRunConfig
{
    /// <summary>Gets or sets image width in pixels.</summary>
    public int Width { get; set; }

    /// <summary>Gets or sets image height in pixels.</summary>
    public int Height { get; set; }
}

/// <summary>Provider selection and portable image-generation defaults.</summary>
public sealed class ImageGenerationClientConfig : ProviderClientConfig
{
    /// <summary>Gets or sets the requested image count.</summary>
    public int? Count { get; set; }

    /// <summary>Gets or sets image dimensions.</summary>
    public ImageSizeRunConfig? ImageSize { get; set; }

    /// <summary>Gets or sets the output media type.</summary>
    public string? MediaType { get; set; }

    /// <summary>Gets or sets the streaming image count.</summary>
    public int? StreamingCount { get; set; }

    /// <summary>Gets or sets provider-specific image options.</summary>
    [JsonIgnore]
    public IImageGenerationProviderOptions? ProviderOptions { get; set; }

    /// <summary>Gets or sets a code-supplied image-generation client used instead of one the provider creates.</summary>
    [ProcessLocal]
    [JsonIgnore]
    public ClientOverride<IImageGenerator>? Override { get; set; }

    /// <summary>
    /// Gets the code-supplied wrappers applied, in order, to every image-generation client the agent resolves.
    /// The first wrapper is outermost. Read from the agent definition.
    /// </summary>
    [ProcessLocal]
    [JsonIgnore]
    public List<Func<IImageGenerator, IServiceProvider?, IImageGenerator>> Middleware { get; set; } = [];
}

/// <summary>Provider selection and portable embedding defaults.</summary>
public sealed class EmbeddingsClientConfig : ProviderClientConfig
{
    /// <summary>Gets or sets the requested embedding dimensions.</summary>
    public int? Dimensions { get; set; }

    /// <summary>Gets or sets provider-specific embedding options.</summary>
    [JsonIgnore]
    public IEmbeddingGenerationProviderOptions? ProviderOptions { get; set; }

    /// <summary>Gets or sets a code-supplied embedding client used instead of one the provider creates.</summary>
    [ProcessLocal]
    [JsonIgnore]
    public ClientOverride<IEmbeddingGenerator>? Override { get; set; }

    /// <summary>
    /// Gets the code-supplied wrappers applied, in order, to every embedding client the agent resolves.
    /// The first wrapper is outermost. Read from the agent definition.
    /// </summary>
    [ProcessLocal]
    [JsonIgnore]
    public List<Func<IEmbeddingGenerator, IServiceProvider?, IEmbeddingGenerator>> Middleware { get; set; } = [];
}

/// <summary>Provider selection and portable text-to-speech defaults.</summary>
public sealed class TextToSpeechClientConfig : ProviderClientConfig
{
    /// <summary>Gets or sets the voice identifier.</summary>
    public string? VoiceId { get; set; }

    /// <summary>Gets or sets the language.</summary>
    public string? Language { get; set; }

    /// <summary>Gets or sets the audio format.</summary>
    public string? AudioFormat { get; set; }

    /// <summary>Gets or sets speech speed.</summary>
    public float? Speed { get; set; }

    /// <summary>Gets or sets speech pitch.</summary>
    public float? Pitch { get; set; }

    /// <summary>Gets or sets speech volume.</summary>
    public float? Volume { get; set; }

    /// <summary>Gets or sets provider-specific synthesis options.</summary>
    [JsonIgnore]
    public ITextToSpeechProviderOptions? ProviderOptions { get; set; }

    /// <summary>Gets or sets a code-supplied text-to-speech client used instead of one the provider creates.</summary>
    [ProcessLocal]
    [JsonIgnore]
    public ClientOverride<ITextToSpeechClient>? Override { get; set; }

    /// <summary>
    /// Gets the code-supplied wrappers applied, in order, to every text-to-speech client the agent resolves.
    /// The first wrapper is outermost. Read from the agent definition.
    /// </summary>
    [ProcessLocal]
    [JsonIgnore]
    public List<Func<ITextToSpeechClient, IServiceProvider?, ITextToSpeechClient>> Middleware { get; set; } = [];
}

/// <summary>Provider selection and portable speech-to-text defaults.</summary>
public sealed class SpeechToTextClientConfig : ProviderClientConfig
{
    /// <summary>Gets or sets the spoken language.</summary>
    public string? SpeechLanguage { get; set; }

    /// <summary>Gets or sets the speech sample rate in hertz.</summary>
    public int? SpeechSampleRate { get; set; }

    /// <summary>Gets or sets the output text language.</summary>
    public string? TextLanguage { get; set; }

    /// <summary>Gets or sets provider-specific recognition options.</summary>
    [JsonIgnore]
    public ISpeechToTextProviderOptions? ProviderOptions { get; set; }

    /// <summary>Gets or sets a code-supplied speech-to-text client used instead of one the provider creates.</summary>
    [ProcessLocal]
    [JsonIgnore]
    public ClientOverride<ISpeechToTextClient>? Override { get; set; }

    /// <summary>
    /// Gets the code-supplied wrappers applied, in order, to every speech-to-text client the agent resolves.
    /// The first wrapper is outermost. Read from the agent definition.
    /// </summary>
    [ProcessLocal]
    [JsonIgnore]
    public List<Func<ISpeechToTextClient, IServiceProvider?, ISpeechToTextClient>> Middleware { get; set; } = [];
}

/// <summary>Provider selection and portable hosted-file defaults.</summary>
public sealed class HostedFilesClientConfig : ProviderClientConfig
{
    /// <summary>Gets or sets the hosted-file scope.</summary>
    public string? Scope { get; set; }

    /// <summary>Gets or sets the hosted-file purpose.</summary>
    public string? Purpose { get; set; }

    /// <summary>Gets or sets the list-result limit.</summary>
    public int? Limit { get; set; }

    /// <summary>Gets or sets provider-specific hosted-file options.</summary>
    [JsonIgnore]
    public IHostedFileProviderOptions? ProviderOptions { get; set; }

    /// <summary>Gets or sets a code-supplied hosted-file client used instead of one the provider creates.</summary>
    [ProcessLocal]
    [JsonIgnore]
    public ClientOverride<IHostedFileClient>? Override { get; set; }

    /// <summary>
    /// Gets the code-supplied wrappers applied, in order, to every hosted-file client the agent resolves.
    /// The first wrapper is outermost. Read from the agent definition.
    /// </summary>
    [ProcessLocal]
    [JsonIgnore]
    public List<Func<IHostedFileClient, IServiceProvider?, IHostedFileClient>> Middleware { get; set; } = [];
}

/// <summary>Common provider-family selection consumed by the leaf-owned voice-activity source contract.</summary>
public sealed class VoiceActivityClientConfig : ProviderClientConfig;

/// <summary>Common provider-family selection consumed by semantic end-of-turn detection.</summary>
public sealed class EndOfTurnClientConfig : ProviderClientConfig;

/// <summary>
/// Provider selection for decision clients (<see cref="IDecisionClient"/>): models that answer yes/no, choice and
/// score questions with a probability for each allowed answer. The model comes from <see cref="ProviderClientConfig"/>;
/// decisions have no other portable defaults.
/// </summary>
public sealed class DecisionClientConfig : ProviderClientConfig
{
    /// <summary>Gets or sets provider-specific decision options.</summary>
    [JsonIgnore]
    public IDecisionProviderOptions? ProviderOptions { get; set; }

    /// <summary>Gets or sets a code-supplied decision client used instead of one the provider creates.</summary>
    [ProcessLocal]
    [JsonIgnore]
    public ClientOverride<IDecisionClient>? Override { get; set; }

    /// <summary>
    /// Gets the code-supplied wrappers applied, in order, to every decision client the agent resolves.
    /// The first wrapper is outermost. Read from the agent definition.
    /// </summary>
    [ProcessLocal]
    [JsonIgnore]
    public List<Func<IDecisionClient, IServiceProvider?, IDecisionClient>> Middleware { get; set; } = [];
}

/// <summary>
/// Provider selection for the model catalog a run falls back on (<see cref="IModelCatalogClient"/>), typically
/// <c>modelsdev</c>. A family's own provider is asked about its models first; this catalog answers what it does not.
/// </summary>
public sealed class ModelCatalogClientConfig : ProviderClientConfig
{
    /// <summary>Gets or sets a code-supplied catalog client used instead of one the provider creates.</summary>
    [ProcessLocal]
    [JsonIgnore]
    public ClientOverride<IModelCatalogClient>? Override { get; set; }

    /// <summary>
    /// Gets the code-supplied wrappers applied, in order, to every catalog client the agent resolves.
    /// The first wrapper is outermost. Read from the agent definition.
    /// </summary>
    [ProcessLocal]
    [JsonIgnore]
    public List<Func<IModelCatalogClient, IServiceProvider?, IModelCatalogClient>> Middleware { get; set; } = [];
}

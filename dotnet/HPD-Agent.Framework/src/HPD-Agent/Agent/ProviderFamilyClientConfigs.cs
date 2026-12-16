#pragma warning disable MEAI001 // HPD pins Microsoft.Extensions.AI 11.1 while adopting its experimental realtime and media contracts.
using System.Collections.Immutable;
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
public sealed record RealtimeAudioFormatRunConfig
{
    /// <summary>Gets the media type.</summary>
    public string? MediaType { get; init; }

    /// <summary>Gets the sample rate in hertz.</summary>
    public int? SampleRate { get; init; }
}

/// <summary>Serializable input-transcription defaults for a Realtime session.</summary>
public sealed record RealtimeTranscriptionRunConfig
{
    /// <summary>Gets the transcription model name.</summary>
    public string? ModelName { get; init; }

    /// <summary>Gets the spoken language.</summary>
    public string? SpeechLanguage { get; init; }

    /// <summary>Gets the transcription prompt.</summary>
    public string? Prompt { get; init; }
}

/// <summary>Provider selection and portable defaults for Realtime sessions.</summary>
public sealed record RealtimeClientConfig : ProviderClientConfig
{
    /// <summary>Gets the output audio format.</summary>
    [RunOverridable] public RealtimeAudioFormatRunConfig? OutputAudioFormat { get; init; }

    /// <summary>Gets the voice.</summary>
    [RunOverridable] public string? Voice { get; init; }

    /// <summary>Gets the maximum output-token count.</summary>
    [RunOverridable] public int? MaxOutputTokens { get; init; }

    /// <summary>Gets the requested output modalities.</summary>
    [RunOverridable] public ImmutableArray<string>? OutputModalities { get; init; }

    /// <summary>Gets input-transcription defaults.</summary>
    [RunOverridable] public RealtimeTranscriptionRunConfig? Transcription { get; init; }

    /// <summary>Gets provider-specific session options. A run replaces them as a whole.</summary>
    [RunOverridable, ProviderBound, JsonIgnore]
    public IRealtimeSessionProviderOptions? ProviderOptions { get; init; }

    /// <summary>Gets a code-supplied Realtime client used instead of one the provider creates.</summary>
    [RunOverridable, ProcessLocal, JsonIgnore]
    public ClientOverride<IRealtimeClient>? Override { get; init; }

    /// <summary>
    /// Gets the code-supplied wrappers applied, in order, to every Realtime client the agent resolves.
    /// The first wrapper is outermost. Definition only.
    /// </summary>
    [ProcessLocal, JsonIgnore]
    public ImmutableArray<Func<IRealtimeClient, IServiceProvider?, IRealtimeClient>> Middleware { get; init; } = ImmutableArray<Func<IRealtimeClient, IServiceProvider?, IRealtimeClient>>.Empty;
}

/// <summary>Serializable image dimensions.</summary>
public sealed record ImageSizeRunConfig
{
    /// <summary>Gets image width in pixels.</summary>
    public int Width { get; init; }

    /// <summary>Gets image height in pixels.</summary>
    public int Height { get; init; }
}

/// <summary>Provider selection and portable image-generation defaults.</summary>
public sealed record ImageGenerationClientConfig : ProviderClientConfig
{
    /// <summary>Gets the requested image count.</summary>
    [RunOverridable] public int? Count { get; init; }

    /// <summary>Gets image dimensions.</summary>
    [RunOverridable] public ImageSizeRunConfig? ImageSize { get; init; }

    /// <summary>Gets the output media type.</summary>
    [RunOverridable] public string? MediaType { get; init; }

    /// <summary>Gets the streaming image count.</summary>
    [RunOverridable] public int? StreamingCount { get; init; }

    /// <summary>Gets provider-specific image options. A run replaces them as a whole.</summary>
    [RunOverridable, ProviderBound, JsonIgnore]
    public IImageGenerationProviderOptions? ProviderOptions { get; init; }

    /// <summary>Gets a code-supplied image-generation client used instead of one the provider creates.</summary>
    [RunOverridable, ProcessLocal, JsonIgnore]
    public ClientOverride<IImageGenerator>? Override { get; init; }

    /// <summary>
    /// Gets the code-supplied wrappers applied, in order, to every image-generation client the agent resolves.
    /// The first wrapper is outermost. Definition only.
    /// </summary>
    [ProcessLocal, JsonIgnore]
    public ImmutableArray<Func<IImageGenerator, IServiceProvider?, IImageGenerator>> Middleware { get; init; } = ImmutableArray<Func<IImageGenerator, IServiceProvider?, IImageGenerator>>.Empty;
}

/// <summary>Provider selection and portable embedding defaults.</summary>
public sealed record EmbeddingsClientConfig : ProviderClientConfig
{
    /// <summary>Gets the requested embedding dimensions.</summary>
    [RunOverridable] public int? Dimensions { get; init; }

    /// <summary>Gets provider-specific embedding options. A run replaces them as a whole.</summary>
    [RunOverridable, ProviderBound, JsonIgnore]
    public IEmbeddingGenerationProviderOptions? ProviderOptions { get; init; }

    /// <summary>Gets a code-supplied embedding client used instead of one the provider creates.</summary>
    [RunOverridable, ProcessLocal, JsonIgnore]
    public ClientOverride<IEmbeddingGenerator>? Override { get; init; }

    /// <summary>
    /// Gets the code-supplied wrappers applied, in order, to every embedding client the agent resolves.
    /// The first wrapper is outermost. Definition only.
    /// </summary>
    [ProcessLocal, JsonIgnore]
    public ImmutableArray<Func<IEmbeddingGenerator, IServiceProvider?, IEmbeddingGenerator>> Middleware { get; init; } = ImmutableArray<Func<IEmbeddingGenerator, IServiceProvider?, IEmbeddingGenerator>>.Empty;
}

/// <summary>Provider selection and portable text-to-speech defaults.</summary>
public sealed record TextToSpeechClientConfig : ProviderClientConfig
{
    /// <summary>Gets the voice identifier.</summary>
    [RunOverridable] public string? VoiceId { get; init; }

    /// <summary>Gets the language.</summary>
    [RunOverridable] public string? Language { get; init; }

    /// <summary>Gets the audio format.</summary>
    [RunOverridable] public string? AudioFormat { get; init; }

    /// <summary>Gets speech speed.</summary>
    [RunOverridable] public float? Speed { get; init; }

    /// <summary>Gets speech pitch.</summary>
    [RunOverridable] public float? Pitch { get; init; }

    /// <summary>Gets speech volume.</summary>
    [RunOverridable] public float? Volume { get; init; }

    /// <summary>Gets provider-specific synthesis options. A run replaces them as a whole.</summary>
    [RunOverridable, ProviderBound, JsonIgnore]
    public ITextToSpeechProviderOptions? ProviderOptions { get; init; }

    /// <summary>Gets a code-supplied text-to-speech client used instead of one the provider creates.</summary>
    [RunOverridable, ProcessLocal, JsonIgnore]
    public ClientOverride<ITextToSpeechClient>? Override { get; init; }

    /// <summary>
    /// Gets the code-supplied wrappers applied, in order, to every text-to-speech client the agent resolves.
    /// The first wrapper is outermost. Definition only.
    /// </summary>
    [ProcessLocal, JsonIgnore]
    public ImmutableArray<Func<ITextToSpeechClient, IServiceProvider?, ITextToSpeechClient>> Middleware { get; init; } = ImmutableArray<Func<ITextToSpeechClient, IServiceProvider?, ITextToSpeechClient>>.Empty;
}

/// <summary>Provider selection and portable speech-to-text defaults.</summary>
public sealed record SpeechToTextClientConfig : ProviderClientConfig
{
    /// <summary>Gets the spoken language.</summary>
    [RunOverridable] public string? SpeechLanguage { get; init; }

    /// <summary>Gets the speech sample rate in hertz.</summary>
    [RunOverridable] public int? SpeechSampleRate { get; init; }

    /// <summary>Gets the output text language.</summary>
    [RunOverridable] public string? TextLanguage { get; init; }

    /// <summary>Gets provider-specific recognition options. A run replaces them as a whole.</summary>
    [RunOverridable, ProviderBound, JsonIgnore]
    public ISpeechToTextProviderOptions? ProviderOptions { get; init; }

    /// <summary>Gets a code-supplied speech-to-text client used instead of one the provider creates.</summary>
    [RunOverridable, ProcessLocal, JsonIgnore]
    public ClientOverride<ISpeechToTextClient>? Override { get; init; }

    /// <summary>
    /// Gets the code-supplied wrappers applied, in order, to every speech-to-text client the agent resolves.
    /// The first wrapper is outermost. Definition only.
    /// </summary>
    [ProcessLocal, JsonIgnore]
    public ImmutableArray<Func<ISpeechToTextClient, IServiceProvider?, ISpeechToTextClient>> Middleware { get; init; } = ImmutableArray<Func<ISpeechToTextClient, IServiceProvider?, ISpeechToTextClient>>.Empty;
}

/// <summary>Provider selection and portable hosted-file defaults.</summary>
public sealed record HostedFilesClientConfig : ProviderClientConfig
{
    /// <summary>Gets the hosted-file scope.</summary>
    [RunOverridable] public string? Scope { get; init; }

    /// <summary>Gets the hosted-file purpose.</summary>
    [RunOverridable] public string? Purpose { get; init; }

    /// <summary>Gets the list-result limit.</summary>
    [RunOverridable] public int? Limit { get; init; }

    /// <summary>Gets provider-specific hosted-file options. A run replaces them as a whole.</summary>
    [RunOverridable, ProviderBound, JsonIgnore]
    public IHostedFileProviderOptions? ProviderOptions { get; init; }

    /// <summary>Gets a code-supplied hosted-file client used instead of one the provider creates.</summary>
    [RunOverridable, ProcessLocal, JsonIgnore]
    public ClientOverride<IHostedFileClient>? Override { get; init; }

    /// <summary>
    /// Gets the code-supplied wrappers applied, in order, to every hosted-file client the agent resolves.
    /// The first wrapper is outermost. Definition only.
    /// </summary>
    [ProcessLocal, JsonIgnore]
    public ImmutableArray<Func<IHostedFileClient, IServiceProvider?, IHostedFileClient>> Middleware { get; init; } = ImmutableArray<Func<IHostedFileClient, IServiceProvider?, IHostedFileClient>>.Empty;
}

/// <summary>Common provider-family selection consumed by the leaf-owned voice-activity source contract.</summary>
public sealed record VoiceActivityClientConfig : ProviderClientConfig;

/// <summary>Common provider-family selection consumed by semantic end-of-turn detection.</summary>
public sealed record EndOfTurnClientConfig : ProviderClientConfig;

/// <summary>
/// Provider selection for decision clients (<see cref="IDecisionClient"/>): models that answer yes/no, choice and
/// score questions with a probability for each allowed answer. The model comes from <see cref="ProviderClientConfig"/>;
/// decisions have no other portable defaults.
/// </summary>
public sealed record DecisionClientConfig : ProviderClientConfig
{
    /// <summary>Gets provider-specific decision options. A run replaces them as a whole.</summary>
    [RunOverridable, ProviderBound, JsonIgnore]
    public IDecisionProviderOptions? ProviderOptions { get; init; }

    /// <summary>Gets a code-supplied decision client used instead of one the provider creates.</summary>
    [RunOverridable, ProcessLocal, JsonIgnore]
    public ClientOverride<IDecisionClient>? Override { get; init; }

    /// <summary>
    /// Gets the code-supplied wrappers applied, in order, to every decision client the agent resolves.
    /// The first wrapper is outermost. Definition only.
    /// </summary>
    [ProcessLocal, JsonIgnore]
    public ImmutableArray<Func<IDecisionClient, IServiceProvider?, IDecisionClient>> Middleware { get; init; } = ImmutableArray<Func<IDecisionClient, IServiceProvider?, IDecisionClient>>.Empty;
}

/// <summary>
/// Provider selection for the model catalog a run falls back on (<see cref="IModelCatalogClient"/>), typically
/// <c>modelsdev</c>. A family's own provider is asked about its models first; this catalog answers what it does not.
/// </summary>
public sealed record ModelCatalogClientConfig : ProviderClientConfig
{
    /// <summary>Gets a code-supplied catalog client used instead of one the provider creates.</summary>
    [RunOverridable, ProcessLocal, JsonIgnore]
    public ClientOverride<IModelCatalogClient>? Override { get; init; }

    /// <summary>
    /// Gets the code-supplied wrappers applied, in order, to every catalog client the agent resolves.
    /// The first wrapper is outermost. Definition only.
    /// </summary>
    [ProcessLocal, JsonIgnore]
    public ImmutableArray<Func<IModelCatalogClient, IServiceProvider?, IModelCatalogClient>> Middleware { get; init; } = ImmutableArray<Func<IModelCatalogClient, IServiceProvider?, IModelCatalogClient>>.Empty;
}

// The generated override layers of the client families. The partial declarations only add the shared interface; the members are generated.
/// <summary>The run-time overrides of <see cref="ChatClientConfig"/>.</summary>
public sealed partial record ChatClientConfigOverrides : IProviderClientConfigOverrides
{
    /// <summary>Compiles this layer's request settings into MEAI options over <paramref name="baseOptions"/>; the layer wins.</summary>
    /// <param name="baseOptions">The options the layer is applied to; may be null.</param>
    public Microsoft.Extensions.AI.ChatOptions? MergeWith(Microsoft.Extensions.AI.ChatOptions? baseOptions) =>
        Apply(new ChatClientConfig(), "run.clients.chat").MergeWith(baseOptions);
}
/// <summary>The run-time overrides of <see cref="TextToSpeechClientConfig"/>.</summary>
public sealed partial record TextToSpeechClientConfigOverrides : IProviderClientConfigOverrides;
/// <summary>The run-time overrides of <see cref="SpeechToTextClientConfig"/>.</summary>
public sealed partial record SpeechToTextClientConfigOverrides : IProviderClientConfigOverrides;
/// <summary>The run-time overrides of <see cref="RealtimeClientConfig"/>.</summary>
public sealed partial record RealtimeClientConfigOverrides : IProviderClientConfigOverrides;
/// <summary>The run-time overrides of <see cref="ImageGenerationClientConfig"/>.</summary>
public sealed partial record ImageGenerationClientConfigOverrides : IProviderClientConfigOverrides;
/// <summary>The run-time overrides of <see cref="EmbeddingsClientConfig"/>.</summary>
public sealed partial record EmbeddingsClientConfigOverrides : IProviderClientConfigOverrides;
/// <summary>The run-time overrides of <see cref="HostedFilesClientConfig"/>.</summary>
public sealed partial record HostedFilesClientConfigOverrides : IProviderClientConfigOverrides;
/// <summary>The run-time overrides of <see cref="VoiceActivityClientConfig"/>.</summary>
public sealed partial record VoiceActivityClientConfigOverrides : IProviderClientConfigOverrides;
/// <summary>The run-time overrides of <see cref="EndOfTurnClientConfig"/>.</summary>
public sealed partial record EndOfTurnClientConfigOverrides : IProviderClientConfigOverrides;
/// <summary>The run-time overrides of <see cref="DecisionClientConfig"/>.</summary>
public sealed partial record DecisionClientConfigOverrides : IProviderClientConfigOverrides;
/// <summary>The run-time overrides of <see cref="ModelCatalogClientConfig"/>.</summary>
public sealed partial record ModelCatalogClientConfigOverrides : IProviderClientConfigOverrides;

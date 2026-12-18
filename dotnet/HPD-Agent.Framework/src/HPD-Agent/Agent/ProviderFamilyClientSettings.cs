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

/// <summary>
/// What every client family's settings record shares, so code written once for every family (resolution, snapshots, sub-agent
/// borrowing) can read a family by its enum value without a type switch. A family's record is a sealed <c>[AgentConfig]</c> record, which
/// cannot inherit from a shared base, so each repeats these members and implements this interface; <c>ProviderClientSettings</c> holds the
/// operations that need the concrete type (<c>with</c>).
/// </summary>
public interface IProviderClientSettings
{
    /// <summary>Gets the portable provider/backend/authentication reference.</summary>
    ProviderReference? Provider { get; }

    /// <summary>Gets the portable model name selected for this client family.</summary>
    string? ModelName { get; }

    /// <summary>Gets the optional provider endpoint override used for client construction.</summary>
    string? Endpoint { get; }

    /// <summary>Gets the custom HTTP headers sent with every request to the provider. Authentication headers are rejected.</summary>
    ImmutableDictionary<string, string>? CustomHeaders { get; }

    /// <summary>Gets the strongly typed provider-specific client configuration.</summary>
    IProviderConfig? ProviderConfig { get; }
}

/// <summary>Serializable audio-format defaults for a Realtime session. A run that sets the member replaces it whole.</summary>
[SettingsValue]
[JsonConverter(typeof(SettingsJsonConverter<RealtimeAudioFormatSettings>))]
public sealed partial record RealtimeAudioFormatSettings
{
    /// <summary>Gets the media type.</summary>
    public string? MediaType { get; init; }

    /// <summary>Gets the sample rate in hertz.</summary>
    public int? SampleRate { get; init; }
}

/// <summary>Serializable input-transcription defaults for a Realtime session. A run that sets the member replaces it whole.</summary>
[SettingsValue]
[JsonConverter(typeof(SettingsJsonConverter<RealtimeTranscriptionSettings>))]
public sealed partial record RealtimeTranscriptionSettings
{
    /// <summary>Gets the transcription model name.</summary>
    public string? ModelName { get; init; }

    /// <summary>Gets the spoken language.</summary>
    public string? SpeechLanguage { get; init; }

    /// <summary>Gets the transcription prompt.</summary>
    public string? Prompt { get; init; }
}

/// <summary>Serializable image dimensions. A run that sets the member replaces it whole.</summary>
[SettingsValue]
[JsonConverter(typeof(SettingsJsonConverter<ImageSizeSettings>))]
public sealed partial record ImageSizeSettings
{
    /// <summary>Gets image width in pixels.</summary>
    public int Width { get; init; }

    /// <summary>Gets image height in pixels.</summary>
    public int Height { get; init; }
}

/// <summary>Provider selection and portable defaults for Realtime sessions.</summary>
[AgentConfig(Section = "realtime")]
[JsonConverter(typeof(SettingsJsonConverter<RealtimeClientSettings>))]
public sealed partial record RealtimeClientSettings : IProviderClientSettings, ISettingsLayering<RealtimeClientSettings>
{
    /// <summary>Gets the portable provider/backend/authentication reference. A run that names a provider starts the family fresh.</summary>
    [RunConfig(Combine.Replace)] public partial ProviderReference? Provider { get; init; }

    /// <summary>Gets the portable model name selected for this client family.</summary>
    [RunConfig(Combine.Replace)] public partial string? ModelName { get; init; }

    /// <summary>Gets the optional provider endpoint override used for client construction.</summary>
    [RunConfig(Combine.Replace)] public partial string? Endpoint { get; init; }

    /// <summary>
    /// Gets custom HTTP headers to include in all requests to this provider.
    /// Authentication headers are rejected; use static authentication registration instead.
    /// </summary>
    [RunConfig(Combine.Replace)] public partial ImmutableDictionary<string, string>? CustomHeaders { get; init; }

    /// <summary>Gets the strongly typed provider-specific client configuration. A run replaces it whole; it is bound out of band by the configuration serializer, so it is not part of the wire document.</summary>
    [ProcessLocal(OutOfBand = true), RunConfig(Combine.Replace)] public partial IProviderConfig? ProviderConfig { get; init; }

    /// <summary>Identifies a trusted framework-inherited authentication reference.</summary>
    [ProcessLocal(OutOfBand = true), RunConfig(Combine.Replace)] internal partial bool AuthenticationIsInherited { get; init; }

    /// <summary>Gets the output audio format.</summary>
    [RunConfig(Combine.Replace)] public partial RealtimeAudioFormatSettings? OutputAudioFormat { get; init; }

    /// <summary>Gets the voice.</summary>
    [RunConfig(Combine.Replace)] public partial string? Voice { get; init; }

    /// <summary>Gets the maximum output-token count.</summary>
    [RunConfig(Combine.Replace)] public partial int? MaxOutputTokens { get; init; }

    /// <summary>Gets the requested output modalities.</summary>
    [RunConfig(Combine.Replace)] public partial ImmutableArray<string> OutputModalities { get; init; }

    /// <summary>Gets input-transcription defaults.</summary>
    [RunConfig(Combine.Replace)] public partial RealtimeTranscriptionSettings? Transcription { get; init; }

    /// <summary>Gets provider-specific session options. A run replaces them as a whole; they are bound out of band, so they are not part of the wire document.</summary>
    [ProcessLocal(OutOfBand = true), RunConfig(Combine.Replace)] public partial IRealtimeSessionProviderOptions? ProviderOptions { get; init; }

    /// <summary>Gets a code-supplied Realtime client used instead of one the provider creates.</summary>
    [ProcessLocal, RunConfig(Combine.Replace)] public partial ClientOverride<IRealtimeClient>? Override { get; init; }

    /// <summary>
    /// Gets the code-supplied wrappers applied, in order, to every Realtime client the agent resolves.
    /// The first wrapper is outermost. Definition only: the wrappers shape the client built with the agent, so a run cannot set them.
    /// </summary>
    [ProcessLocal] public partial ImmutableArray<Func<IRealtimeClient, IServiceProvider?, IRealtimeClient>> Middleware { get; init; }

    /// <inheritdoc />
    RealtimeClientSettings? ISettingsLayering<RealtimeClientSettings>.LayerOver(RealtimeClientSettings lower, string path)
        => ProviderClientLayering.Over(lower, this, alsoStartsFresh: Override is not null);
}

/// <summary>Provider selection and portable image-generation defaults.</summary>
[AgentConfig(Section = "imageGeneration")]
[JsonConverter(typeof(SettingsJsonConverter<ImageGenerationClientSettings>))]
public sealed partial record ImageGenerationClientSettings : IProviderClientSettings, ISettingsLayering<ImageGenerationClientSettings>
{
    /// <summary>Gets the portable provider/backend/authentication reference. A run that names a provider starts the family fresh.</summary>
    [RunConfig(Combine.Replace)] public partial ProviderReference? Provider { get; init; }

    /// <summary>Gets the portable model name selected for this client family.</summary>
    [RunConfig(Combine.Replace)] public partial string? ModelName { get; init; }

    /// <summary>Gets the optional provider endpoint override used for client construction.</summary>
    [RunConfig(Combine.Replace)] public partial string? Endpoint { get; init; }

    /// <summary>
    /// Gets custom HTTP headers to include in all requests to this provider.
    /// Authentication headers are rejected; use static authentication registration instead.
    /// </summary>
    [RunConfig(Combine.Replace)] public partial ImmutableDictionary<string, string>? CustomHeaders { get; init; }

    /// <summary>Gets the strongly typed provider-specific client configuration. A run replaces it whole; it is bound out of band by the configuration serializer, so it is not part of the wire document.</summary>
    [ProcessLocal(OutOfBand = true), RunConfig(Combine.Replace)] public partial IProviderConfig? ProviderConfig { get; init; }

    /// <summary>Identifies a trusted framework-inherited authentication reference.</summary>
    [ProcessLocal(OutOfBand = true), RunConfig(Combine.Replace)] internal partial bool AuthenticationIsInherited { get; init; }

    /// <summary>Gets the requested image count.</summary>
    [RunConfig(Combine.Replace)] public partial int? Count { get; init; }

    /// <summary>Gets image dimensions.</summary>
    [RunConfig(Combine.Replace)] public partial ImageSizeSettings? ImageSize { get; init; }

    /// <summary>Gets the output media type.</summary>
    [RunConfig(Combine.Replace)] public partial string? MediaType { get; init; }

    /// <summary>Gets the streaming image count.</summary>
    [RunConfig(Combine.Replace)] public partial int? StreamingCount { get; init; }

    /// <summary>Gets provider-specific image options. A run replaces them as a whole; they are bound out of band, so they are not part of the wire document.</summary>
    [ProcessLocal(OutOfBand = true), RunConfig(Combine.Replace)] public partial IImageGenerationProviderOptions? ProviderOptions { get; init; }

    /// <summary>Gets a code-supplied image-generation client used instead of one the provider creates.</summary>
    [ProcessLocal, RunConfig(Combine.Replace)] public partial ClientOverride<IImageGenerator>? Override { get; init; }

    /// <summary>
    /// Gets the code-supplied wrappers applied, in order, to every image-generation client the agent resolves.
    /// The first wrapper is outermost. Definition only: the wrappers shape the client built with the agent, so a run cannot set them.
    /// </summary>
    [ProcessLocal] public partial ImmutableArray<Func<IImageGenerator, IServiceProvider?, IImageGenerator>> Middleware { get; init; }

    /// <inheritdoc />
    ImageGenerationClientSettings? ISettingsLayering<ImageGenerationClientSettings>.LayerOver(ImageGenerationClientSettings lower, string path)
        => ProviderClientLayering.Over(lower, this, alsoStartsFresh: Override is not null);
}

/// <summary>Provider selection and portable embedding defaults.</summary>
[AgentConfig(Section = "embeddings")]
[JsonConverter(typeof(SettingsJsonConverter<EmbeddingsClientSettings>))]
public sealed partial record EmbeddingsClientSettings : IProviderClientSettings, ISettingsLayering<EmbeddingsClientSettings>
{
    /// <summary>Gets the portable provider/backend/authentication reference. A run that names a provider starts the family fresh.</summary>
    [RunConfig(Combine.Replace)] public partial ProviderReference? Provider { get; init; }

    /// <summary>Gets the portable model name selected for this client family.</summary>
    [RunConfig(Combine.Replace)] public partial string? ModelName { get; init; }

    /// <summary>Gets the optional provider endpoint override used for client construction.</summary>
    [RunConfig(Combine.Replace)] public partial string? Endpoint { get; init; }

    /// <summary>
    /// Gets custom HTTP headers to include in all requests to this provider.
    /// Authentication headers are rejected; use static authentication registration instead.
    /// </summary>
    [RunConfig(Combine.Replace)] public partial ImmutableDictionary<string, string>? CustomHeaders { get; init; }

    /// <summary>Gets the strongly typed provider-specific client configuration. A run replaces it whole; it is bound out of band by the configuration serializer, so it is not part of the wire document.</summary>
    [ProcessLocal(OutOfBand = true), RunConfig(Combine.Replace)] public partial IProviderConfig? ProviderConfig { get; init; }

    /// <summary>Identifies a trusted framework-inherited authentication reference.</summary>
    [ProcessLocal(OutOfBand = true), RunConfig(Combine.Replace)] internal partial bool AuthenticationIsInherited { get; init; }

    /// <summary>Gets the requested embedding dimensions.</summary>
    [RunConfig(Combine.Replace)] public partial int? Dimensions { get; init; }

    /// <summary>Gets provider-specific embedding options. A run replaces them as a whole; they are bound out of band, so they are not part of the wire document.</summary>
    [ProcessLocal(OutOfBand = true), RunConfig(Combine.Replace)] public partial IEmbeddingGenerationProviderOptions? ProviderOptions { get; init; }

    /// <summary>Gets a code-supplied embedding client used instead of one the provider creates.</summary>
    [ProcessLocal, RunConfig(Combine.Replace)] public partial ClientOverride<IEmbeddingGenerator>? Override { get; init; }

    /// <summary>
    /// Gets the code-supplied wrappers applied, in order, to every embedding client the agent resolves.
    /// The first wrapper is outermost. Definition only: the wrappers shape the client built with the agent, so a run cannot set them.
    /// </summary>
    [ProcessLocal] public partial ImmutableArray<Func<IEmbeddingGenerator, IServiceProvider?, IEmbeddingGenerator>> Middleware { get; init; }

    /// <inheritdoc />
    EmbeddingsClientSettings? ISettingsLayering<EmbeddingsClientSettings>.LayerOver(EmbeddingsClientSettings lower, string path)
        => ProviderClientLayering.Over(lower, this, alsoStartsFresh: Override is not null);
}

/// <summary>Provider selection and portable text-to-speech defaults.</summary>
[AgentConfig(Section = "textToSpeech")]
[JsonConverter(typeof(SettingsJsonConverter<TextToSpeechClientSettings>))]
public sealed partial record TextToSpeechClientSettings : IProviderClientSettings, ISettingsLayering<TextToSpeechClientSettings>
{
    /// <summary>Gets the portable provider/backend/authentication reference. A run that names a provider starts the family fresh.</summary>
    [RunConfig(Combine.Replace)] public partial ProviderReference? Provider { get; init; }

    /// <summary>Gets the portable model name selected for this client family.</summary>
    [RunConfig(Combine.Replace)] public partial string? ModelName { get; init; }

    /// <summary>Gets the optional provider endpoint override used for client construction.</summary>
    [RunConfig(Combine.Replace)] public partial string? Endpoint { get; init; }

    /// <summary>
    /// Gets custom HTTP headers to include in all requests to this provider.
    /// Authentication headers are rejected; use static authentication registration instead.
    /// </summary>
    [RunConfig(Combine.Replace)] public partial ImmutableDictionary<string, string>? CustomHeaders { get; init; }

    /// <summary>Gets the strongly typed provider-specific client configuration. A run replaces it whole; it is bound out of band by the configuration serializer, so it is not part of the wire document.</summary>
    [ProcessLocal(OutOfBand = true), RunConfig(Combine.Replace)] public partial IProviderConfig? ProviderConfig { get; init; }

    /// <summary>Identifies a trusted framework-inherited authentication reference.</summary>
    [ProcessLocal(OutOfBand = true), RunConfig(Combine.Replace)] internal partial bool AuthenticationIsInherited { get; init; }

    /// <summary>Gets the voice identifier.</summary>
    [RunConfig(Combine.Replace)] public partial string? VoiceId { get; init; }

    /// <summary>Gets the language.</summary>
    [RunConfig(Combine.Replace)] public partial string? Language { get; init; }

    /// <summary>Gets the audio format.</summary>
    [RunConfig(Combine.Replace)] public partial string? AudioFormat { get; init; }

    /// <summary>Gets speech speed.</summary>
    [RunConfig(Combine.Replace)] public partial float? Speed { get; init; }

    /// <summary>Gets speech pitch.</summary>
    [RunConfig(Combine.Replace)] public partial float? Pitch { get; init; }

    /// <summary>Gets speech volume.</summary>
    [RunConfig(Combine.Replace)] public partial float? Volume { get; init; }

    /// <summary>Gets provider-specific synthesis options. A run replaces them as a whole; they are bound out of band, so they are not part of the wire document.</summary>
    [ProcessLocal(OutOfBand = true), RunConfig(Combine.Replace)] public partial ITextToSpeechProviderOptions? ProviderOptions { get; init; }

    /// <summary>Gets a code-supplied text-to-speech client used instead of one the provider creates.</summary>
    [ProcessLocal, RunConfig(Combine.Replace)] public partial ClientOverride<ITextToSpeechClient>? Override { get; init; }

    /// <summary>
    /// Gets the code-supplied wrappers applied, in order, to every text-to-speech client the agent resolves.
    /// The first wrapper is outermost. Definition only: the wrappers shape the client built with the agent, so a run cannot set them.
    /// </summary>
    [ProcessLocal] public partial ImmutableArray<Func<ITextToSpeechClient, IServiceProvider?, ITextToSpeechClient>> Middleware { get; init; }

    /// <inheritdoc />
    TextToSpeechClientSettings? ISettingsLayering<TextToSpeechClientSettings>.LayerOver(TextToSpeechClientSettings lower, string path)
        => ProviderClientLayering.Over(lower, this, alsoStartsFresh: Override is not null);
}

/// <summary>Provider selection and portable speech-to-text defaults.</summary>
[AgentConfig(Section = "speechToText")]
[JsonConverter(typeof(SettingsJsonConverter<SpeechToTextClientSettings>))]
public sealed partial record SpeechToTextClientSettings : IProviderClientSettings, ISettingsLayering<SpeechToTextClientSettings>
{
    /// <summary>Gets the portable provider/backend/authentication reference. A run that names a provider starts the family fresh.</summary>
    [RunConfig(Combine.Replace)] public partial ProviderReference? Provider { get; init; }

    /// <summary>Gets the portable model name selected for this client family.</summary>
    [RunConfig(Combine.Replace)] public partial string? ModelName { get; init; }

    /// <summary>Gets the optional provider endpoint override used for client construction.</summary>
    [RunConfig(Combine.Replace)] public partial string? Endpoint { get; init; }

    /// <summary>
    /// Gets custom HTTP headers to include in all requests to this provider.
    /// Authentication headers are rejected; use static authentication registration instead.
    /// </summary>
    [RunConfig(Combine.Replace)] public partial ImmutableDictionary<string, string>? CustomHeaders { get; init; }

    /// <summary>Gets the strongly typed provider-specific client configuration. A run replaces it whole; it is bound out of band by the configuration serializer, so it is not part of the wire document.</summary>
    [ProcessLocal(OutOfBand = true), RunConfig(Combine.Replace)] public partial IProviderConfig? ProviderConfig { get; init; }

    /// <summary>Identifies a trusted framework-inherited authentication reference.</summary>
    [ProcessLocal(OutOfBand = true), RunConfig(Combine.Replace)] internal partial bool AuthenticationIsInherited { get; init; }

    /// <summary>Gets the spoken language.</summary>
    [RunConfig(Combine.Replace)] public partial string? SpeechLanguage { get; init; }

    /// <summary>Gets the speech sample rate in hertz.</summary>
    [RunConfig(Combine.Replace)] public partial int? SpeechSampleRate { get; init; }

    /// <summary>Gets the output text language.</summary>
    [RunConfig(Combine.Replace)] public partial string? TextLanguage { get; init; }

    /// <summary>Gets provider-specific recognition options. A run replaces them as a whole; they are bound out of band, so they are not part of the wire document.</summary>
    [ProcessLocal(OutOfBand = true), RunConfig(Combine.Replace)] public partial ISpeechToTextProviderOptions? ProviderOptions { get; init; }

    /// <summary>Gets a code-supplied speech-to-text client used instead of one the provider creates.</summary>
    [ProcessLocal, RunConfig(Combine.Replace)] public partial ClientOverride<ISpeechToTextClient>? Override { get; init; }

    /// <summary>
    /// Gets the code-supplied wrappers applied, in order, to every speech-to-text client the agent resolves.
    /// The first wrapper is outermost. Definition only: the wrappers shape the client built with the agent, so a run cannot set them.
    /// </summary>
    [ProcessLocal] public partial ImmutableArray<Func<ISpeechToTextClient, IServiceProvider?, ISpeechToTextClient>> Middleware { get; init; }

    /// <inheritdoc />
    SpeechToTextClientSettings? ISettingsLayering<SpeechToTextClientSettings>.LayerOver(SpeechToTextClientSettings lower, string path)
        => ProviderClientLayering.Over(lower, this, alsoStartsFresh: Override is not null);
}

/// <summary>Provider selection and portable hosted-file defaults.</summary>
[AgentConfig(Section = "hostedFiles")]
[JsonConverter(typeof(SettingsJsonConverter<HostedFilesClientSettings>))]
public sealed partial record HostedFilesClientSettings : IProviderClientSettings, ISettingsLayering<HostedFilesClientSettings>
{
    /// <summary>Gets the portable provider/backend/authentication reference. A run that names a provider starts the family fresh.</summary>
    [RunConfig(Combine.Replace)] public partial ProviderReference? Provider { get; init; }

    /// <summary>Gets the portable model name selected for this client family.</summary>
    [RunConfig(Combine.Replace)] public partial string? ModelName { get; init; }

    /// <summary>Gets the optional provider endpoint override used for client construction.</summary>
    [RunConfig(Combine.Replace)] public partial string? Endpoint { get; init; }

    /// <summary>
    /// Gets custom HTTP headers to include in all requests to this provider.
    /// Authentication headers are rejected; use static authentication registration instead.
    /// </summary>
    [RunConfig(Combine.Replace)] public partial ImmutableDictionary<string, string>? CustomHeaders { get; init; }

    /// <summary>Gets the strongly typed provider-specific client configuration. A run replaces it whole; it is bound out of band by the configuration serializer, so it is not part of the wire document.</summary>
    [ProcessLocal(OutOfBand = true), RunConfig(Combine.Replace)] public partial IProviderConfig? ProviderConfig { get; init; }

    /// <summary>Identifies a trusted framework-inherited authentication reference.</summary>
    [ProcessLocal(OutOfBand = true), RunConfig(Combine.Replace)] internal partial bool AuthenticationIsInherited { get; init; }

    /// <summary>Gets the hosted-file scope.</summary>
    [RunConfig(Combine.Replace)] public partial string? Scope { get; init; }

    /// <summary>Gets the hosted-file purpose.</summary>
    [RunConfig(Combine.Replace)] public partial string? Purpose { get; init; }

    /// <summary>Gets the list-result limit.</summary>
    [RunConfig(Combine.Replace)] public partial int? Limit { get; init; }

    /// <summary>Gets provider-specific hosted-file options. A run replaces them as a whole; they are bound out of band, so they are not part of the wire document.</summary>
    [ProcessLocal(OutOfBand = true), RunConfig(Combine.Replace)] public partial IHostedFileProviderOptions? ProviderOptions { get; init; }

    /// <summary>Gets a code-supplied hosted-file client used instead of one the provider creates.</summary>
    [ProcessLocal, RunConfig(Combine.Replace)] public partial ClientOverride<IHostedFileClient>? Override { get; init; }

    /// <summary>
    /// Gets the code-supplied wrappers applied, in order, to every hosted-file client the agent resolves.
    /// The first wrapper is outermost. Definition only: the wrappers shape the client built with the agent, so a run cannot set them.
    /// </summary>
    [ProcessLocal] public partial ImmutableArray<Func<IHostedFileClient, IServiceProvider?, IHostedFileClient>> Middleware { get; init; }

    /// <inheritdoc />
    HostedFilesClientSettings? ISettingsLayering<HostedFilesClientSettings>.LayerOver(HostedFilesClientSettings lower, string path)
        => ProviderClientLayering.Over(lower, this, alsoStartsFresh: Override is not null);
}

/// <summary>Common provider-family selection consumed by the leaf-owned voice-activity source contract.</summary>
[AgentConfig(Section = "voiceActivity")]
[JsonConverter(typeof(SettingsJsonConverter<VoiceActivityClientSettings>))]
public sealed partial record VoiceActivityClientSettings : IProviderClientSettings, ISettingsLayering<VoiceActivityClientSettings>
{
    /// <summary>Gets the portable provider/backend/authentication reference. A run that names a provider starts the family fresh.</summary>
    [RunConfig(Combine.Replace)] public partial ProviderReference? Provider { get; init; }

    /// <summary>Gets the portable model name selected for this client family.</summary>
    [RunConfig(Combine.Replace)] public partial string? ModelName { get; init; }

    /// <summary>Gets the optional provider endpoint override used for client construction.</summary>
    [RunConfig(Combine.Replace)] public partial string? Endpoint { get; init; }

    /// <summary>
    /// Gets custom HTTP headers to include in all requests to this provider.
    /// Authentication headers are rejected; use static authentication registration instead.
    /// </summary>
    [RunConfig(Combine.Replace)] public partial ImmutableDictionary<string, string>? CustomHeaders { get; init; }

    /// <summary>Gets the strongly typed provider-specific client configuration. A run replaces it whole; it is bound out of band by the configuration serializer, so it is not part of the wire document.</summary>
    [ProcessLocal(OutOfBand = true), RunConfig(Combine.Replace)] public partial IProviderConfig? ProviderConfig { get; init; }

    /// <summary>Identifies a trusted framework-inherited authentication reference.</summary>
    [ProcessLocal(OutOfBand = true), RunConfig(Combine.Replace)] internal partial bool AuthenticationIsInherited { get; init; }

    /// <inheritdoc />
    VoiceActivityClientSettings? ISettingsLayering<VoiceActivityClientSettings>.LayerOver(VoiceActivityClientSettings lower, string path)
        => ProviderClientLayering.Over(lower, this, alsoStartsFresh: false);
}

/// <summary>Common provider-family selection consumed by semantic end-of-turn detection.</summary>
[AgentConfig(Section = "endOfTurn")]
[JsonConverter(typeof(SettingsJsonConverter<EndOfTurnClientSettings>))]
public sealed partial record EndOfTurnClientSettings : IProviderClientSettings, ISettingsLayering<EndOfTurnClientSettings>
{
    /// <summary>Gets the portable provider/backend/authentication reference. A run that names a provider starts the family fresh.</summary>
    [RunConfig(Combine.Replace)] public partial ProviderReference? Provider { get; init; }

    /// <summary>Gets the portable model name selected for this client family.</summary>
    [RunConfig(Combine.Replace)] public partial string? ModelName { get; init; }

    /// <summary>Gets the optional provider endpoint override used for client construction.</summary>
    [RunConfig(Combine.Replace)] public partial string? Endpoint { get; init; }

    /// <summary>
    /// Gets custom HTTP headers to include in all requests to this provider.
    /// Authentication headers are rejected; use static authentication registration instead.
    /// </summary>
    [RunConfig(Combine.Replace)] public partial ImmutableDictionary<string, string>? CustomHeaders { get; init; }

    /// <summary>Gets the strongly typed provider-specific client configuration. A run replaces it whole; it is bound out of band by the configuration serializer, so it is not part of the wire document.</summary>
    [ProcessLocal(OutOfBand = true), RunConfig(Combine.Replace)] public partial IProviderConfig? ProviderConfig { get; init; }

    /// <summary>Identifies a trusted framework-inherited authentication reference.</summary>
    [ProcessLocal(OutOfBand = true), RunConfig(Combine.Replace)] internal partial bool AuthenticationIsInherited { get; init; }

    /// <inheritdoc />
    EndOfTurnClientSettings? ISettingsLayering<EndOfTurnClientSettings>.LayerOver(EndOfTurnClientSettings lower, string path)
        => ProviderClientLayering.Over(lower, this, alsoStartsFresh: false);
}

/// <summary>Provider selection for decision clients (<see cref="IDecisionClient"/>): models that answer yes/no, choice and
/// score questions with a probability for each allowed answer. The model comes from <see cref="IProviderClientSettings.ModelName"/>;
/// decisions have no other portable defaults.</summary>
[AgentConfig(Section = "decision")]
[JsonConverter(typeof(SettingsJsonConverter<DecisionClientSettings>))]
public sealed partial record DecisionClientSettings : IProviderClientSettings, ISettingsLayering<DecisionClientSettings>
{
    /// <summary>Gets the portable provider/backend/authentication reference. A run that names a provider starts the family fresh.</summary>
    [RunConfig(Combine.Replace)] public partial ProviderReference? Provider { get; init; }

    /// <summary>Gets the portable model name selected for this client family.</summary>
    [RunConfig(Combine.Replace)] public partial string? ModelName { get; init; }

    /// <summary>Gets the optional provider endpoint override used for client construction.</summary>
    [RunConfig(Combine.Replace)] public partial string? Endpoint { get; init; }

    /// <summary>
    /// Gets custom HTTP headers to include in all requests to this provider.
    /// Authentication headers are rejected; use static authentication registration instead.
    /// </summary>
    [RunConfig(Combine.Replace)] public partial ImmutableDictionary<string, string>? CustomHeaders { get; init; }

    /// <summary>Gets the strongly typed provider-specific client configuration. A run replaces it whole; it is bound out of band by the configuration serializer, so it is not part of the wire document.</summary>
    [ProcessLocal(OutOfBand = true), RunConfig(Combine.Replace)] public partial IProviderConfig? ProviderConfig { get; init; }

    /// <summary>Identifies a trusted framework-inherited authentication reference.</summary>
    [ProcessLocal(OutOfBand = true), RunConfig(Combine.Replace)] internal partial bool AuthenticationIsInherited { get; init; }

    /// <summary>Gets provider-specific decision options. A run replaces them as a whole; they are bound out of band, so they are not part of the wire document.</summary>
    [ProcessLocal(OutOfBand = true), RunConfig(Combine.Replace)] public partial IDecisionProviderOptions? ProviderOptions { get; init; }

    /// <summary>Gets a code-supplied decision client used instead of one the provider creates.</summary>
    [ProcessLocal, RunConfig(Combine.Replace)] public partial ClientOverride<IDecisionClient>? Override { get; init; }

    /// <summary>
    /// Gets the code-supplied wrappers applied, in order, to every decision client the agent resolves.
    /// The first wrapper is outermost. Definition only: the wrappers shape the client built with the agent, so a run cannot set them.
    /// </summary>
    [ProcessLocal] public partial ImmutableArray<Func<IDecisionClient, IServiceProvider?, IDecisionClient>> Middleware { get; init; }

    /// <inheritdoc />
    DecisionClientSettings? ISettingsLayering<DecisionClientSettings>.LayerOver(DecisionClientSettings lower, string path)
        => ProviderClientLayering.Over(lower, this, alsoStartsFresh: Override is not null);
}

/// <summary>Provider selection for the model catalog a run falls back on (<see cref="IModelCatalogClient"/>), typically
/// <c>modelsdev</c>. A family's own provider is asked about its models first; this catalog answers what it does not.</summary>
[AgentConfig(Section = "modelCatalog")]
[JsonConverter(typeof(SettingsJsonConverter<ModelCatalogClientSettings>))]
public sealed partial record ModelCatalogClientSettings : IProviderClientSettings, ISettingsLayering<ModelCatalogClientSettings>
{
    /// <summary>Gets the portable provider/backend/authentication reference. A run that names a provider starts the family fresh.</summary>
    [RunConfig(Combine.Replace)] public partial ProviderReference? Provider { get; init; }

    /// <summary>Gets the portable model name selected for this client family.</summary>
    [RunConfig(Combine.Replace)] public partial string? ModelName { get; init; }

    /// <summary>Gets the optional provider endpoint override used for client construction.</summary>
    [RunConfig(Combine.Replace)] public partial string? Endpoint { get; init; }

    /// <summary>
    /// Gets custom HTTP headers to include in all requests to this provider.
    /// Authentication headers are rejected; use static authentication registration instead.
    /// </summary>
    [RunConfig(Combine.Replace)] public partial ImmutableDictionary<string, string>? CustomHeaders { get; init; }

    /// <summary>Gets the strongly typed provider-specific client configuration. A run replaces it whole; it is bound out of band by the configuration serializer, so it is not part of the wire document.</summary>
    [ProcessLocal(OutOfBand = true), RunConfig(Combine.Replace)] public partial IProviderConfig? ProviderConfig { get; init; }

    /// <summary>Identifies a trusted framework-inherited authentication reference.</summary>
    [ProcessLocal(OutOfBand = true), RunConfig(Combine.Replace)] internal partial bool AuthenticationIsInherited { get; init; }

    /// <summary>Gets a code-supplied catalog client used instead of one the provider creates.</summary>
    [ProcessLocal, RunConfig(Combine.Replace)] public partial ClientOverride<IModelCatalogClient>? Override { get; init; }

    /// <summary>
    /// Gets the code-supplied wrappers applied, in order, to every catalog client the agent resolves.
    /// The first wrapper is outermost. Definition only: the wrappers shape the client built with the agent, so a run cannot set them.
    /// </summary>
    [ProcessLocal] public partial ImmutableArray<Func<IModelCatalogClient, IServiceProvider?, IModelCatalogClient>> Middleware { get; init; }

    /// <inheritdoc />
    ModelCatalogClientSettings? ISettingsLayering<ModelCatalogClientSettings>.LayerOver(ModelCatalogClientSettings lower, string path)
        => ProviderClientLayering.Over(lower, this, alsoStartsFresh: Override is not null);
}

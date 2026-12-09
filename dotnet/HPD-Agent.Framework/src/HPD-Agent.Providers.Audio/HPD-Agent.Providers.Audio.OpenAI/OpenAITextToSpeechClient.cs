// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

using System.ClientModel;
using System.ClientModel.Primitives;
using System.Runtime.CompilerServices;
using System.Text.Json;
using HPD.Agent.Voice.Providers;
using HPD.Agent.Audio.Output;
using HPD.Agent.ErrorHandling;
using Microsoft.Extensions.AI;
using OpenAI.Audio;

namespace HPD.Agent.Providers.Audio.OpenAI;

#pragma warning disable MEAI001
#pragma warning disable OPENAI001

public sealed class OpenAITextToSpeechClient : ITextToSpeechClient, ISpeechConnectionWarmup
{
    private readonly AudioClient _audioClient;
    private readonly string _defaultModelId;
    private readonly string _defaultVoiceId;
    private readonly string _defaultOutputFormat;
    private bool _disposed;

    public OpenAITextToSpeechClient(
        AudioClient audioClient,
        string defaultModelId,
        string defaultVoiceId,
        string defaultOutputFormat)
    {
        _audioClient = audioClient ?? throw new ArgumentNullException(nameof(audioClient));
        _defaultModelId = defaultModelId;
        _defaultVoiceId = defaultVoiceId;
        _defaultOutputFormat = defaultOutputFormat;
    }

    public async Task<TextToSpeechResponse> GetAudioAsync(
        string text,
        TextToSpeechOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(text);

        var voiceId = FirstNonWhiteSpace(options?.VoiceId, _defaultVoiceId)!;
        var outputFormat = FirstNonWhiteSpace(options?.AudioFormat, _defaultOutputFormat)!;
        var speechOptions = CreateSpeechOptions(options, outputFormat);
        BinaryData audioData = await _audioClient.GenerateSpeechAsync(
            text,
            ResolveVoice(voiceId),
            speechOptions,
            cancellationToken).ConfigureAwait(false);

        return new TextToSpeechResponse([new DataContent(audioData.ToArray(), ToContentType(outputFormat))])
        {
            ModelId = FirstNonWhiteSpace(options?.ModelId, _defaultModelId),
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                ["voiceId"] = voiceId,
                ["outputFormat"] = outputFormat
            }
        };
    }

    /// <summary>
    /// Streams the audio as OpenAI sends it: <c>/v1/audio/speech</c> answers with the audio in chunks (chunked transfer),
    /// for every speech model, so playback can start at the first bytes instead of after the whole synthesis. Each update
    /// holds the bytes read so far that were not yet given (raw for <c>pcm</c>, 24 kHz 16-bit mono). OpenAI's
    /// <c>stream_format: sse</c> is not used: <c>tts-1</c> and <c>tts-1-hd</c> refuse it.
    /// </summary>
    public async IAsyncEnumerable<TextToSpeechResponseUpdate> GetStreamingAudioAsync(
        string text,
        TextToSpeechOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(text);

        var voiceId = FirstNonWhiteSpace(options?.VoiceId, _defaultVoiceId)!;
        var outputFormat = FirstNonWhiteSpace(options?.AudioFormat, _defaultOutputFormat)!;
        var contentType = ToContentType(outputFormat);
        var modelId = FirstNonWhiteSpace(_audioClient.Model, _defaultModelId);
        var body = SpeechRequestBody(modelId, text, ResolveVoice(voiceId).ToString(), ResolveFormat(outputFormat).ToString(), options?.Speed);

        ClientResult result = await _audioClient.GenerateSpeechAsync(
                BinaryContent.Create(BinaryData.FromBytes(body)),
                new RequestOptions { BufferResponse = false, CancellationToken = cancellationToken })
            .ConfigureAwait(false);
        using var response = result.GetRawResponse();
        var stream = response.ContentStream
            ?? throw new InvalidOperationException("OpenAI returned no speech audio.");
        var properties = new AdditionalPropertiesDictionary
        {
            ["voiceId"] = voiceId,
            ["outputFormat"] = outputFormat
        };
        var buffer = new byte[StreamReadBytes];
        while (true)
        {
            var read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0)
                break;
            yield return new TextToSpeechResponseUpdate([new DataContent(buffer.AsSpan(0, read).ToArray(), contentType)])
            {
                Kind = TextToSpeechResponseUpdateKind.AudioUpdating,
                ModelId = modelId,
                AdditionalProperties = properties
            };
        }
    }

    /// <summary>
    /// Opens the connection <c>/v1/audio/speech</c> requests use, through the client's own pipeline (the same connection
    /// pool and keep-alive): a request to the API root, which OpenAI answers at once and which costs nothing, as LiveKit's
    /// OpenAI plugin prewarms. Failures are ignored.
    /// </summary>
    public async ValueTask WarmUpAsync(CancellationToken cancellationToken)
    {
        if (_disposed)
            return;
        try
        {
            var message = _audioClient.Pipeline.CreateMessage();
            message.Request.Method = "GET";
            message.Request.Uri = _audioClient.Endpoint;
            message.BufferResponse = true;
            message.Apply(new RequestOptions { CancellationToken = cancellationToken, ErrorOptions = ClientErrorBehaviors.NoThrow });
            await _audioClient.Pipeline.SendAsync(message).ConfigureAwait(false);
            message.Response?.Dispose();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // A warm-up that fails changes nothing: the next request connects as usual.
        }
    }

    // About 100 ms of 24 kHz 16-bit mono PCM per read at most; a read returns what has arrived.
    private const int StreamReadBytes = 4800;

    private static byte[] SpeechRequestBody(string? model, string text, string voice, string format, float? speed)
    {
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            if (!string.IsNullOrWhiteSpace(model))
                json.WriteString("model", model);
            json.WriteString("input", text);
            json.WriteString("voice", voice);
            json.WriteString("response_format", format);
            if (speed is { } value)
                json.WriteNumber("speed", value);
            json.WriteEndObject();
        }
        return buffer.ToArray();
    }

    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        if (serviceType == typeof(IProviderErrorHandler))
            return new OpenAIAudioErrorHandler();

        if (serviceType == typeof(AudioClient))
            return _audioClient;

        if (serviceType == typeof(ISpeechConnectionWarmup))
            return this;

        if (serviceType == typeof(TextToSpeechClientMetadata))
            return new TextToSpeechClientMetadata(
                OpenAIAudioProvider.Key,
                new Uri("https://platform.openai.com/docs/guides/audio"),
                _defaultModelId);

        if (serviceType == typeof(TextToSpeechCapabilityProfile))
            return new TextToSpeechCapabilityProfile
            {
                SupportsCompletedTextSynthesis = true,
                // /v1/audio/speech streams its body (chunked) for every model: GetStreamingAudioAsync reads it as it comes.
                SupportsCompletedTextAudioStreaming = true,
                SupportsPushTextAudioStreaming = false,
                SupportsAlignment = false,
                SupportsCancellationBeforeAudio = true,
                SupportsCancellationAfterAudio = true,
                PreferredStreamingFormats = ["pcm"]
            };

        return null;
    }

    public void Dispose()
    {
        _disposed = true;
    }

    private SpeechGenerationOptions CreateSpeechOptions(
        TextToSpeechOptions? options,
        string outputFormat)
    {
        var speechOptions = new SpeechGenerationOptions
        {
            ResponseFormat = ResolveFormat(outputFormat)
        };

        var speed = options?.Speed;
        if (speed.HasValue)
        {
            speechOptions.SpeedRatio = speed.Value;
        }

        return speechOptions;
    }

    private static GeneratedSpeechVoice ResolveVoice(string voiceName) =>
        voiceName.ToLowerInvariant() switch
        {
            "alloy" => GeneratedSpeechVoice.Alloy,
            "ash" => GeneratedSpeechVoice.Ash,
            "coral" => GeneratedSpeechVoice.Coral,
            "echo" => GeneratedSpeechVoice.Echo,
            "fable" => GeneratedSpeechVoice.Fable,
            "onyx" => GeneratedSpeechVoice.Onyx,
            "nova" => GeneratedSpeechVoice.Nova,
            "sage" => GeneratedSpeechVoice.Sage,
            "shimmer" => GeneratedSpeechVoice.Shimmer,
            _ => GeneratedSpeechVoice.Nova
        };

    private static GeneratedSpeechFormat ResolveFormat(string outputFormat) =>
        outputFormat.ToLowerInvariant() switch
        {
            "mp3" or "audio/mpeg" => GeneratedSpeechFormat.Mp3,
            "opus" or "audio/opus" => GeneratedSpeechFormat.Opus,
            "aac" or "audio/aac" => GeneratedSpeechFormat.Aac,
            "flac" or "audio/flac" => GeneratedSpeechFormat.Flac,
            "wav" or "audio/wav" => GeneratedSpeechFormat.Wav,
            "pcm" or "audio/pcm" => GeneratedSpeechFormat.Pcm,
            _ => GeneratedSpeechFormat.Mp3
        };

    private static string ToContentType(string outputFormat) =>
        outputFormat.ToLowerInvariant() switch
        {
            "mp3" or "audio/mpeg" => "audio/mpeg",
            "opus" or "audio/opus" => "audio/opus",
            "aac" or "audio/aac" => "audio/aac",
            "flac" or "audio/flac" => "audio/flac",
            "wav" or "audio/wav" => "audio/wav",
            "pcm" or "audio/pcm" => "audio/pcm",
            var value when value.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) => value,
            _ => "audio/mpeg"
        };

    private static string? FirstNonWhiteSpace(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }

        return null;
    }
}

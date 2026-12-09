#pragma warning disable MEAI001 // Microsoft.Extensions.AI text-to-speech contracts are experimental.
using System.Runtime.CompilerServices;
using HPD.Agent.Audio.Output;
using HPD.Agent.ErrorHandling;
using HPD.Agent.Voice.Providers;
using HPD.Audio.Primitives;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Pipe = System.Threading.Channels;

namespace HPD.Agent.Voice.Pipeline.Outbound;

/// <summary>How a <see cref="TextToSpeechSynthesizer"/> reaches its provider.</summary>
internal enum SpeechSynthesisPath
{
    /// <summary>One push-text stream per message (<see cref="IPushTextToSpeechStreamFactory"/>): pieces are pushed as they come.</summary>
    PushText,

    /// <summary>One streamed synthesis per piece (<c>GetStreamingAudioAsync</c>).</summary>
    CompletedTextStreaming,

    /// <summary>One whole synthesis per piece (<c>GetAudioAsync</c>).</summary>
    CompletedText
}

/// <summary>
/// The call's text-to-speech over the agent's <see cref="ITextToSpeechClient"/>, picked from its
/// <see cref="TextToSpeechCapabilityProfile"/> (a client without one is treated as the profile's defaults):
/// a push-text stream per message when it supports push-text streaming and gives a factory, else streamed synthesis per
/// piece when it supports completed-text streaming, else whole synthesis per piece. A push-text stream that fails, or ends
/// without audio, before any audio came falls back to whole synthesis of the message's pieces (final-text fallback).
/// </summary>
/// <remarks>
/// Audio is decoded and resampled to PCM16 mono at <see cref="SampleRate"/>: the output format's rate when a call plays
/// it, else the closest rate a call plays. The output format is the one configured
/// (<see cref="TextToSpeechClientConfig.AudioFormat"/>), else the first playable of the profile's
/// <see cref="TextToSpeechCapabilityProfile.PreferredStreamingFormats"/>, else a PCM format for the providers known here
/// (OpenAI <c>pcm</c>, ElevenLabs <c>pcm_24000</c>), else the provider's default, checked when audio arrives.
/// A configured format a call cannot play (MP3, Opus, AAC, FLAC) fails <see cref="Create"/>.
/// Cancelling a message cancels the provider stream (<see cref="IPushTextToSpeechStream.CancelAsync"/>) only when the
/// profile says it can be cancelled at that point (before or after audio); otherwise the stream is dropped and disposed.
/// </remarks>
internal sealed class TextToSpeechSynthesizer : ISpeechSynthesizer
{
    private readonly ITextToSpeechClient _client;
    private readonly TextToSpeechCapabilityProfile _profile;
    private readonly IPushTextToSpeechStreamFactory? _push;
    private readonly TextToSpeechOptions _options;
    private readonly SpeechAudioFormat? _format;
    private readonly string _callId;
    private readonly string _providerKey;
    private readonly TextToSpeechPacingOptions _pacing;
    private readonly ILogger _logger;

    private TextToSpeechSynthesizer(
        ITextToSpeechClient client,
        TextToSpeechCapabilityProfile profile,
        IPushTextToSpeechStreamFactory? push,
        TextToSpeechOptions options,
        SpeechAudioFormat? format,
        int sampleRate,
        string callId,
        string providerKey,
        TextToSpeechPacingOptions pacing,
        ILogger logger)
    {
        _client = client;
        _profile = profile;
        _push = push;
        _options = options;
        _format = format;
        SampleRate = sampleRate;
        _callId = callId;
        _providerKey = providerKey;
        _pacing = pacing;
        _logger = logger;
        Path = push is not null
            ? SpeechSynthesisPath.PushText
            : profile.SupportsCompletedTextAudioStreaming ? SpeechSynthesisPath.CompletedTextStreaming : SpeechSynthesisPath.CompletedText;
    }

    public int SampleRate { get; }

    public SpeechSynthesisPath Path { get; }

    /// <summary>The output format asked of the provider, or null for its default.</summary>
    public string? OutputFormat => _options.AudioFormat;

    /// <summary>Builds the call's synthesizer and checks that a call can play the provider's output format.</summary>
    /// <param name="client">The agent's text-to-speech client.</param>
    /// <param name="config">The agent's <see cref="AgentClientsConfig.TextToSpeech"/>: model, voice, language, format, speed.</param>
    /// <param name="output">How reply text is cut, for the push-text pacing.</param>
    /// <param name="callId">The call.</param>
    /// <param name="logger">Logs fallbacks.</param>
    /// <exception cref="SpeechAudioFormatException">The output format cannot be played on a call.</exception>
    public static TextToSpeechSynthesizer Create(
        ITextToSpeechClient client,
        TextToSpeechClientConfig? config,
        VoiceOutputConfig output,
        string callId,
        ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(output);
        var profile = client.GetService(typeof(TextToSpeechCapabilityProfile)) as TextToSpeechCapabilityProfile
            ?? new TextToSpeechCapabilityProfile();
        var push = profile.SupportsPushTextAudioStreaming
            ? client.GetService(typeof(IPushTextToSpeechStreamFactory)) as IPushTextToSpeechStreamFactory
            : null;
        var metadata = client.GetService(typeof(TextToSpeechClientMetadata)) as TextToSpeechClientMetadata;
        var provider = (metadata?.ProviderName ?? config?.Provider?.Key ?? "unknown").ToLowerInvariant();

        var configured = config?.AudioFormat;
        string? requested;
        SpeechAudioFormat? format;
        if (!string.IsNullOrWhiteSpace(configured))
        {
            requested = configured;
            format = SpeechAudioFormat.Parse(configured, DefaultPcmRate(provider));
            if (format is { IsPlayable: false })
                throw new SpeechAudioFormatException(
                    $"Call {callId}: the text-to-speech output format '{configured}' ({provider}) cannot be played on a " +
                    "call. Calls play PCM16, WAV, μ-law or A-law audio: set Clients.TextToSpeech.AudioFormat to one, such " +
                    "as 'pcm' (OpenAI) or 'pcm_24000' (ElevenLabs).");
        }
        else
        {
            requested = profile.PreferredStreamingFormats.FirstOrDefault(
                    name => SpeechAudioFormat.Parse(name, DefaultPcmRate(provider)) is { IsPlayable: true })
                ?? provider switch
                {
                    "openai" => "pcm",
                    "elevenlabs" => "pcm_24000",
                    _ => null
                };
            format = SpeechAudioFormat.Parse(requested, DefaultPcmRate(provider));
        }

        var rate = format?.SampleRate is { } known ? SpeechAudioFormat.NearestPlayableRate(known) : 24000;
        var options = new TextToSpeechOptions
        {
            ModelId = config?.ModelName,
            VoiceId = config?.VoiceId,
            Language = config?.Language,
            AudioFormat = requested,
            Speed = config?.Speed,
            Pitch = config?.Pitch,
            Volume = config?.Volume
        };
        var pacing = new TextToSpeechPacingOptions
        {
            Mode = output.Chunking == VoiceTextChunking.Phrase ? TextToSpeechPacingMode.Phrase : TextToSpeechPacingMode.Sentence,
            First = new TextToSpeechFirstSegmentOptions
            {
                // Pieces come cut at their end marks, with no minimum (D20 (d)).
                MinCharacters = 1,
                MaxCharacters = output.MaxChunkCharacters
            },
            Continuation = new TextToSpeechContinuationOptions
            {
                MaxCharacters = output.MaxChunkCharacters,
                AllowPhraseBoundaries = output.Chunking == VoiceTextChunking.Phrase
            },
            // The pieces pushed are already stripped.
            Filtering = new TextToSpeechFilteringOptions { Enabled = false }
        };
        return new TextToSpeechSynthesizer(
            client, profile, push, options, format, rate, callId, provider, pacing, logger ?? NullLogger.Instance);
    }

    // What a bare "pcm" means per provider.
    private static int? DefaultPcmRate(string provider) => provider switch
    {
        "openai" => 24000,
        "elevenlabs" => 16000,
        _ => null
    };

    public IAsyncEnumerable<SpeechAudio> SynthesizeAsync(
        string messageId,
        IAsyncEnumerable<SpeechChunk> chunks,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(chunks);
        return Path == SpeechSynthesisPath.PushText
            ? PushTextAsync(messageId, chunks, cancellationToken)
            : CompletedAsync(new Pieces(chunks, cancellationToken), cancellationToken);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    public async ValueTask WarmUpAsync(CancellationToken cancellationToken)
    {
        if (_client.GetService(typeof(ISpeechConnectionWarmup)) is not ISpeechConnectionWarmup warmup)
            return;
        try
        {
            await warmup.WarmUpAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogDebug(exception, "Call {CallId}: warming the text-to-speech connection failed.", _callId);
        }
    }

    // Per-piece synthesis with lookahead 1 (decision D20 (e)): while piece N's audio is read (played), piece N+1 is
    // already being synthesized into a buffer of its own. Audio comes out strictly in piece order. Ending the enumeration,
    // or cancelling it, cancels every piece in flight.
    private async IAsyncEnumerable<SpeechAudio> CompletedAsync(
        Pieces pieces,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var run = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var slots = new SemaphoreSlim(Lookahead + 1, Lookahead + 1);
        var started = Pipe.Channel.CreateUnbounded<Pipe.ChannelReader<SpeechAudio>>(
            new Pipe.UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
        var inFlight = new List<Task>();
        var producing = ProduceAsync();

        async Task ProduceAsync()
        {
            try
            {
                while (true)
                {
                    await slots.WaitAsync(run.Token).ConfigureAwait(false);
                    if (await pieces.NextAsync(run.Token).ConfigureAwait(false) is not { } chunk)
                        break;
                    var audio = Pipe.Channel.CreateUnbounded<SpeechAudio>(
                        new Pipe.UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
                    lock (inFlight)
                        inFlight.Add(SynthesizeIntoAsync(chunk, audio.Writer, run.Token));
                    started.Writer.TryWrite(audio.Reader);
                }
                started.Writer.TryComplete();
            }
            catch (OperationCanceledException) when (run.IsCancellationRequested)
            {
                started.Writer.TryComplete();
            }
            catch (Exception exception)
            {
                started.Writer.TryComplete(exception);
            }
        }

        try
        {
            while (await started.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (!started.Reader.TryRead(out var piece))
                    continue;
                while (await piece.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    while (piece.TryRead(out var audio))
                        yield return audio;
                }
                slots.Release();
            }
        }
        finally
        {
            await run.CancelAsync().ConfigureAwait(false);
            await QuietlyAsync(() => new ValueTask(producing)).ConfigureAwait(false);
            Task[] pending;
            lock (inFlight)
                pending = [.. inFlight];
            foreach (var task in pending)
                await QuietlyAsync(() => new ValueTask(task)).ConfigureAwait(false);
            await pieces.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public ProviderErrorInfo DescribeFailure(Exception exception) =>
        SpeechFailures.Describe(
            exception,
            _client.GetService(typeof(IProviderErrorHandler)) as IProviderErrorHandler,
            SpeechFailures.SynthesisFailed);

    /// <summary>How many pieces past the one playing are synthesized ahead.</summary>
    internal const int Lookahead = 1;

    // One piece's audio into its own buffer; a failure completes the buffer with it, so the reader sees it in order.
    private async Task SynthesizeIntoAsync(SpeechChunk chunk, Pipe.ChannelWriter<SpeechAudio> writer, CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var audio in SynthesizePieceAsync(chunk, cancellationToken).ConfigureAwait(false))
                writer.TryWrite(audio);
            writer.TryComplete();
        }
        catch (Exception exception)
        {
            writer.TryComplete(exception);
        }
    }

    private async IAsyncEnumerable<SpeechAudio> SynthesizePieceAsync(
        SpeechChunk chunk,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var decoder = new SpeechAudioDecoder(_format, SampleRate);
        var any = false;
        if (Path == SpeechSynthesisPath.CompletedTextStreaming)
        {
            var updates = _client.GetStreamingAudioAsync(chunk.Text, _options, cancellationToken).GetAsyncEnumerator(cancellationToken);
            Exception? failure = null;
            try
            {
                while (true)
                {
                    try
                    {
                        if (!await updates.MoveNextAsync().ConfigureAwait(false))
                            break;
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException && !any && _profile.SupportsCompletedTextSynthesis)
                    {
                        failure = exception;
                        break;
                    }
                    foreach (var frame in Decode(decoder, updates.Current.Contents))
                    {
                        any = true;
                        yield return new SpeechAudio(frame, chunk.Index, chunk.Index);
                    }
                }
            }
            finally
            {
                await updates.DisposeAsync().ConfigureAwait(false);
            }

            if (failure is null)
            {
                foreach (var frame in decoder.Flush())
                    yield return new SpeechAudio(frame, chunk.Index, chunk.Index);
                yield break;
            }

            _logger.LogWarning(failure,
                "Call {CallId}: streamed text-to-speech failed before audio; synthesizing the piece whole.", _callId);
            decoder = new SpeechAudioDecoder(_format, SampleRate);
        }

        var response = await _client.GetAudioAsync(chunk.Text, _options, cancellationToken).ConfigureAwait(false);
        foreach (var frame in Decode(decoder, response.Contents))
            yield return new SpeechAudio(frame, chunk.Index, chunk.Index);
        foreach (var frame in decoder.Flush())
            yield return new SpeechAudio(frame, chunk.Index, chunk.Index);
    }

    private static IEnumerable<AudioFrame> Decode(SpeechAudioDecoder decoder, IList<AIContent> contents)
    {
        foreach (var content in contents)
        {
            if (content is DataContent data && !data.Data.IsEmpty)
            {
                foreach (var frame in decoder.Decode(data.Data.Span, data.MediaType))
                    yield return frame;
            }
        }
    }

    private async IAsyncEnumerable<SpeechAudio> PushTextAsync(
        string messageId,
        IAsyncEnumerable<SpeechChunk> chunks,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var pieces = new Pieces(chunks, cancellationToken);
        IPushTextToSpeechStream? stream = null;
        try
        {
            stream = await _push!.OpenStreamAsync(
                new PushTextToSpeechStreamRequest
                {
                    SessionId = new AudioSessionId(_callId),
                    OutputFlowId = new OutputFlowId(_callId + ":" + messageId),
                    ResponseId = new ResponseId(messageId),
                    ProviderKey = _providerKey,
                    ModelId = _options.ModelId,
                    VoiceId = _options.VoiceId,
                    Language = _options.Language,
                    OutputFormat = _options.AudioFormat,
                    Speed = _options.Speed,
                    PacingOptions = _pacing
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException && _profile.SupportsCompletedTextSynthesis)
        {
            _logger.LogWarning(exception,
                "Call {CallId}: opening the push-text speech stream failed; synthesizing message {MessageId} piece by piece.",
                _callId, messageId);
        }

        if (stream is null)
        {
            await foreach (var audio in CompletedFallbackAsync(pieces, cancellationToken).ConfigureAwait(false))
                yield return audio;
            yield break;
        }

        using var run = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var output = Pipe.Channel.CreateUnbounded<SpeechAudio>(new Pipe.UnboundedChannelOptions { SingleReader = true });
        var lastPushed = -1;
        var audioStarted = false;
        var pushing = PushOrFailAsync();
        async Task PushOrFailAsync()
        {
            try
            {
                await PushAsync(stream, messageId, pieces, index => Volatile.Write(ref lastPushed, index), run.Token).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // The audio side stops on a push failure too.
                output.Writer.TryComplete(exception);
                throw;
            }
        }
        var reading = ReadAsync(stream, output.Writer, () => Volatile.Read(ref lastPushed), run.Token);
        Exception? failure = null;
        var finished = false;
        try
        {
            while (true)
            {
                SpeechAudio audio;
                try
                {
                    if (!await output.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
                        break;
                    if (!output.Reader.TryRead(out audio))
                        continue;
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    failure = exception;
                    break;
                }
                audioStarted = true;
                yield return audio;
            }

            // The audio ended: the push side's own failure counts too.
            if (failure is null)
            {
                try
                {
                    await pushing.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    failure = exception;
                }
            }
            finished = failure is null && audioStarted;
        }
        finally
        {
            await run.CancelAsync().ConfigureAwait(false);
            if (!finished)
            {
                var cancellable = audioStarted ? _profile.SupportsCancellationAfterAudio : _profile.SupportsCancellationBeforeAudio;
                if (cancellable)
                    await QuietlyAsync(() => stream.CancelAsync(CancellationToken.None)).ConfigureAwait(false);
            }
            await QuietlyAsync(() => new ValueTask(pushing)).ConfigureAwait(false);
            await QuietlyAsync(() => new ValueTask(reading)).ConfigureAwait(false);
            await QuietlyAsync(() => stream.DisposeAsync()).ConfigureAwait(false);
        }

        if (finished)
        {
            await pieces.DisposeAsync().ConfigureAwait(false);
            yield break;
        }
        cancellationToken.ThrowIfCancellationRequested();

        if (audioStarted || !_profile.SupportsCompletedTextSynthesis)
        {
            await pieces.DisposeAsync().ConfigureAwait(false);
            throw failure ?? new InvalidOperationException("The push-text speech stream ended without audio.");
        }

        _logger.LogWarning(failure,
            "Call {CallId}: the push-text speech stream {Outcome} before any audio; synthesizing message {MessageId} piece by piece.",
            _callId, failure is null ? "ended" : "failed", messageId);
        await foreach (var audio in CompletedFallbackAsync(pieces, cancellationToken).ConfigureAwait(false))
            yield return audio;
    }

    // Final-text fallback: whole synthesis of the pieces already pushed, then of the rest.
    private IAsyncEnumerable<SpeechAudio> CompletedFallbackAsync(Pieces pieces, CancellationToken cancellationToken)
    {
        var fallback = new TextToSpeechSynthesizer(
            _client, _profile with { SupportsCompletedTextAudioStreaming = false }, null, _options, _format, SampleRate,
            _callId, _providerKey, _pacing, _logger);
        return fallback.CompletedAsync(pieces.Replay(), cancellationToken);
    }

    private static async Task PushAsync(
        IPushTextToSpeechStream stream,
        string messageId,
        Pieces pieces,
        Action<int> pushed,
        CancellationToken cancellationToken)
    {
        var end = 0;
        while (await pieces.NextAsync(cancellationToken).ConfigureAwait(false) is { } chunk)
        {
            await stream.PushTextAsync(
                new PushTextToSpeechInput
                {
                    ResponseId = new ResponseId(messageId),
                    // A space after each piece keeps words apart across pushes.
                    Text = chunk.Text + " ",
                    SourceTextStart = chunk.SourceStart,
                    SourceTextLength = chunk.SourceEnd - chunk.SourceStart
                },
                cancellationToken).ConfigureAwait(false);
            pushed(chunk.Index);
            end = chunk.SourceEnd;
        }
        await stream.PushTextAsync(
            new PushTextToSpeechInput
            {
                ResponseId = new ResponseId(messageId),
                Text = string.Empty,
                SourceTextStart = end,
                IsFinalInput = true
            },
            cancellationToken).ConfigureAwait(false);
        await stream.CompleteInputAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task ReadAsync(
        IPushTextToSpeechStream stream,
        Pipe.ChannelWriter<SpeechAudio> output,
        Func<int> lastPushed,
        CancellationToken cancellationToken)
    {
        try
        {
            var decoder = new SpeechAudioDecoder(_format, SampleRate);
            await foreach (var update in stream.ReadAudioAsync(cancellationToken).ConfigureAwait(false))
            {
                if (update.AudioData.IsEmpty)
                    continue;
                foreach (var frame in decoder.Decode(update.AudioData.Span, update.MediaType))
                    await output.WriteAsync(new SpeechAudio(frame, 0, Math.Max(0, lastPushed())), cancellationToken).ConfigureAwait(false);
            }
            foreach (var frame in decoder.Flush())
                await output.WriteAsync(new SpeechAudio(frame, 0, Math.Max(0, lastPushed())), cancellationToken).ConfigureAwait(false);
            output.TryComplete();
        }
        catch (Exception exception)
        {
            output.TryComplete(exception);
        }
    }

    private static async ValueTask QuietlyAsync(Func<ValueTask> action)
    {
        try
        {
            await action().ConfigureAwait(false);
        }
        catch
        {
            // Ending the stream.
        }
    }

    /// <summary>
    /// The message's pieces, read once from the source by a pump of their own, remembering those taken so a fallback can
    /// replay them. A reader that stops waiting leaves the source alone, so another can read on.
    /// </summary>
    private sealed class Pieces : IAsyncDisposable
    {
        private readonly object _gate = new();
        private readonly List<SpeechChunk> _taken = [];
        private readonly CancellationTokenSource _stop;
        private readonly Pipe.Channel<SpeechChunk> _channel =
            Pipe.Channel.CreateUnbounded<SpeechChunk>(new Pipe.UnboundedChannelOptions { SingleWriter = true });
        private int _replayed = -1;

        public Pieces(IAsyncEnumerable<SpeechChunk> source, CancellationToken cancellationToken)
        {
            _stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _ = PumpAsync(source, _stop.Token);
        }

        private async Task PumpAsync(IAsyncEnumerable<SpeechChunk> source, CancellationToken cancellationToken)
        {
            try
            {
                await foreach (var chunk in source.WithCancellation(cancellationToken).ConfigureAwait(false))
                    _channel.Writer.TryWrite(chunk);
                _channel.Writer.TryComplete();
            }
            catch (OperationCanceledException)
            {
                _channel.Writer.TryComplete();
            }
            catch (Exception exception)
            {
                _channel.Writer.TryComplete(exception);
            }
        }

        /// <summary>The next piece, or null when there are no more.</summary>
        public async ValueTask<SpeechChunk?> NextAsync(CancellationToken cancellationToken)
        {
            while (true)
            {
                lock (_gate)
                {
                    if (_replayed >= 0 && _replayed < _taken.Count)
                        return _taken[_replayed++];
                }
                if (!await _channel.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
                    return null;
                if (!_channel.Reader.TryRead(out var chunk))
                    continue;
                lock (_gate)
                {
                    _taken.Add(chunk);
                    if (_replayed >= 0)
                        _replayed = _taken.Count;
                }
                return chunk;
            }
        }

        /// <summary>From now on, the pieces already taken come first.</summary>
        public Pieces Replay()
        {
            lock (_gate)
                _replayed = 0;
            return this;
        }

        public ValueTask DisposeAsync()
        {
            _stop.Cancel();
            return ValueTask.CompletedTask;
        }
    }
}

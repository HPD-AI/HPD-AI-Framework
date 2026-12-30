#pragma warning disable MEAI001 // ISpeechToTextClient is experimental in Microsoft.Extensions.AI.
using System.Runtime.CompilerServices;
using HPD.Agent.ErrorHandling;
using HPD.Agent.Providers;
using HPD.Agent.Voice.Pipeline.Inbound;
using HPD.Agent.Voice.Providers;
using HPD.Audio.Primitives;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Pipe = System.Threading.Channels;

namespace HPD.Agent.Voice.Pipeline.SpeechToText;

/// <summary>Gets the speech-to-text client a call transcribes with, or null when it has none.</summary>
internal delegate ValueTask<ISpeechToTextClient?> SpeechToTextClientSource(CancellationToken cancellationToken);

/// <summary>How a <see cref="StreamingSpeechToTextLeg"/> runs.</summary>
internal sealed record StreamingSpeechToTextLegOptions
{
    /// <summary>The language when the provider's client does not set one; null lets the provider detect it.</summary>
    public string? LanguageCode { get; init; }

    /// <summary>
    /// After the call's audio ends, how long the leg waits for a final still owed (an open utterance or a sent commit)
    /// before it stops the provider session.
    /// </summary>
    public TimeSpan DrainTimeout { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Provider error codes (<see cref="StreamingSpeechToTextObservation.SafeCode"/>) that do not end the transcription:
    /// the leg logs them and goes on, and one that names a commit answers it (no final follows).
    /// </summary>
    public IReadOnlySet<string> RecoverableErrors { get; init; } = DefaultRecoverableErrors;

    /// <summary>
    /// The default <see cref="RecoverableErrors"/>: OpenAI's failed item transcription and empty commit, and ElevenLabs'
    /// throttled commit and commit without enough audio activity.
    /// </summary>
    public static IReadOnlySet<string> DefaultRecoverableErrors { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "openai-realtime-transcription-failed",
        "input_audio_buffer_commit_empty",
        "commit_throttled",
        "insufficient_audio_activity"
    };

    /// <summary>The clock for the commit timeout (<see cref="VoiceTurnSettings.CommitTimeout"/>).</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>How long stopping the provider session may take.</summary>
    public TimeSpan StopTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How long the leg waits for the provider session to close once the call has ended (cancellation), all steps together.
    /// A session that ends for another reason has this on top of <see cref="StopTimeout"/>.
    /// </summary>
    public TimeSpan CloseTimeout { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Given the provider's key and the rest of the close when the leg stops waiting for it. The provider's client is in use
    /// until that task ends; it does not fail. Null: the leg logs it.
    /// </summary>
    public Action<string, Task>? StillClosing { get; init; }
}

/// <summary>
/// The call's speech-to-text leg (tracker item 4), on a provider's retained streaming STT participant: the client's
/// <see cref="IStreamingSpeechToTextParticipantFactory"/> creates one participant per call, the leg connects it for
/// 16 kHz mono PCM16, writes the caller's audio in order and turns its observations into <see cref="CallerTranscript"/>s,
/// publishing the core <see cref="UserAudioTranscriptDeltaEvent"/>, <see cref="UserAudioTranscriptCompletedEvent"/> and
/// <see cref="UserAudioTranscriptFailedEvent"/> before each is yielded.
/// </summary>
/// <remarks>
/// <para>
/// <b>Utterances and ids.</b> An utterance is the provider's partials up to its final. The first partial (or a final with
/// no partial before it) takes a new message id; every update of the utterance carries it; the final closes it and the
/// next update takes a new one. A partial's text is the utterance so far, as the provider gives it (it may revise earlier
/// words), and the <see cref="UserAudioTranscriptDeltaEvent"/> carries that same text, not an increment; a partial whose
/// text did not change is dropped. Final and committed kinds are finals. A provider asked for timestamps may send a commit
/// twice, plain and with timestamps (ElevenLabs): the second form right after the first, with the same text and no partial
/// between, is dropped. An empty final closes an open utterance (published with empty text) and is dropped otherwise.
/// </para>
/// <para>
/// <b>Position</b> is where in the call's inbound audio (<see cref="InboundAudioFrame.Position"/>) the update's speech
/// ends, as well as the leg can tell: for a final with word timings, the last word's end, mapped from the provider's
/// clock (the audio written to it, gaps from dropped frames removed) to the call's, when it lies after the previous
/// final and within the audio written; otherwise, for a manual commit's final, the end of the audio the commit covered;
/// otherwise the end of the audio written when the update arrived, an upper bound that includes the provider's latency.
/// </para>
/// <para>
/// <b>Commits</b> (decision D16). Under manual commit each <see cref="ISpeechToTextLeg.EndOfSpeechAsync"/> takes a commit
/// id, and once the audio up to that end of speech is written the leg commits it. The provider's final names the commit
/// (<see cref="StreamingSpeechToTextObservation.CommitOperationId"/>) and the leg passes it on as
/// <see cref="CallerTranscript.CommitId"/>. Commits may overlap: the caller can speak again before a final arrives. A
/// commit with no audio since the previous one is not sent; it and a commit the provider finds empty are answered by an
/// empty final with the commit's id and no event. A commit whose final does not arrive within
/// <see cref="VoiceTurnSettings.CommitTimeout"/> is forgotten. Who commits follows <see cref="VoiceTurnSettings.Commits"/>
/// (decision D17): <see cref="VoiceTranscriptCommits.Local"/> is manual commit,
/// <see cref="VoiceTranscriptCommits.Provider"/> leaves it to the provider and the leg sends no commits; a provider that
/// does not offer the strategy fails the connect, with no fallback.
/// </para>
/// <para>
/// <b>Failure.</b> A missing client, a client without a streaming factory, a failed connect or write, an
/// <see cref="StreamingSpeechToTextObservationKind.Error"/> observation or a provider session that closes on its own
/// publishes <see cref="UserAudioTranscriptFailedEvent"/> (with the open utterance's id, or a new one) and ends the
/// transcription, except an error in <see cref="StreamingSpeechToTextLegOptions.RecoverableErrors"/>, which is logged; the
/// call goes on and the session decides. There is no reconnect (the old
/// <c>ManagedStreamingSpeechToTextSource</c> had none). When the call ends (cancellation) or the leg is disposed, the
/// leg stops quietly. When the audio completes, it waits up to <see cref="StreamingSpeechToTextLegOptions.DrainTimeout"/>
/// for a final still owed, stops the provider session and ends.
/// </para>
/// <para>
/// <b>Closing.</b> The provider session is stopped and disposed once each, also when a step before hangs. The leg waits for
/// that only so long (<see cref="StreamingSpeechToTextLegOptions.CloseTimeout"/>); the rest goes on without it
/// (<see cref="StreamingSpeechToTextLegOptions.StillClosing"/>), and nothing the session still delivers is used.
/// </para>
/// </remarks>
internal sealed class StreamingSpeechToTextLeg : ISpeechToTextLeg
{
    /// <summary>The audio the leg writes: what the inbound pump gives consumers.</summary>
    public const int SampleRate = InboundAudioPump.SampleRate;

    private readonly SpeechToTextClientSource _source;
    private readonly StreamingSpeechToTextLegOptions _options;
    private readonly StreamingSpeechToTextCommitStrategy _commitStrategy;
    private readonly TimeSpan _commitTimeout;
    private readonly ILogger _logger;
    private readonly Func<string> _newMessageId;
    private readonly CancellationTokenSource _disposed = new();
    private readonly object _gate = new();
    private readonly Queue<(string Id, TimeSpan Target)> _requested = new();
    // The call ended while the caller spoke, and the provider finds the end of speech.
    private bool _cut;
    // Released after each request and each observation: the writer looks at what is due without waiting for more audio.
    private readonly SemaphoreSlim _progress = new(0);
    private int _commits;
    private bool _ended;
    private int _running;
    private StreamingSpeechToTextCommitStrategy? _strategy;

    /// <param name="source">Gets the client; called once, when transcription starts.</param>
    /// <param name="options">How the leg runs.</param>
    /// <param name="logger">Logs.</param>
    /// <param name="newMessageId">Makes each utterance's message id; a new GUID by default.</param>
    /// <param name="turn">The call's turn settings: who commits, and the commit timeout. The defaults when null.</param>
    public StreamingSpeechToTextLeg(
        SpeechToTextClientSource source,
        StreamingSpeechToTextLegOptions? options = null,
        ILogger? logger = null,
        Func<string>? newMessageId = null,
        VoiceTurnSettings? turn = null)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
        _options = options ?? new StreamingSpeechToTextLegOptions();
        turn ??= new VoiceTurnSettings();
        _commitStrategy = StrategyFor(turn.Commits);
        _commitTimeout = turn.CommitTimeout > TimeSpan.Zero
            ? turn.CommitTimeout
            : throw new ArgumentOutOfRangeException(nameof(turn), "Turn.CommitTimeout must be positive.");
        _logger = logger ?? NullLogger.Instance;
        _newMessageId = newMessageId ?? (static () => Guid.NewGuid().ToString());
    }

    /// <summary>The commit strategy the provider session connected with; null before it connects.</summary>
    public StreamingSpeechToTextCommitStrategy? CommitStrategy
    {
        get { lock (_gate) return _strategy; }
    }

    /// <summary>The running transcription's clock: the audio written so far; null before it connects.</summary>
    internal SpeechToTextAudioClock? Clock { get; private set; }

    /// <summary>
    /// The leg for <paramref name="call"/>, or null when its agent has no speech-to-text client configured (no
    /// <c>Clients.SpeechToText</c> and no speech-to-text provider default), in which case the call is not transcribed.
    /// </summary>
    /// <param name="call">The call.</param>
    /// <param name="source">
    /// Gets the agent's client. Null takes it from the call's client set (<see cref="VoiceCallSetup.Clients"/>,
    /// <see cref="AgentClientSet.GetSpeechToTextAsync"/>): the provider-built client with its middleware, or the agent's
    /// <c>Clients.SpeechToText.Override</c>. A call with no client set uses only the override, and without one the leg
    /// fails at its start with <c>stt.client_unresolved</c>. The client streams through the
    /// <see cref="IStreamingSpeechToTextParticipantFactory"/> it returns from <c>GetService</c> (the OpenAI and ElevenLabs
    /// clients do; client middleware passes <c>GetService</c> through).
    /// </param>
    /// <param name="options">How the leg runs; its language defaults to <c>Clients.SpeechToText.SpeechLanguage</c>. Who
    /// commits and the commit timeout come from the call's <c>Voice.Turn</c>.</param>
    public static StreamingSpeechToTextLeg? Create(
        VoiceCallSetup call,
        SpeechToTextClientSource? source = null,
        StreamingSpeechToTextLegOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(call);
        if (!HasSpeechToText(call.Agent))
            return null;
        var config = call.Agent!.Clients.SpeechToText;
        options ??= new StreamingSpeechToTextLegOptions();
        if (options.LanguageCode is null && config?.SpeechLanguage is { Length: > 0 } language)
            options = options with { LanguageCode = language };
        options = options with { StillClosing = options.StillClosing ?? call.StillClosing };
        source ??= call.Clients is { } clients
            ? cancellationToken => clients.GetSpeechToTextAsync(cancellationToken)
            : OverrideSource(config);
        return new StreamingSpeechToTextLeg(
            source, options, call.LoggerFactory?.CreateLogger<StreamingSpeechToTextLeg>(), turn: call.Voice.Turn);
    }

    /// <summary>The provider commit strategy of <paramref name="commits"/>.</summary>
    internal static StreamingSpeechToTextCommitStrategy StrategyFor(VoiceTranscriptCommits commits) => commits switch
    {
        VoiceTranscriptCommits.Local => StreamingSpeechToTextCommitStrategy.Manual,
        VoiceTranscriptCommits.Provider => StreamingSpeechToTextCommitStrategy.ProviderVoiceActivityDetection,
        _ => throw new ArgumentOutOfRangeException(nameof(commits))
    };

    /// <summary>Whether <paramref name="agent"/> configures a speech-to-text client.</summary>
    internal static bool HasSpeechToText(AgentConfig? agent) =>
        agent is not null &&
        (agent.Clients.GetFamilyConfig(ProviderClientFamily.SpeechToText) is not null ||
         agent.ProviderDefaults.Any(static value => value.Family == ProviderClientFamily.SpeechToText));

    private static SpeechToTextClientSource OverrideSource(SpeechToTextClientSettings? config) =>
        _ => config?.Override?.Client is { } client
            ? ValueTask.FromResult<ISpeechToTextClient?>(client)
            : throw new SpeechToTextLegException(
                "stt.client_unresolved",
                "The call has no client set to resolve the agent's provider-built speech-to-text client, and the agent " +
                "has no code-supplied client (Clients.SpeechToText.Override).");

    public ValueTask<string?> EndOfSpeechAsync(TimeSpan position, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_ended || _commitStrategy != StreamingSpeechToTextCommitStrategy.Manual)
            {
                _cut |= position == TimeSpan.MaxValue;
                return ValueTask.FromResult<string?>(null);
            }
            var id = NextCommitId();
            _requested.Enqueue((id, position));
            _progress.Release();
            return ValueTask.FromResult<string?>(id);
        }
    }

    private string NextCommitId() => $"stt-commit-{++_commits}";

    public async IAsyncEnumerable<CallerTranscript> TranscribeAsync(
        Pipe.ChannelReader<InboundAudioFrame> audio,
        IVoiceEventSink events,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(audio);
        ArgumentNullException.ThrowIfNull(events);
        if (Interlocked.Exchange(ref _running, 1) != 0)
            throw new InvalidOperationException("A speech-to-text leg transcribes one call once.");
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposed.Token);

        var session = new ProviderSession();
        var connected = false;
        SpeechToTextLegException? connectFailure = null;
        var connecting = ConnectAsync(session, lifetime.Token);
        try
        {
            await connecting.WaitAsync(lifetime.Token).ConfigureAwait(false);
            connected = true;
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            connectFailure = exception as SpeechToTextLegException ??
                new SpeechToTextLegException("stt.connect_failed", $"Speech-to-text could not connect: {exception.Message}", exception);
        }

        if (!connected)
        {
            lock (_gate)
                _ended = true;
            try
            {
                if (connectFailure is not null)
                {
                    _logger.LogWarning(connectFailure, "Speech-to-text did not start ({Code}).", connectFailure.Code);
                    await PublishFailedAsync(events, _newMessageId(), connectFailure.Code, connectFailure.Message, null, cancellationToken)
                        .ConfigureAwait(false);
                }
            }
            finally
            {
                await CloseAsync(session, lifetime.Token, connecting).ConfigureAwait(false);
            }
            yield break;
        }

        var run = new Run(session, new SpeechToTextAudioClock(SampleRate));
        Clock = run.Clock;
        // The writer stops on its own token; the pump runs until the provider's observations end (after a stop, or a
        // failure), so observations already sent are still read.
        using var writer = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        using var reading = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var pumping = PumpAsync(run, reading.Token);
        var writing = WriteAsync(run, audio, writer.Token, reading);
        try
        {
            while (true)
            {
                Note? note = null;
                Exception? readFailure = null;
                try
                {
                    while (note is null && await run.Notes.Reader.WaitToReadAsync(lifetime.Token).ConfigureAwait(false))
                        run.Notes.Reader.TryRead(out note);
                }
                catch (Exception exception)
                {
                    readFailure = exception;
                }

                if (note is { EmptyCommit: { } emptyCommit })
                {
                    // A commit with nothing to transcribe: the turn waiting on it learns so at once. No event.
                    _progress.Release();
                    yield return new CallerTranscript(_newMessageId(), string.Empty, IsFinal: true, run.Clock.End, emptyCommit);
                    continue;
                }

                var observation = note?.Observation;
                if (observation is null or { Kind: StreamingSpeechToTextObservationKind.SessionClosed })
                {
                    // Ended: by the call (quiet), by the leg after the audio ended (quiet), or by the provider or a fault.
                    if (lifetime.IsCancellationRequested || run.Stopping)
                        yield break;
                    var failure = run.WriteFailure ?? readFailure;
                    var (code, message) = failure switch
                    {
                        SpeechToTextLegException known => (known.Code, known.Message),
                        null => ("stt.session_closed", "The speech-to-text session closed."),
                        _ when ReferenceEquals(failure, run.WriteFailure) =>
                            ("stt.write_failed", $"Speech-to-text could not take the caller's audio: {failure.Message}"),
                        _ => ("stt.read_failed", $"Speech-to-text failed: {failure.Message}")
                    };
                    _logger.LogWarning(failure, "Speech-to-text ended ({Code}).", code);
                    await PublishFailedAsync(events, run.OpenMessageId ?? _newMessageId(), code, message, null, cancellationToken)
                        .ConfigureAwait(false);
                    yield break;
                }

                if (observation.Kind == StreamingSpeechToTextObservationKind.Error &&
                    observation.SafeCode is { } recoverable && _options.RecoverableErrors.Contains(recoverable))
                {
                    _logger.LogInformation(
                        "Speech-to-text provider error {Code} ({EventType}) is recoverable; transcription goes on.",
                        recoverable, observation.ProviderEventType);
                    if (observation.CommitOperationId is { } answered)
                        lock (run.Gate)
                            run.Pending.RemoveAll(pending => pending.Id == answered);
                    _progress.Release();
                    continue;
                }

                if (observation.Kind == StreamingSpeechToTextObservationKind.Error)
                {
                    var code = observation.SafeCode ?? "stt.provider_error";
                    _logger.LogWarning("Speech-to-text provider error {Code} ({EventType}).", code, observation.ProviderEventType);
                    await PublishFailedAsync(
                        events, run.OpenMessageId ?? _newMessageId(), code,
                        observation.Detail ?? $"The speech-to-text provider reported an error ({code}).",
                        observation.ProviderEventType, cancellationToken).ConfigureAwait(false);
                    yield break;
                }

                var (transcript, publish) = Map(run, observation);
                _progress.Release();
                if (transcript is null)
                    continue;

                if (publish)
                {
                    AgentEvent evt = transcript.IsFinal
                        ? new UserAudioTranscriptCompletedEvent(transcript.Text, transcript.MessageId)
                        : new UserAudioTranscriptDeltaEvent(transcript.Text, transcript.MessageId);
                    await events.PublishAsync(evt, cancellationToken).ConfigureAwait(false);
                }
                yield return transcript;
            }
        }
        finally
        {
            lock (_gate)
                _ended = true;
            await writer.CancelAsync().ConfigureAwait(false);
            await reading.CancelAsync().ConfigureAwait(false);
            await CloseAsync(session, lifetime.Token, writing, pumping).ConfigureAwait(false);
        }
    }

    public ValueTask DisposeAsync()
    {
        _disposed.Cancel();
        return ValueTask.CompletedTask;
    }

    // Leaves what it created in the session, also when it fails: the caller closes it.
    private async Task ConnectAsync(ProviderSession session, CancellationToken cancellationToken)
    {
        var client = await _source(cancellationToken).ConfigureAwait(false) ??
            throw new SpeechToTextLegException("stt.client_missing", "The call has no speech-to-text client.");
        var factory = client.GetService(typeof(IStreamingSpeechToTextParticipantFactory)) as IStreamingSpeechToTextParticipantFactory ??
            throw new SpeechToTextLegException(
                "stt.streaming_unsupported",
                "The agent's speech-to-text client does not stream (it has no IStreamingSpeechToTextParticipantFactory).");

        var strategy = _commitStrategy;
        session.Provider = factory.Configuration.ProviderKey;
        var participant = await factory.CreateAsync(cancellationToken).ConfigureAwait(false);
        session.Participant = participant;
        await participant.ConnectAsync(Request(factory.Configuration, strategy), cancellationToken).ConfigureAwait(false);
        session.Connected = true;
        lock (_gate)
            _strategy = strategy;
        _logger.LogDebug(
            "Speech-to-text connected: {Provider} {Model}, commit {Strategy}.",
            factory.Configuration.ProviderKey, factory.Configuration.ModelId, strategy);
    }

    // Reads the provider's observations into the run's notes, where the writer adds its empty-commit answers.
    private static async Task PumpAsync(Run run, CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var observation in run.Participant.ReadObservationsAsync(cancellationToken).WithCancellation(cancellationToken)
                               .ConfigureAwait(false))
            {
                await run.Notes.Writer.WriteAsync(new Note(observation, null), cancellationToken).ConfigureAwait(false);
                if (observation.Kind == StreamingSpeechToTextObservationKind.SessionClosed)
                    break;
            }
            run.Notes.Writer.TryComplete();
        }
        catch (Exception exception)
        {
            run.Notes.Writer.TryComplete(exception is OperationCanceledException ? null : exception);
        }
    }

    private StreamingSpeechToTextConnectRequest Request(
        StreamingSpeechToTextParticipantConfiguration configuration,
        StreamingSpeechToTextCommitStrategy strategy) => new()
    {
        ModelId = configuration.ModelId,
        AudioFormat = new StreamingSpeechToTextAudioFormat
        {
            SampleRateHz = SampleRate,
            ChannelCount = 1,
            BitsPerSample = 16,
            Encoding = "pcm"
        },
        CommitStrategy = strategy,
        CommitTimeout = _commitTimeout,
        LanguageCode = configuration.LanguageCode ?? _options.LanguageCode,
        Keyterms = configuration.Keyterms,
        IncludeTimestamps = configuration.IncludeTimestamps,
        IncludeLanguageDetection = configuration.IncludeLanguageDetection
    };

    // Writes the caller's audio in order, commits at each end of speech under manual commit, and when the audio ends
    // waits for a final still owed and stops the session. A failure is kept for the reader and ends the reading.
    private async Task WriteAsync(
        Run run, Pipe.ChannelReader<InboundAudioFrame> audio, CancellationToken cancellationToken, CancellationTokenSource reading)
    {
        try
        {
            ulong sequence = 0;
            Task<bool>? more = null;
            Task? progress = null;
            while (true)
            {
                more ??= audio.WaitToReadAsync(cancellationToken).AsTask();
                progress ??= _progress.WaitAsync(cancellationToken);
                if (!more.IsCompleted)
                    await Task.WhenAny(more, progress).ConfigureAwait(false);
                if (progress.IsCompleted)
                {
                    // An end of speech may be found after the last frame before it was written.
                    await progress.ConfigureAwait(false);
                    progress = null;
                    await CommitDueAsync(run, atEnd: false, cancellationToken).ConfigureAwait(false);
                    ExpireCommits(run);
                }
                if (!more.IsCompleted)
                    continue;
                if (!await more.ConfigureAwait(false))
                    break;
                more = null;
                while (audio.TryRead(out var frame))
                {
                    if (frame.Pcm.IsEmpty || frame.SamplesPerChannel <= 0)
                        continue;
                    if (frame.Format.SampleFormat != AudioSampleFormat.Pcm16 || frame.Format.SampleRate != SampleRate ||
                        frame.Format.ChannelCount != 1)
                        throw new SpeechToTextLegException(
                            "stt.audio_format",
                            $"Speech-to-text takes 16 kHz mono PCM16; a frame was {frame.Format.SampleRate} Hz, " +
                            $"{frame.Format.ChannelCount} channel(s), {frame.Format.SampleFormat}.");
                    // The chunk copies the frame, which is valid only until the next read.
                    var chunk = new StreamingSpeechToTextAudioChunk(++sequence, frame.Pcm.Span);
                    await run.Participant.WriteAudioAsync(chunk, cancellationToken).ConfigureAwait(false);
                    run.Clock.Advance(frame.Position, frame.SamplesPerChannel);
                    await CommitDueAsync(run, atEnd: false, cancellationToken).ConfigureAwait(false);
                    ExpireCommits(run);
                }
            }

            // The audio ended: commit what was asked and an open utterance under manual commit, wait a while for what is
            // owed, then stop.
            await CommitDueAsync(run, atEnd: true, cancellationToken).ConfigureAwait(false);
            sequence = await EndWithSilenceAsync(run, sequence, cancellationToken).ConfigureAwait(false);
            using var drain = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            drain.CancelAfter(_options.DrainTimeout);
            try
            {
                progress ??= _progress.WaitAsync(cancellationToken);
                while (run.OwesFinal)
                {
                    await progress.WaitAsync(drain.Token).ConfigureAwait(false);
                    await CommitDueAsync(run, atEnd: true, cancellationToken).ConfigureAwait(false);
                    progress = _progress.WaitAsync(cancellationToken);
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogDebug("Speech-to-text stopped with a final still owed after the call's audio ended.");
            }
            run.Stopping = true;
            await StopAsync(run.Session).ConfigureAwait(false);
            // A stopped participant ends its observations; one that does not is cut off.
            reading.CancelAfter(_options.StopTimeout);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            run.WriteFailure ??= exception;
            await reading.CancelAsync().ConfigureAwait(false);
        }
    }

    // A provider that finds the end of speech itself hears it in silence, which a call that ended no longer sends.
    private async ValueTask<ulong> EndWithSilenceAsync(Run run, ulong sequence, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_strategy == StreamingSpeechToTextCommitStrategy.Manual)
                return sequence;
            lock (run.Gate)
            {
                run.Cut = _cut;
                if (!run.Cut && run.OpenMessageId is null)
                    return sequence;
            }
        }
        var silence = new byte[SilenceChunkSamples * 2];
        for (var written = 0; written < SilenceSamples; written += SilenceChunkSamples)
        {
            await run.Participant.WriteAudioAsync(new StreamingSpeechToTextAudioChunk(++sequence, silence), cancellationToken)
                .ConfigureAwait(false);
            lock (run.Gate)
                run.Clock.Pad(SilenceChunkSamples);
        }
        return sequence;
    }

    private const int SilenceChunkSamples = SampleRate / 10;
    private const int SilenceSamples = SampleRate * 2;

    // Sends each requested commit whose end of speech the written audio has reached (all of them once the audio ended,
    // plus one for an open utterance). A commit with no audio since the last is answered empty instead.
    private async ValueTask CommitDueAsync(Run run, bool atEnd, CancellationToken cancellationToken)
    {
        while (true)
        {
            string id;
            bool empty;
            lock (_gate)
            {
                if (_strategy != StreamingSpeechToTextCommitStrategy.Manual)
                    return;
                lock (run.Gate)
                {
                    if (_requested.TryPeek(out var next) && (atEnd || run.Clock.End >= next.Target))
                    {
                        _requested.Dequeue();
                        id = next.Id;
                    }
                    else if (atEnd && run.OpenMessageId is not null && run.Clock.Written > run.SamplesAtCommit)
                    {
                        id = NextCommitId();
                    }
                    else
                    {
                        return;
                    }
                    empty = run.Clock.Written == run.SamplesAtCommit;
                    if (!empty)
                    {
                        run.SamplesAtCommit = run.Clock.Written;
                        run.Pending.Add(new PendingCommit(id, run.Clock.End, _options.TimeProvider.GetTimestamp()));
                    }
                }
            }

            if (!empty)
            {
                var dispatch = await run.Participant.CommitAsync(
                    new StreamingSpeechToTextCommitRequest { OperationId = id },
                    cancellationToken).ConfigureAwait(false);
                if (dispatch.Outcome != StreamingSpeechToTextCommitDispatchOutcome.Empty)
                {
                    if (dispatch.PaddingSamples > 0)
                    {
                        // The provider heard silence the caller did not send; its clock moved on by that much. The
                        // padding is not audio of the next commit.
                        lock (run.Gate)
                        {
                            run.Clock.Pad(dispatch.PaddingSamples);
                            run.SamplesAtCommit = run.Clock.Written;
                        }
                    }
                    continue;
                }
                lock (run.Gate)
                    run.Pending.RemoveAll(pending => pending.Id == id);
            }
            run.Notes.Writer.TryWrite(new Note(null, id));
        }
    }

    // Forgets commits whose final is overdue, so they no longer hold the drain.
    private void ExpireCommits(Run run)
    {
        lock (run.Gate)
        {
            for (var index = run.Pending.Count - 1; index >= 0; index--)
            {
                var pending = run.Pending[index];
                if (_options.TimeProvider.GetElapsedTime(pending.SentAt) < _commitTimeout)
                    continue;
                run.Pending.RemoveAt(index);
                _logger.LogWarning(
                    "Speech-to-text commit {CommitId} got no final within {Timeout}; it is forgotten.",
                    pending.Id, _commitTimeout);
            }
        }
    }

    // The transcript for an observation, and whether to publish its event (not for an empty answer to a commit).
    private (CallerTranscript? Transcript, bool Publish) Map(Run run, StreamingSpeechToTextObservation observation)
    {
        switch (observation.Kind)
        {
            case StreamingSpeechToTextObservationKind.PartialTranscript:
            {
                var text = observation.Text?.Trim();
                if (string.IsNullOrEmpty(text))
                    return default;
                lock (run.Gate)
                {
                    run.LastFinal = null;
                    run.OpenMessageId ??= _newMessageId();
                    if (text == run.LastPartial)
                        return default;
                    run.LastPartial = text;
                    return (new CallerTranscript(run.OpenMessageId, text, IsFinal: false, run.Clock.End), true);
                }
            }

            case StreamingSpeechToTextObservationKind.FinalTranscript:
            case StreamingSpeechToTextObservationKind.FinalTranscriptWithTimestamps:
            case StreamingSpeechToTextObservationKind.CommittedTranscript:
            case StreamingSpeechToTextObservationKind.CommittedTranscriptWithTimestamps:
            {
                var text = observation.Text?.Trim() ?? string.Empty;
                var timestamped = observation.Kind is StreamingSpeechToTextObservationKind.FinalTranscriptWithTimestamps
                    or StreamingSpeechToTextObservationKind.CommittedTranscriptWithTimestamps;
                var committed = observation.Kind is StreamingSpeechToTextObservationKind.CommittedTranscript
                    or StreamingSpeechToTextObservationKind.CommittedTranscriptWithTimestamps;
                var commitId = observation.CommitOperationId;
                lock (run.Gate)
                {
                    // The same commit in its other form (plain, then with timestamps): already closed.
                    if (run.LastFinal is { } last && last.Timestamped != timestamped && last.Text == text &&
                        last.CommitId == commitId)
                    {
                        run.LastFinal = null;
                        return default;
                    }
                    // The commit it answers: the one it names, or (a provider that does not name it) the oldest sent.
                    var pending = commitId is not null
                        ? run.Pending.Find(value => value.Id == commitId)
                        : committed && _strategy == StreamingSpeechToTextCommitStrategy.Manual && run.Pending.Count > 0
                            ? run.Pending[0]
                            : null;
                    if (pending is not null)
                    {
                        run.Pending.Remove(pending);
                        commitId ??= pending.Id;
                    }
                    if (text.Length == 0 && commitId is not null)
                    {
                        // An empty answer to a commit (nothing was said since the last one): only the turn waiting
                        // on it needs it. The utterance open now, if any, belongs to another commit and stays open.
                        return (new CallerTranscript(_newMessageId(), string.Empty, IsFinal: true, run.Clock.End, commitId), false);
                    }
                    var messageId = run.OpenMessageId ?? (text.Length == 0 ? null : _newMessageId());
                    run.OpenMessageId = null;
                    run.LastPartial = null;
                    run.LastFinal = (timestamped, text, commitId);
                    if (messageId is null)
                    {
                        // An empty final with no utterance open: only the turn waiting on its commit needs it.
                        return commitId is null
                            ? default
                            : (new CallerTranscript(_newMessageId(), string.Empty, IsFinal: true, run.Clock.End, commitId), false);
                    }
                    var position = FinalPosition(run, observation, pending?.Position);
                    run.LastFinalPosition = position;
                    return (new CallerTranscript(messageId, text, IsFinal: true, position, commitId), true);
                }
            }

            default:
                _logger.LogDebug(
                    "Speech-to-text observation {Kind} ({EventType}) ignored.", observation.Kind, observation.ProviderEventType);
                return default;
        }
    }

    private static TimeSpan FinalPosition(Run run, StreamingSpeechToTextObservation observation, TimeSpan? commitPosition)
    {
        TimeSpan? lastWordEnd = null;
        foreach (var word in observation.WordTimings)
            if (word.End is { } end && (lastWordEnd is null || end > lastWordEnd))
                lastWordEnd = end;
        // Trusted only when it reads as the provider's session clock: after the previous final, within the audio written.
        if (lastWordEnd is { } providerEnd && run.Clock.ToCall(providerEnd) is { } call && call >= run.LastFinalPosition)
            return call;
        return commitPosition ?? run.Clock.End;
    }

    // Closes the provider session, whose work (running) has been told to end. A provider that does not close must not keep the
    // call from ending, so after a while the leg goes on without it.
    private async Task CloseAsync(ProviderSession session, CancellationToken callEnded, params Task[] running)
    {
        // On its own thread: a provider may also block instead of awaiting.
        var closing = Task.Run(() => CloseSessionAsync(session, Task.WhenAll(running)), CancellationToken.None);
        using var limit = new CancellationTokenSource(_options.StopTimeout + _options.CloseTimeout);
        using var hangUp = callEnded.Register(() => limit.CancelAfter(_options.CloseTimeout));
        try
        {
            await closing.WaitAsync(limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (_options.StillClosing is { } stillClosing)
                stillClosing(session.Provider, closing);
            else
                _logger.LogWarning("The speech-to-text session of {Provider} did not close in time; it closes in the background.", session.Provider);
        }
    }

    // Ends when nothing of the session runs any more, so the provider's client is free then. Does not throw.
    private async Task CloseSessionAsync(ProviderSession session, Task running)
    {
        await QuietlyAsync(running.WaitAsync(_options.StopTimeout), "Ending the speech-to-text session's work").ConfigureAwait(false);
        await StopAndDisposeAsync(session).ConfigureAwait(false);
        await QuietlyAsync(running, "The speech-to-text session's work").ConfigureAwait(false);
        // One that was still being created is there only now.
        await StopAndDisposeAsync(session).ConfigureAwait(false);
        await QuietlyAsync(session.Stopping, "Stopping the speech-to-text session").ConfigureAwait(false);
    }

    private async Task StopAndDisposeAsync(ProviderSession session)
    {
        if (session.Participant is not { } participant || !session.TryDispose())
            return;
        if (session.Connected)
            await StopAsync(session).ConfigureAwait(false);
        try { await participant.DisposeAsync().ConfigureAwait(false); }
        catch (Exception exception) { _logger.LogDebug(exception, "Disposing the speech-to-text participant failed."); }
    }

    // Asks once, and waits StopTimeout at most.
    private Task StopAsync(ProviderSession session)
    {
        return QuietlyAsync(session.Stop(StopParticipantAsync).WaitAsync(_options.StopTimeout), "Stopping the speech-to-text session");

        async Task StopParticipantAsync()
        {
            using var timeout = new CancellationTokenSource(_options.StopTimeout);
            await session.Participant!.StopAsync(timeout.Token).ConfigureAwait(false);
        }
    }

    private async Task QuietlyAsync(Task task, string what)
    {
        try { await task.ConfigureAwait(false); }
        catch (Exception exception) { _logger.LogDebug(exception, "{What} failed.", what); }
    }

    private static async ValueTask PublishFailedAsync(
        IVoiceEventSink events,
        string messageId,
        string code,
        string message,
        string? providerEventType,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
            return;
        await events.PublishAsync(
            new UserAudioTranscriptFailedEvent(
                messageId,
                message,
                Error: new ProviderErrorInfo { Code = code, Message = message, ErrorType = providerEventType }),
            cancellationToken).ConfigureAwait(false);
    }

    // The provider's side of one transcription, which can outlive the leg: see CloseAsync.
    private sealed class ProviderSession
    {
        private readonly object _gate = new();
        private Task? _stopping;
        private int _disposed;

        public volatile string Provider = "unknown";
        public volatile IStreamingSpeechToTextParticipant? Participant;
        public volatile bool Connected;

        /// <summary>The one stop of the participant; it does not end before the provider does.</summary>
        public Task Stopping
        {
            get { lock (_gate) return _stopping ?? Task.CompletedTask; }
        }

        public Task Stop(Func<Task> stop)
        {
            lock (_gate)
                return _stopping ??= stop();
        }

        public bool TryDispose() => Interlocked.Exchange(ref _disposed, 1) == 0;
    }

    // One transcription's state: the writer and the reader share it under Gate.
    private sealed class Run(ProviderSession session, SpeechToTextAudioClock clock)
    {
        public object Gate { get; } = new();
        public ProviderSession Session { get; } = session;
        public IStreamingSpeechToTextParticipant Participant { get; } = session.Participant!;
        public SpeechToTextAudioClock Clock { get; } = clock;

        /// <summary>The provider's observations and the writer's empty-commit answers, in the order they happened.</summary>
        public Pipe.Channel<Note> Notes { get; } = Pipe.Channel.CreateUnbounded<Note>(new Pipe.UnboundedChannelOptions { SingleReader = true });

        /// <summary>Commits sent whose final has not arrived, oldest first.</summary>
        public List<PendingCommit> Pending { get; } = [];

        /// <summary>
        /// The call's end cut speech whose final a provider that commits on its own still owes. It does not say which speech a
        /// final is of, so none settles it.
        /// </summary>
        public bool Cut;

        public string? OpenMessageId;
        public string? LastPartial;
        public (bool Timestamped, string Text, string? CommitId)? LastFinal;
        public TimeSpan LastFinalPosition;
        public long SamplesAtCommit;
        public volatile bool Stopping;
        public volatile Exception? WriteFailure;

        public bool OwesFinal
        {
            get { lock (Gate) return Pending.Count > 0 || OpenMessageId is not null || Cut; }
        }
    }

    /// <summary>A sent commit: its id, the end of the audio it covers, and when it was sent.</summary>
    private sealed record PendingCommit(string Id, TimeSpan Position, long SentAt);

    /// <summary>A provider observation, or the id of a commit answered empty without the provider.</summary>
    private sealed record Note(StreamingSpeechToTextObservation? Observation, string? EmptyCommit);
}

/// <summary>Why the speech-to-text leg could not transcribe; <see cref="Code"/> is the failed event's error code.</summary>
internal sealed class SpeechToTextLegException(string code, string message, Exception? inner = null)
    : Exception(message, inner)
{
    public string Code { get; } = code;
}

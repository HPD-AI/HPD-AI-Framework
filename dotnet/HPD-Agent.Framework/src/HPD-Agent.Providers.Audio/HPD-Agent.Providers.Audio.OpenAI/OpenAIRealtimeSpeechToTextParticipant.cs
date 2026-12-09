#pragma warning disable MEAI001 // HPD-Agent intentionally wraps the experimental Microsoft.Extensions.AI audio contracts.
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text;
using System.Buffers.Binary;
using HPD.Agent.Voice.Providers;

namespace HPD.Agent.Providers.Audio.OpenAI;

internal sealed class OpenAIRealtimeSpeechToTextParticipantFactory(
    string apiKey, Uri endpoint, string modelId, string? languageCode,
    OpenAISttOptions options, IReadOnlyDictionary<string, string>? headers = null)
    : IStreamingSpeechToTextParticipantFactory
{
    public StreamingSpeechToTextParticipantConfiguration Configuration { get; } = new()
    {
        ProviderKey = OpenAIAudioProvider.Key,
        Safety = StreamingSpeechToTextContributionSafety.Complete,
        ModelId = modelId,
        LanguageCode = languageCode,
        Keyterms = options.Keywords ?? [],
        IncludeTimestamps = false,
        IncludeLanguageDetection = string.Equals(modelId, "gpt-transcribe", StringComparison.Ordinal)
    };

    public ValueTask<IStreamingSpeechToTextParticipant> CreateAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult<IStreamingSpeechToTextParticipant>(
            new OpenAIRealtimeSpeechToTextParticipant(apiKey, endpoint, options, headers));
    }
}

internal sealed class OpenAIRealtimeSpeechToTextParticipant : IStreamingSpeechToTextParticipant
{
    private readonly string _apiKey;
    private readonly Uri _endpoint;
    private readonly OpenAISttOptions _options;
    private readonly IReadOnlyDictionary<string, string>? _headers;
    private readonly Func<IOpenAIRealtimeSttSocket> _socketFactory;
    private readonly TimeSpan _shutdownTimeout;
    private TimeSpan _commitTimeout;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private readonly object _lifecycleSync = new();
    private readonly object _correlationSync = new();
    private readonly CancellationTokenSource _lifetime = new();
    private IOpenAIRealtimeSttSocket? _socket;
    private StreamingSpeechToTextConnectRequest? _request;
    private StreamingSpeechToTextParticipantState _state;
    private ulong _audioSequence;
    private ulong _commitSequence;
    private ulong _observationSequence;
    private int _readerClaimed;
    private const int MaximumItems = 16;
    private readonly Dictionary<string, StringBuilder> _partials = new(StringComparer.Ordinal);
    private bool _disposed;
    private long _resampleWeight;
    private long _weightedSampleSum;
    private bool _audioSinceCommit;
    // Commits sent and not yet acknowledged by input_audio_buffer.committed, in send order (OpenAI acknowledges in order).
    private readonly Queue<PendingProviderCommit> _unacknowledged = new();
    // Committed items whose transcript is still owed: item id → the HPD commit's operation id (null for a server commit).
    private readonly Dictionary<string, OwedItem> _items = new(StringComparer.Ordinal);
    // Items whose transcript did not come within the commit timeout: no longer counted against the limit, still matched
    // when their transcript arrives late. The oldest are forgotten past ExpiredItems.
    private readonly Dictionary<string, string?> _expired = new(StringComparer.Ordinal);
    private readonly Queue<string> _expiredOrder = new();
    private const int ExpiredItems = 64;

    private sealed record PendingProviderCommit(string OperationId, ulong DispatchSequence, string EventId, long SentAt);

    private sealed record OwedItem(string? OperationId, long SentAt);

    /// <summary>
    /// The default for how long a commit's transcript is owed before the commit stops counting against the 16 in flight:
    /// the speech-to-text leg's own commit timeout.
    /// </summary>
    internal static readonly TimeSpan DefaultCommitTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The default server voice activity detection sent for
    /// <see cref="StreamingSpeechToTextCommitStrategy.ProviderVoiceActivityDetection"/> (the LiveKit Agents defaults);
    /// <see cref="OpenAISttOptions.ServerVadThreshold"/> and its siblings override them.
    /// </summary>
    internal const double ServerVadThreshold = 0.5;
    internal const int ServerVadPrefixPaddingMs = 600;
    internal const int ServerVadSilenceDurationMs = 350;

    private bool ServerCommits => _request?.CommitStrategy == StreamingSpeechToTextCommitStrategy.ProviderVoiceActivityDetection;

    internal OpenAIRealtimeSpeechToTextParticipant(string apiKey, Uri endpoint,
        OpenAISttOptions options, IReadOnlyDictionary<string, string>? headers = null,
        Func<IOpenAIRealtimeSttSocket>? socketFactory = null, TimeSpan? shutdownTimeout = null,
        TimeSpan? commitTimeout = null, TimeProvider? timeProvider = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(apiKey);
        _apiKey = apiKey;
        _endpoint = endpoint ?? throw new ArgumentNullException(nameof(endpoint));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _headers = headers;
        _socketFactory = socketFactory ?? (() => new ClientWebSocketOpenAIRealtimeSttSocket());
        _shutdownTimeout = shutdownTimeout ?? TimeSpan.FromSeconds(5);
        if (_shutdownTimeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(shutdownTimeout));
        _commitTimeout = commitTimeout ?? DefaultCommitTimeout;
        if (_commitTimeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(commitTimeout));
        _time = timeProvider ?? TimeProvider.System;
    }

    public StreamingSpeechToTextParticipantState State
    { get { lock (_lifecycleSync) return _state; } }
    public ulong ProviderSessionEpoch { get; private set; }

    public async ValueTask<StreamingSpeechToTextReady> ConnectAsync(
        StreamingSpeechToTextConnectRequest request, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(request);
        ValidateConnectRequest(request);
        ValidateOptions();
        if (request.CommitTimeout is { } commitTimeout)
        {
            if (commitTimeout <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(request), "The commit timeout must be positive.");
            _commitTimeout = commitTimeout;
        }
        lock (_lifecycleSync)
        {
            if (_state != StreamingSpeechToTextParticipantState.Created)
                throw new InvalidOperationException("The retained STT participant can connect exactly once.");
            _state = StreamingSpeechToTextParticipantState.Connecting;
        }
        _request = request;
        ProviderSessionEpoch = checked(ProviderSessionEpoch + 1);
        _socket = _socketFactory();
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
            await _socket.ConnectAsync(BuildUri(request.ModelId), _apiKey, _headers, linked.Token)
                .ConfigureAwait(false);
            using var created = await ReceiveDocumentAsync(linked.Token).ConfigureAwait(false);
            RequireEvent(created.RootElement, "session.created");
            await SendSessionUpdateAsync(request, linked.Token).ConfigureAwait(false);
            using var updated = await ReceiveDocumentAsync(linked.Token).ConfigureAwait(false);
            RequireEvent(updated.RootElement, "session.updated");
            ValidateUpdatedSession(updated.RootElement, request);
            var sessionId = NestedString(updated.RootElement, "session", "id") ??
                NestedString(created.RootElement, "session", "id") ?? String(created.RootElement, "event_id");
            if (string.IsNullOrWhiteSpace(sessionId))
                throw new InvalidDataException("OpenAI realtime transcription omitted session identity.");
            SetState(StreamingSpeechToTextParticipantState.Ready);
            return new()
            {
                ProviderSessionEpoch = ProviderSessionEpoch,
                ProviderSessionId = sessionId,
                EffectiveAudioFormat = request.AudioFormat
            };
        }
        catch
        {
            SetState(StreamingSpeechToTextParticipantState.Faulted);
            throw;
        }
    }

    public async ValueTask WriteAudioAsync(StreamingSpeechToTextAudioChunk chunk,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(chunk);
        EnsureReady();
        ValidateChunkBound(chunk, _request!.AudioFormat);
        if (!await _sendGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            throw new InvalidOperationException("The retained STT outbound capacity is occupied.");
        try
        {
            if (chunk.Sequence != checked(_audioSequence + 1))
                throw new InvalidOperationException("Audio chunks must be written in contiguous sequence order.");
            var payload = ResampleTo24Khz(chunk.Payload.Span, _request.AudioFormat.SampleRateHz);
            if (payload.Length > 0)
                await SendAsync(writer =>
                {
                    writer.WriteStartObject();
                    writer.WriteString("type", "input_audio_buffer.append");
                    writer.WriteBase64String("audio", payload);
                    writer.WriteEndObject();
                }, cancellationToken).ConfigureAwait(false);
            _audioSequence = chunk.Sequence;
            _audioSinceCommit = true;
        }
        finally { _sendGate.Release(); }
    }

    public async ValueTask<StreamingSpeechToTextCommitDispatch> CommitAsync(
        StreamingSpeechToTextCommitRequest request, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.OperationId);
        EnsureReady();
        if (_request!.CommitStrategy != StreamingSpeechToTextCommitStrategy.Manual)
            throw new InvalidOperationException("Explicit commit is unavailable under provider VAD.");
        if (!await _sendGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            throw new InvalidOperationException("The retained STT outbound capacity is occupied.");
        try
        {
            // Nothing written since the last commit: OpenAI would answer input_audio_buffer_commit_empty, so send nothing.
            if (!_audioSinceCommit)
                return new()
                {
                    OperationId = request.OperationId,
                    ProviderSessionEpoch = ProviderSessionEpoch,
                    DispatchSequence = 0,
                    Outcome = StreamingSpeechToTextCommitDispatchOutcome.Empty
                };
            PendingProviderCommit pending;
            lock (_correlationSync)
            {
                // A commit whose transcript never came (lost by the provider) stops counting after the commit timeout,
                // so lost transcripts do not use up the limit for the rest of the session.
                ExpireLocked();
                if (LiveUnacknowledgedLocked() + _items.Count >= MaximumItems)
                    throw new InvalidOperationException("OpenAI retained STT has too many commits awaiting their transcripts.");
                var sequence = checked(_commitSequence + 1);
                pending = new PendingProviderCommit(
                    request.OperationId, sequence, $"hpd-commit-{ProviderSessionEpoch}-{sequence}", _time.GetTimestamp());
                _unacknowledged.Enqueue(pending);
            }
            var tail = FlushResampler();
            if (tail.Length > 0)
                await SendAsync(writer =>
                {
                    writer.WriteStartObject();
                    writer.WriteString("type", "input_audio_buffer.append");
                    writer.WriteBase64String("audio", tail);
                    writer.WriteEndObject();
                }, cancellationToken).ConfigureAwait(false);
            await SendAsync(writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("event_id", pending.EventId);
                writer.WriteString("type", "input_audio_buffer.commit");
                writer.WriteEndObject();
            }, cancellationToken).ConfigureAwait(false);
            _commitSequence = pending.DispatchSequence;
            _audioSinceCommit = false;
            return new()
            {
                OperationId = request.OperationId,
                ProviderSessionEpoch = ProviderSessionEpoch,
                DispatchSequence = pending.DispatchSequence
            };
        }
        finally { _sendGate.Release(); }
    }

    public async IAsyncEnumerable<StreamingSpeechToTextObservation> ReadObservationsAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        EnsureReady();
        if (Interlocked.Exchange(ref _readerClaimed, 1) != 0)
            throw new InvalidOperationException("A retained STT participant has exactly one observation reader.");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        while (State == StreamingSpeechToTextParticipantState.Ready)
        {
            OpenAIRealtimeSttSocketMessage message = default;
            var stopped = false;
            try { message = await _socket!.ReceiveAsync(linked.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
            {
                stopped = true;
            }
            catch
            {
                if (State is StreamingSpeechToTextParticipantState.Stopping or StreamingSpeechToTextParticipantState.Stopped)
                    yield break;
                SetState(StreamingSpeechToTextParticipantState.Faulted);
                throw;
            }
            if (stopped)
            {
                yield return Observation(StreamingSpeechToTextObservationKind.SessionClosed, "session.stopped");
                yield break;
            }
            if (message.IsClose)
            {
                SetState(StreamingSpeechToTextParticipantState.Stopped);
                yield return Observation(StreamingSpeechToTextObservationKind.SessionClosed, "session.closed");
                yield break;
            }
            if (message.CapacityExceeded)
            {
                yield return Observation(StreamingSpeechToTextObservationKind.Error, "oversized") with
                { SafeCode = "provider-message-capacity-exceeded", EvidenceSha256 = message.EvidenceSha256 };
                continue;
            }
            StreamingSpeechToTextObservation? observation;
            try { observation = ParseObservation(message.Payload); }
            catch
            {
                SetState(StreamingSpeechToTextParticipantState.Faulted);
                throw;
            }
            if (observation is not null) yield return observation;
        }
    }

    public ValueTask<StreamingSpeechToTextUpdateDisposition> UpdateAsync(
        StreamingSpeechToTextUpdateRequest request, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        EnsureReady();
        var unchanged = string.Equals(request.LanguageCode, _request!.LanguageCode,
            StringComparison.OrdinalIgnoreCase) && (request.Keyterms is null ||
            request.Keyterms.SequenceEqual(_request.Keyterms, StringComparer.Ordinal));
        // OpenAI supports session.update, but HPD does not claim it effective until
        // a correlated acknowledgement is retained. Replacement is the safe cut.
        return ValueTask.FromResult(unchanged ? StreamingSpeechToTextUpdateDisposition.Unchanged :
            StreamingSpeechToTextUpdateDisposition.ReconnectRequired);
    }

    public async ValueTask StopAsync(CancellationToken cancellationToken = default)
    {
        lock (_lifecycleSync)
        {
            if (_state is StreamingSpeechToTextParticipantState.Created or StreamingSpeechToTextParticipantState.Stopped)
            { _state = StreamingSpeechToTextParticipantState.Stopped; return; }
            if (_state == StreamingSpeechToTextParticipantState.Stopping) return;
            _state = StreamingSpeechToTextParticipantState.Stopping;
        }
        await _lifetime.CancelAsync().ConfigureAwait(false);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_shutdownTimeout);
        if (_socket is not null) await _socket.CloseAsync(timeout.Token).ConfigureAwait(false);
        if (!await _sendGate.WaitAsync(_shutdownTimeout, cancellationToken).ConfigureAwait(false))
            throw new TimeoutException("The retained STT send did not settle within the shutdown budget.");
        _sendGate.Release();
        SetState(StreamingSpeechToTextParticipantState.Stopped);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            if (_socket is not null)
            {
                if (_socket.IsOpen) await _socket.CloseAsync(CancellationToken.None).AsTask()
                    .WaitAsync(_shutdownTimeout).ConfigureAwait(false);
                await _socket.DisposeAsync().AsTask().WaitAsync(_shutdownTimeout).ConfigureAwait(false);
            }
        }
        finally { _lifetime.Dispose(); SetState(StreamingSpeechToTextParticipantState.Stopped); }
    }

    private async ValueTask SendSessionUpdateAsync(StreamingSpeechToTextConnectRequest request,
        CancellationToken cancellationToken) => await SendAsync(writer =>
    {
        writer.WriteStartObject(); writer.WriteString("type", "session.update");
        writer.WriteStartObject("session"); writer.WriteString("type", "transcription");
        writer.WriteStartObject("audio"); writer.WriteStartObject("input");
        writer.WriteStartObject("format"); writer.WriteString("type", "audio/pcm");
        writer.WriteNumber("rate", 24_000); writer.WriteEndObject();
        writer.WriteStartObject("transcription"); writer.WriteString("model", request.ModelId);
        if (!string.IsNullOrWhiteSpace(_options.Prompt)) writer.WriteString("prompt", _options.Prompt);
        var keywords = request.Keyterms.Count == 0 ? _options.Keywords ?? [] : request.Keyterms;
        if (keywords.Count > 0) { writer.WriteStartArray("keywords"); foreach (var value in keywords) writer.WriteStringValue(value); writer.WriteEndArray(); }
        if (!string.IsNullOrWhiteSpace(request.LanguageCode))
        {
            if (request.ModelId == "gpt-live-transcribe")
            { writer.WriteStartArray("languages"); writer.WriteStringValue(request.LanguageCode); writer.WriteEndArray(); }
            else writer.WriteString("language", request.LanguageCode);
        }
        if (!string.IsNullOrWhiteSpace(_options.RealtimeDelay)) writer.WriteString("delay", _options.RealtimeDelay);
        writer.WriteEndObject();
        if (request.CommitStrategy == StreamingSpeechToTextCommitStrategy.ProviderVoiceActivityDetection)
        {
            writer.WriteStartObject("turn_detection"); writer.WriteString("type", "server_vad");
            writer.WriteNumber("threshold", _options.ServerVadThreshold ?? ServerVadThreshold);
            writer.WriteNumber("prefix_padding_ms", _options.ServerVadPrefixPaddingMilliseconds ?? ServerVadPrefixPaddingMs);
            writer.WriteNumber("silence_duration_ms", _options.ServerVadSilenceDurationMilliseconds ?? ServerVadSilenceDurationMs);
            writer.WriteEndObject();
        }
        else writer.WriteNull("turn_detection");
        writer.WriteEndObject();
        writer.WriteEndObject(); writer.WriteEndObject(); writer.WriteEndObject();
    }, cancellationToken, 65_536).ConfigureAwait(false);

    private async ValueTask SendAsync(Action<Utf8JsonWriter> write, CancellationToken cancellationToken,
        int maximumBytes = 262_144)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream)) write(writer);
        if (stream.Length > maximumBytes)
            throw new InvalidDataException("OpenAI realtime outbound message exceeded its capacity bound.");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        await _socket!.SendTextAsync(stream.ToArray(), linked.Token).ConfigureAwait(false);
    }

    private async ValueTask<JsonDocument> ReceiveDocumentAsync(CancellationToken cancellationToken)
    {
        var message = await _socket!.ReceiveAsync(cancellationToken).ConfigureAwait(false);
        if (message.IsClose || message.CapacityExceeded)
            throw new InvalidDataException("OpenAI closed or exceeded capacity before session readiness.");
        return JsonDocument.Parse(message.Payload);
    }

    private StreamingSpeechToTextObservation? ParseObservation(ReadOnlyMemory<byte> payload)
    {
        try
        {
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            var type = String(root, "type") ?? "unknown";
            return type switch
            {
                "conversation.item.input_audio_transcription.delta" => Delta(root, type),
                "conversation.item.input_audio_transcription.completed" => Completed(root, type, payload.Span),
                "conversation.item.input_audio_transcription.failed" => ItemFailed(root, type, payload.Span),
                "error" => ProviderError(root, type, payload.Span),
                "input_audio_buffer.committed" => BindCommittedItem(root, payload.Span),
                "session.created" or "session.updated" or "rate_limits.updated" or
                    "input_audio_buffer.cleared" or "input_audio_buffer.speech_started" or
                    "input_audio_buffer.speech_stopped" => null,
                _ => Observation(StreamingSpeechToTextObservationKind.Unknown, type) with
                    { EvidenceSha256 = Digest(payload.Span) }
            };
        }
        catch (JsonException)
        {
            return Observation(StreamingSpeechToTextObservationKind.Error, "malformed") with
            { SafeCode = "malformed-provider-message", EvidenceSha256 = Digest(payload.Span) };
        }
    }

    private StreamingSpeechToTextObservation Observation(StreamingSpeechToTextObservationKind kind,
        string eventType) => new()
    {
        ProviderSessionEpoch = ProviderSessionEpoch,
        Sequence = checked(++_observationSequence), Kind = kind, ProviderEventType = eventType
    };

    private StreamingSpeechToTextObservation Delta(JsonElement root, string type)
    {
        var itemId = RequireItem(root);
        var text = AppendDelta(itemId, root);
        string? operationId;
        lock (_correlationSync)
            operationId = _items.TryGetValue(itemId, out var owed) ? owed.OperationId
                : _expired.TryGetValue(itemId, out var late) ? late : null;
        return Observation(StreamingSpeechToTextObservationKind.PartialTranscript, type) with
        { Text = text, CommitOperationId = operationId };
    }

    private StreamingSpeechToTextObservation Completed(JsonElement root, string type, ReadOnlySpan<byte> payload)
    {
        var itemId = RequireItem(root);
        var transcript = String(root, "transcript") ??
            throw new InvalidDataException("OpenAI transcription completion omitted transcript text.");
        if (!TryTakeItem(itemId, out var operationId))
            return CorrelationError(type, payload);
        _partials.Remove(itemId);
        return Observation(StreamingSpeechToTextObservationKind.CommittedTranscript, type) with
        { Text = transcript, LanguageCode = FirstLanguage(root), CommitOperationId = operationId };
    }

    // One item's transcription failed: the commit is answered, and the session goes on (LiveKit logs it and continues).
    private StreamingSpeechToTextObservation ItemFailed(JsonElement root, string type, ReadOnlySpan<byte> payload)
    {
        var itemId = String(root, "item_id");
        string? operationId = null;
        if (itemId is not null)
        {
            TryTakeItem(itemId, out operationId);
            _partials.Remove(itemId);
        }
        return Observation(StreamingSpeechToTextObservationKind.Error, type) with
        {
            SafeCode = TranscriptionFailedCode, CommitOperationId = operationId,
            Detail = Bound(NestedString(root, "error", "message")), EvidenceSha256 = Digest(payload)
        };
    }

    // input_audio_buffer_commit_empty answers the commit that caused it with an empty transcript; other errors are errors.
    private StreamingSpeechToTextObservation? ProviderError(JsonElement root, string type, ReadOnlySpan<byte> payload)
    {
        var code = NestedString(root, "error", "code");
        if (code == CommitEmptyCode)
        {
            var eventId = NestedString(root, "error", "event_id");
            PendingProviderCommit? empty = null;
            lock (_correlationSync)
            {
                if (eventId is not null && _unacknowledged.TryPeek(out var head) && head.EventId == eventId)
                    empty = _unacknowledged.Dequeue();
                else if (eventId is not null && _unacknowledged.Any(pending => pending.EventId == eventId))
                {
                    var kept = _unacknowledged.Where(pending => pending.EventId != eventId).ToArray();
                    empty = _unacknowledged.First(pending => pending.EventId == eventId);
                    _unacknowledged.Clear();
                    foreach (var pending in kept) _unacknowledged.Enqueue(pending);
                }
            }
            // Not ours (or already answered): harmless, nothing to report.
            return empty is null ? null : Observation(StreamingSpeechToTextObservationKind.CommittedTranscript, CommitEmptyCode) with
            { Text = string.Empty, CommitOperationId = empty.OperationId };
        }
        return Observation(StreamingSpeechToTextObservationKind.Error, type) with
        {
            SafeCode = code is { Length: > 0 and <= 64 } && code.All(static c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.')
                ? code
                : "openai-realtime-error",
            Detail = Bound(NestedString(root, "error", "message")), EvidenceSha256 = Digest(payload)
        };
    }

    /// <summary>The safe code of an item whose transcription failed (the session goes on).</summary>
    internal const string TranscriptionFailedCode = "openai-realtime-transcription-failed";

    /// <summary>OpenAI's error code for a commit with no (or too little) audio.</summary>
    internal const string CommitEmptyCode = "input_audio_buffer_commit_empty";

    private bool TryTakeItem(string itemId, out string? operationId)
    {
        lock (_correlationSync)
        {
            if (_items.Remove(itemId, out var owed))
            {
                operationId = owed.OperationId;
                return true;
            }
            // A transcript later than the commit timeout still names its commit; the leg drops it if its turn went.
            if (_expired.Remove(itemId, out operationId))
                return true;
        }
        operationId = null;
        // A server commit's transcript may follow an item this participant did not see bound; a manual one may not.
        return ServerCommits;
    }

    private string AppendDelta(string itemId, JsonElement root)
    {
        var delta = String(root, "delta");
        if (delta is null)
            throw new InvalidDataException("OpenAI transcription delta omitted text.");
        if (!_partials.TryGetValue(itemId, out var text))
        {
            if (_partials.Count >= 8)
                DropAbandonedPartials();
            if (_partials.Count >= 8)
                throw new InvalidDataException("OpenAI transcription item residence exceeded its bound.");
            text = new StringBuilder();
            _partials.Add(itemId, text);
        }
        if (text.Length + delta.Length > 65_536)
            throw new InvalidDataException("OpenAI transcription text exceeded its bound.");
        text.Append(delta);
        return text.ToString();
    }

    // Binds a committed item to the oldest commit sent; under server turn detection the server commits on its own.
    private StreamingSpeechToTextObservation? BindCommittedItem(JsonElement root, ReadOnlySpan<byte> payload)
    {
        var itemId = String(root, "item_id");
        if (string.IsNullOrWhiteSpace(itemId))
            return CorrelationError("input_audio_buffer.committed", payload);
        lock (_correlationSync)
        {
            ExpireLocked();
            if (_items.ContainsKey(itemId) || _items.Count >= MaximumItems)
                return CorrelationError("input_audio_buffer.committed", payload);
            if (_unacknowledged.TryDequeue(out var pending))
            {
                if (Expired(pending.SentAt))
                    RememberExpiredLocked(itemId, pending.OperationId);
                else
                    _items.Add(itemId, new OwedItem(pending.OperationId, pending.SentAt));
            }
            else if (ServerCommits)
                _items.Add(itemId, new OwedItem(null, _time.GetTimestamp()));
            else
                return CorrelationError("input_audio_buffer.committed", payload);
        }
        return null;
    }

    private bool Expired(long sentAt) => _time.GetElapsedTime(sentAt) >= _commitTimeout;

    // Commits sent within the commit timeout and not yet acknowledged. Older ones stay queued, so a late acknowledgement
    // still binds to the commit it answers (OpenAI acknowledges in order), but no longer count against the limit.
    private int LiveUnacknowledgedLocked()
    {
        var live = 0;
        foreach (var pending in _unacknowledged)
            if (!Expired(pending.SentAt))
                live++;
        return live;
    }

    // Moves items whose transcript is overdue out of the owed set, and drops unacknowledged commits that are both overdue
    // and beyond what the queue may hold.
    private void ExpireLocked()
    {
        List<string>? overdue = null;
        foreach (var (itemId, owed) in _items)
            if (Expired(owed.SentAt))
                (overdue ??= []).Add(itemId);
        if (overdue is not null)
            foreach (var itemId in overdue)
            {
                _items.Remove(itemId, out var owed);
                RememberExpiredLocked(itemId, owed!.OperationId);
            }
        while (_unacknowledged.Count > MaximumItems + ExpiredItems && _unacknowledged.TryPeek(out var head) && Expired(head.SentAt))
            _unacknowledged.Dequeue();
    }

    private void RememberExpiredLocked(string itemId, string? operationId)
    {
        if (!_expired.TryAdd(itemId, operationId))
            return;
        _expiredOrder.Enqueue(itemId);
        while (_expiredOrder.Count > ExpiredItems)
            _expired.Remove(_expiredOrder.Dequeue());
    }

    // Partial text of items no longer owed (expired and forgotten, or answered); reader thread only, as _partials is.
    private void DropAbandonedPartials()
    {
        List<string>? abandoned = null;
        lock (_correlationSync)
        {
            foreach (var itemId in _partials.Keys)
                if (!_items.ContainsKey(itemId) && !_expired.ContainsKey(itemId))
                    (abandoned ??= []).Add(itemId);
        }
        if (abandoned is not null)
            foreach (var itemId in abandoned)
                _partials.Remove(itemId);
    }

    private static string RequireItem(JsonElement root)
    {
        var itemId = String(root, "item_id");
        if (string.IsNullOrWhiteSpace(itemId))
            throw new InvalidDataException("OpenAI transcription event omitted its item.");
        if (!root.TryGetProperty("content_index", out var index) || index.ValueKind != JsonValueKind.Number ||
            !index.TryGetInt32(out var contentIndex) || contentIndex != 0)
            throw new InvalidDataException("OpenAI transcription event has an unsupported content index.");
        return itemId;
    }

    private StreamingSpeechToTextObservation CorrelationError(string eventType, ReadOnlySpan<byte> payload) =>
        Observation(StreamingSpeechToTextObservationKind.Error, eventType) with
        { SafeCode = "openai-realtime-correlation-failed", EvidenceSha256 = Digest(payload) };

    private Uri BuildUri(string modelId)
    {
        var builder = new UriBuilder(_endpoint);
        builder.Scheme = builder.Scheme == Uri.UriSchemeHttps ? "wss" :
            builder.Scheme == Uri.UriSchemeHttp ? "ws" : builder.Scheme;
        builder.Path = builder.Path.TrimEnd('/') + "/realtime";
        // A transcription session is opened by intent; the model goes in the session's
        // audio.input.transcription.model (session.update). "?model=" opens a conversation session,
        // which refuses transcription models.
        builder.Query = "intent=transcription";
        return builder.Uri;
    }

    private static void ValidateConnectRequest(StreamingSpeechToTextConnectRequest request)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ModelId);
        if (request.ModelId is not ("gpt-live-transcribe" or "gpt-transcribe"))
            throw new NotSupportedException(
                "OpenAI retained STT requires gpt-live-transcribe or gpt-transcribe.");
        // Server turn detection exists for gpt-transcribe only; the realtime-only models reject turn_detection.
        if (request.CommitStrategy == StreamingSpeechToTextCommitStrategy.ProviderVoiceActivityDetection &&
            request.ModelId != "gpt-transcribe")
            throw new NotSupportedException(
                $"OpenAI {request.ModelId} has no provider turn detection; use manual commit (gpt-transcribe has both).");
        if (request.AudioFormat.SampleRateHz is < 8_000 or > 192_000 || request.AudioFormat.ChannelCount != 1 ||
            request.AudioFormat.BitsPerSample != 16 ||
            !string.Equals(request.AudioFormat.Encoding, "pcm", StringComparison.OrdinalIgnoreCase))
            throw new NotSupportedException("OpenAI retained STT requires mono PCM16 input between 8 and 192 kHz.");
        if (request.Keyterms.Count > 100 || request.Keyterms.Sum(static value => value.Length) > 10_000 ||
            request.Keyterms.Any(static value => value.Length > 100 ||
            value.IndexOfAny(['<', '>', '\r', '\n']) >= 0))
            throw new ArgumentOutOfRangeException(nameof(request), "OpenAI realtime keywords are invalid or unbounded.");
    }

    private void ValidateOptions()
    {
        if (_options.Prompt?.Length > 8_192)
            throw new ArgumentOutOfRangeException(nameof(_options), "OpenAI realtime prompt exceeds its capacity bound.");
        if (_options.Keywords is { } keywords && (keywords.Length > 100 ||
            keywords.Sum(static value => value.Length) > 10_000 ||
            keywords.Any(static value => value.Length > 100 || value.IndexOfAny(['<', '>', '\r', '\n']) >= 0)))
            throw new ArgumentOutOfRangeException(nameof(_options), "OpenAI realtime keywords are invalid or unbounded.");
        if (_options.RealtimeDelay is { } delay && delay is not ("minimal" or "low" or "medium" or "high" or "xhigh"))
            throw new ArgumentOutOfRangeException(nameof(_options), "OpenAI realtime delay is unsupported.");
        if (OpenAISttOptions.ValidateServerVad(_options) is { } vadError)
            throw new ArgumentOutOfRangeException(nameof(_options), vadError);
    }

    private void ValidateUpdatedSession(JsonElement root, StreamingSpeechToTextConnectRequest request)
    {
        if (!root.TryGetProperty("session", out var session) ||
            String(session, "type") != "transcription" ||
            !TryNested(session, out var input, "audio", "input") ||
            !TryNested(input, out var format, "format") || String(format, "type") != "audio/pcm" ||
            !format.TryGetProperty("rate", out var rate) || !rate.TryGetInt32(out var rateValue) || rateValue != 24_000 ||
            !TryNested(input, out var transcription, "transcription") ||
            String(transcription, "model") != request.ModelId ||
            !input.TryGetProperty("turn_detection", out var turnDetection) ||
            (request.CommitStrategy == StreamingSpeechToTextCommitStrategy.ProviderVoiceActivityDetection
                ? turnDetection.ValueKind != JsonValueKind.Object || String(turnDetection, "type") != "server_vad"
                : turnDetection.ValueKind != JsonValueKind.Null))
            throw new InvalidDataException("OpenAI did not acknowledge the requested retained transcription session.");
        if (!string.IsNullOrWhiteSpace(request.LanguageCode))
        {
            var languageMatches = request.ModelId == "gpt-live-transcribe"
                ? transcription.TryGetProperty("languages", out var languages) &&
                  languages.ValueKind == JsonValueKind.Array && languages.GetArrayLength() == 1 &&
                  languages[0].ValueKind == JsonValueKind.String && languages[0].GetString() == request.LanguageCode
                : String(transcription, "language") == request.LanguageCode;
            if (!languageMatches)
                throw new InvalidDataException("OpenAI did not acknowledge the requested transcription language.");
        }
        if (!string.IsNullOrWhiteSpace(_options.Prompt) && String(transcription, "prompt") != _options.Prompt)
            throw new InvalidDataException("OpenAI did not acknowledge the requested transcription prompt.");
        var expectedKeywords = request.Keyterms.Count == 0 ? _options.Keywords ?? [] : request.Keyterms;
        if (expectedKeywords.Count > 0 && (!transcription.TryGetProperty("keywords", out var keywords) ||
            keywords.ValueKind != JsonValueKind.Array ||
            !keywords.EnumerateArray().Select(static value => value.GetString()).SequenceEqual(expectedKeywords)))
            throw new InvalidDataException("OpenAI did not acknowledge the requested transcription keywords.");
        if (!string.IsNullOrWhiteSpace(_options.RealtimeDelay) &&
            String(transcription, "delay") != _options.RealtimeDelay)
            throw new InvalidDataException("OpenAI did not acknowledge the requested transcription delay.");
    }

    private static void ValidateChunkBound(StreamingSpeechToTextAudioChunk chunk,
        StreamingSpeechToTextAudioFormat format)
    {
        var bytesPerSecond = checked(format.SampleRateHz * format.ChannelCount * format.BitsPerSample / 8);
        if (chunk.Payload.Length > bytesPerSecond)
            throw new ArgumentOutOfRangeException(nameof(chunk), "One wire audio item cannot exceed one second.");
    }

    private byte[] ResampleTo24Khz(ReadOnlySpan<byte> input, int inputRate)
    {
        if ((input.Length & 1) != 0) throw new InvalidDataException("PCM16 input must be sample-aligned.");
        var maximumSamples = checked((int)((_resampleWeight + (long)(input.Length / 2) * 24_000) / inputRate));
        var output = new byte[checked(maximumSamples * sizeof(short))];
        var written = 0;
        for (var offset = 0; offset < input.Length; offset += sizeof(short))
        {
            var sample = BinaryPrimitives.ReadInt16LittleEndian(input[offset..]);
            var remaining = 24_000L;
            while (remaining > 0)
            {
                var accepted = Math.Min(remaining, inputRate - _resampleWeight);
                _weightedSampleSum += sample * accepted;
                _resampleWeight += accepted;
                remaining -= accepted;
                if (_resampleWeight != inputRate) continue;
                var rounded = _weightedSampleSum >= 0
                    ? (_weightedSampleSum + inputRate / 2) / inputRate
                    : (_weightedSampleSum - inputRate / 2) / inputRate;
                BinaryPrimitives.WriteInt16LittleEndian(output.AsSpan(written),
                    checked((short)Math.Clamp(rounded, short.MinValue, short.MaxValue)));
                written += sizeof(short);
                _resampleWeight = 0;
                _weightedSampleSum = 0;
            }
        }
        return written == output.Length ? output : output[..written];
    }

    private byte[] FlushResampler()
    {
        if (_resampleWeight == 0) return [];
        var rounded = _weightedSampleSum >= 0
            ? (_weightedSampleSum + _resampleWeight / 2) / _resampleWeight
            : (_weightedSampleSum - _resampleWeight / 2) / _resampleWeight;
        var output = new byte[sizeof(short)];
        BinaryPrimitives.WriteInt16LittleEndian(output,
            checked((short)Math.Clamp(rounded, short.MinValue, short.MaxValue)));
        _resampleWeight = 0;
        _weightedSampleSum = 0;
        return output;
    }

    private static void RequireEvent(JsonElement root, string expected)
    {
        var actual = String(root, "type");
        if (actual == "error") throw new InvalidDataException(Bound(NestedString(root, "error", "message")) ?? "OpenAI session failed.");
        if (!string.Equals(actual, expected, StringComparison.Ordinal))
            throw new InvalidDataException($"OpenAI expected {expected} before retained readiness.");
    }
    private static string? String(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static string? NestedString(JsonElement root, string parent, string name) =>
        root.TryGetProperty(parent, out var value) && value.ValueKind == JsonValueKind.Object ? String(value, name) : null;
    private static bool TryNested(JsonElement root, out JsonElement value, params string[] path)
    {
        value = root;
        foreach (var name in path)
        {
            if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(name, out value))
                return false;
        }
        return true;
    }
    private static string? FirstLanguage(JsonElement root) =>
        root.TryGetProperty("languages", out var values) && values.ValueKind == JsonValueKind.Array &&
        values.GetArrayLength() > 0 ? String(values[0], "code") : null;
    private static string? Bound(string? value) => value is null ? null : value[..Math.Min(value.Length, 1024)];
    private static string Digest(ReadOnlySpan<byte> payload) =>
        Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
    private void EnsureReady()
    {
        if (State != StreamingSpeechToTextParticipantState.Ready || _socket is null || !_socket.IsOpen)
            throw new InvalidOperationException("The retained STT participant is not ready.");
    }
    private void SetState(StreamingSpeechToTextParticipantState state)
    { lock (_lifecycleSync) _state = state; }
}

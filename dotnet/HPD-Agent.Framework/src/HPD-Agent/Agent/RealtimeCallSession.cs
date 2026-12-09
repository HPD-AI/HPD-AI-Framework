#pragma warning disable MEAI001 // HPD pins Microsoft.Extensions.AI 10.11 while adopting its experimental realtime and media contracts.
using Microsoft.Extensions.AI;
using Pipe = System.Threading.Channels;

namespace HPD.Agent;

/// <summary>
/// The realtime model session of one live call: the caller's audio streams into it, and every realtime turn of the call
/// runs on it. A call adds it to its channel as a capability (<c>AgentChannel.AddCapability</c>); a turn that runs on
/// the realtime transport for that channel then uses this session instead of the agent's own, and the call disposes it
/// when the call ends, which closes the provider session.
/// </summary>
/// <remarks>
/// <para>
/// The provider session opens on the call's first turn, with that turn's instructions and tools, because the agent and
/// its realtime client are known only then. Audio appended before that is held (up to <see cref="MaxBufferedAudio"/>,
/// oldest dropped first) and sent when the session opens.
/// </para>
/// <para>
/// The provider's own turn detection is off: the call decides when the caller's turn ended, calls
/// <see cref="CommitTurnAsync"/>, and then sends the turn's input to the channel with the same message ID. The input's
/// user message gets the provider's transcript of the audio as its text.
/// </para>
/// <para>
/// Once open, the session is the only reader of the provider session's events, for the whole call: a provider session
/// has one reader (<c>IRealtimeClientSession.GetStreamingResponseAsync</c> cannot be called concurrently), and the
/// call's events arrive between turns too, while a turn waits on a permission request. Events of an answer commit
/// (<see cref="CommitAnswerAsync"/>) go to its <see cref="RealtimeCallAnswer"/>; the provider's acknowledgement of a
/// deleted item is dropped; every other event is queued, in order, for the call's realtime turns.
/// </para>
/// <para>Audio in and out is 16-bit little-endian mono PCM at <see cref="SampleRate"/>.</para>
/// </remarks>
public sealed class RealtimeCallSession : IAsyncDisposable
{
    /// <summary>The sample rate realtime models take and produce by default: 24 kHz.</summary>
    public const int DefaultSampleRate = AudioContent.DefaultRealtimeInputSampleRate;

    private readonly object _gate = new();
    private readonly SemaphoreSlim _opening = new(1, 1);
    private readonly Queue<RealtimeClientMessage> _held = new();
    private readonly HashSet<string> _committedTurns = new(StringComparer.Ordinal);
    // Commits sent and not yet answered by the provider's user item, oldest first.
    private readonly LinkedList<PendingCommit> _pendingCommits = new();
    // The provider's input item of each answered turn commit, and the user message it is.
    private readonly Dictionary<string, string> _itemMessages = new(StringComparer.Ordinal);
    // The provider's input item of each answered answer commit, while its answer listens.
    private readonly Dictionary<string, RealtimeCallAnswer> _answerItems = new(StringComparer.Ordinal);
    // The client event IDs of the deletes sent, so the provider's errors about them reach no turn.
    private readonly HashSet<string> _deleteEventIds = new(StringComparer.Ordinal);
    // Transcripts of input items no commit has claimed yet: a provider can transcribe the caller's audio while it streams,
    // before the commit that makes it an item (and before the item event). They wait for the item, so an answer's
    // transcript never reaches a turn and a turn's never an answer.
    private readonly Dictionary<string, List<InputAudioTranscriptionRealtimeServerMessage>> _unclaimedTranscripts =
        new(StringComparer.Ordinal);
    // The caller's transcripts of the call's turns, for the call to publish as they arrive (PublishesCallerTranscripts),
    // and each item's text so far.
    private readonly Pipe.Channel<RealtimeCallerTranscript> _callerTranscripts =
        Pipe.Channel.CreateUnbounded<RealtimeCallerTranscript>(new Pipe.UnboundedChannelOptions { SingleReader = true });
    private readonly Dictionary<string, string> _callerSoFar = new(StringComparer.Ordinal);
    private readonly long _maxHeldBytes;
    private long _heldBytes;
    private bool _disposed;
    // The events for the call's turns, and the loop that reads the provider session, once it is open.
    private Pipe.Channel<RealtimeServerMessage>? _turnEvents;
    private CancellationTokenSource? _readStop;
    private Task? _reading;

    /// <summary>Creates the session of one call; nothing is opened until the call's first realtime turn.</summary>
    /// <param name="sampleRate">The rate of the audio in and out. Default: 24 kHz.</param>
    /// <param name="maxBufferedAudio">How much audio to hold before the session opens. Default: 30 seconds.</param>
    public RealtimeCallSession(int sampleRate = DefaultSampleRate, TimeSpan? maxBufferedAudio = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        var max = maxBufferedAudio ?? TimeSpan.FromSeconds(30);
        ArgumentOutOfRangeException.ThrowIfLessThan(max, TimeSpan.Zero, nameof(maxBufferedAudio));
        SampleRate = sampleRate;
        MaxBufferedAudio = max;
        _maxHeldBytes = (long)(max.TotalSeconds * sampleRate * sizeof(short));
    }

    /// <summary>The rate of the audio in and out, in samples per second.</summary>
    public int SampleRate { get; }

    /// <summary>
    /// Whether the call publishes the caller's transcripts of its turns itself, as they arrive
    /// (<see cref="ReadCallerTranscriptsAsync"/>), instead of the turn that reads them. A turn reads the provider's events
    /// only while it runs, so a transcript that arrives while the turn waits on a tool call or a permission request would
    /// otherwise be published only once the turn goes on. The turn still makes the transcript its message's text.
    /// </summary>
    public bool PublishesCallerTranscripts { get; init; }

    /// <summary>
    /// The caller's transcripts of the call's turns as the provider sends them, each under the turn's user message: the
    /// text so far, then the final text. Only with <see cref="PublishesCallerTranscripts"/>; ends with the call. Failed
    /// transcripts are not included: the turn reports them.
    /// </summary>
    public IAsyncEnumerable<RealtimeCallerTranscript> ReadCallerTranscriptsAsync(CancellationToken cancellationToken = default) =>
        _callerTranscripts.Reader.ReadAllAsync(cancellationToken);

    /// <summary>
    /// True when the call publishes the transcript of the provider's input item <paramref name="itemId"/> itself: it is a
    /// committed turn's, and <see cref="PublishesCallerTranscripts"/> is on.
    /// </summary>
    internal bool PublishesTranscriptOf(string? itemId)
    {
        if (!PublishesCallerTranscripts || string.IsNullOrEmpty(itemId))
            return false;
        lock (_gate)
            return _itemMessages.TryGetValue(itemId, out var messageId) && _committedTurns.Contains(messageId);
    }

    /// <summary>The media type of the audio in and out: <c>audio/pcm;rate=</c><see cref="SampleRate"/>.</summary>
    public string MediaType => $"{AudioContent.PcmMediaType};rate={SampleRate}";

    /// <summary>How much audio is held before the session opens.</summary>
    public TimeSpan MaxBufferedAudio { get; }

    /// <summary>True once the call's first realtime turn opened the provider session, until it is disposed.</summary>
    public bool IsOpen
    {
        get
        {
            lock (_gate)
                return State.Session is not null && !_disposed;
        }
    }

    /// <summary>The provider session and the executor's state for it.</summary>
    internal RealtimeProviderSessionState State { get; } = new();

    /// <summary>
    /// Streams the caller's audio, 16-bit little-endian mono PCM at <see cref="SampleRate"/>, into the session's input
    /// buffer, in order. Before the session opens it is held.
    /// </summary>
    /// <param name="pcm16">The audio. It is copied.</param>
    /// <param name="cancellationToken">Cancels sending.</param>
    /// <exception cref="ObjectDisposedException">The session was disposed.</exception>
    public async ValueTask AppendAudioAsync(ReadOnlyMemory<byte> pcm16, CancellationToken cancellationToken = default)
    {
        if (pcm16.IsEmpty)
            return;
        var message = new InputAudioBufferAppendRealtimeClientMessage(
            new DataContent(pcm16.ToArray(), MediaType));
        await SendOrHoldAsync(message, pcm16.Length, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Ends the caller's turn: the audio appended since the last commit becomes the user message
    /// <paramref name="messageId"/>. Send the turn's input to the channel next, with that <c>MessageId</c>; the realtime
    /// turn that answers it asks the model for a response to this audio.
    /// </summary>
    /// <param name="messageId">The ID of the user message the turn becomes.</param>
    /// <param name="cancellationToken">Cancels sending.</param>
    /// <exception cref="ObjectDisposedException">The session was disposed.</exception>
    public async ValueTask CommitTurnAsync(string messageId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
        var commit = new InputAudioBufferCommitRealtimeClientMessage { MessageId = CreateCommitEventId() };
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _committedTurns.Add(messageId);
        }

        await SendOrHoldAsync(commit, 0, cancellationToken, new PendingCommit(commit.MessageId!, messageId)).ConfigureAwait(false);
    }

    /// <summary>
    /// Ends the caller's turn as an answer to a permission request, not a turn: the audio appended since the last commit
    /// becomes a user item of the model's conversation, and no response is asked for, so the model does not reply. The
    /// provider's transcript of it goes to the returned answer and never to a turn.
    /// </summary>
    /// <param name="messageId">
    /// The ID the caller's transcript events of the answer carry, and the user message's ID should the answer become a
    /// turn (<see cref="RealtimeCallAnswer.ContinueAsTurn"/>).
    /// </param>
    /// <param name="cancellationToken">Cancels sending.</param>
    /// <exception cref="ObjectDisposedException">The session was disposed.</exception>
    public async ValueTask<RealtimeCallAnswer> CommitAnswerAsync(string messageId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
        var answer = new RealtimeCallAnswer(this, messageId);
        var commit = new InputAudioBufferCommitRealtimeClientMessage { MessageId = CreateCommitEventId() };
        await SendOrHoldAsync(commit, 0, cancellationToken, new PendingCommit(commit.MessageId!, messageId, answer))
            .ConfigureAwait(false);
        return answer;
    }

    internal static string CreateCommitEventId() => $"commit_{Guid.NewGuid():N}";

    /// <summary>
    /// The events for the call's turns, in order, from the session's read loop. Ends when the provider session's events
    /// end, and throws what ended them; empty before the session opens.
    /// </summary>
    internal IAsyncEnumerable<RealtimeServerMessage> ReadTurnEventsAsync(CancellationToken cancellationToken)
    {
        Pipe.Channel<RealtimeServerMessage>? events;
        lock (_gate)
            events = _turnEvents;
        return events is null ? NoEventsAsync() : events.Reader.ReadAllAsync(cancellationToken);
    }

    private static async IAsyncEnumerable<RealtimeServerMessage> NoEventsAsync()
    {
        await Task.CompletedTask.ConfigureAwait(false);
        yield break;
    }

    /// <summary>
    /// The provider answered the oldest unanswered commit with the input item <paramref name="itemId"/>: transcripts of
    /// that item belong to the commit's user message, or to its answer. An item already answered is ignored.
    /// </summary>
    /// <returns>The answer the item is, or null when it is a turn's (or unknown).</returns>
    internal RealtimeCallAnswer? AcknowledgeCommittedItem(string itemId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(itemId);
        lock (_gate)
        {
            if (_answerItems.TryGetValue(itemId, out var known))
                return known;
            if (_itemMessages.ContainsKey(itemId) || _pendingCommits.First is not { } oldest)
                return null;
            _pendingCommits.RemoveFirst();
            if (oldest.Value.Answer is { } answer)
            {
                answer.ItemId = itemId;
                _answerItems[itemId] = answer;
                return answer;
            }
            _itemMessages[itemId] = oldest.Value.MessageId;
            return null;
        }
    }

    /// <summary>
    /// The provider rejected the client event <paramref name="eventId"/>; when it was a commit (an empty one), that
    /// commit will get no input item, and an answer's ends with no transcript. True when it was a commit of this session.
    /// </summary>
    internal bool RejectCommit(string? eventId)
    {
        if (string.IsNullOrEmpty(eventId))
            return false;
        lock (_gate)
        {
            for (var node = _pendingCommits.First; node is not null; node = node.Next)
            {
                if (!string.Equals(node.Value.EventId, eventId, StringComparison.Ordinal))
                    continue;
                _pendingCommits.Remove(node);
                node.Value.Answer?.End();
                return true;
            }
            return false;
        }
    }

    /// <summary>Records a commit the executor sent itself (uploaded audio), so its input item is answered in order.</summary>
    internal void RecordCommit(string eventId, string messageId)
    {
        lock (_gate)
            _pendingCommits.AddLast(new PendingCommit(eventId, messageId));
    }

    /// <summary>The user message whose audio is the provider's input item <paramref name="itemId"/>, once known.</summary>
    internal string? GetItemMessageId(string? itemId)
    {
        if (string.IsNullOrEmpty(itemId))
            return null;
        lock (_gate)
            return _itemMessages.TryGetValue(itemId, out var messageId) && messageId.Length > 0 ? messageId : null;
    }

    /// <summary>
    /// Closes the provider session and ends its read loop. Later appends and commits throw; later turns use the agent's
    /// own session.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        IRealtimeClientSession? session;
        CancellationTokenSource? readStop;
        Task? reading;
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            _held.Clear();
            _heldBytes = 0;
            readStop = _readStop;
            reading = _reading;
        }

        readStop?.Cancel();
        await State.SendLock.WaitAsync().ConfigureAwait(false);
        try
        {
            session = State.Session;
            State.Reset();
        }
        finally
        {
            State.SendLock.Release();
        }

        if (session is not null)
            await session.DisposeAsync().ConfigureAwait(false);
        if (reading is not null)
            await reading.ConfigureAwait(false);
        _callerTranscripts.Writer.TryComplete();
        readStop?.Dispose();
    }

    /// <summary>True when <paramref name="messageId"/> is a turn whose audio <see cref="CommitTurnAsync"/> committed.</summary>
    internal bool IsCommittedTurn(string? messageId)
    {
        if (messageId is null)
            return false;
        lock (_gate)
            return _committedTurns.Contains(messageId);
    }

    /// <summary>
    /// Opens the provider session on <paramref name="client"/> once, then sends the held audio and commits in order.
    /// </summary>
    /// <remarks>
    /// The caller's audio is not held up while the provider connects (which takes a second or more): it is held until
    /// the session is published, and the session is published only once everything held has reached it.
    /// </remarks>
    internal ValueTask<IRealtimeClientSession> OpenAsync(
        IRealtimeClient client,
        RealtimeSessionOptions options,
        CancellationToken cancellationToken)
        => OpenAsync(client, options, [], cancellationToken);

    /// <summary>
    /// Opens the provider session as <see cref="OpenAsync(IRealtimeClient, RealtimeSessionOptions, CancellationToken)"/>
    /// does, sending <paramref name="first"/> (the conversation so far) before the held audio and commits.
    /// </summary>
    internal async ValueTask<IRealtimeClientSession> OpenAsync(
        IRealtimeClient client,
        RealtimeSessionOptions options,
        IReadOnlyList<RealtimeClientMessage> first,
        CancellationToken cancellationToken)
    {
        await _opening.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (State.Session is { } open)
                    return open;
            }

            // A failure closes the new session and keeps everything held, so the next turn opens a new session and
            // sends it all again.
            var session = await client.CreateSessionAsync(options, cancellationToken).ConfigureAwait(false);
            try
            {
                await State.SendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                // What left the held queue for the new session, so a failure can put it back in front.
                var sent = new List<RealtimeClientMessage>();
                try
                {
                    foreach (var message in first)
                        await session.SendAsync(message, cancellationToken).ConfigureAwait(false);
                    while (true)
                    {
                        RealtimeClientMessage[] batch;
                        lock (_gate)
                        {
                            ObjectDisposedException.ThrowIf(_disposed, this);
                            if (_held.Count == 0)
                            {
                                // Everything held reached the session: from now on audio and commits go straight to it,
                                // and its events are read for the rest of the call.
                                State.Session = session;
                                StartReadingLocked(session);
                                break;
                            }
                            batch = _held.ToArray();
                            _held.Clear();
                            _heldBytes = 0;
                        }
                        sent.AddRange(batch);
                        foreach (var message in batch)
                            await session.SendAsync(message, cancellationToken).ConfigureAwait(false);
                    }
                }
                catch
                {
                    lock (_gate)
                    {
                        RealtimeClientMessage[] later = [.. _held];
                        _held.Clear();
                        _heldBytes = 0;
                        foreach (var message in sent.Concat(later))
                        {
                            _held.Enqueue(message);
                            if (message is InputAudioBufferAppendRealtimeClientMessage append)
                                _heldBytes += append.Content.Data.Length;
                        }
                    }
                    throw;
                }
                finally
                {
                    State.SendLock.Release();
                }
            }
            catch
            {
                try { await session.DisposeAsync().ConfigureAwait(false); }
                catch { }
                throw;
            }
            return session;
        }
        finally
        {
            _opening.Release();
        }
    }

    private async ValueTask SendOrHoldAsync(
        RealtimeClientMessage message,
        int bytes,
        CancellationToken cancellationToken,
        PendingCommit? commit = null)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            // Commits are answered in the order they are sent, held ones first.
            if (commit is not null)
                _pendingCommits.AddLast(commit);
            // Not open yet, or opening: held, without waiting for the provider.
            if (State.Session is null)
            {
                Hold(message, bytes);
                return;
            }
        }

        await State.SendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            IRealtimeClientSession? session;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                session = State.Session;
            }
            if (session is null)
                throw new ObjectDisposedException(nameof(RealtimeCallSession));
            await session.SendAsync(message, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            State.SendLock.Release();
        }
    }

    // Starts the loop that reads the provider session's events for the rest of the call. Under the gate.
    private void StartReadingLocked(IRealtimeClientSession session)
    {
        var events = Pipe.Channel.CreateUnbounded<RealtimeServerMessage>(new Pipe.UnboundedChannelOptions
        {
            SingleWriter = true
        });
        var stop = new CancellationTokenSource();
        _turnEvents = events;
        _readStop = stop;
        _reading = Task.Run(() => ReadAsync(session, events.Writer, stop.Token));
    }

    // The call's one reader of the provider session: routes each event to an answer, drops it, or queues it for the
    // turns. It ends when the provider's events end or the session is disposed; the turns' queue ends with it.
    private async Task ReadAsync(
        IRealtimeClientSession session,
        Pipe.ChannelWriter<RealtimeServerMessage> turns,
        CancellationToken cancellationToken)
    {
        Exception? failure = null;
        try
        {
            await foreach (var message in session.GetStreamingResponseAsync(cancellationToken).ConfigureAwait(false))
            {
                if (Route(message, turns) is { } deleteItem)
                    await TryDeleteAsync(deleteItem, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            // The call ended.
        }
        catch (Exception exception)
        {
            failure = exception;
        }
        finally
        {
            turns.TryComplete(failure);
            RealtimeCallAnswer[] listening;
            lock (_gate)
            {
                listening = [.. _answerItems.Values, .. _pendingCommits.Select(static commit => commit.Answer).OfType<RealtimeCallAnswer>()];
                _answerItems.Clear();
                _unclaimedTranscripts.Clear();
            }
            _callerTranscripts.Writer.TryComplete();
            foreach (var answer in listening)
                answer.End();
        }
    }

    // Where one event goes. Returns an item to delete: an answer's item whose delete was asked for before the provider
    // named it.
    private string? Route(RealtimeServerMessage message, Pipe.ChannelWriter<RealtimeServerMessage> turns)
    {
        switch (message)
        {
            case ConversationItemDeletedRealtimeServerMessage:
                // The acknowledgement of an answer's delete: nothing a turn reads.
                return null;

            case ErrorRealtimeServerMessage { OriginatingMessageId: { Length: > 0 } origin }:
                lock (_gate)
                {
                    // A delete the provider refused leaves the item in the model's conversation; it is no failed turn.
                    if (_deleteEventIds.Remove(origin))
                        return null;
                }
                // A rejected commit (an empty one) is no failed turn either.
                if (!RejectCommit(origin))
                    turns.TryWrite(message);
                return null;

            case ResponseOutputItemRealtimeServerMessage { Item: { Id: { Length: > 0 } itemId } item } itemMessage
                when (itemMessage.Type == RealtimeServerMessageType.ConversationItemAdded ||
                      itemMessage.Type == RealtimeServerMessageType.ConversationItemDone) &&
                     item.Role == ChatRole.User &&
                     !State.IsSubmittedItem(itemId):
                // The user item a commit created arrives in commit order, so it answers the oldest unanswered commit.
                lock (_gate)
                {
                    var answer = AcknowledgeCommittedItem(itemId);
                    if (answer is null)
                        turns.TryWrite(message);
                    // Transcripts that arrived before the item was claimed go where the item went.
                    if (_unclaimedTranscripts.Remove(itemId, out var early))
                    {
                        foreach (var transcript in early)
                            RouteTranscriptLocked(transcript, itemId, turns);
                    }
                    return answer?.TakePendingDelete();
                }

            case InputAudioTranscriptionRealtimeServerMessage { ItemId: { Length: > 0 } transcribedItem } transcription:
                lock (_gate)
                {
                    if (!_answerItems.ContainsKey(transcribedItem) && !_itemMessages.ContainsKey(transcribedItem))
                    {
                        // No commit has claimed the item yet: it waits for its item event.
                        if (!_unclaimedTranscripts.TryGetValue(transcribedItem, out var early))
                            _unclaimedTranscripts[transcribedItem] = early = [];
                        early.Add(transcription);
                        return null;
                    }
                    RouteTranscriptLocked(transcription, transcribedItem, turns);
                    return null;
                }

            default:
                turns.TryWrite(message);
                return null;
        }
    }

    // A transcript of a claimed item: to its answer, or to the turns (and, for a call turn's, to the call's transcripts).
    private void RouteTranscriptLocked(
        InputAudioTranscriptionRealtimeServerMessage transcription,
        string itemId,
        Pipe.ChannelWriter<RealtimeServerMessage> turns)
    {
        if (_answerItems.TryGetValue(itemId, out var answer))
        {
            answer.Hear(transcription);
            return;
        }
        turns.TryWrite(transcription);
        PublishCallerTranscriptLocked(transcription, itemId);
    }

    private void PublishCallerTranscriptLocked(InputAudioTranscriptionRealtimeServerMessage transcription, string itemId)
    {
        if (!PublishesCallerTranscripts ||
            !_itemMessages.TryGetValue(itemId, out var messageId) ||
            !_committedTurns.Contains(messageId))
            return;
        if (transcription.Type == RealtimeServerMessageType.InputAudioTranscriptionDelta)
        {
            var soFar = (_callerSoFar.TryGetValue(itemId, out var before) ? before : string.Empty) + transcription.Transcription;
            _callerSoFar[itemId] = soFar;
            if (!string.IsNullOrWhiteSpace(soFar))
                _callerTranscripts.Writer.TryWrite(
                    new RealtimeCallerTranscript(messageId, itemId, transcription.ContentIndex, soFar, IsFinal: false));
        }
        else if (transcription.Type == RealtimeServerMessageType.InputAudioTranscriptionCompleted)
        {
            _callerSoFar.Remove(itemId);
            if (!string.IsNullOrWhiteSpace(transcription.Transcription))
                _callerTranscripts.Writer.TryWrite(
                    new RealtimeCallerTranscript(messageId, itemId, transcription.ContentIndex, transcription.Transcription!, IsFinal: true));
        }
        else if (transcription.Type == RealtimeServerMessageType.InputAudioTranscriptionFailed)
        {
            _callerSoFar.Remove(itemId);
        }
    }

    /// <summary>
    /// Asks the provider to remove an answer's item from the model's conversation, once: now when the provider named the
    /// item, otherwise as soon as it does. False when it is not sent now (the item is not known yet, or the answer became
    /// a turn).
    /// </summary>
    internal async ValueTask<bool> DeleteAnswerAsync(RealtimeCallAnswer answer, CancellationToken cancellationToken)
    {
        string itemId;
        lock (_gate)
        {
            if (answer.RequestDelete() is not { } known)
                return false;
            itemId = known;
        }
        await SendDeleteAsync(itemId, cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// The answer is no answer after all (the request closed elsewhere first): its item becomes the user message
    /// <see cref="RealtimeCallAnswer.MessageId"/> of a turn, and its transcript, heard so far and to come, goes to the
    /// turns. Send the turn's input to the channel next, with that <c>MessageId</c>.
    /// </summary>
    internal void ContinueAsTurn(RealtimeCallAnswer answer)
    {
        lock (_gate)
        {
            if (_disposed || !answer.BecomeTurn(out var heard))
                return;
            _committedTurns.Add(answer.MessageId);
            if (answer.ItemId is { } itemId)
            {
                _answerItems.Remove(itemId);
                _itemMessages[itemId] = answer.MessageId;
            }
            else
            {
                foreach (var commit in _pendingCommits)
                {
                    if (ReferenceEquals(commit.Answer, answer))
                        commit.Answer = null;
                }
            }
            // Under the gate, so a later transcript of the item, which the loop now queues for the turns, comes after.
            foreach (var message in heard)
            {
                _turnEvents?.Writer.TryWrite(message);
                if (message is InputAudioTranscriptionRealtimeServerMessage { ItemId: { Length: > 0 } heardItem } transcription)
                    PublishCallerTranscriptLocked(transcription, heardItem);
            }
        }
    }

    private async ValueTask TryDeleteAsync(string itemId, CancellationToken cancellationToken)
    {
        try
        {
            await SendDeleteAsync(itemId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // The item stays in the model's conversation; the call goes on.
        }
    }

    private async ValueTask SendDeleteAsync(string itemId, CancellationToken cancellationToken)
    {
        var delete = new DeleteConversationItemRealtimeClientMessage(itemId) { MessageId = $"delete_{Guid.NewGuid():N}" };
        lock (_gate)
            _deleteEventIds.Add(delete.MessageId);
        await SendOrHoldAsync(delete, 0, cancellationToken).ConfigureAwait(false);
    }

    // Holds a message until the session opens; drops the oldest audio past the limit, never a commit.
    private void Hold(RealtimeClientMessage message, int bytes)
    {
        _held.Enqueue(message);
        _heldBytes += bytes;
        while (_heldBytes > _maxHeldBytes)
        {
            var dropped = false;
            var count = _held.Count;
            for (var i = 0; i < count; i++)
            {
                var item = _held.Dequeue();
                if (!dropped && item is InputAudioBufferAppendRealtimeClientMessage append)
                {
                    _heldBytes -= append.Content.Data.Length;
                    dropped = true;
                    continue;
                }
                _held.Enqueue(item);
            }
            if (!dropped)
                break;
        }
    }

    private sealed class PendingCommit(string eventId, string messageId, RealtimeCallAnswer? answer = null)
    {
        public string EventId { get; } = eventId;

        public string MessageId { get; } = messageId;

        /// <summary>The answer the commit is; null for a turn's commit (or an answer that became a turn).</summary>
        public RealtimeCallAnswer? Answer { get; set; } = answer;
    }
}

/// <summary>
/// The caller's speech committed as an answer to a permission request (<see cref="RealtimeCallSession.CommitAnswerAsync"/>):
/// its transcript, and what becomes of its item in the model's conversation.
/// </summary>
/// <remarks>
/// Once the answer is taken, <see cref="DeleteAsync"/> removes the item, so the model's conversation matches the thread,
/// which stores no message for an answer. When the request closed elsewhere first, <see cref="ContinueAsTurn"/> makes the
/// item an ordinary turn instead.
/// </remarks>
public sealed class RealtimeCallAnswer
{
    private readonly RealtimeCallSession _session;
    private readonly Pipe.Channel<RealtimeCallAnswerTranscript> _transcripts =
        Pipe.Channel.CreateUnbounded<RealtimeCallAnswerTranscript>(new Pipe.UnboundedChannelOptions { SingleWriter = true });
    // The provider's transcript events of the item, kept for the turns should the answer become a turn. Under the
    // session's gate, as is every field below.
    private readonly List<RealtimeServerMessage> _heard = [];
    private string _soFar = string.Empty;
    private bool _deleteRequested;
    private bool _deleteSent;
    private bool _turned;
    private string? _itemId;

    internal RealtimeCallAnswer(RealtimeCallSession session, string messageId)
    {
        _session = session;
        MessageId = messageId;
    }

    /// <summary>The ID the answer's transcript events carry, and its user message's should it become a turn.</summary>
    public string MessageId { get; }

    /// <summary>The provider's ID of the answer's item in the model's conversation, once the provider named it.</summary>
    public string? ItemId
    {
        get => Volatile.Read(ref _itemId);
        internal set => Volatile.Write(ref _itemId, value);
    }

    /// <summary>
    /// The provider's transcript of the answer: the text so far as it streams, then the final text. Ends after the final
    /// text; with none when transcription failed, the commit was empty, or the session closed.
    /// </summary>
    public IAsyncEnumerable<RealtimeCallAnswerTranscript> ReadTranscriptAsync(CancellationToken cancellationToken = default) =>
        _transcripts.Reader.ReadAllAsync(cancellationToken);

    /// <summary>
    /// Asks the provider to remove the answer's item from the model's conversation, once. Sent now when the provider has
    /// named the item, otherwise as soon as it does. A provider that does not support it ignores it.
    /// </summary>
    /// <returns>True when the delete was sent now.</returns>
    public ValueTask<bool> DeleteAsync(CancellationToken cancellationToken = default) =>
        _session.DeleteAnswerAsync(this, cancellationToken);

    /// <summary>
    /// Makes the answer an ordinary turn: the request it answered closed elsewhere first. The item is kept, it becomes the
    /// user message <see cref="MessageId"/>, and its transcript goes to the turns. Send the turn's input to the channel
    /// next with that <c>MessageId</c>; the turn that answers it asks the model for a response.
    /// </summary>
    public void ContinueAsTurn() => _session.ContinueAsTurn(this);

    internal void Hear(InputAudioTranscriptionRealtimeServerMessage message)
    {
        if (_turned)
            return;
        _heard.Add(message);
        if (message.Type == RealtimeServerMessageType.InputAudioTranscriptionDelta)
        {
            _soFar += message.Transcription ?? string.Empty;
            _transcripts.Writer.TryWrite(new RealtimeCallAnswerTranscript(_soFar, IsFinal: false));
        }
        else if (message.Type == RealtimeServerMessageType.InputAudioTranscriptionCompleted)
        {
            _transcripts.Writer.TryWrite(new RealtimeCallAnswerTranscript(message.Transcription ?? _soFar, IsFinal: true));
            _transcripts.Writer.TryComplete();
        }
        else if (message.Type == RealtimeServerMessageType.InputAudioTranscriptionFailed)
        {
            _transcripts.Writer.TryComplete();
        }
    }

    internal void End() => _transcripts.Writer.TryComplete();

    // The item to delete now, once: null when the item is not known yet (the delete waits for it), already deleted, or
    // the answer became a turn.
    internal string? RequestDelete()
    {
        if (_turned)
            return null;
        _deleteRequested = true;
        return TakePendingDelete();
    }

    // The item to delete now that the provider named it, when its delete was asked for and not sent yet.
    internal string? TakePendingDelete()
    {
        if (!_deleteRequested || _deleteSent || _turned || ItemId is not { } itemId)
            return null;
        _deleteSent = true;
        return itemId;
    }

    internal bool BecomeTurn(out IReadOnlyList<RealtimeServerMessage> heard)
    {
        heard = [];
        if (_turned || _deleteRequested)
            return false;
        _turned = true;
        heard = [.. _heard];
        _heard.Clear();
        _transcripts.Writer.TryComplete();
        return true;
    }
}

/// <summary>The caller's transcript of one of the call's turns, as the provider transcribed it so far.</summary>
/// <param name="MessageId">The turn's user message.</param>
/// <param name="ItemId">The provider's input item.</param>
/// <param name="ContentIndex">The item's content the transcript is of.</param>
/// <param name="Text">The text so far, from the start of the turn; with <paramref name="IsFinal"/>, the whole text.</param>
/// <param name="IsFinal">True for the final transcript.</param>
public sealed record RealtimeCallerTranscript(string MessageId, string ItemId, int? ContentIndex, string Text, bool IsFinal);

/// <summary>The caller's answer as the provider transcribed it so far.</summary>
/// <param name="Text">The text so far, from the start of the answer; with <paramref name="IsFinal"/>, the whole text.</param>
/// <param name="IsFinal">True for the final transcript.</param>
public sealed record RealtimeCallAnswerTranscript(string Text, bool IsFinal);

/// <summary>
/// One provider session as the realtime executor drives it: the session, the user messages already sent to it, and
/// whether a response is running. The executor keeps one for runs outside a call; each <see cref="RealtimeCallSession"/>
/// has its own.
/// </summary>
internal sealed class RealtimeProviderSessionState
{
    /// <summary>Serializes sends on the session: the call's audio and the executor's requests share it.</summary>
    public SemaphoreSlim SendLock { get; } = new(1, 1);

    public IRealtimeClientSession? Session { get; set; }

    /// <summary>A response was requested and its turn has not read it to the end yet.</summary>
    public bool ResponseRequested { get; set; }

    /// <summary>
    /// The turn reading a response was cancelled before the response ended, so the provider may still be producing it.
    /// The next turn reads it to its end before asking for another.
    /// </summary>
    public bool ResponseAbandoned { get; set; }

    /// <summary>
    /// The keys of the request messages the session's conversation holds: those sent to it, its own replies, and (as
    /// <c>result:</c> call IDs) the tool results sent to it. A turn sends only messages not seen yet.
    /// </summary>
    public HashSet<string> SeenMessageKeys { get; } = new(StringComparer.Ordinal);

    // The IDs of the conversation items the executor sent itself (messages as items). A call's read loop reads
    // them while a turn adds to them.
    private readonly HashSet<string> _submittedItemIds = new(StringComparer.Ordinal);

    public void MarkSubmittedItem(string itemId)
    {
        lock (_submittedItemIds)
            _submittedItemIds.Add(itemId);
    }

    public bool IsSubmittedItem(string itemId)
    {
        lock (_submittedItemIds)
            return _submittedItemIds.Contains(itemId);
    }

    public async Task SendAsync(RealtimeClientMessage message, CancellationToken cancellationToken)
    {
        var session = Session ?? throw new InvalidOperationException("The realtime session is not open.");
        await SendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await session.SendAsync(message, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            SendLock.Release();
        }
    }

    public void Reset()
    {
        Session = null;
        ResponseRequested = false;
        ResponseAbandoned = false;
        SeenMessageKeys.Clear();
        lock (_submittedItemIds)
            _submittedItemIds.Clear();
    }
}

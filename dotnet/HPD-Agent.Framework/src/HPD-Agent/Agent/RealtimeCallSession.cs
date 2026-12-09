#pragma warning disable MEAI001 // HPD pins Microsoft.Extensions.AI 10.11 while adopting its experimental realtime and media contracts.
using Microsoft.Extensions.AI;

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
    // Commits sent and not yet answered by the provider's user item, oldest first: (client event ID, message ID).
    private readonly LinkedList<(string EventId, string MessageId)> _pendingCommits = new();
    // The provider's input item of each answered commit, and the user message it is.
    private readonly Dictionary<string, string> _itemMessages = new(StringComparer.Ordinal);
    private readonly long _maxHeldBytes;
    private long _heldBytes;
    private bool _disposed;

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

        await SendOrHoldAsync(commit, 0, cancellationToken, messageId).ConfigureAwait(false);
    }

    internal static string CreateCommitEventId() => $"commit_{Guid.NewGuid():N}";

    /// <summary>
    /// The provider answered the oldest unanswered commit with the input item <paramref name="itemId"/>: transcripts of
    /// that item belong to the commit's user message. An item already answered is ignored.
    /// </summary>
    internal void AcknowledgeCommittedItem(string itemId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(itemId);
        lock (_gate)
        {
            if (_itemMessages.ContainsKey(itemId) || _pendingCommits.First is not { } oldest)
                return;
            _pendingCommits.RemoveFirst();
            _itemMessages[itemId] = oldest.Value.MessageId;
        }
    }

    /// <summary>
    /// The provider rejected the client event <paramref name="eventId"/>; when it was a commit (an empty one), that
    /// commit will get no input item. True when it was a commit of this session.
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
                return true;
            }
            return false;
        }
    }

    /// <summary>Records a commit the executor sent itself (uploaded audio), so its input item is answered in order.</summary>
    internal void RecordCommit(string eventId, string messageId)
    {
        lock (_gate)
            _pendingCommits.AddLast((eventId, messageId));
    }

    /// <summary>The user message whose audio is the provider's input item <paramref name="itemId"/>, once known.</summary>
    internal string? GetItemMessageId(string? itemId)
    {
        if (string.IsNullOrEmpty(itemId))
            return null;
        lock (_gate)
            return _itemMessages.TryGetValue(itemId, out var messageId) && messageId.Length > 0 ? messageId : null;
    }

    /// <summary>Closes the provider session. Later appends and commits throw; later turns use the agent's own session.</summary>
    public async ValueTask DisposeAsync()
    {
        IRealtimeClientSession? session;
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            _held.Clear();
            _heldBytes = 0;
        }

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
    internal async ValueTask<IRealtimeClientSession> OpenAsync(
        IRealtimeClient client,
        RealtimeSessionOptions options,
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
                    while (true)
                    {
                        RealtimeClientMessage[] batch;
                        lock (_gate)
                        {
                            ObjectDisposedException.ThrowIf(_disposed, this);
                            if (_held.Count == 0)
                            {
                                // Everything held reached the session: from now on audio and commits go straight to it.
                                State.Session = session;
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
        string? commitMessageId = null)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            // Commits are answered in the order they are sent, held ones first.
            if (commitMessageId is not null)
                _pendingCommits.AddLast((message.MessageId!, commitMessageId));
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
}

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

    public HashSet<string> SubmittedUserMessageKeys { get; } = new(StringComparer.Ordinal);

    /// <summary>The IDs of the conversation items the executor sent itself (user messages as items).</summary>
    public HashSet<string> SubmittedItemIds { get; } = new(StringComparer.Ordinal);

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
        SubmittedUserMessageKeys.Clear();
        SubmittedItemIds.Clear();
    }
}

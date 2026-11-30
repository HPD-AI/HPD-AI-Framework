#nullable enable

using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;

namespace HPD.Media.Sctp;

/// <summary>
/// A negotiated WebRTC data channel (RFC 8831): one SCTP stream id in each direction, opened by both sides out of band
/// with <see cref="SctpAssociation.OpenNegotiatedAsync"/>.
/// </summary>
/// <remarks>
/// <para>
/// <b>Sending.</b> <see cref="SendAsync(ReadOnlyMemory{byte}, DataChannelMessageKind, CancellationToken)"/> copies the
/// message into the send buffer and returns; the association sends it as the congestion and receive windows allow, round
/// robin with the other channels. A reliable channel's send waits while <see cref="BufferedAmount"/> is above
/// <see cref="DataChannelOptions.BufferedAmountHighWater"/>; a lossy channel (a retransmit or lifetime limit) drops its
/// oldest unsent message instead and counts it in <see cref="DroppedSentMessages"/>. Messages larger than the peer's
/// <c>a=max-message-size</c> are refused.
/// </para>
/// <para>
/// <b>Receiving.</b> Messages wait for <see cref="ReadAsync"/> or <see cref="TryRead"/> oldest first, up to
/// <see cref="DataChannelOptions.ReceiveCapacity"/>. At the limit a reliable channel closes the association's receive window,
/// so the peer stops sending until the reader catches up; a lossy one drops its oldest unread message and counts it in
/// <see cref="DroppedReceivedMessages"/>.
/// </para>
/// <para>
/// <b>Closing</b> resets the outgoing stream once queued messages are sent; the peer resets its own in turn (RFC 8831
/// section 6.7). A peer that resets first closes the channel the same way. Reading ends after the last message.
/// </para>
/// <para>Every member is thread-safe; one reader at a time.</para>
/// </remarks>
public sealed class DataChannel : IAsyncDisposable
{
    private readonly SctpAssociation association;
    private readonly Channel<DataChannelMessage> inbound = Channel.CreateUnbounded<DataChannelMessage>(
        new UnboundedChannelOptions { SingleReader = false, SingleWriter = true, AllowSynchronousContinuations = false });
    private readonly TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile DataChannelState state;
    private long buffered;
    private long droppedReceived;
    private long droppedSent;

    internal DataChannel(SctpAssociation association, DataChannelOptions options)
    {
        this.association = association;
        Options = options;
    }

    /// <summary>Gets the stream id.</summary>
    public ushort Id => Options.Id;

    /// <summary>Gets the label.</summary>
    public string Label => Options.Label;

    /// <summary>Gets the options the channel was opened with.</summary>
    public DataChannelOptions Options { get; }

    /// <summary>Gets the channel state.</summary>
    public DataChannelState State => state;

    /// <summary>Gets the bytes of messages queued and not yet transmitted for the first time.</summary>
    public long BufferedAmount => Interlocked.Read(ref buffered);

    /// <summary>Gets the send buffer limit (<see cref="DataChannelOptions.BufferedAmountHighWater"/>).</summary>
    public long BufferedAmountHighWater => Options.BufferedAmountHighWater;

    /// <summary>Gets the received messages a lossy channel dropped because the reader fell behind.</summary>
    public long DroppedReceivedMessages => Interlocked.Read(ref droppedReceived);

    /// <summary>Gets the messages a lossy channel dropped or abandoned before they were delivered: send buffer full, or the retransmit or lifetime limit reached.</summary>
    public long DroppedSentMessages => Interlocked.Read(ref droppedSent);

    /// <summary>Gets why the channel closed, or null while it is open.</summary>
    public string? CloseReason { get; private set; }

    internal int InboundCount { get; set; }

    internal bool CountsAgainstWindow { get; set; }

    internal bool LocalResetDone { get; set; }

    internal bool RemoteResetDone { get; set; }

    internal bool CloseRequested { get; set; }

    internal List<TaskCompletionSource>? SendWaiters { get; set; }

    internal ChannelReader<DataChannelMessage> Reader => inbound.Reader;

    /// <summary>
    /// Queues a message. An empty message is sent as RFC 8831 says: one zero byte with the empty PPID of its kind.
    /// </summary>
    /// <exception cref="ArgumentException">The message is larger than the peer accepts.</exception>
    /// <exception cref="InvalidOperationException">The channel is closing or closed.</exception>
    /// <exception cref="SctpAssociationException">The association ended while a reliable send waited for buffer room.</exception>
    public ValueTask SendAsync(ReadOnlyMemory<byte> message, DataChannelMessageKind kind = DataChannelMessageKind.Binary, CancellationToken cancellationToken = default) =>
        association.SendAsync(this, message, kind, cancellationToken);

    /// <summary>Queues a text message (UTF-8, PPID 51; 56 when empty).</summary>
    public ValueTask SendAsync(string text, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        return SendAsync(Encoding.UTF8.GetBytes(text), DataChannelMessageKind.Text, cancellationToken);
    }

    /// <summary>Takes the oldest received message, if any.</summary>
    public bool TryRead(out DataChannelMessage message)
    {
        if (inbound.Reader.TryRead(out message))
        {
            association.OnMessageRead(this, message.Data.Length);
            return true;
        }

        return false;
    }

    /// <summary>Reads received messages oldest first until the channel closes and every message was read.</summary>
    public async IAsyncEnumerable<DataChannelMessage> ReadAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        while (await inbound.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
        {
            while (TryRead(out DataChannelMessage message))
            {
                yield return message;
            }
        }
    }

    /// <summary>Closes the channel and waits until both directions of its stream are reset or the association ends.</summary>
    public Task CloseAsync(CancellationToken cancellationToken = default)
    {
        association.CloseChannel(this);
        return closed.Task.WaitAsync(cancellationToken);
    }

    /// <summary>Waits until the channel is closed.</summary>
    public Task WaitForClosedAsync(CancellationToken cancellationToken = default) => closed.Task.WaitAsync(cancellationToken);

    /// <summary>Starts closing the channel (see <see cref="CloseAsync"/>) without waiting.</summary>
    public ValueTask DisposeAsync()
    {
        association.CloseChannel(this);
        return ValueTask.CompletedTask;
    }

    internal void SetState(DataChannelState next) => state = next;

    internal void AddBuffered(long delta) => Interlocked.Add(ref buffered, delta);

    internal void CountDroppedReceived() => Interlocked.Increment(ref droppedReceived);

    internal void CountDroppedSent() => Interlocked.Increment(ref droppedSent);

    internal bool Enqueue(in DataChannelMessage message) => inbound.Writer.TryWrite(message);

    internal bool TryDropOldest(out DataChannelMessage message) => inbound.Reader.TryRead(out message);

    /// <summary>Ends reading after the queued messages (the peer reset its stream, or the association ended).</summary>
    internal void CompleteInbound() => inbound.Writer.TryComplete();

    internal void MarkClosed(string reason)
    {
        if (state == DataChannelState.Closed)
        {
            return;
        }

        CloseReason = reason;
        state = DataChannelState.Closed;
        inbound.Writer.TryComplete();
        closed.TrySetResult();
    }
}

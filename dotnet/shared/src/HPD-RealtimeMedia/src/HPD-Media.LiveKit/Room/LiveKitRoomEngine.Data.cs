using System.Threading.Channels;
using HPD.Media.LiveKit.Protocol;
using HPD.Media.Sctp;
using HPD.Media.WebRTC;

namespace HPD.Media.LiveKit;

/// <summary>
/// LiveKit data over the peer connection's SCTP association (design T-S9 sections 6.3 and 7.4, findings 3.5; the JS SDK's
/// <c>RTCEngine</c> and <c>ReliableDataChannel</c>):
/// <list type="bullet">
/// <item><b>Channels.</b> With <see cref="LiveKitRoomOptions.Data"/>, every peer connection opens the negotiated channels
/// <c>_reliable</c> (stream 100, ordered) and <c>_lossy</c> (stream 101, unordered, no retransmissions) the server opens on
/// its side for protocol 18 clients; they open once the association is established. One SCTP message is one
/// <c>DataPacket</c>.</item>
/// <item><b>Sending.</b> Reliable packets carry a sequence number from 1, strictly increasing, assigned under one send lock
/// so the channel carries them in order; each is kept in a replay buffer (<see cref="LiveKitReliableReplay"/>). A reliable
/// send waits for the channel to open and for room in its send buffer. A lossy send is dropped and counted when the channel
/// is not open or the session is being recovered; the channel itself drops its oldest unsent message when its buffer is
/// full. A packet larger than the server's <c>a=max-message-size</c> is refused.</item>
/// <item><b>Recovery.</b> While the session is recovered, reliable packets are numbered and queued unsent (at most as many
/// as the replay buffer holds; then the send waits). A resume replays, in order, every kept packet above the reconnect
/// response's <c>last_message_seq</c> (the server drops repeats by sequence); its sync state lists the channels and the
/// last sequence received from each publisher. A full rejoin opens fresh channels on the new peer connection: sent
/// packets are forgotten, queued ones are numbered again from 1 and sent once the rejoin settles.</item>
/// <item><b>Receiving.</b> One pump per channel reads messages and hands them to the event loop, which decodes them, drops
/// repeats of reliable packets per publisher, drops packets addressed to others, and reports user packets, <c>sip_dtmf</c>,
/// chat messages and transcriptions as events. A pump hands a message on, and reads the next one, only while fewer than
/// <see cref="LiveKitRoomOptions.DataReceiveCapacity"/> data events wait for the reader, so a slow reader closes the reliable
/// channel's receive window instead of losing messages.</item>
/// </list>
/// </summary>
internal sealed partial class LiveKitRoomEngine
{
    /// <summary>The negotiated stream id of <c>_reliable</c> (LiveKit <c>NDCI_RELIABLE</c>).</summary>
    internal const ushort ReliableChannelId = 100;

    /// <summary>The negotiated stream id of <c>_lossy</c> (LiveKit <c>NDCI_LOSSY</c>).</summary>
    internal const ushort LossyChannelId = 101;

    internal const string ReliableLabel = "_reliable";
    internal const string LossyLabel = "_lossy";

    /// <summary>The lossy channel's send buffer: beyond it the oldest unsent message is dropped, so stale data does not pile up.</summary>
    private const long LossyBufferedAmountHighWater = 128 * 1024;

    // ---- data state shared by senders and the loop: guarded by dataGate ----
    private readonly object dataGate = new();
    private readonly SemaphoreSlim reliableSend = new(1, 1);
    private readonly LiveKitReliableReplay replay = new();
    private DataGeneration? dataChannels;
    private uint nextSequence = 1;
    private bool dataDeferring;
    private bool dataEnded;
    private TaskCompletionSource deferralEnded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private SemaphoreSlim? dataCredits;
    private long droppedData;

    // ---- loop state ----
    private readonly LiveKitReceiveStates receiveStates = new();
    private readonly HashSet<DataPacket.ValueOneofCase> unsupportedLogged = [];
    private long malformedData;

    /// <summary>Gets the reliable packets kept for a replay (tests).</summary>
    internal IReadOnlyList<uint> ReplaySequences
    {
        get
        {
            lock (dataGate)
            {
                return [.. replay.Sequences];
            }
        }
    }

    /// <summary>Gets the data packets dropped so far, sent and received.</summary>
    public long DroppedData => Interlocked.Read(ref droppedData);

    /// <summary>
    /// Waits until both data channels of the current peer connection are open (a full rejoin replaces them; the wait goes on
    /// with the new ones).
    /// </summary>
    /// <exception cref="InvalidOperationException">Data is off.</exception>
    /// <exception cref="ObjectDisposedException">The membership ended first.</exception>
    public async Task WaitForDataChannelsAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            DataGeneration generation = CurrentDataGeneration();
            try
            {
                await Task.WhenAll(generation.Reliable, generation.Lossy).WaitAsync(cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested && !ReferenceEquals(generation, Volatile.Read(ref dataChannels)))
            {
                // Replaced while waiting: wait for the new channels.
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                ThrowIfDataEnded();
                throw new InvalidOperationException("The data channels could not be opened: " + exception.Message, exception);
            }
        }
    }

    /// <summary>
    /// Sends a data packet: on <c>_reliable</c> with the next sequence number, or on <c>_lossy</c>. The packet's sender
    /// fields are left to the server, which sets them.
    /// </summary>
    /// <exception cref="InvalidOperationException">Data is off, or the lossy channel is unavailable (counted, not thrown, for lossy).</exception>
    /// <exception cref="ArgumentException">The packet is larger than the server accepts.</exception>
    /// <exception cref="ObjectDisposedException">The membership ended.</exception>
    public Task SendDataPacketAsync(DataPacket packet, LiveKitDataChannelKind channel, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(packet);
        if (!options.Data)
        {
            throw new InvalidOperationException("Data is off for this membership (LiveKitRoomOptions.Data).");
        }

        ThrowIfDataEnded();

        // The sequence field (16) takes at most two tag bytes and five value bytes.
        CheckSize(packet.CalculateSize() + (channel == LiveKitDataChannelKind.Reliable ? 7 : 0));
        return channel == LiveKitDataChannelKind.Reliable
            ? SendReliableAsync(packet, cancellationToken)
            : SendLossyAsync(packet, cancellationToken);
    }

    private void CheckSize(int size)
    {
        long limit = peer.Sctp?.RemoteMaxMessageSize ?? 0;
        if (limit > 0 && size > limit)
        {
            throw new ArgumentException($"The data packet is {size} bytes; the server accepts messages of at most {limit} bytes.", "payload");
        }
    }

    private void ThrowIfDataEnded()
    {
        if (Volatile.Read(ref dataEnded))
        {
            throw new ObjectDisposedException(nameof(LiveKitRoomConnection), "The room membership has ended.");
        }
    }

    private DataGeneration CurrentDataGeneration()
    {
        if (!options.Data)
        {
            throw new InvalidOperationException("Data is off for this membership (LiveKitRoomOptions.Data).");
        }

        lock (dataGate)
        {
            if (dataEnded || dataChannels is null)
            {
                throw new ObjectDisposedException(nameof(LiveKitRoomConnection), "The room membership has ended.");
            }

            return dataChannels;
        }
    }

    private async Task SendReliableAsync(DataPacket packet, CancellationToken cancellationToken)
    {
        while (true)
        {
            await reliableSend.WaitAsync(cancellationToken).ConfigureAwait(false);
            Task? waitForRecovery = null;
            try
            {
                DataGeneration generation;
                lock (dataGate)
                {
                    if (dataEnded)
                    {
                        throw new ObjectDisposedException(nameof(LiveKitRoomConnection), "The room membership has ended.");
                    }

                    if (dataDeferring)
                    {
                        int size = packet.CalculateSize() + 7;
                        if (replay.CanQueue(size))
                        {
                            packet.Sequence = nextSequence++;
                            replay.AddUnsent(packet, packet.ToByteArray());
                            return;
                        }

                        waitForRecovery = deferralEnded.Task;
                    }

                    generation = dataChannels!;
                }

                if (waitForRecovery is null)
                {
                    DataChannel? channel = await OpenedAsync(generation, generation.Reliable, cancellationToken).ConfigureAwait(false);
                    if (channel is null)
                    {
                        // Replaced or recovering while waiting for the channel: try again under the new conditions.
                        continue;
                    }

                    uint sequence;
                    byte[] encoded;
                    lock (dataGate)
                    {
                        if (dataDeferring || !ReferenceEquals(generation, dataChannels))
                        {
                            continue;
                        }

                        sequence = nextSequence++;
                        packet.Sequence = sequence;
                        encoded = packet.ToByteArray();
                        replay.AddSent(packet, encoded);
                    }

                    try
                    {
                        await channel.SendAsync(encoded, DataChannelMessageKind.Binary, cancellationToken).ConfigureAwait(false);
                        metrics.RecordData(sent: true, LiveKitDataChannelKind.Reliable);
                    }
                    catch (OperationCanceledException)
                    {
                        lock (dataGate)
                        {
                            replay.Remove(sequence);
                        }

                        throw;
                    }
                    catch (Exception exception) when (exception is InvalidOperationException or SctpAssociationException)
                    {
                        // The channel closed under the send (the session is being lost): the packet stays queued, and the
                        // recovery's replay or the fresh channels of a rejoin send it. Unless the membership ended.
                        lock (dataGate)
                        {
                            if (dataEnded)
                            {
                                throw new ObjectDisposedException(nameof(LiveKitRoomConnection), "The room membership ended while the data was being sent.");
                            }

                            replay.MarkUnsent(sequence);
                        }
                    }

                    return;
                }
            }
            finally
            {
                reliableSend.Release();
            }

            // Too many packets already queued for the replay: wait until the session is recovered (or the membership ends).
            await waitForRecovery.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task SendLossyAsync(DataPacket packet, CancellationToken cancellationToken)
    {
        DataGeneration generation;
        lock (dataGate)
        {
            if (dataEnded)
            {
                throw new ObjectDisposedException(nameof(LiveKitRoomConnection), "The room membership has ended.");
            }

            if (dataDeferring)
            {
                CountDropped(sent: true, LiveKitDataChannelKind.Lossy, "unavailable");
                return;
            }

            generation = dataChannels!;
        }

        DataChannel? channel = await OpenedAsync(generation, generation.Lossy, cancellationToken).ConfigureAwait(false);
        if (channel is null)
        {
            CountDropped(sent: true, LiveKitDataChannelKind.Lossy, "unavailable");
            return;
        }

        try
        {
            await channel.SendAsync(packet.ToByteArray(), DataChannelMessageKind.Binary, cancellationToken).ConfigureAwait(false);
            metrics.RecordData(sent: true, LiveKitDataChannelKind.Lossy);
        }
        catch (Exception exception) when (exception is InvalidOperationException or SctpAssociationException)
        {
            CountDropped(sent: true, LiveKitDataChannelKind.Lossy, "unavailable");
            return;
        }

        long dropped = channel.DroppedSentMessages;
        long seen = Interlocked.Exchange(ref generation.LossySendDropsSeen, dropped);
        if (dropped > seen)
        {
            CountDropped(sent: true, LiveKitDataChannelKind.Lossy, "send_buffer_full", dropped - seen);
        }
    }

    /// <summary>
    /// Waits for a channel of <paramref name="generation"/> to open; null when the generation was replaced or a recovery
    /// started meanwhile.
    /// </summary>
    private static async Task<DataChannel?> OpenedAsync(DataGeneration generation, Task<DataChannel> opening, CancellationToken cancellationToken)
    {
        if (opening.IsCompletedSuccessfully)
        {
            return opening.Result;
        }

        Task finished = await Task.WhenAny(opening, generation.Retired.Task).WaitAsync(cancellationToken).ConfigureAwait(false);
        if (ReferenceEquals(finished, opening) && opening.IsCompletedSuccessfully)
        {
            return opening.Result;
        }

        if (generation.Retired.Task.IsCompleted)
        {
            return null;
        }

        throw new InvalidOperationException("The data channel could not be opened: " + opening.Exception?.GetBaseException().Message, opening.Exception?.GetBaseException());
    }

    private void CountDropped(bool sent, LiveKitDataChannelKind channel, string reason, long count = 1)
    {
        metrics.RecordDataDropped(sent, channel, reason, count);
        long total = Interlocked.Add(ref droppedData, count);
        long before = total - count;
        if (before == 0 || before / 256 != total / 256)
        {
            LiveKitLog.DataDropped(logger, total, sent ? "sent" : "received", reason);
        }
    }

    // ---- channels ----

    /// <summary>Opens the negotiated channels on a peer connection and starts their pumps (the join, and each full rejoin).</summary>
    private void OpenDataChannels(WebRtcPeerConnection target)
    {
        if (!options.Data)
        {
            return;
        }

        dataCredits ??= new SemaphoreSlim(options.DataReceiveCapacity, options.DataReceiveCapacity);
        var generation = new DataGeneration(
            target,
            target.OpenDataChannelAsync(new DataChannelOptions { Id = ReliableChannelId, Label = ReliableLabel, Ordered = true }).AsTask(),
            target.OpenDataChannelAsync(new DataChannelOptions
            {
                Id = LossyChannelId,
                Label = LossyLabel,
                Ordered = false,
                MaxRetransmits = 0,
                BufferedAmountHighWater = LossyBufferedAmountHighWater
            }).AsTask());
        _ = generation.Reliable.Exception;
        _ = generation.Lossy.Exception;
        DataGeneration? previous;
        lock (dataGate)
        {
            previous = dataChannels;
            dataChannels = generation;
        }

        previous?.Retire();
        lock (pumps)
        {
            pumps.RemoveAll(static task => task.IsCompleted);
            pumps.Add(PumpDataAsync(generation, generation.Reliable, LiveKitDataChannelKind.Reliable));
            pumps.Add(PumpDataAsync(generation, generation.Lossy, LiveKitDataChannelKind.Lossy));
        }
    }

    /// <summary>Reads one channel's messages into the loop, while the reader has room for them.</summary>
    private async Task PumpDataAsync(DataGeneration generation, Task<DataChannel> opening, LiveKitDataChannelKind kind)
    {
        await Task.Yield();
        CancellationToken stop = generation.Stop.Token;
        DataChannel channel;
        try
        {
            channel = await opening.WaitAsync(stop).ConfigureAwait(false);
        }
        catch (Exception exception) when (!stop.IsCancellationRequested)
        {
            // The association could not be set up under a live generation: as a channel that closed.
            await PostDataInputAsync(new DataClosedInput(generation, kind == LiveKitDataChannelKind.Reliable ? ReliableLabel : LossyLabel, exception.Message)).ConfigureAwait(false);
            return;
        }
        catch (Exception)
        {
            return;
        }

        try
        {
            await inbox.Writer.WriteAsync(new DataOpenedInput(generation, channel)).ConfigureAwait(false);
            SemaphoreSlim credits = dataCredits!;
            await using IAsyncEnumerator<DataChannelMessage> messages = channel.ReadAsync(stop).GetAsyncEnumerator(stop);
            while (await messages.MoveNextAsync().ConfigureAwait(false))
            {
                // One message in hand; the next stays in the channel (and the association's window) until the reader has
                // room: a credit per data event waiting for the reader.
                await credits.WaitAsync(stop).ConfigureAwait(false);

                if (kind == LiveKitDataChannelKind.Lossy)
                {
                    long dropped = channel.DroppedReceivedMessages;
                    long seen = Interlocked.Exchange(ref generation.LossyReceiveDropsSeen, dropped);
                    if (dropped > seen)
                    {
                        CountDropped(sent: false, kind, "receive_queue_full", dropped - seen);
                    }
                }

                try
                {
                    await inbox.Writer.WriteAsync(new DataInput(generation, kind, messages.Current.Data)).ConfigureAwait(false);
                }
                catch
                {
                    credits.Release();
                    throw;
                }
            }

            await inbox.Writer.WriteAsync(new DataClosedInput(generation, channel.Label, channel.CloseReason ?? "closed")).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is OperationCanceledException or ChannelClosedException or ObjectDisposedException)
        {
        }
    }

    private async Task PostDataInputAsync(DataInputBase input)
    {
        try
        {
            await inbox.Writer.WriteAsync(input).ConfigureAwait(false);
        }
        catch (ChannelClosedException)
        {
        }
    }

    // ---- the loop ----

    private ValueTask OnDataInputAsync(DataInputBase input)
    {
        switch (input)
        {
            case DataInput data:
                OnData(data);
                break;
            case DataOpenedInput opened when ReferenceEquals(opened.Generation, dataChannels):
                LiveKitLog.DataChannelOpen(logger, opened.Channel.Label, opened.Channel.Id, peer.Sctp?.RemoteMaxMessageSize ?? 0);
                break;
            case DataClosedInput closed when ReferenceEquals(closed.Generation, dataChannels) && state != LiveKitRoomConnectionState.Disconnected:
                // The association ended under the session: only a new peer connection brings data back. While the session
                // is being recovered the recovery goes on; a resume that completes with the channels closed then rejoins.
                closed.Generation.Closed = true;
                LiveKitLog.DataChannelClosed(logger, closed.Label, closed.Reason);
                if (state == LiveKitRoomConnectionState.Connected && dataDownTimer is null)
                {
                    RejoinUnlessTheServerEndsTheSession(closed.Generation, $"data channel {closed.Label} closed ({closed.Reason})");
                }

                break;
        }

        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// A connected session's data channels closed. A server that ends the session closes its transport and sends its leave
    /// request on the signal connection, in either order: rejoining at once would discard that request with the connection
    /// that carries it, and join a deleted room anew. So the rejoin waits <see cref="LiveKitRoomOptions.ResumeAfter"/>, as
    /// lost media does, and reliable packets are queued meanwhile (loop).
    /// </summary>
    private void RejoinUnlessTheServerEndsTheSession(DataGeneration generation, string why)
    {
        DeferData();
        dataDownTimer = options.TimeProvider.CreateTimer(static boxed =>
        {
            var (engine, closed, reason) = ((LiveKitRoomEngine, DataGeneration, string))boxed!;
            engine.Post(new DataDownInput(closed, reason));
        }, (this, generation, why), options.ResumeAfter, Timeout.InfiniteTimeSpan);
    }

    /// <summary>A resume completed on a peer connection whose data channels closed meanwhile: a full rejoin opens fresh ones (loop).</summary>
    private ValueTask CheckDataAfterResumeAsync() =>
        options.Data && dataChannels is { Closed: true } && state == LiveKitRoomConnectionState.Connected
            ? BeginRecoveryAsync(LiveKitReconnectKind.Rejoin, ReconnectReason.RrPublisherFailed, "the data channels closed while the session was resumed")
            : ValueTask.CompletedTask;

    private void OnData(DataInput input)
    {
        if (!ReferenceEquals(input.Generation, dataChannels) || state == LiveKitRoomConnectionState.Disconnected)
        {
            dataCredits!.Release();
            return;
        }

        metrics.RecordData(sent: false, input.Channel);
        DataPacket packet;
        try
        {
            packet = DataPacket.Parse(input.Data.Span);
        }
        catch (ProtoFormatException exception)
        {
            long count = ++malformedData;
            if (count == 1 || count % 256 == 0)
            {
                LiveKitLog.DataMalformed(logger, input.Channel, count, exception.Message);
            }

            DropReceived(input.Channel, "malformed");
            return;
        }

        string? senderSid = NullIfEmpty(packet.ParticipantSid);
        string? senderIdentity = NullIfEmpty(packet.ParticipantIdentity);
        if (input.Channel == LiveKitDataChannelKind.Reliable && packet.Sequence > 0 && senderSid is not null && !receiveStates.Accept(senderSid, packet.Sequence))
        {
            // A repeat: the server replays what a publisher resent after its resume.
            DropReceived(input.Channel, "duplicate");
            return;
        }

        List<string> destinations = packet.DestinationIdentities;
        if (destinations.Count == 0 && packet.User is { DestinationIdentities.Count: > 0 } legacy)
        {
            destinations = legacy.DestinationIdentities;
        }

        if (destinations.Count > 0 && !destinations.Contains(local.Identity, StringComparer.Ordinal))
        {
            DropReceived(input.Channel, "not_addressed");
            return;
        }

        LiveKitRoomEvent? next = null;
        switch (packet.ValueCase)
        {
            case DataPacket.ValueOneofCase.User:
                UserPacket user = packet.User!;
                next = new LiveKitDataReceivedEvent(new LiveKitDataMessage(
                    user.Payload,
                    user.Topic,
                    senderIdentity ?? NullIfEmpty(user.ParticipantIdentity),
                    senderSid ?? NullIfEmpty(user.ParticipantSid),
                    input.Channel,
                    destinations.Count == 0 ? [] : [.. destinations],
                    user.Id));
                break;
            case DataPacket.ValueOneofCase.SipDtmf:
                SipDTMF dtmf = packet.SipDtmf!;
                next = new LiveKitSipDtmfReceivedEvent(senderIdentity, senderSid, (int)Math.Min(dtmf.Code, int.MaxValue), dtmf.Digit);
                break;
            case DataPacket.ValueOneofCase.ChatMessage:
                ChatMessage chat = packet.ChatMessage!;
                next = new LiveKitChatMessageReceivedEvent(new LiveKitChatMessage(
                    chat.Id,
                    FromUnixMilliseconds(chat.Timestamp),
                    chat.EditTimestamp is { } edited ? FromUnixMilliseconds(edited) : null,
                    chat.Message,
                    chat.Deleted,
                    chat.Generated,
                    senderIdentity,
                    senderSid));
                break;
            case DataPacket.ValueOneofCase.Transcription:
                Transcription transcription = packet.Transcription!;
                var segments = new LiveKitTranscriptionSegment[transcription.Segments.Count];
                for (int i = 0; i < segments.Length; i++)
                {
                    TranscriptionSegment segment = transcription.Segments[i];
                    segments[i] = new LiveKitTranscriptionSegment(segment.Id, segment.Text, segment.StartTime, segment.EndTime, segment.Final, segment.Language);
                }

                next = new LiveKitTranscriptionReceivedEvent(new LiveKitTranscription(
                    transcription.TranscribedParticipantIdentity, transcription.TrackId, segments, senderIdentity, senderSid));
                break;
            default:
                if (unsupportedLogged.Add(packet.ValueCase))
                {
                    LiveKitLog.DataUnsupported(logger, packet.ValueCase.ToString());
                }

                DropReceived(input.Channel, "unsupported");
                return;
        }

        if (!events.Writer.TryWrite(next))
        {
            Interlocked.Increment(ref droppedEvents);
            DropReceived(input.Channel, "receive_queue_full");
        }
    }

    private void DropReceived(LiveKitDataChannelKind channel, string reason)
    {
        dataCredits!.Release();
        CountDropped(sent: false, channel, reason);
    }

    private static string? NullIfEmpty(string value) => value.Length == 0 ? null : value;

    private static DateTimeOffset FromUnixMilliseconds(long milliseconds) =>
        DateTimeOffset.FromUnixTimeMilliseconds(Math.Clamp(milliseconds, -62135596800000L, 253402300799999L));

    /// <summary>Gets whether an event carries a data credit, released when the reader takes it.</summary>
    private static bool IsDataEvent(LiveKitRoomEvent next) =>
        next is LiveKitDataReceivedEvent or LiveKitSipDtmfReceivedEvent or LiveKitChatMessageReceivedEvent or LiveKitTranscriptionReceivedEvent;

    /// <summary>A reader took an event: a data event's credit lets the pumps read one more message.</summary>
    private void OnEventRead(LiveKitRoomEvent next)
    {
        if (IsDataEvent(next))
        {
            dataCredits?.Release();
        }
    }

    // ---- recovery ----

    /// <summary>The session is lost: reliable packets are queued for the replay from now on (loop).</summary>
    private void DeferData()
    {
        if (!options.Data)
        {
            return;
        }

        lock (dataGate)
        {
            if (dataDeferring || dataEnded)
            {
                return;
            }

            dataDeferring = true;
            if (deferralEnded.Task.IsCompleted)
            {
                deferralEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        LiveKitLog.DataDeferred(logger);
    }

    /// <summary>
    /// A full rejoin replaced the peer connection: fresh channels on it, sent packets forgotten, queued ones numbered again
    /// from 1, and the receive states cleared (loop).
    /// </summary>
    private void RenewDataChannels(WebRtcPeerConnection replacement)
    {
        if (!options.Data)
        {
            return;
        }

        int queued;
        int forgotten;
        lock (dataGate)
        {
            (forgotten, nextSequence) = replay.Renumber(1);
            queued = replay.UnsentCount;
        }

        receiveStates.Clear();
        OpenDataChannels(replacement);
        LiveKitLog.DataFreshChannels(logger, queued, forgotten);
    }

    /// <summary>
    /// The session is recovered: the kept reliable packets above <paramref name="lastMessageSeq"/> are sent again in order,
    /// before any later send (they hold the send lock), then sends go out directly again.
    /// </summary>
    private void ReplayData(uint lastMessageSeq)
    {
        if (!options.Data)
        {
            return;
        }

        _ = ReplayDataAsync(lastMessageSeq);
    }

    private async Task ReplayDataAsync(uint lastMessageSeq)
    {
        await reliableSend.WaitAsync().ConfigureAwait(false);
        List<(uint Sequence, byte[] Encoded)> pending;
        DataGeneration generation;
        TaskCompletionSource ended;
        try
        {
            lock (dataGate)
            {
                if (dataEnded || dataChannels is null)
                {
                    return;
                }

                replay.AcknowledgeThrough(lastMessageSeq);
                pending = replay.TakeForReplay();
                dataDeferring = false;
                generation = dataChannels;
                ended = deferralEnded;
            }

            ended.TrySetResult();
            if (pending.Count == 0)
            {
                return;
            }

            int sent = 0;
            try
            {
                DataChannel channel = await OpenedAsync(generation, generation.Reliable, CancellationToken.None).ConfigureAwait(false)
                    ?? throw new InvalidOperationException("the peer connection was replaced");
                foreach ((uint _, byte[] encoded) in pending)
                {
                    await channel.SendAsync(encoded, DataChannelMessageKind.Binary).ConfigureAwait(false);
                    sent++;
                }

                metrics.RecordData(sent: true, LiveKitDataChannelKind.Reliable, sent);
                LiveKitLog.DataReplayed(logger, sent, lastMessageSeq);
            }
            catch (Exception exception) when (exception is InvalidOperationException or SctpAssociationException or ObjectDisposedException)
            {
                // The rest stays queued for the next recovery.
                lock (dataGate)
                {
                    for (int i = sent; i < pending.Count; i++)
                    {
                        replay.MarkUnsent(pending[i].Sequence);
                    }
                }

                metrics.RecordData(sent: true, LiveKitDataChannelKind.Reliable, sent);
                LiveKitLog.DataReplayFailed(logger, sent, pending.Count, exception.Message);
            }
        }
        finally
        {
            reliableSend.Release();
        }
    }

    /// <summary>The data part of a resume's sync state: the negotiated channels and the last sequence received per publisher (loop).</summary>
    private void AddDataChannelStates(SyncState sync)
    {
        if (!options.Data)
        {
            return;
        }

        sync.DataChannels.Add(new DataChannelInfo { Label = ReliableLabel, Id = ReliableChannelId, Target = SignalTarget.Publisher });
        sync.DataChannels.Add(new DataChannelInfo { Label = LossyLabel, Id = LossyChannelId, Target = SignalTarget.Publisher });
        receiveStates.AddTo(sync);
    }

    /// <summary>The membership ended: sends fail, waiting ones too, and the pumps stop (loop).</summary>
    private void EndData()
    {
        DataGeneration? last;
        lock (dataGate)
        {
            dataEnded = true;
            last = dataChannels;
            replay.Clear();
            deferralEnded.TrySetResult();
        }

        last?.Retire();
    }

    // ---- inputs and state ----

    /// <summary>The data channels of one peer connection.</summary>
    private sealed class DataGeneration(WebRtcPeerConnection peer, Task<DataChannel> reliable, Task<DataChannel> lossy)
    {
        public long LossySendDropsSeen;
        public long LossyReceiveDropsSeen;

        /// <summary>Gets or sets a value indicating whether a channel of the generation closed (loop).</summary>
        public bool Closed { get; set; }

        public WebRtcPeerConnection Peer { get; } = peer;

        public Task<DataChannel> Reliable { get; } = reliable;

        public Task<DataChannel> Lossy { get; } = lossy;

        /// <summary>Gets a signal completed when the generation is replaced or the membership ends.</summary>
        public TaskCompletionSource Retired { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public CancellationTokenSource Stop { get; } = new();

        public void Retire()
        {
            Retired.TrySetResult();
            Stop.Cancel();
        }
    }

    private abstract class DataInputBase(DataGeneration generation) : Input
    {
        public DataGeneration Generation { get; } = generation;
    }

    private sealed class DataInput(DataGeneration generation, LiveKitDataChannelKind channel, ReadOnlyMemory<byte> data) : DataInputBase(generation)
    {
        public LiveKitDataChannelKind Channel { get; } = channel;

        public ReadOnlyMemory<byte> Data { get; } = data;
    }

    private sealed class DataOpenedInput(DataGeneration generation, DataChannel channel) : DataInputBase(generation)
    {
        public DataChannel Channel { get; } = channel;
    }

    private sealed class DataClosedInput(DataGeneration generation, string label, string reason) : DataInputBase(generation)
    {
        public string Label { get; } = label;

        public string Reason { get; } = reason;
    }
}

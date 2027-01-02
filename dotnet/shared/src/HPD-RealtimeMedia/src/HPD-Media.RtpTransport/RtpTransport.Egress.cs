#nullable enable

using System.Buffers;
using System.Buffers.Binary;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using HPD.Media.Transport;

namespace HPD.Media.RtpTransport;

public sealed partial class RtpTransport
{
    private readonly AsyncSignal signal = new();
    private readonly Queue<ControlItem> control = new();
    private readonly Queue<ControlItem> finalControl = new();
    private readonly object controlGate = new();
    private readonly Dictionary<uint, IPacketProtector> outboundRtp = [];
    private readonly Dictionary<uint, IPacketProtector> outboundRtcp = [];
    private readonly long[] pacerDropReported = new long[4];
    private readonly CancellationTokenSource egressStop = new();
    private Task egressTask = Task.CompletedTask;
    private ITimer? wakeTimer;
    private ITimer? sweepTimer;
    private KeyState? outboundState;
    private bool egressDone;
    private bool sendFailing;
    private bool clearedOnClose;
    private long sentRtp;
    private long sentRtcp;
    private long retransmitted;
    private long sendDropped;
    private long pacerDropped;
    private long extensionOmitted;
    private int extensionOmittedLogged;
    private RtpBufferSlab? videoSlab;
    private readonly uint[] frameSsrcs = new uint[64];
    private readonly uint[] frameTimestamps = new uint[64];
    private int frameCount;
    private int frameCursor;

    /// <summary>An RTCP packet waiting for the egress loop: the leased buffer, and where it came from and what it is.</summary>
    /// <param name="Buffer">The buffer: from <see cref="ArrayPool{T}.Shared"/>, or from the feedback slab when <paramref name="FromSlab"/>.</param>
    /// <param name="Length">The packet's length.</param>
    /// <param name="FromSlab">Whether the buffer goes back to the transport's slab.</param>
    private readonly record struct ControlItem(byte[] Buffer, int Length, bool FromSlab);

    /// <summary>The SRTP state one keying produced, with the previous keying's for the inbound grace period.</summary>
    internal sealed class KeyState(RtpKeying keying, int generation, KeyState? previous, long previousDeadline, int rtpExpansion, int rtcpExpansion)
    {
        public RtpKeying Keying { get; } = keying;

        public IPacketProtectorFactory Factory => Keying.Factory;

        public int Generation { get; } = generation;

        public KeyState? Previous { get; set; } = previous;

        public long PreviousDeadline { get; } = previousDeadline;

        public int RtpExpansion { get; } = rtpExpansion;

        public int RtcpExpansion { get; } = rtcpExpansion;
    }

    /// <summary>Gets the slab video buffers come from, or null before the first one, for tests.</summary>
    internal RtpBufferSlab? VideoSlabForTesting => Volatile.Read(ref videoSlab);

    /// <summary>Gets the packets resent so far, without building the statistics snapshot.</summary>
    internal long RetransmittedCount => Interlocked.Read(ref retransmitted);

    /// <summary>Queues a packet in its class of the pacer and wakes the egress loop.</summary>
    internal void Enqueue(in PacerItem item)
    {
        if (Volatile.Read(ref disposed) != 0 || Volatile.Read(ref rtpStopped) != 0 || MediaHeld)
        {
            if (item.KeyFrame is { } tally)
            {
                pacer.CutKeyFrame(tally, BinaryPrimitives.ReadUInt32BigEndian(item.Buffer.AsSpan(4, 4)));
            }

            RtpPacer.ReturnBuffer(item);
            Interlocked.Increment(ref sendDropped);
            return;
        }

        int dropped = pacer.Enqueue(item, time.GetTimestamp(), out long droppedBytes, out bool accepted);
        if (item.Priority != RtpPacketPriority.Audio)
        {
            long delta = accepted ? item.Length - droppedBytes : 0;
            if (delta != 0)
            {
                metrics.PacerQueueBytes.Add(delta, RtpTransportMetrics.Tag(item.Priority));
            }
        }

        if (dropped > 0)
        {
            Interlocked.Add(ref pacerDropped, dropped);
            metrics.PacerDropped.Add(dropped, RtpTransportMetrics.Tag(item.Priority));
        }

        signal.Set();
    }

    /// <summary>
    /// Drops what the pacer holds for a stream (<see cref="RtpPacer.Discard"/>). The caller holds the sender's lock: sender before pacer.
    /// Returns false, with nothing dropped, when <paramref name="unlessQueued"/> says a keyframe is queued.
    /// </summary>
    internal bool DiscardFromPacer(uint ssrc, uint otherSsrc, KeyFrameTally? unlessQueued = null)
    {
        Span<long> bytes = stackalloc long[4];
        int count = pacer.Discard(ssrc, otherSsrc, bytes, unlessQueued);
        if (count < 0)
        {
            return false;
        }

        for (int i = (int)RtpPacketPriority.Retransmission; i < 4; i++)
        {
            if (bytes[i] > 0)
            {
                metrics.PacerQueueBytes.Add(-bytes[i], RtpTransportMetrics.Tag((RtpPacketPriority)i));
            }
        }

        if (count > 0)
        {
            Interlocked.Add(ref sendDropped, count);
        }

        return true;
    }

    /// <summary>
    /// Leases the buffer of one outgoing packet. Video comes from the transport's slab: it is rented on the caller's thread and returned on the send
    /// loop's, which makes the shared pool allocate in bursts. More small packets queued than the slab holds fall back to the pool.
    /// </summary>
    internal byte[] RentPayloadBuffer(RtpMediaKind kind, int length, out RtpBufferSlab? slab)
    {
        if (kind == RtpMediaKind.Video)
        {
            // Not a method group given to LazyInitializer: that would allocate its delegate for every packet.
            RtpBufferSlab video = Volatile.Read(ref videoSlab) ?? CreateVideoSlab();
            byte[]? buffer = video.TryRent();
            if (buffer is not null)
            {
                slab = video;
                return buffer;
            }
        }

        slab = null;
        return ArrayPool<byte>.Shared.Rent(length);
    }

    // Room for a full video queue and resend queue of full-size packets, twice over for smaller ones; buffers are made only when first needed.
    private RtpBufferSlab CreateVideoSlab()
    {
        var created = new RtpBufferSlab(
            options.MaxPacketSize + 64,
            2 * (int)(((long)options.Pacer.VideoQueueBytes + options.Pacer.RetransmissionQueueBytes) / options.MaxPacketSize) + 16);
        return Interlocked.CompareExchange(ref videoSlab, created, null) ?? created;
    }

    /// <summary>Queues a plaintext RTCP packet in a leased buffer for the egress loop to protect and send.</summary>
    /// <param name="leased">The buffer; the egress loop returns it to where it came from.</param>
    /// <param name="length">The packet's length.</param>
    /// <param name="final">True for the closing compound: it goes out after the audio still queued, when the transport ends.</param>
    /// <param name="fromSlab">True when the buffer is from the transport's feedback slab, false when it is from the shared array pool.</param>
    internal void EnqueueRtcp(byte[] leased, int length, bool final = false, bool fromSlab = false)
    {
        lock (controlGate)
        {
            if (!egressDone)
            {
                (final ? finalControl : control).Enqueue(new ControlItem(leased, length, fromSlab));
                signal.Set();
                return;
            }
        }

        ReturnControlBuffer(leased, fromSlab);
    }

    private void ReturnControlBuffer(byte[] buffer, bool fromSlab)
    {
        if (fromSlab)
        {
            feedbackSlab.Return(buffer);
        }
        else
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private bool TryDequeueControl(out ControlItem item)
    {
        lock (controlGate)
        {
            return control.TryDequeue(out item);
        }
    }

    private bool TryDequeueFinalControl(out ControlItem item)
    {
        lock (controlGate)
        {
            return finalControl.TryDequeue(out item);
        }
    }

    private async Task EgressLoopAsync(CancellationToken cancellationToken)
    {
        byte[] scratch = new byte[options.MaxPacketSize + 512];
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                if (Volatile.Read(ref closing) != 0)
                {
                    // Closing: what is queued for audio goes out, the rest is dropped, then the BYE.
                    if (!clearedOnClose)
                    {
                        clearedOnClose = true;
                        ClearNonAudio();
                    }

                    if (pacer.TryDequeue(time.GetTimestamp(), out PacerItem last, out _) == PacerOutcome.Released)
                    {
                        await SendItemAsync(last, scratch, cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    if (TryDequeueControl(out ControlItem pending) || TryDequeueFinalControl(out pending))
                    {
                        await SendRtcpAsync(pending, scratch, cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    break;
                }

                if (TryDequeueControl(out ControlItem report))
                {
                    await SendRtcpAsync(report, scratch, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                long now = time.GetTimestamp();
                PacerOutcome outcome = pacer.TryDequeue(now, out PacerItem item, out long waitTicks);
                if (outcome == PacerOutcome.Released)
                {
                    if (item.Priority != RtpPacketPriority.Audio)
                    {
                        metrics.PacerQueueBytes.Add(-item.Length, RtpTransportMetrics.Tag(item.Priority));
                    }

                    await SendItemAsync(item, scratch, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                if (outcome is PacerOutcome.Padding or PacerOutcome.Probe)
                {
                    // The pacer only asked (design section 5.3): the packet is built here, outside its lock, by a sender that may pad.
                    int cluster = item.ProbeClusterId;
                    if (TryBuildPadding(item, now, out PacerItem built))
                    {
                        int bytes = built.Length;
                        await SendItemAsync(built, scratch, cancellationToken).ConfigureAwait(false);
                        if (outcome == PacerOutcome.Probe)
                        {
                            pacer.ProbeSent(cluster, bytes);
                        }
                        else
                        {
                            pacer.PaddingSent(bytes);
                        }
                    }
                    else if (outcome == PacerOutcome.Probe)
                    {
                        pacer.ProbeFailed(cluster);
                    }
                    else
                    {
                        pacer.PaddingUnavailable(now);
                    }

                    continue;
                }

                if (outcome == PacerOutcome.Wait)
                {
                    // The budget is spent: wake when it allows the next packet, or sooner when audio arrives.
                    wakeTimer?.Change(TimeSpan.FromSeconds(waitTicks / (double)time.TimestampFrequency), Timeout.InfiniteTimeSpan);
                }

                await signal.WaitAsync().ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            lock (controlGate)
            {
                egressDone = true;
                while (control.TryDequeue(out ControlItem left))
                {
                    ReturnControlBuffer(left.Buffer, left.FromSlab);
                }

                while (finalControl.TryDequeue(out ControlItem left))
                {
                    ReturnControlBuffer(left.Buffer, left.FromSlab);
                }
            }
        }
    }

    private void ClearNonAudio()
    {
        for (int i = (int)RtpPacketPriority.Retransmission; i < 4; i++)
        {
            long bytes = pacer.QueuedBytes((RtpPacketPriority)i);
            if (bytes > 0)
            {
                metrics.PacerQueueBytes.Add(-bytes, RtpTransportMetrics.Tag((RtpPacketPriority)i));
            }
        }

        pacer.ClearNonAudio();
    }

    private void DrainQueues()
    {
        ClearNonAudio();
        pacer.Clear();
        lock (controlGate)
        {
            while (control.TryDequeue(out ControlItem left))
            {
                ReturnControlBuffer(left.Buffer, left.FromSlab);
            }

            while (finalControl.TryDequeue(out ControlItem left))
            {
                ReturnControlBuffer(left.Buffer, left.FromSlab);
            }
        }
    }

    /// <summary>
    /// The egress step for one packet: its sender numbers it, then the sequencer, header extensions, SRTP protection, then the path. The RTP number is
    /// taken before anything here can fail, so a packet lost to missing keys, protection or the path leaves a gap the peer sees. Every packet except a same-SSRC
    /// resend is reported to the congestion sink once the path accepted it (design section 3.3). It takes the next transport-wide number when the peer's feedback
    /// reports its sender's packets, and goes without one otherwise: a number the peer never reports would count as loss. One that took a number and did
    /// not leave is reported as not sent, so the peer's gap for it is not counted as loss.
    /// </summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask SendItemAsync(PacerItem item, byte[] scratch, CancellationToken cancellationToken)
    {
        long sequence = -1;
        bool reported = false;
        try
        {
            long sendTicks = time.GetTimestamp();
            if (MediaHeld)
            {
                // Held while the send loop had it: dropped before it takes a number, so the peer sees no gap for it.
                Interlocked.Increment(ref sendDropped);
                return;
            }

            if (item.Stream is { } owner && !owner.TryRelease(ref item, sendTicks))
            {
                // Its stream ended while the send loop held it.
                Interlocked.Increment(ref sendDropped);
                return;
            }

            // Nothing is queued before the transport has keys (RtpSender.CanSend), and keys are never taken away.
            KeyState keys = Volatile.Read(ref keyState)!;
            UseKeys(keys);

            if (Volatile.Read(ref rtpStopped) != 0)
            {
                // The circuit breaker stopped RTP (design section 4.5): what was in flight is dropped.
                Interlocked.Increment(ref sendDropped);
                return;
            }

            // A resend on the media SSRC is written with the map and values of its original, so its header is the original's: it takes
            // no new number and is no new send to the controller. Everything else is stamped here, at the moment of sending, and numbered if its arrival is reported.
            RtpHeaderExtensionMap map = item.PinnedMap ?? ExtensionMap;
            bool newSend = item.PinnedMap is null;
            if (newSend)
            {
                if (item.Stream is null or { Sender.FeedbackReportsPackets: true })
                {
                    sequence = sequencer.Next();
                }

                item.Transport = StampTransportValues(item.Transport, map, sequence, sendTicks);
            }

            if (!TryGetOutbound(outboundRtp, PacketProtectionPurpose.Rtp, item.Ssrc, keys, out IPacketProtector? protector) ||
                !RtpHeaderExtensionWriter.TryWrite(map, item.Buffer.AsSpan(0, item.Length), item.Values, item.Transport, scratch, out int plain, out int omitted))
            {
                Interlocked.Increment(ref sendDropped);
                return;
            }

            if (omitted > 0)
            {
                Interlocked.Add(ref extensionOmitted, omitted);
            }

            PacketProtectionStatus status = protector.Protect(scratch, plain, out int protectedLength);
            if (status != PacketProtectionStatus.Success)
            {
                Interlocked.Increment(ref sendDropped);
                if (status == PacketProtectionStatus.KeyExpired)
                {
                    RaiseKeyExpired();
                }

                return;
            }

            // The packet took its SRTP index: from here a resend must repeat exactly these header bytes.
            ushort rtpSequence = BinaryPrimitives.ReadUInt16BigEndian(item.Buffer.AsSpan(2, 2));
            if (item.IsNewMedia)
            {
                item.Stream?.Keep(in item, map, sendTicks);
            }

            if (await SendOnPathAsync(scratch.AsMemory(0, protectedLength), rtcp: false, cancellationToken).ConfigureAwait(false))
            {
                if (item.Generated)
                {
                    Interlocked.Increment(ref paddingSent);
                    Interlocked.Add(ref paddingBytesSent, item.Length);
                    metrics.PaddingBytes.Add(item.Length);
                    if (item.ProbeClusterId != 0)
                    {
                        Interlocked.Increment(ref probePacketsSent);
                    }

                    if (item.ProbeClusterId != 0 && item.ProbeClusterId != lastProbeClusterReported)
                    {
                        lastProbeClusterReported = item.ProbeClusterId;
                        Interlocked.Increment(ref probeClustersSent);
                        metrics.ProbeClusters.Add(1);
                    }
                }
                else if (item.Retransmission)
                {
                    Interlocked.Increment(ref retransmitted);
                    metrics.Retransmitted.Add(1);
                    if (item.Rtx)
                    {
                        metrics.RtxSent.Add(1);
                    }
                }
                else
                {
                    Interlocked.Increment(ref sentRtp);
                }

                if (newSend)
                {
                    reported = true;
                    Volatile.Read(ref congestionSink)?.OnPacketSent(new SentPacket
                    {
                        TransportSequence = sequence,
                        Ssrc = item.Ssrc,
                        RtpSequence = rtpSequence,
                        SendTicks = sendTicks,
                        SizeBytes = protectedLength,
                        Class = (SentPacketClass)(byte)item.Priority,
                        ProbeClusterId = item.ProbeClusterId,
                        StartsFrame = StartsFrame(item)
                    });
                }
            }
        }
        finally
        {
            if (sequence >= 0 && !reported)
            {
                Volatile.Read(ref congestionSink)?.OnPacketNotSent(sequence);
            }

            RtpPacer.ReturnBuffer(item);
        }
    }

    /// <summary>
    /// Whether a numbered packet starts a media frame, for the circuit breaker's frame interval (RFC 8083 section 3): an audio packet always does, a video packet
    /// when its RTP timestamp is not the last one its SSRC sent, and padding and repair never do. Egress loop only.
    /// </summary>
    private bool StartsFrame(in PacerItem item)
    {
        if (item.Priority == RtpPacketPriority.Audio)
        {
            return true;
        }

        if (item.Priority != RtpPacketPriority.Video)
        {
            return false;
        }

        uint timestamp = BinaryPrimitives.ReadUInt32BigEndian(item.Buffer.AsSpan(4, 4));
        for (int i = 0; i < frameCount; i++)
        {
            if (frameSsrcs[i] == item.Ssrc)
            {
                bool starts = frameTimestamps[i] != timestamp;
                frameTimestamps[i] = timestamp;
                return starts;
            }
        }

        int slot = frameCount < frameSsrcs.Length ? frameCount++ : frameCursor++ % frameSsrcs.Length;
        frameSsrcs[slot] = item.Ssrc;
        frameTimestamps[slot] = timestamp;
        return true;
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask SendRtcpAsync(ControlItem item, byte[] scratch, CancellationToken cancellationToken)
    {
        byte[] leased = item.Buffer;
        int length = item.Length;
        try
        {
            KeyState? keys = Volatile.Read(ref keyState);
            if (keys is null || length < 8 || length > scratch.Length - keys.RtcpExpansion)
            {
                Interlocked.Increment(ref sendDropped);
                return;
            }

            UseKeys(keys);
            uint ssrc = BinaryPrimitives.ReadUInt32BigEndian(leased.AsSpan(4, 4));
            leased.AsSpan(0, length).CopyTo(scratch);
            if (!TryGetOutbound(outboundRtcp, PacketProtectionPurpose.Rtcp, ssrc, keys, out IPacketProtector? protector))
            {
                Interlocked.Increment(ref sendDropped);
                return;
            }

            PacketProtectionStatus status = protector.Protect(scratch, length, out int protectedLength);
            if (status != PacketProtectionStatus.Success)
            {
                Interlocked.Increment(ref sendDropped);
                if (status == PacketProtectionStatus.KeyExpired)
                {
                    RaiseKeyExpired();
                }

                return;
            }

            if (await SendOnPathAsync(scratch.AsMemory(0, protectedLength), rtcp: true, cancellationToken).ConfigureAwait(false))
            {
                Interlocked.Increment(ref sentRtcp);
            }
        }
        finally
        {
            ReturnControlBuffer(leased, item.FromSlab);
        }
    }

    /// <summary>
    /// Sends on the path that is current. When an ICE restart replaced and disposed the path while the packet was being
    /// protected, the packet goes on the new one: a restart never stops the stream. A path that refuses to send while it is
    /// still current (consent expired) drops the packet, counts it, and logs once until a send succeeds.
    /// </summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<bool> SendOnPathAsync(ReadOnlyMemory<byte> packet, bool rtcp, CancellationToken cancellationToken)
    {
        IDatagramPath target = rtcp && rtcpPath is not null ? rtcpPath : Volatile.Read(ref path);
        try
        {
            await target.SendAsync(packet, cancellationToken).ConfigureAwait(false);
            sendFailing = false;
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException or SocketException)
        {
            IDatagramPath current = Volatile.Read(ref path);
            if (!(rtcp && rtcpPath is not null) && !ReferenceEquals(current, target) && Volatile.Read(ref closing) == 0)
            {
                try
                {
                    await current.SendAsync(packet, cancellationToken).ConfigureAwait(false);
                    sendFailing = false;
                    return true;
                }
                catch (Exception retry) when (retry is InvalidOperationException or ObjectDisposedException or SocketException)
                {
                    ex = retry;
                }
            }

            Interlocked.Increment(ref sendDropped);
            if (!sendFailing)
            {
                sendFailing = true;
                RtpTransportLog.PathSendFailed(logger, ex.GetType().Name);
            }

            return false;
        }
    }

    /// <summary>Starts over with the outbound contexts when the keying changed: outbound packets use the new keys from the next one.</summary>
    private void UseKeys(KeyState keys)
    {
        if (!ReferenceEquals(keys, outboundState))
        {
            outboundRtp.Clear();
            outboundRtcp.Clear();
            outboundState = keys;
        }
    }

    private bool TryGetOutbound(
        Dictionary<uint, IPacketProtector> contexts,
        PacketProtectionPurpose purpose,
        uint ssrc,
        KeyState keys,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out IPacketProtector? protector)
    {
        if (contexts.TryGetValue(ssrc, out protector))
        {
            return true;
        }

        if (contexts.Count >= RtpTransportLimits.MaxOutboundContexts)
        {
            // Contexts of SSRCs that ended (a replaced SSRC, a removed sender) make room.
            RtpSender[] current = Volatile.Read(ref senderSnapshot);
            List<uint>? stale = null;
            foreach (uint known in contexts.Keys)
            {
                bool live = known == fallbackReporterSsrc;
                foreach (RtpSender sender in current)
                {
                    foreach (RtpSendStream stream in sender.Streams)
                    {
                        live |= stream.Ssrc == known || (stream.RtxSsrc == known && known != 0);
                    }
                }

                if (!live)
                {
                    (stale ??= []).Add(known);
                }
            }

            if (stale is null)
            {
                protector = null;
                return false;
            }

            foreach (uint known in stale)
            {
                contexts.Remove(known);
            }
        }

        protector = keys.Factory.Create(purpose, PacketDirection.Outbound, ssrc);
        contexts[ssrc] = protector;
        if (purpose == PacketProtectionPurpose.Rtp)
        {
            // A context holds about 130 KiB of scratch space. The SSRC's RTCP context is made with its RTP context, when the SSRC first sends, because
            // its first report is due at a random time within minutes (RFC 3550 section 6.3.1) and would otherwise be made then, on this loop, in the
            // middle of the media. A full table is no failure here: the report makes its own room, or is dropped, as before.
            TryGetOutbound(outboundRtcp, PacketProtectionPurpose.Rtcp, ssrc, keys, out _);
        }

        return true;
    }

    private static KeyState CreateKeyState(RtpKeying keying, int generation, KeyState? previous, long previousDeadline = 0)
    {
        int rtp = keying.Factory.Create(PacketProtectionPurpose.Rtp, PacketDirection.Outbound, 0).MaximumExpansionBytes;
        int rtcp = keying.Factory.Create(PacketProtectionPurpose.Rtcp, PacketDirection.Outbound, 0).MaximumExpansionBytes;
        return new KeyState(keying, generation, previous, previousDeadline, rtp, rtcp);
    }
}

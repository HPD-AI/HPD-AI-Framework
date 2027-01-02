#nullable enable

using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using HPD.Media.Rtcp;
using HPD.Media.Rtcp.Feedback;
using HPD.Media.Transport;
using Microsoft.Extensions.Logging;

namespace HPD.Media.RtpTransport;

public sealed partial class RtpTransport
{
    private readonly object receiveGate = new();
    private readonly Queue<(byte[] Datagram, IPEndPoint? Source, long Arrival)> early = new();
    private readonly Dictionary<uint, InboundContext> inboundRtp = [];
    private readonly Dictionary<uint, InboundContext> inboundRtcp = [];
    private readonly byte[] graceScratch = new byte[ReceiveBufferBytes];
    private readonly RtcpReceptionReportBlock[] rtcpBlocks = new RtcpReceptionReportBlock[RtpTransportLimits.MaxReportBlocksPerReport];
    private readonly RtcpNackEntry[] nackEntries = new RtcpNackEntry[64];
    private readonly RtcpDlrrSubBlock[] xrSubBlocks = new RtcpDlrrSubBlock[8];
    private readonly RtcpFullIntraRequestEntry[] firEntries = new RtcpFullIntraRequestEntry[32];
    private readonly uint[] rembSsrcs = new uint[64];
    private readonly RtpLatch latch;
    private readonly bool keyedLatching;
    private readonly CancellationTokenSource receiveStop;
    private CancellationTokenSource receiveLoopStop;
    private Task receiveLoop = Task.CompletedTask;
    private Task rtcpReceiveLoop = Task.CompletedTask;
    private ITimer? inactivityTimer;
    private long lastRtpArrival;
    private bool waitingForFirstPacket;
    private bool inactivitySuspended;
    private bool inactivityAlerted;
    private int keyExpiredAlerted;
    private int keyGeneration;
    private long receivedRtp;
    private long receivedRtcp;
    private long droppedRtp;
    private long rejectedSrtp;
    private long unknownRtcp;
    private long earlyDropped;

    /// <summary>One remote SSRC's SRTP context, and the previous keying's during a rekey grace period.</summary>
    private sealed class InboundContext(uint ssrc, IPacketProtector protector)
    {
        public uint Ssrc { get; } = ssrc;

        public IPacketProtector Protector { get; set; } = protector;

        public IPacketProtector? Previous { get; set; }

        public long PreviousDeadline { get; set; }
    }

    void IRtpDeliverySink.Deliver(RtpReceiver target, ReadOnlySpan<byte> packet, in RtpWireView view, in RtpReceivedExtensions extensions, DateTimeOffset arrival, bool recovered)
    {
        var values = new RtpExtensionValues { AudioLevel = extensions.AudioLevel, VideoOrientation = extensions.VideoOrientation, PlayoutDelay = extensions.PlayoutDelay };
        target.Deliver(packet, view, values, extensions.DependencyDescriptor, arrival, recovered);
    }

    void IRtpDeliverySink.DeliverSkipped(RtpReceiver target, in RtpWireView view, DateTimeOffset arrival) => target.DeliverSkipped(view, arrival);

    private async Task ReceiveLoopAsync(IDatagramPath source, CancellationToken cancellationToken, bool isRtcpPath)
    {
        byte[] buffer = new byte[ReceiveBufferBytes];
        while (!cancellationToken.IsCancellationRequested)
        {
            DatagramReceiveResult result;
            try
            {
                result = await source.ReceiveAsync(buffer, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex) when (ex is ObjectDisposedException or SocketException or InvalidOperationException)
            {
                return;
            }

            if (!result.HasDatagram)
            {
                return;
            }

            // The arrival time of the datagram is taken here, at the receive call, before any lock wait (design section 3.9).
            long arrival = time.GetTimestamp();
            if (isRtcpPath)
            {
                ProcessRtcpPathDatagram(buffer, result.BytesWritten, result.RemoteEndPoint, source);
            }
            else if (result.Hint == DatagramProtocolHint.SrtpOrSrtcp)
            {
                // DTLS and STUN datagrams are not the transport's: the path's owner handles them.
                ProcessDatagramAt(buffer, result.BytesWritten, result.RemoteEndPoint, arrival);
            }
        }
    }

    private async ValueTask SwapReadLoopAsync(IDatagramPath next)
    {
        await receiveLoopStop.CancelAsync().ConfigureAwait(false);
        try
        {
            await receiveLoop.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        receiveLoopStop.Dispose();
        Volatile.Write(ref path, next);
        receiveLoopStop = CancellationTokenSource.CreateLinkedTokenSource(receiveStop.Token);
        receiveLoop = ReceiveLoopAsync(next, receiveLoopStop.Token, isRtcpPath: false);
    }

    private void HandleDatagramLocked(Span<byte> datagram, int length, IPEndPoint? source, long arrival)
    {
        if (length < 8)
        {
            Interlocked.Increment(ref droppedRtp);
            return;
        }

        if (Volatile.Read(ref keyState) is null)
        {
            // Media that beat the DTLS handshake (the peer finished first) is replayed once keyed.
            if (early.Count < options.EarlyMediaCapacity)
            {
                early.Enqueue((datagram[..length].ToArray(), source, arrival));
            }
            else
            {
                Interlocked.Increment(ref earlyDropped);
            }

            return;
        }

        // RFC 5761 section 4: payload types 64-95 in the second byte are RTCP, whether or not mux was negotiated.
        if ((datagram[1] & 0x7F) is >= 64 and <= 95)
        {
            HandleRtcpLocked(datagram, length, inboundRtcp, rtcpPath: false, source);
        }
        else
        {
            HandleRtpLocked(datagram, length, source, arrival);
        }
    }

    private void HandleRtpLocked(Span<byte> datagram, int length, IPEndPoint? source, long arrival)
    {
        if (length < RtpWire.FixedHeaderLength || (datagram[0] >> 6) != 2)
        {
            Interlocked.Increment(ref droppedRtp);
            return;
        }

        KeyState keys = Volatile.Read(ref keyState)!;
        long now = time.GetTimestamp();
        uint ssrc = BinaryPrimitives.ReadUInt32BigEndian(datagram.Slice(8, 4));
        bool known = inboundRtp.TryGetValue(ssrc, out InboundContext? context);
        if (!known)
        {
            if (inboundRtp.Count >= RtpTransportLimits.MaxInboundContexts)
            {
                Interlocked.Increment(ref rejectedSrtp);
                return;
            }

            context = CreateContext(keys, PacketProtectionPurpose.Rtp, ssrc, now);
        }

        PacketProtectionStatus protection = UnprotectLocked(context!, datagram, length, now, out int clearLength);
        RtpWireView view = default;
        bool parsed = protection == PacketProtectionStatus.Success && RtpWire.TryParse(datagram[..clearLength], out view);
        if (!parsed)
        {
            if (protection == PacketProtectionStatus.Success)
            {
                Interlocked.Increment(ref droppedRtp);
            }
            else
            {
                Interlocked.Increment(ref rejectedSrtp);
            }

            if (protection == PacketProtectionStatus.KeyExpired)
            {
                RaiseKeyExpired();
            }

            ushort rejectedSequence = BinaryPrimitives.ReadUInt16BigEndian(datagram.Slice(2, 2));
            ObserveLatchLocked(source, valid: false, ssrc, rejectedSequence, now);
            return;
        }

        // SRTP: authentication makes a packet valid. Plain RTP: a negotiated receive payload type does (the latch adds SSRC
        // continuity while the current remote is live).
        bool payloadKnown = LookupPayload(view.PayloadType, out RtpPayloadInfo info);
        bool valid = keys.Keying.Protects || payloadKnown;
        if (ObserveLatchLocked(source, valid, ssrc, view.SequenceNumber, now) == RtpLatchVerdict.Drop)
        {
            Interlocked.Increment(ref droppedRtp);
            return;
        }

        if (!known)
        {
            // A context is kept only once a packet of its SSRC authenticates, so forged SSRCs never take a slot.
            inboundRtp[ssrc] = context!;

            // A context holds about 130 KiB of scratch space. The SSRC's RTCP context is made with its RTP one, from the first
            // authenticated packet, because its first sender report arrives at a random time within the report interval
            // (RFC 3550 section 6.3.1) and would otherwise be made then, on the receive path, in the middle of the media. A full
            // table is no failure here: the report makes its own room, or is refused, as before.
            if (keys.Keying.Protects && !inboundRtcp.ContainsKey(ssrc) && inboundRtcp.Count < RtpTransportLimits.MaxInboundContexts)
            {
                inboundRtcp[ssrc] = CreateContext(keys, PacketProtectionPurpose.Rtcp, ssrc, now);
            }
        }

        // Any authenticated packet of the transport's media keeps the media timeout away.
        lastRtpArrival = now;
        waitingForFirstPacket = false;
        inactivityAlerted = false;
        Interlocked.Increment(ref receivedRtp);

        if (keys.Keying.Protects && IsOurRtxSsrc(ssrc))
        {
            // An authenticated packet from the peer carries an SSRC of our RTX stream: an SSRC collision (RFC 3550 section 8.2). Only the colliding stream
            // changes, the media stream keeps its SSRC (RFC 4588 section 4); the move runs off this lock, through the work item.
            Interlocked.Exchange(ref collidingRtxSsrc, ssrc);
            RtxCollisionSignal.Raise(0);
            return;
        }

        // An RTX stream is the retransmission of another (RFC 4588): the description paired its SSRC, the receive path learned it, or the payload
        // type is an RTX format. It is unwrapped here, before the demultiplexer, so held and replayed packets are already media (design section 3.6).
        bool isRtx = IsRtxSsrcLocked(ssrc) || (payloadKnown && info.IsRtx);
        if (isRtx)
        {
            // RFC 3550 section 6.4.1: the RTX timestamps are the originals' and say nothing about this stream's jitter; the stream still has its own report block (RFC 4588 section 6).
            scheduler.OnRtpReceived(ssrc, view.SequenceNumber, view.Timestamp, 0, false);
        }
        else
        {
            scheduler.OnRtpReceived(ssrc, view.SequenceNumber, view.Timestamp, payloadKnown ? info.ClockRate : 0, payloadKnown && info.CountsForJitter);
        }

        // One pass over the extension block serves the arrival record, the router and the receiver.
        RtpReceivedExtensions extensions = RtpHeaderExtensionReader.Read(ExtensionMap, datagram[..clearLength], view);
        // On an RTX stream, padding and retransmissions that no NACK asked for are the sender testing the path (V-S6 design section 5).
        bool isProbe = isRtx && (view.PayloadLength < 2 ||
            !receiveFeedback.IsRequested(ssrc, BinaryPrimitives.ReadUInt16BigEndian(datagram.Slice(view.PayloadOffset, 2))));
        receiveFeedback.OnRtp(ssrc, view.SequenceNumber, extensions, arrival, length, payloadKnown && !isRtx && info.Remb, isProbe);
        if (isRtx)
        {
            HandleRtxLocked(datagram, clearLength, view, payloadKnown, info, now);
            return;
        }

        RtpRouteOutcome outcome = demultiplexer.RouteRtp(datagram[..clearLength], view, extensions, time.GetUtcNow(), recovered: false, out RtpReceiver? routedTo);
        if (outcome is RtpRouteOutcome.DiscardedNotForDecoding or RtpRouteOutcome.DiscardedNotReceiving)
        {
            Interlocked.Increment(ref droppedRtp);
        }

        if (routedTo is { GeneratesNack: true })
        {
            // Every packet of the stream, whatever its payload type, takes a sequence number: a gap is a loss (RFC 4585 section 6.2.1).
            receiveFeedback.OnMediaPacket(ssrc, view.SequenceNumber, now, routedTo);
        }
    }

    private bool LookupPayload(byte payloadType, out RtpPayloadInfo info)
    {
        foreach (RtpReceiver receiver in Volatile.Read(ref receiverSnapshot))
        {
            if (receiver.TryGetPayload(payloadType, out info))
            {
                return true;
            }
        }

        info = default;
        return false;
    }

    private void HandleRtcpLocked(Span<byte> datagram, int length, Dictionary<uint, InboundContext> contexts, bool rtcpPath, IPEndPoint? source)
    {
        KeyState keys = Volatile.Read(ref keyState)!;
        long now = time.GetTimestamp();
        uint ssrc = BinaryPrimitives.ReadUInt32BigEndian(datagram.Slice(4, 4));
        bool known = contexts.TryGetValue(ssrc, out InboundContext? context);
        if (!known)
        {
            if (contexts.Count >= RtpTransportLimits.MaxInboundContexts)
            {
                Interlocked.Increment(ref rejectedSrtp);
                return;
            }

            context = CreateContext(keys, PacketProtectionPurpose.Rtcp, ssrc, now);
        }

        PacketProtectionStatus status = UnprotectLocked(context!, datagram, length, now, out int clearLength);
        if (rtcpPath)
        {
            ObserveRtcpLatchLocked(source, status == PacketProtectionStatus.Success, now);
        }

        if (status != PacketProtectionStatus.Success)
        {
            Interlocked.Increment(ref rejectedSrtp);
            if (status == PacketProtectionStatus.KeyExpired)
            {
                RaiseKeyExpired();
            }

            return;
        }

        if (!known)
        {
            contexts[ssrc] = context!;
        }

        Interlocked.Increment(ref receivedRtcp);
        ApplyRtcpLocked(datagram[..clearLength]);
    }

    private void ProcessRtcpPathDatagram(byte[] buffer, int length, IPEndPoint? source, IDatagramPath from)
    {
        // RTCP before keying completes is dropped: reports are periodic, and the next one follows.
        if (length < 8 || (buffer[0] >> 6) != 2 || Volatile.Read(ref keyState) is null)
        {
            return;
        }

        lock (receiveGate)
        {
            if (Volatile.Read(ref disposed) != 0)
            {
                return;
            }

            HandleRtcpLocked(buffer, length, inboundRtcp, rtcpPath: true, source);
        }
    }

    private InboundContext CreateContext(KeyState keys, PacketProtectionPurpose purpose, uint ssrc, long now)
    {
        var context = new InboundContext(ssrc, keys.Factory.Create(purpose, PacketDirection.Inbound, ssrc));
        if (keys.Previous is { } previous && now < keys.PreviousDeadline)
        {
            context.Previous = previous.Factory.Create(purpose, PacketDirection.Inbound, ssrc);
            context.PreviousDeadline = keys.PreviousDeadline;
        }

        return context;
    }

    /// <summary>
    /// Unprotects in place with the SSRC's context; during a rekey grace period, the previous context too. The first success
    /// with the new keys ends the grace period for the SSRC.
    /// </summary>
    private PacketProtectionStatus UnprotectLocked(InboundContext context, Span<byte> datagram, int length, long now, out int clearLength)
    {
        if (context.Previous is not null && now >= context.PreviousDeadline)
        {
            context.Previous = null;
        }

        if (context.Previous is not { } previous)
        {
            return context.Protector.Unprotect(datagram, length, out clearLength);
        }

        // A failed attempt may leave the buffer altered; the previous keys need the original bytes.
        datagram[..length].CopyTo(graceScratch);
        PacketProtectionStatus status = context.Protector.Unprotect(datagram, length, out clearLength);
        if (status == PacketProtectionStatus.Success)
        {
            context.Previous = null;
            return status;
        }

        graceScratch.AsSpan(0, length).CopyTo(datagram);
        return previous.Unprotect(datagram, length, out clearLength) == PacketProtectionStatus.Success
            ? PacketProtectionStatus.Success
            : status;
    }

    private void ApplyKeying(RtpKeying keying)
    {
        lock (receiveGate)
        {
            if (Volatile.Read(ref disposed) != 0)
            {
                throw new ObjectDisposedException(nameof(RtpTransport));
            }

            KeyState? previous = Volatile.Read(ref keyState);
            long now = time.GetTimestamp();
            int generation = (previous?.Generation ?? 0) + 1;
            long deadline = now + (long)(RtpTransportLimits.RekeyGrace.TotalSeconds * time.TimestampFrequency);
            if (previous is not null)
            {
                previous.Previous = null;
            }

            KeyState next = CreateKeyState(keying, generation, previous, deadline);
            if (previous is not null)
            {
                RekeyInboundLocked(inboundRtp, PacketProtectionPurpose.Rtp, next);
                RekeyInboundLocked(inboundRtcp, PacketProtectionPurpose.Rtcp, next);
            }

            Volatile.Write(ref keyState, next);
            Interlocked.Exchange(ref keyExpiredAlerted, 0);
            keyGeneration = generation;
            if (previous is null)
            {
                StartInactivityLocked();
            }

            // Holding the receive lock while keys appear and early media replays keeps packet order.
            while (early.TryDequeue(out (byte[] Datagram, IPEndPoint? Source, long Arrival) held))
            {
                HandleDatagramLocked(held.Datagram, held.Datagram.Length, held.Source, held.Arrival);
            }
        }

        RtpTransportLog.KeysUpdated(logger, keyGeneration);
    }

    private static void RekeyInboundLocked(Dictionary<uint, InboundContext> contexts, PacketProtectionPurpose purpose, KeyState next)
    {
        foreach (InboundContext context in contexts.Values)
        {
            context.Previous = context.Protector;
            context.PreviousDeadline = next.PreviousDeadline;
            context.Protector = next.Factory.Create(purpose, PacketDirection.Inbound, context.Ssrc);
        }
    }

    private RtpLatchVerdict ObserveLatchLocked(IPEndPoint? source, bool valid, uint ssrc, ushort sequenceNumber, long now)
    {
        RtpLatchVerdict verdict = latch.OnRtp(source, valid, ssrc, sequenceNumber, now, out RtpRemoteChange? change, out RtpRemoteChange? rtcpChange);
        if (change is { } moved)
        {
            ApplyRemote(Volatile.Read(ref path), moved.New);
            ReportRemoteChange(moved);
        }

        if (rtcpChange is { } followed && rtcpPath is not null)
        {
            ApplyRemote(rtcpPath, followed.New);
            ReportRemoteChange(followed);
        }

        return verdict;
    }

    private void ObserveRtcpLatchLocked(IPEndPoint? source, bool valid, long now)
    {
        latch.OnRtcp(source, valid, now, out RtpRemoteChange? change);
        if (change is { } moved && rtcpPath is not null)
        {
            ApplyRemote(rtcpPath, moved.New);
            ReportRemoteChange(moved);
        }
    }

    private static bool SameRemote(IPEndPoint? left, IPEndPoint? right) =>
        left is null ? right is null : RtpLatch.Same(left, right);

    private static void ApplyRemote(IDatagramPath target, IPEndPoint? remote)
    {
        if (target is ILatchingDatagramPath latching)
        {
            latching.SetRemoteEndPoint(remote);
        }
    }

    /// <summary>Logs a change of the remote the transport sends to and reports it through <see cref="RtpTransportOptions.RemoteChanged"/>.</summary>
    private void ReportRemoteChange(in RtpRemoteChange change)
    {
        RtpTransportLog.RemoteChanged(logger, change.IsRtcp ? "RTCP" : "RTP", change.Old, change.New, change.Reason);
        options.RemoteChanged?.Invoke(change);
    }

    /// <summary>Reports <see cref="RtpTransportAlert.KeyExpired"/> once until new keys arrive.</summary>
    private void RaiseKeyExpired()
    {
        if (Interlocked.Exchange(ref keyExpiredAlerted, 1) == 0)
        {
            RtpTransportLog.KeyExpired(logger);
            options.Alert?.Invoke(RtpTransportAlert.KeyExpired);
        }
    }

    // RTCP -------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Applies an authenticated RTCP compound: sender reports to the receivers and the reception statistics, report blocks to
    /// the senders they are about, NACK to the sender (RFC 4585 section 6.2.1), PLI, FIR, and REMB counted per sender, SDES
    /// to the demultiplexer, and BYE to the group. Unknown packet types are ignored and the known ones of the compound still
    /// apply (RFC 8834 section 4.1).
    /// </summary>
    private void ApplyRtcpLocked(ReadOnlySpan<byte> compound)
    {
        if (RtcpPacketReader.TryReadCompound(compound, out RtcpCompoundPacketEnumerator packets) != RtcpPacketStatus.Success)
        {
            return;
        }

        scheduler.OnRtcpReceived(compound.Length);
        long now = time.GetTimestamp();
        CongestionSink?.OnRtcpReceived(now, compound.Length);
        while (packets.MoveNext())
        {
            RtcpPacketView view = packets.Current;
            ReadOnlySpan<byte> packet = view.Packet;
            switch ((byte)view.PacketType)
            {
                case 200:
                    if (RtcpPacketReader.TryParseSenderReport(packet, rtcpBlocks, out RtcpSenderReport sr) == RtcpPacketStatus.Success)
                    {
                        scheduler.OnSenderReport(sr);
                        if (demultiplexer.FindRemote(sr.SenderSsrc) is { } reported)
                        {
                            // The compound's SDES follows its sender report: the name is noted first, so the two are seen together.
                            NoteCompoundCnameLocked(compound, sr.SenderSsrc);
                            reported.OnSenderReport(new RtpRemoteSenderReport(
                                sr.SenderSsrc, sr.NtpTimestamp, sr.RtpTimestamp, sr.SenderPacketCount, sr.SenderOctetCount, time.GetUtcNow())
                            {
                                CanonicalName = cnames.GetValueOrDefault(sr.SenderSsrc),
                                ArrivalTimestamp = now,
                            });
                        }
                        ApplyReportBlocks(sr.Reports.Span, now, fromSenderReport: true);
                    }

                    break;
                case 201:
                    if (RtcpPacketReader.TryParseReceiverReport(packet, rtcpBlocks, out RtcpReceiverReport rr) == RtcpPacketStatus.Success)
                    {
                        scheduler.OnRemoteHeard(rr.ReporterSsrc);
                        ApplyReportBlocks(rr.Reports.Span, now, fromSenderReport: false);
                    }

                    break;
                case 202:
                    ApplySdes(packet);
                    break;
                case 203:
                    ApplyBye(packet);
                    break;
                case 205:
                    ApplyTransportFeedback(packet, now);
                    break;
                case 206:
                    ApplyPayloadFeedback(packet, now);
                    break;
                case 207:
                    ApplyExtendedReport(packet, now);
                    break;
                default:
                    Interlocked.Increment(ref unknownRtcp);
                    break;
            }
        }
    }

    private void NoteCompoundCnameLocked(ReadOnlySpan<byte> compound, uint ssrc)
    {
        if (RtcpPacketReader.TryReadCompound(compound, out RtcpCompoundPacketEnumerator packets) != RtcpPacketStatus.Success)
        {
            return;
        }

        while (packets.MoveNext())
        {
            if ((byte)packets.Current.PacketType != 202)
            {
                continue;
            }

            var chunks = new RtcpSdesChunkEnumerator(packets.Current.Packet);
            while (chunks.MoveNext())
            {
                RtcpSdesChunkView chunk = chunks.Current;
                RtcpSdesItemEnumerator items = chunk.GetItems();
                while (chunk.Ssrc == ssrc && items.MoveNext())
                {
                    if (items.Current.Type == 1)
                    {
                        NoteCnameLocked(ssrc, items.Current.Utf8Value);
                    }
                }
            }
        }
    }

    private void ApplySdes(ReadOnlySpan<byte> packet)
    {
        var chunks = new RtcpSdesChunkEnumerator(packet);
        while (chunks.MoveNext())
        {
            RtcpSdesChunkView chunk = chunks.Current;
            scheduler.OnRemoteHeard(chunk.Ssrc);
            RtcpSdesItemEnumerator items = chunk.GetItems();
            while (items.MoveNext())
            {
                if (items.Current.Type == 15)
                {
                    // RFC 9143 section 15.1: the MID SDES item names the section of the chunk's SSRC.
                    demultiplexer.OnSdesMid(chunk.Ssrc, items.Current.Utf8Value);
                }
                else if (items.Current.Type == 1)
                {
                    // RFC 4588 section 5.2: an original stream and its RTX stream share a CNAME, which associates them when nothing signaled the pair.
                    NoteCnameLocked(chunk.Ssrc, items.Current.Utf8Value);
                }
            }
        }
    }

    private void ApplyBye(ReadOnlySpan<byte> packet)
    {
        int count = packet[0] & 0x1F;
        for (int i = 0; i < count && 8 + (i * 4) <= packet.Length; i++)
        {
            uint ssrc = BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(4 + (i * 4), 4));
            scheduler.OnBye(ssrc);
            demultiplexer.OnBye(ssrc);
            ForgetRtxLocked(ssrc);
        }
    }

    private void ApplyTransportFeedback(ReadOnlySpan<byte> packet, long now)
    {
        RtpFeedbackSet feedback = Feedback;
        bool applied = (packet[0] & 0x1F) switch
        {
            1 => ApplyNack(packet, now),
            15 => feedback is { ConsumeCongestionFeedback: true, Mechanism: RtpCongestionMechanism.TransportCc } && ApplyTransportCcFeedback(packet, now),
            11 => feedback is { ConsumeCongestionFeedback: true, Mechanism: RtpCongestionMechanism.CongestionControlFeedback } && ApplyCongestionControlFeedback(packet, now),
            _ => false
        };
        if (!applied)
        {
            // Other formats, and congestion feedback of a mechanism that was not negotiated, have no consumer (RFC 4585 section 4.2).
            Interlocked.Increment(ref unknownRtcp);
        }
    }

    private void ApplyPayloadFeedback(ReadOnlySpan<byte> packet, long now)
    {
        switch (packet[0] & 0x1F)
        {
            case 1:
                if (RtcpFeedbackPacketReader.TryParsePictureLossIndication(packet, out RtcpPictureLossIndication pli) == RtcpPacketStatus.Success)
                {
                    FindMediaStream(pli.MediaSsrc)?.OnPictureLossIndication(now);
                    return;
                }

                break;
            case 4:
                if (RtcpFeedbackPacketReader.TryParseFullIntraRequest(packet, firEntries, out RtcpFullIntraRequest fir) == RtcpPacketStatus.Success)
                {
                    foreach (RtcpFullIntraRequestEntry entry in fir.Entries.Span)
                    {
                        FindMediaStream(entry.Ssrc)?.OnFullIntraRequest(fir.SenderSsrc, entry.SequenceNumber, now);
                    }

                    return;
                }

                break;
            case 15:
                if (ApplyRemb(packet, now))
                {
                    return;
                }

                break;
        }

        Interlocked.Increment(ref unknownRtcp);
    }

    /// <summary>
    /// Finds the encoding an SSRC belongs to: its media SSRC or its RTX SSRC (design section 3.5: report blocks and REMB about an RTX stream reach the
    /// sink and the circuit breaker as well).
    /// </summary>
    private RtpSendStream? FindStream(uint ssrc) => FindStream(ssrc, out _);

    private RtpSendStream? FindStream(uint ssrc, out bool isRtx)
    {
        isRtx = false;
        foreach (RtpSender sender in Volatile.Read(ref senderSnapshot))
        {
            foreach (RtpSendStream stream in sender.Streams)
            {
                if (stream.Ssrc == ssrc)
                {
                    return stream;
                }

                if (stream.RtxSsrc == ssrc)
                {
                    isRtx = true;
                    return stream;
                }
            }
        }

        return null;
    }

    /// <summary>Finds the encoding whose media SSRC is <paramref name="ssrc"/>: feedback that is only about the original stream (NACK, PLI, FIR) never names an RTX SSRC (RFC 4588 section 6.3).</summary>
    private RtpSendStream? FindMediaStream(uint ssrc)
    {
        RtpSendStream? stream = FindStream(ssrc, out bool isRtx);
        return isRtx ? null : stream;
    }

    // Inactivity -------------------------------------------------------------------------------------------------

    private void StartInactivityLocked()
    {
        if (options.Inactivity is not { } inactivity || inactivityTimer is not null)
        {
            return;
        }

        lastRtpArrival = time.GetTimestamp();
        waitingForFirstPacket = true;
        TimeSpan shortest = inactivity.Initial < inactivity.Ongoing ? inactivity.Initial : inactivity.Ongoing;
        TimeSpan period = TimeSpan.FromTicks(Math.Clamp(shortest.Ticks / 8, TimeSpan.TicksPerMillisecond * 10, TimeSpan.TicksPerSecond));
        inactivityTimer = time.CreateTimer(static state => ((RtpTransport)state!).CheckInactivity(), this, period, period);
    }

    /// <summary>Restarts the media timeout at its initial length, as for a new remote.</summary>
    private void RestartInactivityLocked()
    {
        lastRtpArrival = time.GetTimestamp();
        waitingForFirstPacket = true;
        inactivityAlerted = false;
    }

    private void CheckInactivity()
    {
        bool expired = false;
        TimeSpan expiredAfter = TimeSpan.Zero;
        lock (receiveGate)
        {
            if (Volatile.Read(ref disposed) != 0 || options.Inactivity is not { } inactivity)
            {
                return;
            }

            long now = time.GetTimestamp();
            if (!Volatile.Read(ref anyReceiverCanReceive))
            {
                // On hold (sendonly or inactive): the peer sends nothing, and that is not a timeout.
                inactivitySuspended = true;
                return;
            }

            if (inactivitySuspended)
            {
                inactivitySuspended = false;
                RestartInactivityLocked();
                return;
            }

            TimeSpan limit = waitingForFirstPacket ? inactivity.Initial : inactivity.Ongoing;
            if (!inactivityAlerted && time.GetElapsedTime(lastRtpArrival, now) >= limit)
            {
                inactivityAlerted = true;
                expired = true;
                expiredAfter = limit;
            }
        }

        if (expired)
        {
            RtpTransportLog.MediaTimeout(logger, expiredAfter);
            options.Alert?.Invoke(RtpTransportAlert.MediaTimeout);
        }
    }
}

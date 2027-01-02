#nullable enable

using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using HPD.Media.Rtcp;
using HPD.Media.Rtcp.Feedback;
using HPD.Media.Rtp.Repair;

namespace HPD.Media.RtpTransport;

/// <summary>
/// What belongs to one encoding of an <see cref="RtpSender"/>: the SSRC and the RTX SSRC (RFC 4588), their sequence numbers and
/// retransmission history, what sender reports, SDES, BYE and statistics are made of, its packets in the pacer, and the key frame
/// requests that name it. Its state is under the sender's lock, so a sender's encodings change together.
/// </summary>
internal sealed class RtpSendStream
{
    private const int MaxFirRequesters = 8;

    // RFC 4588 section 4: an RTX packet starts its payload with the original sequence number.
    private const int RtxSequenceNumberBytes = 2;

    // Retransmitted bitrate: 50 buckets of 100 ms.
    private const int ResentBuckets = 50;
    private const int ResentBucketsPerSecond = 10;

    private readonly RtpSender sender;
    private readonly RtpTransport transport;
    private readonly RepairSink repairs;
    private RtpRetransmissionStore? store;
    private uint ssrc;
    private ulong extendedSequence;
    // The stream the queued packets belong to: it moves on when the SSRC is replaced and when the sender is removed.
    private int epoch;

    // A media packet was queued or padding built on the SSRC: what a BYE and a new SSRC are decided by. The next one, a media packet left: what reports need.
    private bool queuedOrSent;
    // The clock rate of what went on this SSRC: it outlives a codec negotiated away in between.
    private int sentClockRate;
    private bool mediaSent;
    private bool rtxQueuedOrSent;
    private uint packetCount;
    private uint octetCount;
    private uint lastRtpTimestamp;
    private long lastSentTicks;
    private long suppressed;
    private long retransmitted;
    private long skipped;
    private uint rtxSsrc;
    private ulong rtxExtendedSequence;
    private uint rtxPacketCount;
    private uint rtxOctetCount;
    private long rtxSent;
    private long rtxLastSentTicks;
    private long coalescedKeyFrames;
    private long servedKeyFrames;
    // The keyframe packets in the pacer; its fields are the pacer's lock's.
    private readonly KeyFrameTally keyFrames = new();
    // RFC 5104 section 4.3.1.2: the command sequence number is per requester. The last few requesters are remembered.
    private readonly (uint Requester, byte Sequence)[] firRequesters = new (uint, byte)[MaxFirRequesters];
    private int firRequesterCount;
    private int firRequesterNext;
    // A full intra request that waits for the end of the window of the last key frame.
    private bool firPending;
    private ITimer? firTimer;
    private readonly long[] resentBytes = new long[ResentBuckets];
    private readonly long[] resentBucket = new long[ResentBuckets];
    private readonly RtpCoalescedWorkItem keyFrameSignal;
    private long nacks;
    private long plis;
    private long firs;
    private long rembs;
    private TimeSpan? roundTrip;
    private RtcpReceptionReportBlock? remoteReport;
    // RFC 8843 section 15.2, RFC 8852 section 4: the identifiers are repeated until the peer has bound the SSRC, which a report block shows.
    private bool mediaAcknowledged;
    private bool rtxAcknowledged;
    private long announceUntil = long.MinValue;

    public RtpSendStream(RtpSender sender, RtpTransport transport, int index, uint ssrc, string? rid)
    {
        this.sender = sender;
        this.transport = transport;
        Index = index;
        this.ssrc = ssrc;
        RidBytes = rid is null ? null : Encoding.ASCII.GetBytes(rid);
        repairs = new RepairSink(this);
        extendedSequence = BeforeFirstSequenceNumber();
        keyFrameSignal = new RtpCoalescedWorkItem(RunKeyFrameRequested);
    }

    /// <summary>The encoding's index in the sender's encodings, which is its rank in the pacer: smaller sizes leave first.</summary>
    public int Index { get; }

    public RtpSender Sender => sender;

    /// <summary>The encoding's rid, or null for a lone encoding.</summary>
    public byte[]? RidBytes { get; }

    /// <summary>Whether negotiation lets the encoding be sent. Under the sender's lock.</summary>
    public bool Negotiated { get; set; } = true;

    /// <summary>Whether the rid is written and reported: negotiation took the simulcast. Under the sender's lock.</summary>
    public bool WritesRid { get; set; }

    /// <summary>The reasons the encoding is off, one bit each (<see cref="RtpSuspendReason"/>). Under the sender's lock.</summary>
    public int Suspensions { get; set; }

    /// <summary>Gets or sets a value indicating whether the allocator last gave this encoding of several something. Under the sender's lock.</summary>
    public bool Allocated { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the allocator has turned this encoding of several off: nothing of it is resent. Under the sender's
    /// lock.
    /// </summary>
    public bool TurnedOff { get; set; }

    private object gate => sender.Gate;

    private bool Removed => sender.IsRemovedLocked;

    private RtpCodecParameters? Codec => sender.CodecLocked;

    private RtpRtxParameters? Rtx => sender.RtxLocked;

    private bool NegotiatedToSend => sender.NegotiatedToSendLocked;

    private RtpMediaKind Kind => sender.Kind;

    /// <summary>
    /// Draws the number before a stream's first one, which is therefore random (RFC 3550 section 5.1) and at most 0x7FFF. A
    /// receiver takes the first packet it gets for rollover 0, so a stream that began near 0xFFFF and lost its packets up to
    /// the rollover would never authenticate (RFC 3711 section 3.3.1). From the lower half, 32768 packets have to be lost for that.
    /// </summary>
    private static ushort BeforeFirstSequenceNumber() => (ushort)RandomNumberGenerator.GetInt32(0x7FFF);

    public uint Ssrc
    {
        get
        {
            lock (gate)
            {
                return ssrc;
            }
        }
    }

    public uint RtxSsrc => Volatile.Read(ref rtxSsrc);

    /// <summary>Whether a payload would be queued now: the sender can send and nothing turns this encoding off. Under the sender's lock.</summary>
    public bool CanSendLocked => sender.ConditionsAllowSendingLocked && IsOnLocked;

    /// <summary>Whether the encoding is active, negotiated and suspended for no reason. Under the sender's lock.</summary>
    public bool IsOnLocked => Negotiated && Suspensions == 0 && sender.EncodingLocked(Index).Active;

    public long RetransmittedBitrate
    {
        get
        {
            lock (gate)
            {
                long bucket = ResentBucketAt(transport.Timestamp);
                long bytes = 0;
                for (int i = 0; i < ResentBuckets; i++)
                {
                    if (bucket - resentBucket[i] < ResentBuckets)
                    {
                        bytes += resentBytes[i];
                    }
                }

                return bytes * 8 * ResentBucketsPerSecond / ResentBuckets;
            }
        }
    }

    private long ResentBucketAt(long ticks) => ticks / Math.Max(1, transport.TimestampFrequency / ResentBucketsPerSecond);

    private void CountResentLocked(int bytes, long now)
    {
        long bucket = ResentBucketAt(now);
        int index = (int)((ulong)bucket % ResentBuckets);
        if (resentBucket[index] != bucket)
        {
            resentBucket[index] = bucket;
            resentBytes[index] = 0;
        }

        resentBytes[index] += bytes;
    }

    public RtpSenderStatistics Statistics
    {
        get
        {
            lock (gate)
            {
                return new RtpSenderStatistics
                {
                    Ssrc = ssrc,
                    PacketCount = packetCount,
                    OctetCount = octetCount,
                    LastRtpTimestamp = lastRtpTimestamp,
                    PacketsSuppressed = suppressed,
                    RetransmittedPackets = retransmitted,
                    RetransmissionsSkipped = skipped,
                    NacksReceived = nacks,
                    PictureLossIndicationsReceived = plis,
                    FullIntraRequestsReceived = firs,
                    RembReceived = rembs,
                    KeyFrameRequestsCoalesced = coalescedKeyFrames,
                    KeyFrameRequestsServed = servedKeyFrames,
                    RtxPacketsSent = rtxSent,
                    RoundTripTime = roundTrip,
                    RemoteReport = remoteReport
                };
            }
        }
    }

    public TimeSpan QueuedDuration
    {
        get
        {
            uint media;
            uint repair;
            lock (gate)
            {
                media = ssrc;
                repair = rtxSsrc;
            }

            return transport.QueuedDurationOf(media, repair);
        }
    }

    /// <summary>
    /// The identifiers a packet of the media or the RTX stream carries now. A sender with one encoding writes its media identifier
    /// on every packet and no rid; one with several writes the media identifier and the rid, or on the RTX stream the repaired rid
    /// (RFC 8852 section 3), until a report block about that SSRC arrives, and again for a while after the path changed.
    /// </summary>
    private RtpTransportValues TransportValuesLocked(bool isRtx, long now)
    {
        if (sender.EncodingCount > 1 && (isRtx ? rtxAcknowledged : mediaAcknowledged) && now >= announceUntil)
        {
            return default;
        }

        byte[]? rid = WritesRid ? RidBytes : null;
        return new RtpTransportValues
        {
            Mid = sender.MidLocked,
            Rid = isRtx ? null : rid,
            RepairedRid = isRtx ? rid : null
        };
    }

    /// <summary>The path changed: the identifiers are written again until <paramref name="until"/>.</summary>
    public void AnnounceUntil(long until)
    {
        lock (gate)
        {
            announceUntil = until;
        }
    }

    public RtpSendResult Send(in RtpOutgoingPayload payload, byte payloadType, bool keyFrame)
    {
        // Under the sender's lock, after its checks.
        sender.NoteWork();
        if (!CanSendLocked)
        {
            // Not negotiated for sending, turned off, no keys yet, stopped by the circuit breaker, or a non-audio sender while its cut holds (RFC 8083 section 4.3).
            suppressed++;
            if (keyFrame)
            {
                transport.Pacer.CutKeyFrame(keyFrames, payload.Timestamp);
            }

            return RtpSendResult.Suppressed;
        }

        int payloadLength = payload.Payload.Length;
        int length = RtpWire.FixedHeaderLength + payloadLength;
        byte[] buffer = transport.RentPayloadBuffer(Kind, length, out RtpBufferSlab? slab);
        buffer[0] = 0x80;
        buffer[1] = (byte)(payloadType | (payload.Marker ? 0x80 : 0));
        BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(4, 4), payload.Timestamp);
        payload.Payload.Span.CopyTo(buffer.AsSpan(RtpWire.FixedHeaderLength));

        queuedOrSent = true;
        sentClockRate = Codec!.ClockRate;

        RtpExtensionValues values = payload.Extensions;
        values = Kind == RtpMediaKind.Video ? values with { AudioLevel = default } : values with { VideoOrientation = null, PlayoutDelay = null, DependencyDescriptor = default };

        // The sequence number and the SSRC are written when the send loop takes the packet (TryRelease).
        transport.Enqueue(new PacerItem
        {
            Buffer = buffer,
            Slab = slab,
            Length = length,
            Ssrc = ssrc,
            Values = values,
            Priority = payload.Priority,
            Kind = Kind,
            Transport = TransportValuesLocked(isRtx: false, transport.Timestamp),
            Stream = this,
            Group = sender.PacerGroup,
            Rank = Index,
            Epoch = epoch,
            PadsOnMedia = Rtx is null,
            KeyFrame = keyFrame ? keyFrames : null
        });
        return RtpSendResult.Queued;
    }

    /// <summary>Drops everything of the stream that waits in the pacer, a key frame too. Under the sender's lock.</summary>
    public void DiscardQueuedLocked() => transport.DiscardFromPacer(ssrc, rtxSsrc);

    public bool DiscardQueued()
    {
        lock (gate)
        {
            return Removed || transport.DiscardFromPacer(ssrc, rtxSsrc, keyFrames);
        }
    }

    /// <summary>
    /// Numbers a packet the send loop took from the pacer: new media gets the SSRC and the next sequence number, after those its lane skipped, and counts
    /// in the sender reports; an RTX packet gets the next number of the RTX stream; a resend on the media SSRC keeps its original's header. Nothing else
    /// writes the sequence numbers of queued packets, so they leave in order.
    /// </summary>
    /// <param name="item">The packet.</param>
    /// <param name="now">The time of sending, in timestamp ticks.</param>
    /// <returns>False when the packet's stream ended while the send loop held it: it is not sent.</returns>
    public bool TryRelease(ref PacerItem item, long now)
    {
        lock (gate)
        {
            if (Removed || item.Epoch != epoch)
            {
                return false;
            }

            int octets = item.Length - RtpWire.FixedHeaderLength;
            if (item.Rtx)
            {
                // The RTX stream moved or went: its packet belongs to the old one.
                if (item.Ssrc != rtxSsrc)
                {
                    return false;
                }

                rtxExtendedSequence++;
                BinaryPrimitives.WriteUInt16BigEndian(item.Buffer.AsSpan(2, 2), (ushort)rtxExtendedSequence);
                rtxPacketCount++;
                rtxOctetCount += (uint)octets;
                rtxLastSentTicks = now;
                rtxSent++;
            }
            else if (!item.Retransmission)
            {
                extendedSequence += (ulong)item.Skip + 1;
                item.ExtendedSequenceNumber = extendedSequence;
                BinaryPrimitives.WriteUInt16BigEndian(item.Buffer.AsSpan(2, 2), (ushort)extendedSequence);
                BinaryPrimitives.WriteUInt32BigEndian(item.Buffer.AsSpan(8, 4), ssrc);
                item.Ssrc = ssrc;
                mediaSent = true;
                packetCount++;
                octetCount += (uint)octets;
                lastRtpTimestamp = BinaryPrimitives.ReadUInt32BigEndian(item.Buffer.AsSpan(4, 4));
                lastSentTicks = now;
                sender.NoteLineLocked(lastRtpTimestamp, now);
            }

            if (item.Retransmission)
            {
                CountResentLocked(item.Length + sender.PacketOverheadLocked(), now);
            }

            return true;
        }
    }

    /// <summary>
    /// Keeps a media packet for resending when NACK is negotiated, once it took its SRTP index: from here a resend must repeat exactly these header bytes.
    /// </summary>
    /// <param name="item">The packet, numbered, with the transport values it was written with.</param>
    /// <param name="map">The extension map it was written with.</param>
    /// <param name="sentAt">When it was sent.</param>
    public void Keep(in PacerItem item, RtpHeaderExtensionMap map, long sentAt)
    {
        lock (gate)
        {
            if (item.Epoch == epoch)
            {
                store?.Store((ushort)item.ExtendedSequenceNumber, item.ExtendedSequenceNumber, item.Buffer.AsSpan(0, item.Length), item.Values, map, item.Transport, sentAt);
            }
        }
    }

    /// <summary>Takes the negotiated RTX and retransmission state. Under the sender's lock.</summary>
    /// <param name="retransmission">How much the stream keeps.</param>
    /// <param name="keep">Whether the codec negotiated <c>nack</c>.</param>
    /// <param name="newRtxSsrc">An SSRC for the RTX stream, used when RTX is applied and the stream has none.</param>
    public void ApplyLocked(RtpRetransmissionOptions retransmission, bool keep, uint newRtxSsrc)
    {
        if (Rtx is not null && rtxSsrc == 0)
        {
            ResetRtxLocked(newRtxSsrc);
        }
        else if (Rtx is null && rtxSsrc != 0)
        {
            transport.DiscardFromPacer(rtxSsrc, 0);
            Volatile.Write(ref rtxSsrc, 0);
        }

        if (keep && store is null)
        {
            store = new RtpRetransmissionStore(retransmission, transport.TimestampFrequency);
        }
        else if (!keep && store is not null)
        {
            store.Dispose();
            store = null;
        }
    }

    private void ResetRtxLocked(uint newRtxSsrc)
    {
        Volatile.Write(ref rtxSsrc, newRtxSsrc);
        rtxExtendedSequence = BeforeFirstSequenceNumber();
        rtxPacketCount = 0;
        rtxOctetCount = 0;
        rtxLastSentTicks = 0;
        rtxQueuedOrSent = false;
        rtxAcknowledged = false;
    }

    public bool NeedsNewSsrcLocked(RtpCodecParameters next) => queuedOrSent && next.ClockRate != sentClockRate;

    public void MarkRemoved()
    {
        keyFrameSignal.Stop();
        lock (gate)
        {
            firPending = false;
            firTimer?.Dispose();
            firTimer = null;
            epoch++;
            transport.DiscardFromPacer(ssrc, rtxSsrc);
            store?.Dispose();
            store = null;
        }
    }

    public ushort LastSequenceNumber
    {
        get
        {
            lock (gate)
            {
                return (ushort)extendedSequence;
            }
        }
    }

    public ushort LastRtxSequenceNumber
    {
        get
        {
            lock (gate)
            {
                return (ushort)rtxExtendedSequence;
            }
        }
    }

    public int QueuedKeyFramePackets => Volatile.Read(ref keyFrames.Queued);

    public void SetNextSequenceNumber(ushort next)
    {
        lock (gate)
        {
            extendedSequence = (ushort)(next - 1);
        }
    }

    public bool TryCreatePadding(int wantedBytes, int clusterId, byte[] buffer, RtpBufferSlab slab, long now, out PacerItem item)
    {
        item = default;
        lock (gate)
        {
            return CanSendLocked && Codec is not null && queuedOrSent && TryBuildPaddingLocked(wantedBytes, clusterId, buffer, slab, now, out item);
        }
    }

    public void OnRemb()
    {
        lock (gate)
        {
            rembs++;
        }
    }

    public void OnReportBlock(in RtcpReceptionReportBlock block, TimeSpan? rtt)
    {
        lock (gate)
        {
            mediaAcknowledged = true;
            remoteReport = block;
            if (rtt is { } value)
            {
                roundTrip = value;
            }
        }
    }

    /// <summary>A report block about the RTX stream: the peer has bound it.</summary>
    public void OnRtxReportBlock()
    {
        lock (gate)
        {
            rtxAcknowledged = true;
        }
    }

    /// <summary>
    /// A picture loss indication named the stream (RFC 4585 section 6.3.1). It is counted. A video sender drops it while a key frame is queued, and for
    /// <see cref="RtpSender.KeyFrameCoalesceInterval"/> or one round trip, whichever is longer, after a whole key frame left; otherwise it serves it. An
    /// audio sender ignores it.
    /// </summary>
    public void OnPictureLossIndication(long now)
    {
        bool serve = false;
        bool full = false;
        lock (gate)
        {
            plis++;
            if (AcceptsKeyFrameRequestsLocked)
            {
                if (WindowLocked(now) is not null)
                {
                    coalescedKeyFrames++;
                }
                else
                {
                    servedKeyFrames++;
                    serve = true;

                    // The key frame this makes is the one a waiting full intra request asked for.
                    full = firPending;
                    firPending = false;
                }
            }
        }

        if (serve)
        {
            Raise(full ? RtpKeyFrameRequestKind.FullIntraRequest : RtpKeyFrameRequestKind.PictureLossIndication);
        }
    }

    /// <summary>
    /// A full intra request named the stream (RFC 5104 section 4.3.1). A repetition (the sequence number of that requester's last command) is dropped. A
    /// new command is a decoder refresh point the encoder MUST send (section 4.3.1.2): it is served at once, or, inside the window of the last key frame,
    /// once at the window's end, however many commands arrived in it. An audio sender ignores it.
    /// </summary>
    public void OnFullIntraRequest(uint requester, byte sequenceNumber, long now)
    {
        bool serve = false;
        lock (gate)
        {
            firs++;
            if (AcceptsKeyFrameRequestsLocked)
            {
                if (IsRepeatedCommandLocked(requester, sequenceNumber) || firPending)
                {
                    coalescedKeyFrames++;
                }
                else if (WindowLocked(now) is { } wait)
                {
                    firPending = true;
                    firTimer ??= transport.Time.CreateTimer(static state => ((RtpSendStream)state!).OnFirTimer(), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                    firTimer.Change(wait, Timeout.InfiniteTimeSpan);
                }
                else
                {
                    servedKeyFrames++;
                    serve = true;
                }
            }
        }

        if (serve)
        {
            Raise(RtpKeyFrameRequestKind.FullIntraRequest);
        }
    }

    private void OnFirTimer()
    {
        lock (gate)
        {
            if (!firPending)
            {
                return;
            }

            if (!AcceptsKeyFrameRequestsLocked)
            {
                firPending = false;
                return;
            }

            if (WindowLocked(transport.Timestamp) is { } wait)
            {
                firTimer?.Change(wait, Timeout.InfiniteTimeSpan);
                return;
            }

            firPending = false;
            servedKeyFrames++;
        }

        Raise(RtpKeyFrameRequestKind.FullIntraRequest);
    }

    // How long requests are still held for: null when a key frame would be served now.
    private TimeSpan? WindowLocked(long now)
    {
        (bool queued, long? leftAt) = transport.Pacer.ReadKeyFrame(keyFrames);
        TimeSpan window = transport.RoundTrip > RtpSender.KeyFrameCoalesceInterval ? transport.RoundTrip : RtpSender.KeyFrameCoalesceInterval;
        if (queued)
        {
            return window;
        }

        if (leftAt is { } left)
        {
            TimeSpan remaining = window - TimeSpan.FromSeconds((double)(now - left) / transport.TimestampFrequency);
            if (remaining > TimeSpan.Zero)
            {
                return remaining;
            }
        }

        return null;
    }

    private void Raise(RtpKeyFrameRequestKind kind) => keyFrameSignal.Raise((int)kind, keepStrongest: true);

    /// <summary>
    /// Gives the sender the SSRC of its RTX stream before RTX is applied, so the answer that negotiates it can name it (<see cref="RtpTransport.ReserveRtxSsrc"/>).
    /// An apply that negotiates RTX keeps it; one that does not drops it. Returns the SSRC the sender has.
    /// </summary>
    public uint ReserveRtx(uint newRtxSsrc)
    {
        lock (gate)
        {
            if (rtxSsrc == 0)
            {
                ResetRtxLocked(newRtxSsrc);
                sender.UpdateEncodingSsrcsLocked();
            }

            return Volatile.Read(ref rtxSsrc);
        }
    }

    /// <summary>Moves the RTX stream to a new SSRC with a new random sequence number: its own collision (RFC 4588 section 4).</summary>
    public void SwitchRtxSsrc(uint newRtxSsrc)
    {
        lock (gate)
        {
            transport.DiscardFromPacer(rtxSsrc, 0);
            ResetRtxLocked(newRtxSsrc);
            sender.UpdateEncodingSsrcsLocked();
        }
    }

    /// <summary>Gets a value indicating whether a packet of the RTX stream was queued or sent, so its end is announced with a BYE (RFC 3550 section 6.3.7).</summary>
    public bool RtxHasQueuedOrSent
    {
        get
        {
            lock (gate)
            {
                return rtxQueuedOrSent && rtxSsrc != 0;
            }
        }
    }

    public void SwitchSsrc(uint newSsrc, uint newRtxSsrc)
    {
        lock (gate)
        {
            // What is queued belongs to the old stream, resends included; what the send loop holds is refused by the epoch.
            epoch++;
            transport.DiscardFromPacer(ssrc, rtxSsrc);
            ssrc = newSsrc;
            if (rtxSsrc != 0)
            {
                // RFC 7160 section 4.1: a clock change of the media ends the RTX stream with it (its timestamps are the media's).
                ResetRtxLocked(newRtxSsrc);
                sender.UpdateEncodingSsrcsLocked();
            }

            extendedSequence = BeforeFirstSequenceNumber();
            queuedOrSent = false;
            mediaSent = false;
            packetCount = 0;
            octetCount = 0;
            lastRtpTimestamp = 0;
            lastSentTicks = 0;
            roundTrip = null;
            mediaAcknowledged = false;
            firPending = false;
            remoteReport = null;
            store?.Clear();
            transport.Pacer.ResetKeyFrame(keyFrames);
            Array.Clear(resentBytes);
        }
    }

    /// <summary>Gets what a sender report needs: the packet and octet counts, and the RTP timestamp that corresponds to <paramref name="nowTicks"/>.</summary>
    /// <param name="nowTicks">The time, in <see cref="TimeProvider"/> timestamp ticks.</param>
    /// <param name="sentSinceTicks">The time after which a packet counts as recent sending (RFC 3550 section 6.3.8).</param>
    /// <param name="info">The report's sender information.</param>
    /// <returns>False when the sender has sent nothing recently, so it reports as a receiver.</returns>
    public bool TryGetSenderReport(long nowTicks, long sentSinceTicks, out RtpSender.SenderReportInfo info)
    {
        info = default;
        IRtpSenderClock? timeline = sender.Clock;
        long lastSent;
        uint lastRtp;
        uint packets;
        uint octets;
        int clockRate;
        lock (gate)
        {
            if (!mediaSent || Codec is null || lastSentTicks < sentSinceTicks)
            {
                return false;
            }

            (lastRtp, lastSent) = sender.LineLocked(lastRtpTimestamp, lastSentTicks);
            packets = packetCount;
            octets = octetCount;
            clockRate = Codec.ClockRate;
        }

        // The clock is the audio timeline's, which takes its own lock while it sends through this sender: it is asked outside
        // the sender's lock so the two never wait for each other.
        uint rtp;
        if (timeline is null || !timeline.TryGetRtpTimestamp(nowTicks, out rtp))
        {
            // RFC 3550 section 6.4.1: the RTP timestamp corresponds to the NTP time of the report; extrapolate from the last packet.
            double elapsed = transport.ElapsedSeconds(lastSent, nowTicks);
            rtp = unchecked(lastRtp + (uint)(long)(elapsed * clockRate));
        }

        info = new RtpSender.SenderReportInfo(ssrc, rtp, packets, octets);
        return true;
    }

    /// <summary>
    /// Gets what a sender report of the RTX stream needs (RFC 4588 section 6.1: the RTX stream is an independent sender in the same session): its packet
    /// and octet counts, and the RTP timestamp that corresponds to <paramref name="nowTicks"/> on the media's timeline, which the RTX timestamps follow.
    /// </summary>
    public bool TryGetRtxSenderReport(long nowTicks, long sentSinceTicks, out RtpSender.SenderReportInfo info)
    {
        info = default;
        IRtpSenderClock? timeline = sender.Clock;
        long lastSent;
        uint lastRtp;
        uint packets;
        uint octets;
        uint rtxId;
        int clockRate;
        lock (gate)
        {
            if (rtxSsrc == 0 || rtxPacketCount == 0 || !mediaSent || Codec is null || rtxLastSentTicks < sentSinceTicks)
            {
                return false;
            }

            rtxId = rtxSsrc;
            (lastRtp, lastSent) = sender.LineLocked(lastRtpTimestamp, lastSentTicks);
            packets = rtxPacketCount;
            octets = rtxOctetCount;
            clockRate = Codec.ClockRate;
        }

        uint rtp;
        if (timeline is null || !timeline.TryGetRtpTimestamp(nowTicks, out rtp))
        {
            double elapsed = transport.ElapsedSeconds(lastSent, nowTicks);
            rtp = unchecked(lastRtp + (uint)(long)(elapsed * clockRate));
        }

        info = new RtpSender.SenderReportInfo(rtxId, rtp, packets, octets);
        return true;
    }

    public bool HasSentSince(long sinceTicks)
    {
        lock (gate)
        {
            return mediaSent && lastSentTicks >= sinceTicks;
        }
    }

    /// <summary>Gets a value indicating whether a packet of the SSRC was queued or sent: it then ends with a BYE, and a new clock rate needs a new SSRC.</summary>
    public bool HasQueuedOrSent
    {
        get
        {
            lock (gate)
            {
                return queuedOrSent;
            }
        }
    }

    public void OnNack(in RtcpNackPacket nack, long now, bool countsPacket = true)
    {
        lock (gate)
        {
            if (countsPacket)
            {
                nacks++;
            }

            if (Removed || store is null || !NegotiatedToSend || TurnedOff)
            {
                return;
            }

            repairs.Now = now;
            _ = RtpRepairRequestReader.TryWriteRequests(nack, repairs);
        }
    }

    /// <summary>Gets a value indicating whether no key frame request waits to reach the observer, for tests on fake time.</summary>
    public bool KeyFrameRequestsDelivered => keyFrameSignal.IsIdle;

    private bool AcceptsKeyFrameRequestsLocked => Kind == RtpMediaKind.Video && NegotiatedToSend && !Removed;

    private void RunKeyFrameRequested(int kind)
    {
        if (sender.Observer is not { } listener)
        {
            return;
        }

        try
        {
            listener.KeyFrameRequested(new RtpKeyFrameRequest((RtpKeyFrameRequestKind)kind, Ssrc, Index));
        }
        catch (Exception exception)
        {
            transport.OnCallbackFailed("KeyFrameRequested", exception);
        }
    }

    private bool IsRepeatedCommandLocked(uint requester, byte sequenceNumber)
    {
        for (int i = 0; i < firRequesterCount; i++)
        {
            if (firRequesters[i].Requester == requester)
            {
                bool repeated = firRequesters[i].Sequence == sequenceNumber;
                firRequesters[i].Sequence = sequenceNumber;
                return repeated;
            }
        }

        firRequesters[firRequesterNext] = (requester, sequenceNumber);
        firRequesterNext = (firRequesterNext + 1) % MaxFirRequesters;
        firRequesterCount = Math.Min(firRequesterCount + 1, MaxFirRequesters);
        return false;
    }

    /// <summary>
    /// Queues one requested packet for resending when it is kept, went out, was not resent within one round trip, and the retransmission budget has
    /// room (design section 3.5). Under the sender's lock. With RTX negotiated a packet of the codec goes out as an RTX packet; anything else
    /// (a telephone event, a comfort noise packet: no RTX format is paired with it) goes out on the media SSRC with the header of its original.
    /// </summary>
    private void QueueResend(ushort sequenceNumber, long now)
    {
        if (store is null || Codec is null)
        {
            return;
        }

        long frequency = transport.TimestampFrequency;
        long roundTrip = (long)(transport.RoundTrip.TotalSeconds * frequency);
        long sinceSend = (long)(transport.MeasuredRoundTrip.TotalSeconds * frequency);

        // The store keeps a packet for max(MaxAge, 3 x RTT), and at least rtx-time when one was negotiated (RFC 4588 section 8.1).
        long maxAge = Math.Max(store.ConfiguredMaxAgeTicks, 3 * roundTrip);
        if (Rtx is { RtxTime: { } kept })
        {
            maxAge = Math.Max(maxAge, (long)(kept.TotalSeconds * frequency));
        }

        bool viaRtx = Rtx is not null;
        RtpHeaderExtensionMap map = transport.ExtensionMap;
        RetransmissionLookup lookup = store.Probe(sequenceNumber, now, maxAge, roundTrip, sinceSend, viaRtx, extendedSequence, map, out int length, out byte payloadType);
        if (lookup == RetransmissionLookup.Found && viaRtx && payloadType != Codec.PayloadType)
        {
            viaRtx = false;
            lookup = store.Probe(sequenceNumber, now, maxAge, roundTrip, sinceSend, viaRtx: false, extendedSequence, map, out length, out _);
        }

        if (lookup != RetransmissionLookup.Found || !transport.TryUseRetransmissionBudget(length + (viaRtx ? 2 : 0), now))
        {
            skipped++;
            return;
        }

        if (viaRtx)
        {
            QueueRtx(sequenceNumber, now);
        }
        else
        {
            QueueSameSsrc(sequenceNumber, now);
        }
    }

    private void QueueSameSsrc(ushort sequenceNumber, long now)
    {
        byte[] buffer = transport.RentPayloadBuffer(Kind, transport.MaxPacketSize, out RtpBufferSlab? slab);
        store!.TakeForResend(sequenceNumber, now, buffer, out int length, out RtpExtensionValues values, out RtpHeaderExtensionMap? pinned, out RtpTransportValues transportValues);
        retransmitted++;
        transport.Enqueue(new PacerItem
        {
            Buffer = buffer,
            Length = length,
            Ssrc = ssrc,
            Values = values,
            Priority = RtpPacketPriority.Retransmission,
            Retransmission = true,
            Kind = Kind,
            Slab = slab,
            Transport = transportValues,
            PinnedMap = pinned,
            Stream = this,
            Group = sender.PacerGroup,
            Rank = Index,
            Epoch = epoch
        });
    }

    /// <summary>
    /// Queues the RTX packet of a stored packet (RFC 4588 section 4): on the RTX SSRC, in a slab buffer; its RTX sequence number is written when it leaves. The packet carries
    /// no pinned map, so the sequencer numbers it and it takes fresh transport values: the controller sees it.
    /// </summary>
    private void QueueRtx(ushort sequenceNumber, long now)
    {
        RtpBufferSlab slab = transport.RtxSlab;
        byte[]? buffer = slab.TryRent();
        if (buffer is null)
        {
            skipped++;
            return;
        }

        var mapping = new RtpRtxRepairMapping
        {
            MediaSsrc = ssrc,
            RtxSsrc = rtxSsrc,
            MediaPayloadType = Codec!.PayloadType,
            RtxPayloadType = Rtx!.Value.PayloadType
        };
        RtpRepairStatus status = store!.TakeForRtx(sequenceNumber, now, mapping, rtxSequenceNumber: 0, buffer, out int length, out RtpExtensionValues values);
        if (status != RtpRepairStatus.Success)
        {
            slab.Return(buffer);
            skipped++;
            return;
        }

        rtxQueuedOrSent = true;
        retransmitted++;
        transport.Enqueue(new PacerItem
        {
            Buffer = buffer,
            Length = length,
            Ssrc = rtxSsrc,
            Values = values,
            Priority = RtpPacketPriority.Retransmission,
            Retransmission = true,
            Rtx = true,
            Kind = Kind,
            Transport = TransportValuesLocked(isRtx: true, now),
            Slab = slab,
            Stream = this,
            Group = sender.PacerGroup,
            Rank = Index,
            Epoch = epoch
        });
    }

    private bool TryBuildPaddingLocked(int wantedBytes, int clusterId, byte[] buffer, RtpBufferSlab slab, long now, out PacerItem item)
    {
        item = default;
        int payloadRoom = transport.MaxPayloadSize(Kind, sender.MidLength, sender.RidLengthLocked());
        bool viaRtx = Rtx is not null && rtxSsrc != 0;
        if (viaRtx && store is not null && wantedBytes > 1)
        {
            long maxAge = Math.Max(store.ConfiguredMaxAgeTicks, (long)(transport.RoundTrip.TotalSeconds * 3 * transport.TimestampFrequency));
            ushort latest = (ushort)extendedSequence;
            for (int back = 0; back < 8; back++)
            {
                ushort sequence = (ushort)(latest - back);
                if (!store.TryMeasure(sequence, now, maxAge, out int stored, out byte payloadType) ||
                    stored < RtpSender.MinimumPayloadPaddingBytes || stored > 3 * wantedBytes || stored + 2 > RtpWire.FixedHeaderLength + payloadRoom || payloadType != Codec!.PayloadType)
                {
                    continue;
                }

                var mapping = new RtpRtxRepairMapping
                {
                    MediaSsrc = ssrc,
                    RtxSsrc = rtxSsrc,
                    MediaPayloadType = Codec.PayloadType,
                    RtxPayloadType = Rtx!.Value.PayloadType
                };
                if (store.TakeForPadding(sequence, mapping, (ushort)(rtxExtendedSequence + 1), buffer, out int length, out RtpExtensionValues values) != RtpRepairStatus.Success)
                {
                    continue;
                }

                rtxExtendedSequence++;
                rtxPacketCount++;
                rtxOctetCount += (uint)(length - RtpWire.FixedHeaderLength);
                rtxLastSentTicks = now;
                rtxQueuedOrSent = true;
                item = PaddingItem(buffer, slab, length, rtxSsrc, values, clusterId, now);
                return true;
            }
        }

        int padding = Math.Min(Math.Clamp(wantedBytes - RtpWire.FixedHeaderLength, 1, RtpSender.MaxPaddingBytes), payloadRoom);
        if (padding < 1)
        {
            return false;
        }

        // Inside a frame the media SSRC takes no padding: it would sit between the frame's packets (design V-S4 section 3.2, rule 2).
        if (!viaRtx && transport.Pacer.IsMidFrame(ssrc))
        {
            return false;
        }

        uint packetSsrc;
        ushort sequenceNumber;
        byte payloadTypeToUse;
        if (viaRtx)
        {
            rtxExtendedSequence++;
            sequenceNumber = (ushort)rtxExtendedSequence;
            packetSsrc = rtxSsrc;
            payloadTypeToUse = Rtx!.Value.PayloadType;
            rtxPacketCount++;
            rtxLastSentTicks = now;
            rtxQueuedOrSent = true;
        }
        else
        {
            // Without RTX the padding goes on the media SSRC of a video sender (design section 3.5): it takes a media sequence number, which a
            // peer counts as a packet and never asks to be resent.
            extendedSequence++;
            sequenceNumber = (ushort)extendedSequence;
            packetSsrc = ssrc;
            payloadTypeToUse = Codec!.PayloadType;
            packetCount++;
            queuedOrSent = true;
            sentClockRate = Codec.ClockRate;
        }

        int total = RtpWire.FixedHeaderLength + padding;
        buffer[0] = 0x80 | 0x20;
        buffer[1] = payloadTypeToUse;
        BinaryPrimitives.WriteUInt16BigEndian(buffer.AsSpan(2, 2), sequenceNumber);
        BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(4, 4), lastRtpTimestamp);
        BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(8, 4), packetSsrc);
        buffer.AsSpan(RtpWire.FixedHeaderLength, padding).Clear();
        buffer[total - 1] = (byte)padding;
        item = PaddingItem(buffer, slab, total, packetSsrc, default, clusterId, now);
        return true;
    }

    // Padding carries no sender and no epoch: the send loop builds it and writes it before it takes anything else, the BYE of an SSRC that is
    // replaced or removed meanwhile included, so on the wire it left before the change.
    private PacerItem PaddingItem(byte[] buffer, RtpBufferSlab slab, int length, uint packetSsrc, in RtpExtensionValues values, int clusterId, long now) => new()
    {
        Buffer = buffer,
        Slab = slab,
        Length = length,
        Ssrc = packetSsrc,
        Values = values,
        Priority = RtpPacketPriority.Padding,
        Kind = Kind,
        ProbeClusterId = clusterId,
        Generated = true,
        Transport = TransportValuesLocked(isRtx: packetSsrc != ssrc, now)
    };

    private sealed class RepairSink(RtpSendStream stream) : IRtpRepairRequestSink
    {
        public long Now { get; set; }

        public bool TryWrite(in RtpRepairRequest request)
        {
            stream.QueueResend(request.SequenceNumber, Now);
            return true;
        }
    }
}

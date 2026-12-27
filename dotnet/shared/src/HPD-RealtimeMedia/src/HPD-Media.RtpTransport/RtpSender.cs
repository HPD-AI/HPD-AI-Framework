#nullable enable

using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using HPD.Media.Congestion;
using HPD.Media.Rtcp;
using HPD.Media.Rtcp.Feedback;
using HPD.Media.Rtp.Repair;

namespace HPD.Media.RtpTransport;

/// <summary>
/// The sending half of a media section (W3C WebRTC <c>RTCRtpSender</c>): it owns the SSRC and the sequence numbers, writes
/// the RTP header around each payload, and hands the packet to the transport's pacer.
/// </summary>
/// <remarks>
/// <para>
/// <b>Send path.</b> <see cref="Send"/> writes the header (the caller's timestamp and marker and the negotiated payload
/// type) and queues the packet by priority. When the egress loop takes it from the pacer, the packet gets the SSRC and the next
/// per-SSRC sequence number (starting at a random value) and counts in the sender reports. The loop then writes the negotiated
/// header extensions, protects the packet with SRTP, keeps it for retransmission when NACK is negotiated, and sends it on the path.
/// </para>
/// <para>
/// <b>Gaps.</b> A packet that is dropped from the pacer's queue never had a number, so a dropped media packet makes the next one
/// skip one: the peer sees the loss. A packet the loop took and could not send (protection, the path) has taken its
/// number. <see cref="DiscardQueued"/>, <see cref="ReplaceSsrc"/> and <see cref="RtpTransport.RemoveSender"/> discard what is queued, resends included,
/// and skip nothing. Before the transport has keys nothing is queued (<see cref="CanSend"/>).
/// </para>
/// <para>
/// <b>Retransmission.</b> A generic NACK (RFC 4585 section 6.2.1) takes the packets from the plaintext store and queues
/// them at <see cref="RtpPacketPriority.Retransmission"/>, at most once per round trip each and within the retransmission budget
/// (<c>target rate x 500 ms</c>). With RTX negotiated (<see cref="RtpSenderParameters.Rtx"/>) the packet goes out as an RTX packet (RFC 4588
/// section 4) on the encoding's RTX SSRC, with its own sequence number and fresh transport values; without it, on the media SSRC with the
/// SSRC, sequence number and header extension values of the original, through the egress writer and SRTP again.
/// </para>
/// <para>Thread-safe. Payloads of one priority are numbered in the order they were given.</para>
/// </remarks>
public sealed class RtpSender
{
    private readonly object gate = new();
    private readonly RtpTransport transport;
    private IRtpSenderClock? clock;
    private IRtpSenderObserver? observer;
    private readonly RepairSink repairs;
    private RtpEncodingParameters[] encodings;
    private RtpSendParameters? lastReturned;
    private long transactionCounter;
    private RtpCodecParameters? codec;
    private RtpCodecParameters[] auxiliary = [];
    private bool negotiated;
    private bool canSend;
    private byte[]? midBytes;
    private RtpRetransmissionStore? store;
    private uint ssrc;
    private ulong extendedSequence;
    // The stream the sender's queued packets belong to: it moves on when the SSRC is replaced and when the sender is removed.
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
    private RtpRtxParameters? rtx;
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
    private readonly long[] resentBytes = new long[ResentBuckets];
    private readonly long[] resentBucket = new long[ResentBuckets];
    private readonly RtpCoalescedWorkItem keyFrameSignal;
    private readonly object allocationGate = new();
    private RtpAllocationParameters allocationParameters;
    private AllocationHandle? allocationHandle;
    private RtpSenderAllocation currentAllocation;
    private RtpSenderAllocation lastRaisedAllocation;
    private bool haveAllocation;
    private bool haveRaisedAllocation;
    private bool pendingAllocation;
    private bool allocationClosed;
    private long nacks;
    private long plis;
    private long firs;
    private long rembs;
    private TimeSpan? roundTrip;
    private HPD.Media.Rtcp.RtcpReceptionReportBlock? remoteReport;
    private bool removed;

    internal RtpSender(RtpTransport transport, RtpMediaKind kind, uint ssrc, RtpEncodingParameters[] encodings, IRtpSenderClock? clock, RtpAllocationParameters? allocation = null)
    {
        this.transport = transport;
        allocationParameters = allocation ?? RtpAllocationParameters.Default(kind);
        Kind = kind;
        this.ssrc = ssrc;
        this.encodings = encodings;
        this.clock = clock;
        repairs = new RepairSink(this);
        extendedSequence = BeforeFirstSequenceNumber();
        keyFrameSignal = new RtpCoalescedWorkItem(RunKeyFrameRequested);
    }

    /// <summary>
    /// Draws the number before a stream's first one, which is therefore random (RFC 3550 section 5.1) and at most 0x7FFF. A
    /// receiver takes the first packet it gets for rollover 0, so a stream that began near 0xFFFF and lost its packets up to
    /// the rollover would never authenticate (RFC 3711 section 3.3.1). From the lower half, 32768 packets have to be lost for that.
    /// </summary>
    private static ushort BeforeFirstSequenceNumber() => (ushort)RandomNumberGenerator.GetInt32(0x7FFF);

    private const int MaxFirRequesters = 8;

    // RFC 4588 section 4: an RTX packet starts its payload with the original sequence number.
    private const int RtxSequenceNumberBytes = 2;

    // Retransmitted bitrate: 50 buckets of 100 ms.
    private const int ResentBuckets = 50;
    private const int ResentBucketsPerSecond = 10;

    /// <summary>
    /// The least time after a keyframe has left during which a picture loss indication is dropped; a longer round trip lengthens it
    /// (<c>video/encoder_rtcp_feedback.cc:32</c>): the peer sent the indication before it could have seen that keyframe.
    /// </summary>
    public static readonly TimeSpan KeyFrameCoalesceInterval = TimeSpan.FromMilliseconds(300);

    /// <summary>
    /// Gets the SSRC of the sender's RTX stream (RFC 4588 section 4, SSRC multiplexing), or 0 while RTX is not negotiated. The sender assigns it when
    /// <see cref="RtpSenderParameters.Rtx"/> is applied, or <see cref="RtpTransport.ReserveRtxSsrc"/> reserved it for the answer that negotiates RTX; it is also in
    /// <see cref="RtpEncodingParameters.RtxSsrc"/>.
    /// </summary>
    public uint RtxSsrc => Volatile.Read(ref rtxSsrc);

    /// <summary>Gets the media kind.</summary>
    public RtpMediaKind Kind { get; }

    /// <summary>
    /// Gets the clock of the sender's transport. The instants <see cref="IRtpSenderClock"/> is asked about are its timestamps.
    /// </summary>
    public TimeProvider TimeProvider => transport.Time;

    /// <summary>
    /// Gets what the bitrate allocator gave the sender last (design section 4.7), or null before the transport made its first allocation. The share
    /// is a rate for each encoding, or a pause; the sender's owner follows it (<see cref="IRtpSenderObserver.BitrateAllocated"/>).
    /// </summary>
    public RtpSenderAllocation? Allocation
    {
        get
        {
            lock (allocationGate)
            {
                return haveAllocation ? currentAllocation : null;
            }
        }
    }

    /// <summary>
    /// Changes what the sender asks of the bitrate allocator (<see cref="RtpSenderInit.Allocation"/>) after the sender was made. The sender of a peer
    /// connection or a call exists before its codec is chosen, and the audio pipeline, which knows the encoder's range, sets it when it starts.
    /// </summary>
    /// <param name="allocation">The new request.</param>
    public void SetAllocationParameters(RtpAllocationParameters allocation)
    {
        ArgumentNullException.ThrowIfNull(allocation);
        allocation.Validate();
        Volatile.Write(ref allocationParameters, allocation);
        transport.UpdateAllocation(this);
    }

    /// <summary>
    /// Gets the time the sender's queued packets need at the pacer's current rate, RTX stream included (design section 5.2). A video encoder drops frames
    /// on it. Audio is never queued, so it is zero for an audio sender.
    /// </summary>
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
    /// Sets the media timeline sender reports extrapolate their RTP timestamp from (RFC 3550 section 6.4.1), or null to
    /// extrapolate from the last packet sent. The audio pipeline sets itself when it starts on the sender and clears
    /// itself when it ends, so a sender made before its pipeline (a peer connection's transceiver) gets the same timeline
    /// as one made for it.
    /// </summary>
    /// <param name="timeline">The timeline, or null.</param>
    public void SetClock(IRtpSenderClock? timeline) => Volatile.Write(ref clock, timeline);

    /// <summary>
    /// Sets who hears that <see cref="RtpTransport.Apply"/> is about to stop the sender, that a peer asked it for a key frame, and what the bitrate
    /// allocator gave it (<see cref="IRtpSenderObserver.BitrateAllocated"/>, delivered at once when the sender has an allocation), or null for nobody.
    /// </summary>
    /// <param name="listener">The observer.</param>
    public void SetObserver(IRtpSenderObserver? listener)
    {
        Volatile.Write(ref observer, listener);
        if (listener is null)
        {
            return;
        }

        // A new observer hears the allocation the sender has now: it would otherwise wait for the next change.
        bool deliver;
        lock (allocationGate)
        {
            deliver = haveAllocation && !allocationClosed;
            pendingAllocation |= deliver;
        }

        if (deliver)
        {
            transport.RaiseAllocationDelivery();
        }
    }

    internal bool IsOf(RtpTransport owner) => ReferenceEquals(transport, owner);

    /// <summary>Tells the observer, outside the sender's lock, that the sender is sending and the next apply stops it.</summary>
    internal void NotifySendingStopping()
    {
        bool sending;
        lock (gate)
        {
            sending = canSend && negotiated && encodings[0].Active && !removed;
        }

        if (sending)
        {
            Volatile.Read(ref observer)?.SendingStopping();
        }
    }

    /// <summary>Gets the SSRC the sender sends and reports with. <see cref="ReplaceSsrc"/> changes it.</summary>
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

    /// <summary>
    /// Gets the largest payload <see cref="Send"/> takes: the transport's <see cref="RtpTransportOptions.MaxPacketSize"/> minus the
    /// 12-byte RTP header, minus the extension block the negotiated extensions a sender of this <see cref="Kind"/> writes can need, minus the SRTP
    /// expansion (authentication tag and MKI) of the transport's current keying, and, while RTX is negotiated, minus the 2 bytes of the original
    /// sequence number a resend carries (RFC 4588 section 4). The audio pipeline sizes its packet time from it.
    /// </summary>
    public int MaxPayloadSize
    {
        get
        {
            lock (gate)
            {
                return MaxPayloadSizeLocked();
            }
        }
    }

    private int MaxPayloadSizeLocked() => Math.Max(0, transport.MaxPayloadSize(Kind, midBytes?.Length ?? 0) - (rtx is null ? 0 : RtxSequenceNumberBytes));

    /// <summary>
    /// Gets the bytes every packet of the sender carries besides its payload: the 12-byte RTP header, the header-extension block the negotiated
    /// extensions a sender of this <see cref="Kind"/> writes can need (no contributing sources are written), and the SRTP expansion (authentication
    /// tag and MKI) of the transport's current keying. It is the overhead the bitrate allocator counts in its rates
    /// (<see cref="RtpSenderAllocation"/>), so an audio pipeline subtracts it, at its packet rate, from an allocation to get the rate of its
    /// encoder's payload. It reads no more than one lock and allocates nothing.
    /// </summary>
    public int PacketOverheadBytes
    {
        get
        {
            byte[]? mid;
            lock (gate)
            {
                mid = midBytes;
            }

            return RtpWire.FixedHeaderLength + transport.PacketOverheadBeyondHeader(Kind, mid?.Length ?? 0);
        }
    }

    /// <summary>
    /// Gets a value indicating whether <see cref="Send"/> would queue a payload now: something is negotiated for sending, the encoding is active, the
    /// circuit breaker does not hold the sender, and the transport has keys.
    /// </summary>
    public bool CanSend
    {
        get
        {
            lock (gate)
            {
                return CanSendLocked;
            }
        }
    }

    private bool CanSendLocked => !removed && negotiated && canSend && encodings[0].Active && transport.HasKeys && transport.MaySend(Kind);

    /// <summary>
    /// Gets the bits per second resent over the last 5 seconds, counted as each resend leaves (header, extensions and protection included, padding
    /// not): what an encoder takes from its allocation before it encodes.
    /// </summary>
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

    /// <summary>
    /// Gets a value indicating whether the negotiated header extensions let the sender write the audio level
    /// (the extension of RFC 6464): an audio pipeline measures the level of the audio it sends only then.
    /// </summary>
    public bool SendsAudioLevel => transport.ExtensionMap.CanSend(RtpHeaderExtensionKind.AudioLevel);

    /// <summary>
    /// Gets a value indicating whether the negotiated header extensions let the sender write the video orientation
    /// (<c>urn:3gpp:video-orientation</c>): a video pipeline turns the pixels itself when they do not (RFC 7742 section 4).
    /// </summary>
    public bool SendsVideoOrientation => transport.ExtensionMap.CanSend(RtpHeaderExtensionKind.VideoOrientation);

    /// <summary>
    /// Gets the sender's encoding as it is now. Unlike <see cref="GetParameters"/> it does not start a parameters transaction, so a
    /// video pipeline can read it at every frame without ending the application's.
    /// </summary>
    public RtpEncodingParameters CurrentEncoding
    {
        get
        {
            lock (gate)
            {
                return encodings[0];
            }
        }
    }

    /// <summary>Gets the sender's statistics.</summary>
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

    /// <summary>
    /// Gets the current parameters (W3C WebRTC <c>getParameters</c>). The transaction identifier in them is the only one
    /// <see cref="SetParameters"/> accepts, once.
    /// </summary>
    public RtpSendParameters GetParameters()
    {
        RtpHeaderExtensionMap map = transport.ExtensionMap;
        lock (gate)
        {
            var parameters = new RtpSendParameters
            {
                TransactionId = (++transactionCounter).ToString(System.Globalization.CultureInfo.InvariantCulture),
                Encodings = [.. encodings],
                Codec = codec,
                HeaderExtensions = map.Entries,
                Rtcp = new RtpRtcpParameters(transport.CanonicalName, transport.ReducedSizeRtcp)
            };
            lastReturned = parameters;
            return parameters;
        }
    }

    /// <summary>
    /// Changes the encodings within what was negotiated (W3C WebRTC <c>setParameters</c>): <see cref="RtpEncodingParameters.Active"/>
    /// and <see cref="RtpEncodingParameters.MaxBitrate"/>. It never triggers renegotiation.
    /// </summary>
    /// <param name="parameters">The parameters <see cref="GetParameters"/> returned, with the encodings changed.</param>
    /// <exception cref="InvalidOperationException">The transaction identifier is stale, the number of encodings changed, the encodings were re-ordered or a rid changed, the codec changed, or an encoding's codec is not negotiated.</exception>
    /// <exception cref="NotSupportedException">The parameters carry more than one encoding (simulcast), or an encoding sets a scalability mode.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A scale is below 1.0 or a frame rate is 0 or less.</exception>
    public void SetParameters(RtpSendParameters parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(parameters.Encodings);
        lock (gate)
        {
            if (lastReturned is null || !string.Equals(parameters.TransactionId, lastReturned.TransactionId, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("The transaction identifier is stale: call GetParameters, change the result, and pass it to SetParameters once.");
            }

            if (parameters.Codec is { } requested && (codec is null || requested.PayloadType != codec.PayloadType || !requested.Matches(codec)))
            {
                throw new InvalidOperationException("The codec cannot be changed: it comes from negotiation.");
            }

            encodings = RtpEncodingValidation.ValidateForSetParameters(Kind, parameters.Encodings, encodings, codec);
            lastReturned = null;
        }

        // The encoding's active flag, maximum and priority are what the allocator shares by: it hears them outside the sender's lock.
        transport.UpdateAllocation(this);
    }

    /// <summary>
    /// Sends one payload: writes its RTP header and queues the packet by <see cref="RtpOutgoingPayload.Priority"/>; the packet is numbered when it
    /// leaves. It never waits.
    /// </summary>
    /// <param name="payload">The payload; it is copied before this returns. A header extension value of the other media kind is not written.</param>
    /// <returns>
    /// <see cref="RtpSendResult.Queued"/>, which does not promise delivery, or <see cref="RtpSendResult.Suppressed"/> while <see cref="CanSend"/> is
    /// false: the payload is counted in <see cref="RtpSenderStatistics.PacketsSuppressed"/>, takes no sequence number and leaves no gap.
    /// </returns>
    /// <exception cref="ArgumentException">The payload is larger than <see cref="MaxPayloadSize"/>, names a payload type that is not negotiated, or its priority is not one this sender may queue (retransmissions belong to the transport; video to a video sender).</exception>
    /// <exception cref="InvalidOperationException">Nothing is negotiated for the sender yet (<see cref="RtpTransport.Apply"/>).</exception>
    /// <exception cref="ObjectDisposedException">The sender was removed or its transport disposed.</exception>
    public RtpSendResult Send(in RtpOutgoingPayload payload)
    {
        RtpPacketPriority priority = payload.Priority;
        if (!Enum.IsDefined(priority) || priority == RtpPacketPriority.Retransmission || (priority == RtpPacketPriority.Video && Kind != RtpMediaKind.Video))
        {
            throw new ArgumentException($"A {Kind} sender cannot queue packets of priority {priority}.", nameof(payload));
        }

        int payloadLength = payload.Payload.Length;
        bool video = Kind == RtpMediaKind.Video;
        lock (gate)
        {
            if (removed)
            {
                throw new ObjectDisposedException(nameof(RtpSender));
            }

            if (!negotiated || codec is null)
            {
                throw new InvalidOperationException("Nothing is negotiated for this sender yet; apply the transport's parameters first.");
            }

            int maxPayload = MaxPayloadSizeLocked();
            if (payloadLength > maxPayload)
            {
                throw new ArgumentException($"The payload is {payloadLength} bytes; the largest this sender takes is {maxPayload} (MaxPayloadSize).", nameof(payload));
            }

            byte payloadType = codec.PayloadType;
            if (payload.PayloadType is { } requested && requested != payloadType)
            {
                bool known = false;
                foreach (RtpCodecParameters other in auxiliary)
                {
                    if (other.PayloadType == requested)
                    {
                        known = true;
                        break;
                    }
                }

                if (!known)
                {
                    throw new ArgumentException($"Payload type {requested} is not negotiated for this sender.", nameof(payload));
                }

                payloadType = requested;
            }

            bool keyFrame = video && payload.IsKeyFrame;
            if (!CanSendLocked)
            {
                // Not negotiated for sending, inactive, no keys yet, stopped by the circuit breaker, or a non-audio sender while its cut holds (RFC 8083 section 4.3).
                suppressed++;
                if (keyFrame)
                {
                    transport.Pacer.CutKeyFrame(keyFrames, payload.Timestamp);
                }

                return RtpSendResult.Suppressed;
            }

            int length = RtpWire.FixedHeaderLength + payloadLength;
            byte[] buffer = transport.RentPayloadBuffer(Kind, length, out RtpBufferSlab? slab);
            buffer[0] = 0x80;
            buffer[1] = (byte)(payloadType | (payload.Marker ? 0x80 : 0));
            BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(4, 4), payload.Timestamp);
            payload.Payload.Span.CopyTo(buffer.AsSpan(RtpWire.FixedHeaderLength));

            queuedOrSent = true;
            sentClockRate = codec.ClockRate;

            RtpExtensionValues values = payload.Extensions;
            values = video ? values with { AudioLevel = default } : values with { VideoOrientation = null, PlayoutDelay = null };

            // The sequence number and the SSRC are written when the send loop takes the packet (TryRelease).
            transport.Enqueue(new PacerItem
            {
                Buffer = buffer,
                Slab = slab,
                Length = length,
                Ssrc = ssrc,
                Values = values,
                Priority = priority,
                Kind = Kind,
                Transport = new RtpTransportValues { Mid = midBytes },
                Sender = this,
                Epoch = epoch,
                PadsOnMedia = rtx is null,
                KeyFrame = keyFrame ? keyFrames : null
            });
        }

        return RtpSendResult.Queued;
    }

    /// <summary>
    /// Removes everything of the sender that waits in the pacer: new packets, and resends on the media and RTX SSRCs. No sequence number is skipped
    /// for them. The packet the send loop already holds still goes out. <b>The next frame sent must be a keyframe.</b>
    /// </summary>
    /// <returns>False, with nothing removed, while a keyframe is queued (<see cref="RtpOutgoingPayload.IsKeyFrame"/>).</returns>
    public bool DiscardQueued()
    {
        lock (gate)
        {
            return removed || transport.DiscardFromPacer(ssrc, rtxSsrc, keyFrames);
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
    internal bool TryRelease(ref PacerItem item, long now)
    {
        lock (gate)
        {
            if (removed || item.Epoch != epoch)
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
            }

            if (item.Retransmission)
            {
                CountResentLocked(item.Length + transport.PacketOverheadBeyondHeader(Kind, midBytes?.Length ?? 0), now);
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
    internal void Keep(in PacerItem item, RtpHeaderExtensionMap map, long sentAt)
    {
        lock (gate)
        {
            if (item.Epoch == epoch)
            {
                store?.Store((ushort)item.ExtendedSequenceNumber, item.ExtendedSequenceNumber, item.Buffer.AsSpan(0, item.Length), item.Values, map, item.Transport, sentAt);
            }
        }
    }

    /// <summary>
    /// Moves the sender to a new SSRC with a new random sequence number, as RFC 9429 section 5.11 requires when the clock
    /// rate of the codec changes ("a new SSRC MUST be chosen", RFC 7160 section 4.1). The old SSRC is ended with an RTCP BYE,
    /// and the retransmission store starts over. Everything the sender has queued, resends included, is discarded. The signaling that names the SSRC (<c>a=ssrc</c>) is the caller's to update.
    /// </summary>
    /// <param name="newSsrc">The new SSRC, or null for a random one. It must differ from the transport's other SSRCs.</param>
    /// <returns>The new SSRC.</returns>
    public uint ReplaceSsrc(uint? newSsrc = null)
    {
        lock (gate)
        {
            if (removed)
            {
                throw new ObjectDisposedException(nameof(RtpSender));
            }
        }

        return transport.ReplaceSsrc(this, newSsrc);
    }

    /// <summary>Gets the media identifier bytes the sender's RTCP SDES carries, or null.</summary>
    internal byte[]? MidBytesForRtcp
    {
        get
        {
            lock (gate)
            {
                return midBytes;
            }
        }
    }

    /// <summary>Gets the sequence number of the last packet numbered, for tests.</summary>
    internal ushort LastSequenceNumberForTesting
    {
        get
        {
            lock (gate)
            {
                return (ushort)extendedSequence;
            }
        }
    }

    /// <summary>Gets the sequence number of the last RTX packet numbered, for tests.</summary>
    internal ushort LastRtxSequenceNumberForTesting
    {
        get
        {
            lock (gate)
            {
                return (ushort)rtxExtendedSequence;
            }
        }
    }

    /// <summary>Gets the keyframe packets of the sender in the pacer, for tests.</summary>
    internal int QueuedKeyFramePacketsForTesting => Volatile.Read(ref keyFrames.Queued);

    /// <summary>Sets the next sequence number, for tests that need to cross the rollover.</summary>
    internal void SetNextSequenceNumberForTesting(ushort next)
    {
        lock (gate)
        {
            extendedSequence = (ushort)(next - 1);
        }
    }

    internal bool CanSendNow
    {
        get
        {
            lock (gate)
            {
                return canSend && negotiated;
            }
        }
    }

    /// <summary>
    /// Gets the codec the transport negotiated for the sender, or null before <see cref="RtpTransport.Apply"/> named one. Unlike
    /// <see cref="GetParameters"/> it does not start a parameters transaction, so it can be read at any time.
    /// </summary>
    public RtpCodecParameters? NegotiatedCodec
    {
        get
        {
            lock (gate)
            {
                return codec;
            }
        }
    }

    /// <summary>Checks the RTX format of the negotiated state before anything is applied: its payload type differs from the codec's and every auxiliary payload type, and its <c>rtx-time</c> is positive.</summary>
    internal static void ValidateRtx(RtpSenderParameters parameters)
    {
        if (parameters.Rtx is not { } requested)
        {
            return;
        }

        if (requested.PayloadType > 127 || requested.RtxTime is { } kept && kept <= TimeSpan.Zero)
        {
            throw new ArgumentException("The RTX payload type must be 0 to 127 and its rtx-time above zero.", "parameters.Rtx");
        }

        bool clash = parameters.Codec is { } codec && codec.PayloadType == requested.PayloadType;
        foreach (RtpCodecParameters other in parameters.AuxiliaryCodecs)
        {
            clash |= other.PayloadType == requested.PayloadType;
        }

        if (clash)
        {
            throw new ArgumentException("The RTX payload type must differ from the codec's and every auxiliary payload type.", "parameters.Rtx");
        }
    }

    /// <summary>The sender's lock, which <see cref="RtpTransport.Apply"/> holds from its checks to the change, so nothing is queued between them.</summary>
    internal object Gate => gate;

    /// <summary>Whether <paramref name="next"/> needs a new SSRC: its clock rate is not the one of what was queued or sent on this one.</summary>
    internal bool NeedsNewSsrc(RtpCodecParameters next)
    {
        lock (gate)
        {
            return queuedOrSent && next.ClockRate != sentClockRate;
        }
    }

    /// <summary>Applies the negotiated state. The transport has moved the sender to a new SSRC when it <see cref="NeedsNewSsrc"/>, while holding <see cref="Gate"/>.</summary>
    /// <param name="parameters">The negotiated state.</param>
    /// <param name="retransmission">How much the sender keeps.</param>
    /// <param name="resendOnNack">Whether the codec negotiated <c>nack</c>.</param>
    /// <param name="newRtxSsrc">An SSRC for the RTX stream, used when RTX is applied and the sender has none; the transport chose it under its lock, unique among its SSRCs.</param>
    internal void Apply(RtpSenderParameters parameters, RtpRetransmissionOptions retransmission, bool resendOnNack, uint newRtxSsrc)
    {
        RtpCodecParameters? next = parameters.Codec;
        next?.Validate("parameters.Codec");
        foreach (RtpCodecParameters other in parameters.AuxiliaryCodecs)
        {
            other.Validate("parameters.AuxiliaryCodecs");
        }

        lock (gate)
        {
            negotiated = next is not null;
            codec = next;
            auxiliary = [.. parameters.AuxiliaryCodecs];
            canSend = parameters.CanSend && next is not null;
            midBytes = parameters.Mid is { Length: > 0 } mid ? Encoding.UTF8.GetBytes(mid) : null;

            // RFC 4588: RTX answers NACKs, so it needs nack on the codec; it never rides in the auxiliary codecs.
            rtx = next is not null && resendOnNack ? parameters.Rtx : null;
            if (rtx is not null && rtxSsrc == 0)
            {
                Volatile.Write(ref rtxSsrc, newRtxSsrc);
                rtxExtendedSequence = BeforeFirstSequenceNumber();
                rtxPacketCount = 0;
                rtxOctetCount = 0;
                rtxLastSentTicks = 0;
                rtxQueuedOrSent = false;
            }
            else if (rtx is null && rtxSsrc != 0)
            {
                transport.DiscardFromPacer(rtxSsrc, 0);
                Volatile.Write(ref rtxSsrc, 0);
            }

            UpdateEncodingRtxSsrcLocked();
            bool wantStore = next is not null && resendOnNack;
            if (wantStore && store is null)
            {
                store = new RtpRetransmissionStore(retransmission, transport.TimestampFrequency);
            }
            else if (!wantStore && store is not null)
            {
                store.Dispose();
                store = null;
            }

            lastReturned = null;
        }
    }

    /// <summary>
    /// Gives the sender the SSRC of its RTX stream before RTX is applied, so the answer that negotiates it can name it (<see cref="RtpTransport.ReserveRtxSsrc"/>).
    /// An apply that negotiates RTX keeps it; one that does not drops it. Returns the SSRC the sender has.
    /// </summary>
    internal uint ReserveRtx(uint newRtxSsrc)
    {
        lock (gate)
        {
            if (rtxSsrc == 0)
            {
                Volatile.Write(ref rtxSsrc, newRtxSsrc);
                rtxExtendedSequence = BeforeFirstSequenceNumber();
                rtxPacketCount = 0;
                rtxOctetCount = 0;
                rtxLastSentTicks = 0;
                rtxQueuedOrSent = false;
                UpdateEncodingRtxSsrcLocked();
            }

            return Volatile.Read(ref rtxSsrc);
        }
    }

    /// <summary>Puts the RTX SSRC of the encoding into the encodings <see cref="GetParameters"/> returns. Under the sender's lock.</summary>
    private void UpdateEncodingRtxSsrcLocked()
    {
        uint current = Volatile.Read(ref rtxSsrc);
        uint? wanted = current == 0 ? null : current;
        for (int i = 0; i < encodings.Length; i++)
        {
            if (encodings[i].RtxSsrc != wanted)
            {
                encodings[i] = encodings[i] with { RtxSsrc = wanted };
            }
        }
    }

    /// <summary>Moves the RTX stream to a new SSRC with a new random sequence number: its own collision (RFC 4588 section 4).</summary>
    internal void SwitchRtxSsrc(uint newRtxSsrc)
    {
        lock (gate)
        {
            transport.DiscardFromPacer(rtxSsrc, 0);
            Volatile.Write(ref rtxSsrc, newRtxSsrc);
            rtxQueuedOrSent = false;
            rtxExtendedSequence = BeforeFirstSequenceNumber();
            rtxPacketCount = 0;
            rtxOctetCount = 0;
            rtxLastSentTicks = 0;
            UpdateEncodingRtxSsrcLocked();
        }
    }

    /// <summary>Gets a value indicating whether a packet of the RTX stream was queued or sent, so its end is announced with a BYE (RFC 3550 section 6.3.7).</summary>
    internal bool RtxHasQueuedOrSent
    {
        get
        {
            lock (gate)
            {
                return rtxQueuedOrSent && rtxSsrc != 0;
            }
        }
    }

    internal void SwitchSsrc(uint newSsrc, uint newRtxSsrc)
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
                Volatile.Write(ref rtxSsrc, newRtxSsrc);
                rtxExtendedSequence = BeforeFirstSequenceNumber();
                rtxPacketCount = 0;
                rtxOctetCount = 0;
                rtxLastSentTicks = 0;
                rtxQueuedOrSent = false;
                UpdateEncodingRtxSsrcLocked();
            }

            extendedSequence = BeforeFirstSequenceNumber();
            queuedOrSent = false;
            mediaSent = false;
            packetCount = 0;
            octetCount = 0;
            lastRtpTimestamp = 0;
            lastSentTicks = 0;
            roundTrip = null;
            remoteReport = null;
            store?.Clear();
            transport.Pacer.ResetKeyFrame(keyFrames);
            Array.Clear(resentBytes);
        }
    }

    internal void MarkRemoved()
    {
        keyFrameSignal.Stop();
        lock (allocationGate)
        {
            allocationClosed = true;
            pendingAllocation = false;
        }

        lock (gate)
        {
            removed = true;
            canSend = false;
            epoch++;
            transport.DiscardFromPacer(ssrc, rtxSsrc);
            store?.Dispose();
            store = null;
        }
    }

    /// <summary>Gets what a sender report needs: the packet and octet counts, and the RTP timestamp that corresponds to <paramref name="nowTicks"/>.</summary>
    /// <param name="nowTicks">The time, in <see cref="TimeProvider"/> timestamp ticks.</param>
    /// <param name="sentSinceTicks">The time after which a packet counts as recent sending (RFC 3550 section 6.3.8).</param>
    /// <param name="info">The report's sender information.</param>
    /// <returns>False when the sender has sent nothing recently, so it reports as a receiver.</returns>
    internal bool TryGetSenderReport(long nowTicks, long sentSinceTicks, out SenderReportInfo info)
    {
        info = default;
        IRtpSenderClock? timeline = Volatile.Read(ref clock);
        long lastSent;
        uint lastRtp;
        uint packets;
        uint octets;
        int clockRate;
        lock (gate)
        {
            if (!mediaSent || codec is null || lastSentTicks < sentSinceTicks)
            {
                return false;
            }

            lastSent = lastSentTicks;
            lastRtp = lastRtpTimestamp;
            packets = packetCount;
            octets = octetCount;
            clockRate = codec.ClockRate;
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

        info = new SenderReportInfo(ssrc, rtp, packets, octets);
        return true;
    }

    /// <summary>
    /// Gets what a sender report of the RTX stream needs (RFC 4588 section 6.1: the RTX stream is an independent sender in the same session): its packet
    /// and octet counts, and the RTP timestamp that corresponds to <paramref name="nowTicks"/> on the media's timeline, which the RTX timestamps follow.
    /// </summary>
    internal bool TryGetRtxSenderReport(long nowTicks, long sentSinceTicks, out SenderReportInfo info)
    {
        info = default;
        IRtpSenderClock? timeline = Volatile.Read(ref clock);
        long lastSent;
        uint lastRtp;
        uint packets;
        uint octets;
        uint rtxId;
        int clockRate;
        lock (gate)
        {
            if (rtxSsrc == 0 || rtxPacketCount == 0 || !mediaSent || codec is null || rtxLastSentTicks < sentSinceTicks)
            {
                return false;
            }

            rtxId = rtxSsrc;
            lastSent = lastSentTicks;
            lastRtp = lastRtpTimestamp;
            packets = rtxPacketCount;
            octets = rtxOctetCount;
            clockRate = codec.ClockRate;
        }

        uint rtp;
        if (timeline is null || !timeline.TryGetRtpTimestamp(nowTicks, out rtp))
        {
            double elapsed = transport.ElapsedSeconds(lastSent, nowTicks);
            rtp = unchecked(lastRtp + (uint)(long)(elapsed * clockRate));
        }

        info = new SenderReportInfo(rtxId, rtp, packets, octets);
        return true;
    }

    internal bool HasSentSince(long sinceTicks)
    {
        lock (gate)
        {
            return mediaSent && lastSentTicks >= sinceTicks;
        }
    }

    /// <summary>Gets a value indicating whether a packet of the SSRC was queued or sent: it then ends with a BYE, and a new clock rate needs a new SSRC.</summary>
    internal bool HasQueuedOrSent
    {
        get
        {
            lock (gate)
            {
                return queuedOrSent;
            }
        }
    }

    internal void OnNack(in RtcpNackPacket nack, long now, bool countsPacket = true)
    {
        lock (gate)
        {
            if (countsPacket)
            {
                nacks++;
            }

            if (removed || store is null || !canSend)
            {
                return;
            }

            repairs.Now = now;
            _ = RtpRepairRequestReader.TryWriteRequests(nack, repairs);
        }
    }

    /// <summary>
    /// A picture loss indication named the sender (RFC 4585 section 6.3.1). It is counted. A video sender drops it while a keyframe is queued, and for
    /// <see cref="KeyFrameCoalesceInterval"/> or one round trip, whichever is longer, after a whole keyframe left; otherwise it serves it. An audio
    /// sender ignores it.
    /// </summary>
    internal void OnPictureLossIndication(long now)
    {
        bool serve = false;
        lock (gate)
        {
            plis++;
            if (AcceptsKeyFrameRequestsLocked)
            {
                (bool queued, long? leftAt) = transport.Pacer.ReadKeyFrame(keyFrames);
                TimeSpan window = transport.RoundTrip > KeyFrameCoalesceInterval ? transport.RoundTrip : KeyFrameCoalesceInterval;
                if (queued || (leftAt is { } left && now - left < (long)(window.TotalSeconds * transport.TimestampFrequency)))
                {
                    coalescedKeyFrames++;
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
            keyFrameSignal.Raise((int)RtpKeyFrameRequestKind.PictureLossIndication, keepStrongest: true);
        }
    }

    /// <summary>
    /// A full intra request named the sender (RFC 5104 section 4.3.1). A repetition (the sequence number of that requester's last command) is dropped;
    /// a command with a new sequence number is always served: RFC 5104 section 4.3.1.2 makes it a decoder refresh point the encoder MUST send. An
    /// audio sender ignores it.
    /// </summary>
    internal void OnFullIntraRequest(uint requester, byte sequenceNumber)
    {
        bool serve = false;
        lock (gate)
        {
            firs++;
            if (AcceptsKeyFrameRequestsLocked)
            {
                if (IsRepeatedCommandLocked(requester, sequenceNumber))
                {
                    coalescedKeyFrames++;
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
            keyFrameSignal.Raise((int)RtpKeyFrameRequestKind.FullIntraRequest, keepStrongest: true);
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

    private bool AcceptsKeyFrameRequestsLocked => Kind == RtpMediaKind.Video && canSend && negotiated && !removed;

    private void RunKeyFrameRequested(int kind)
    {
        IRtpSenderObserver? listener = Volatile.Read(ref observer);
        if (listener is null)
        {
            return;
        }

        try
        {
            listener.KeyFrameRequested(new RtpKeyFrameRequest((RtpKeyFrameRequestKind)kind, Ssrc));
        }
        catch (Exception exception)
        {
            transport.OnCallbackFailed("KeyFrameRequested", exception);
        }
    }

    internal void OnRemb()
    {
        lock (gate)
        {
            rembs++;
        }
    }

    internal void OnReportBlock(in RtcpReceptionReportBlock block, TimeSpan? rtt)
    {
        lock (gate)
        {
            remoteReport = block;
            if (rtt is { } value)
            {
                roundTrip = value;
            }
        }
    }

    /// <summary>
    /// Queues one requested packet for resending when it is kept, went out, was not resent within one round trip, and the retransmission budget has
    /// room (design section 3.5). Under the sender's lock. With RTX negotiated a packet of the codec goes out as an RTX packet; anything else
    /// (a telephone event, a comfort noise packet: no RTX format is paired with it) goes out on the media SSRC with the header of its original.
    /// </summary>
    private void QueueResend(ushort sequenceNumber, long now)
    {
        if (store is null || codec is null)
        {
            return;
        }

        long frequency = transport.TimestampFrequency;
        long roundTrip = (long)(transport.RoundTrip.TotalSeconds * frequency);
        long sinceSend = (long)(transport.MeasuredRoundTrip.TotalSeconds * frequency);

        // The store keeps a packet for max(MaxAge, 3 x RTT), and at least rtx-time when one was negotiated (RFC 4588 section 8.1).
        long maxAge = Math.Max(store.ConfiguredMaxAgeTicks, 3 * roundTrip);
        if (rtx is { RtxTime: { } kept })
        {
            maxAge = Math.Max(maxAge, (long)(kept.TotalSeconds * frequency));
        }

        bool viaRtx = rtx is not null;
        RtpHeaderExtensionMap map = transport.ExtensionMap;
        RetransmissionLookup lookup = store.Probe(sequenceNumber, now, maxAge, roundTrip, sinceSend, viaRtx, extendedSequence, map, out int length, out byte payloadType);
        if (lookup == RetransmissionLookup.Found && viaRtx && payloadType != codec.PayloadType)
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
            Sender = this,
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
            MediaPayloadType = codec!.PayloadType,
            RtxPayloadType = rtx!.Value.PayloadType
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
            Transport = new RtpTransportValues { Mid = midBytes },
            Slab = slab,
            Sender = this,
            Epoch = epoch
        });
    }

    // Allocation (design section 4.7) ---------------------------------------------------------------------------------

    /// <summary>Gets the handle the transport's allocator knows the sender by, or null when it has none (the fixed-rate test mode).</summary>
    internal AllocationHandle? AllocationHandle
    {
        get
        {
            lock (allocationGate)
            {
                return allocationHandle;
            }
        }
    }

    internal void SetAllocationHandle(AllocationHandle handle)
    {
        lock (allocationGate)
        {
            allocationHandle = handle;
        }
    }

    /// <summary>
    /// What the sender asks the allocator for now: its kind's defaults or its <see cref="RtpSenderInit.Allocation"/>, completed by the encoding's maximum
    /// and priority. The encoding is active only while the sender can send what was negotiated.
    /// </summary>
    internal AllocationConfig BuildAllocationConfig()
    {
        RtpEncodingParameters[] current;
        bool sending;
        lock (gate)
        {
            current = encodings;
            sending = canSend && negotiated && !removed;
        }

        var ranges = new EncodingRange[current.Length];
        long firstMinimum = 0;
        RtpAllocationParameters allocationParameters = Volatile.Read(ref this.allocationParameters);
        for (int i = 0; i < current.Length; i++)
        {
            long max = current[i].MaxBitrate ?? allocationParameters.MaxBitrate ??
                (Kind == RtpMediaKind.Audio ? RtpAllocationParameters.DefaultAudioMaxBitrate : RtpAllocationParameters.DefaultVideoMaxBitrate);
            long min = Math.Min(allocationParameters.MinBitrate, max);
            ranges[i] = new EncodingRange(min, max, sending && current[i].Active);
            if (i == 0)
            {
                firstMinimum = min;
            }
        }

        return new AllocationConfig
        {
            Kind = Kind == RtpMediaKind.Audio ? AllocationKind.Audio : AllocationKind.Video,
            Priority = current[0].Priority switch
            {
                RtpPriority.VeryLow => AllocationPriority.VeryLow,
                RtpPriority.Medium => AllocationPriority.Medium,
                RtpPriority.High => AllocationPriority.High,
                _ => AllocationPriority.Low
            },
            EnforceMinimum = allocationParameters.EnforceMinimum,
            PriorityBitrate = Math.Max(allocationParameters.PriorityBitrate ?? firstMinimum, firstMinimum),
            Elastic = allocationParameters.Elastic,
            Encodings = ranges
        };
    }

    /// <summary>Keeps the allocator's latest share; returns true when it differs enough from the last one raised that the observer should hear it.</summary>
    internal bool SetAllocation(in RtpSenderAllocation allocation)
    {
        lock (allocationGate)
        {
            if (allocationClosed)
            {
                return false;
            }

            currentAllocation = allocation;
            haveAllocation = true;
            if (haveRaisedAllocation && !allocation.DiffersFrom(lastRaisedAllocation))
            {
                return false;
            }

            lastRaisedAllocation = allocation;
            haveRaisedAllocation = true;
            pendingAllocation = true;
            return true;
        }
    }

    /// <summary>Delivers the pending allocation to the observer, outside every lock; never after the sender was removed.</summary>
    internal void DeliverAllocation()
    {
        RtpSenderAllocation allocation;
        lock (allocationGate)
        {
            if (!pendingAllocation || allocationClosed || !haveAllocation)
            {
                return;
            }

            pendingAllocation = false;
            allocation = currentAllocation;
        }

        IRtpSenderObserver? listener = Volatile.Read(ref observer);
        if (listener is null)
        {
            return;
        }

        try
        {
            listener.BitrateAllocated(in allocation);
        }
        catch (Exception exception)
        {
            transport.OnCallbackFailed("BitrateAllocated", exception);
        }
    }

    // Padding and probes (design section 5.3) --------------------------------------------------------------------------

    /// <summary>The largest RTP padding the P bit can state: the count is one byte (RFC 3550 section 5.1).</summary>
    internal const int MaxPaddingBytes = 255;

    /// <summary>The smallest stored packet worth re-sending as payload padding, in bytes (design section 3.5).</summary>
    internal const int MinimumPayloadPaddingBytes = 50;

    /// <summary>
    /// Builds the packet that fills a padding or probe request (design sections 3.5 and 5.3), asking for the sender's own state under its own lock, which the
    /// egress loop calls after it left the pacer's: first payload padding, a recent stored packet sent again as RTX, at least 50 bytes and at most three times the
    /// request; then a padding-only packet (the P bit, at most 255 bytes of padding and no payload) on the RTX SSRC, or without RTX on the media SSRC.
    /// An audio sender never pads (design R8), and nothing goes on the media SSRC inside a frame. A sender that has not sent
    /// media yet pads nothing either, probes and RTX included (design V-S5 section 4.2, as libwebrtc's RTPSender does): a video
    /// section without frames puts no packet on the wire, which the peer's browser could otherwise take for a stream that
    /// started and hold the audio of the same stream back for.
    /// </summary>
    /// <param name="wantedBytes">The size the pacer asks for, as an RTP packet before extensions and protection.</param>
    /// <param name="clusterId">The probe cluster the packet belongs to, or 0 for plain padding.</param>
    /// <param name="slab">The slab to build in.</param>
    /// <param name="now">The time, in timestamp ticks.</param>
    /// <param name="item">The packet.</param>
    /// <returns>False when this sender cannot pad now.</returns>
    internal bool TryCreatePadding(int wantedBytes, int clusterId, RtpBufferSlab slab, long now, out PacerItem item)
    {
        item = default;
        if (Kind == RtpMediaKind.Audio)
        {
            return false;
        }

        byte[]? buffer = slab.TryRent();
        if (buffer is null)
        {
            return false;
        }

        bool built = false;
        lock (gate)
        {
            if (CanSendLocked && codec is not null && queuedOrSent)
            {
                built = TryBuildPaddingLocked(wantedBytes, clusterId, buffer, slab, now, out item);
            }
        }

        if (!built)
        {
            slab.Return(buffer);
            item = default;
        }

        return built;
    }

    private bool TryBuildPaddingLocked(int wantedBytes, int clusterId, byte[] buffer, RtpBufferSlab slab, long now, out PacerItem item)
    {
        item = default;
        int payloadRoom = transport.MaxPayloadSize(Kind, midBytes?.Length ?? 0);
        bool viaRtx = rtx is not null && rtxSsrc != 0;
        if (viaRtx && store is not null && wantedBytes > 1)
        {
            long maxAge = Math.Max(store.ConfiguredMaxAgeTicks, (long)(transport.RoundTrip.TotalSeconds * 3 * transport.TimestampFrequency));
            ushort latest = (ushort)extendedSequence;
            for (int back = 0; back < 8; back++)
            {
                ushort sequence = (ushort)(latest - back);
                if (!store.TryMeasure(sequence, now, maxAge, out int stored, out byte payloadType) ||
                    stored < MinimumPayloadPaddingBytes || stored > 3 * wantedBytes || stored + 2 > RtpWire.FixedHeaderLength + payloadRoom || payloadType != codec!.PayloadType)
                {
                    continue;
                }

                var mapping = new RtpRtxRepairMapping
                {
                    MediaSsrc = ssrc,
                    RtxSsrc = rtxSsrc,
                    MediaPayloadType = codec.PayloadType,
                    RtxPayloadType = rtx!.Value.PayloadType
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
                item = PaddingItem(buffer, slab, length, rtxSsrc, values, clusterId);
                return true;
            }
        }

        int padding = Math.Min(Math.Clamp(wantedBytes - RtpWire.FixedHeaderLength, 1, MaxPaddingBytes), payloadRoom);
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
            payloadTypeToUse = rtx!.Value.PayloadType;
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
            payloadTypeToUse = codec!.PayloadType;
            packetCount++;
            queuedOrSent = true;
            sentClockRate = codec.ClockRate;
        }

        int total = RtpWire.FixedHeaderLength + padding;
        buffer[0] = 0x80 | 0x20;
        buffer[1] = payloadTypeToUse;
        BinaryPrimitives.WriteUInt16BigEndian(buffer.AsSpan(2, 2), sequenceNumber);
        BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(4, 4), lastRtpTimestamp);
        BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(8, 4), packetSsrc);
        buffer.AsSpan(RtpWire.FixedHeaderLength, padding).Clear();
        buffer[total - 1] = (byte)padding;
        item = PaddingItem(buffer, slab, total, packetSsrc, default, clusterId);
        return true;
    }

    // Padding carries no sender and no epoch: the send loop builds it and writes it before it takes anything else, the BYE of an SSRC that is
    // replaced or removed meanwhile included, so on the wire it left before the change.
    private PacerItem PaddingItem(byte[] buffer, RtpBufferSlab slab, int length, uint packetSsrc, in RtpExtensionValues values, int clusterId) => new()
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
        Transport = new RtpTransportValues { Mid = midBytes }
    };

    internal readonly record struct SenderReportInfo(uint Ssrc, uint RtpTimestamp, uint PacketCount, uint OctetCount);

    private sealed class RepairSink(RtpSender sender) : IRtpRepairRequestSink
    {
        public long Now { get; set; }

        public bool TryWrite(in RtpRepairRequest request)
        {
            sender.QueueResend(request.SequenceNumber, Now);
            return true;
        }
    }
}

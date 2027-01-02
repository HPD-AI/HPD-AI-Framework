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
/// The sending half of a media section (W3C WebRTC <c>RTCRtpSender</c>). A video sender has one to three encodings (simulcast,
/// RFC 8853), audio one; each has its own SSRC, sequence numbers, history, reports and key frame requests. The sender writes
/// the RTP header around each payload and hands the packet to the transport's pacer, which lets the encodings of one sender
/// leave in their order, the first one first.
/// </summary>
/// <remarks>
/// <para>
/// <b>Send path.</b> <see cref="Send"/> writes an encoding's header (the caller's timestamp and marker and the negotiated payload
/// type) and queues the packet by priority. When the egress loop takes it from the pacer, the packet gets the SSRC and the next
/// per-SSRC sequence number (starting at a random value) and counts in the sender reports. The loop then writes the negotiated
/// header extensions, protects the packet with SRTP, keeps it for retransmission when NACK is negotiated, and sends it on the path.
/// </para>
/// <para>
/// <b>Gaps.</b> A packet that is dropped from the pacer's queue never had a number, so a dropped media packet makes the next one
/// skip one: the peer sees the loss. A packet the loop took and could not send (protection, the path) has taken its
/// number. <see cref="DiscardQueued"/>, <see cref="ReplaceSsrc(int, uint?)"/> and <see cref="RtpTransport.RemoveSender"/> discard what is queued, resends included,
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
    private readonly RtpSendStream[] streams;
    private RtpEncodingParameters[] encodings;
    private RtpSendParameters? lastReturned;
    private long transactionCounter;
    private RtpCodecParameters? codec;
    private RtpCodecParameters[] auxiliary = [];
    private bool negotiated;
    private bool feedbackReportsPackets = true;
    private bool canSend;
    private byte[]? midBytes;
    private RtpRtxParameters? rtx;
    private long? maxTotalBitrate;
    private RtpPeerVideoRequest peerRequest;
    // With several encodings: one point of the RTP timeline and when it was sent, for the reports of a sender without a clock.
    private uint lineRtpTimestamp;
    private long lineTicks;
    private bool haveLine;
    private readonly object allocationGate = new();
    private RtpAllocationParameters allocationParameters;
    private AllocationHandle? allocationHandle;
    private RtpSenderAllocation currentAllocation;
    private RtpSenderAllocation lastRaisedAllocation;
    private bool haveAllocation;
    private bool haveRaisedAllocation;
    private bool pendingAllocation;
    private bool allocationClosed;
    private long shareSince;
    private long lastWork;
    private bool idle;
    private bool removed;

    internal RtpSender(RtpTransport transport, RtpMediaKind kind, uint[] ssrcs, RtpEncodingParameters[] encodings, IRtpSenderClock? clock, RtpAllocationParameters? allocation = null)
    {
        this.transport = transport;
        allocationParameters = allocation ?? RtpAllocationParameters.Default(kind);
        RequireOneForEach(allocationParameters, encodings.Length);
        Kind = kind;
        this.encodings = encodings;
        this.clock = clock;
        streams = new RtpSendStream[encodings.Length];
        for (int i = 0; i < streams.Length; i++)
        {
            streams[i] = new RtpSendStream(this, transport, i, ssrcs[i], encodings.Length > 1 ? encodings[i].Rid : null) { WritesRid = encodings.Length > 1 };
            encodings[i] = encodings[i] with { Ssrc = ssrcs[i] };
        }
    }

    // RFC 4588 section 4: an RTX packet starts its payload with the original sequence number.
    private const int RtxSequenceNumberBytes = 2;

    /// <summary>
    /// The least time after a keyframe has left during which a picture loss indication is dropped; a longer round trip lengthens it
    /// (<c>video/encoder_rtcp_feedback.cc:32</c>): the peer sent the indication before it could have seen that keyframe.
    /// </summary>
    public static readonly TimeSpan KeyFrameCoalesceInterval = TimeSpan.FromMilliseconds(500);

    /// <summary>Gets the media kind.</summary>
    public RtpMediaKind Kind { get; }

    /// <summary>Gets the number of encodings: 1, or for a video sender up to 3. It never changes.</summary>
    public int EncodingCount => streams.Length;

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
        RequireOneForEach(allocation, streams.Length);
        Volatile.Write(ref allocationParameters, allocation);
        transport.UpdateAllocation(this);
    }

    private static void RequireOneForEach(RtpAllocationParameters allocation, int encodingCount)
    {
        if (allocation.Layers is not { } each)
        {
            return;
        }

        bool matches = each.Count == encodingCount;
        for (int i = 0; matches && i < encodingCount; i++)
        {
            matches = each[i].Layer == new RtpSendLayer(i);
        }

        if (!matches)
        {
            throw new ArgumentException($"The sender has {encodingCount} encodings of one spatial layer each; the allocation must name them in order.", nameof(allocation));
        }
    }

    // Each encoding is one picture size, so it has the one layer.
    private RtpSendStream Stream(RtpSendLayer layer)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(layer.SpatialLayer, 0, nameof(layer));
        return Stream(layer.Encoding);
    }

    /// <summary>
    /// Gets or sets the most the sender's encodings may be given together, in bit/s, or null for no limit but their own maxima. The bitrate
    /// allocator divides within it.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is 0 or less.</exception>
    public long? MaxTotalBitrate
    {
        get
        {
            lock (gate)
            {
                return maxTotalBitrate;
            }
        }

        set
        {
            if (value is <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "The total maximum must be above 0.");
            }

            lock (gate)
            {
                if (maxTotalBitrate == value)
                {
                    return;
                }

                maxTotalBitrate = value;
            }

            transport.UpdateAllocation(this);
        }
    }

    /// <summary>
    /// Gets or sets what the peer asked of the video it is sent: a further scale and a frame rate. The video pipeline applies it on top of the
    /// encodings' own, which stay the application's.
    /// </summary>
    /// <exception cref="InvalidOperationException">The sender is not a video sender.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The scale is below 1.0, or the frame rate is 0 or less.</exception>
    public RtpPeerVideoRequest PeerRequest
    {
        get
        {
            lock (gate)
            {
                return peerRequest;
            }
        }

        set
        {
            if (Kind != RtpMediaKind.Video)
            {
                throw new InvalidOperationException("Only a video sender has a scale and a frame rate.");
            }

            if (value.ScaleResolutionDownBy is { } scale && !(scale >= 1.0))
            {
                throw new ArgumentOutOfRangeException(nameof(value), scale, "ScaleResolutionDownBy must be at least 1.0.");
            }

            if (value.MaxFramerate is { } rate && !(rate > 0.0))
            {
                throw new ArgumentOutOfRangeException(nameof(value), rate, "MaxFramerate must be greater than 0.");
            }

            lock (gate)
            {
                peerRequest = value;
            }
        }
    }

    /// <summary>
    /// Turns an encoding off for a reason, or takes the reason back. An encoding is sent while it is <see cref="RtpEncodingParameters.Active"/>,
    /// negotiated, and no reason holds. Each owner sets and clears its own reason only. The allocator gives an encoding that is off nothing, and the
    /// observer hears of it as of any other allocation (<see cref="IRtpSenderObserver.BitrateAllocated"/>). Turning one back on needs a key frame of it.
    /// </summary>
    /// <param name="layer">The encoding, or the spatial layer of it.</param>
    /// <param name="reason">The reason.</param>
    /// <param name="suspended">Whether the reason holds now.</param>
    /// <exception cref="ArgumentOutOfRangeException">The sender does not have the layer, or the reason is not defined.</exception>
    public void SetSuspended(RtpSendLayer layer, RtpSuspendReason reason, bool suspended)
    {
        RtpSendStream stream = Stream(layer);
        if (!Enum.IsDefined(reason))
        {
            throw new ArgumentOutOfRangeException(nameof(reason), reason, "The reason is not defined.");
        }

        lock (gate)
        {
            int bit = 1 << (int)reason;
            bool wasSuspended = stream.Suspensions != 0;
            stream.Suspensions = suspended ? stream.Suspensions | bit : stream.Suspensions & ~bit;
            if (wasSuspended == (stream.Suspensions != 0))
            {
                return;
            }
        }

        TellNextAllocation();
        transport.UpdateAllocation(this);
    }

    // The next allocation is told even when its rates are those of the last: what is off changed.
    private void TellNextAllocation()
    {
        lock (allocationGate)
        {
            haveRaisedAllocation = false;
        }
    }

    // Takes validated encodings, with the lock held; returns whether one was turned on or off.
    private bool TakeEncodingsLocked(RtpEncodingParameters[] next)
    {
        bool turned = false;
        for (int i = 0; i < next.Length; i++)
        {
            turned |= next[i].Active != encodings[i].Active;
        }

        encodings = next;
        lastReturned = null;
        return turned;
    }

    /// <summary>Gets a value indicating whether any reason of <see cref="SetSuspended"/> holds for the encoding.</summary>
    /// <param name="layer">The encoding, or the spatial layer of it.</param>
    /// <exception cref="ArgumentOutOfRangeException">The sender does not have the layer.</exception>
    public bool IsSuspended(RtpSendLayer layer)
    {
        RtpSendStream stream = Stream(layer);
        lock (gate)
        {
            return stream.Suspensions != 0;
        }
    }

    /// <summary>
    /// Gets the time the encoding's queued packets need at the pacer's current rate, RTX stream included (design section 5.2). A video encoder drops
    /// frames on it. Audio is never queued, so it is zero for an audio sender.
    /// </summary>
    /// <param name="encoding">The encoding's index.</param>
    /// <exception cref="ArgumentOutOfRangeException">The index is out of range.</exception>
    public TimeSpan QueuedDuration(int encoding) => Stream(encoding).QueuedDuration;

    /// <summary>
    /// Sets the media timeline sender reports extrapolate their RTP timestamp from (RFC 3550 section 6.4.1), or null to
    /// extrapolate from the last packet sent. The audio pipeline sets itself when it starts on the sender and clears
    /// itself when it ends, so a sender made before its pipeline (a peer connection's transceiver) gets the same timeline
    /// as one made for it.
    /// </summary>
    /// <param name="timeline">The timeline, or null.</param>
    public void SetClock(IRtpSenderClock? timeline) => Volatile.Write(ref clock, timeline);

    /// <summary>
    /// Sends a sender report soon, for a timeline that has moved against the clock without a gap in its timestamps, as after a stall: until the
    /// peer has it, it places the sender's media by the report before. At most four such reports go out a second. It takes no lock,
    /// so a timeline (<see cref="SetClock"/>) may call it while it holds its own.
    /// </summary>
    public void RequestSenderReport() => transport.Rtcp.RequestReport();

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
            sending = canSend && negotiated && AnyOnLocked && !removed;
        }

        if (sending)
        {
            Volatile.Read(ref observer)?.SendingStopping();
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

    private int MaxPayloadSizeLocked() => Math.Max(0, transport.MaxPayloadSize(Kind, MidLength, RidLengthLocked()) - (rtx is null ? 0 : RtxSequenceNumberBytes));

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
            lock (gate)
            {
                return RtpWire.FixedHeaderLength + PacketOverheadLocked();
            }
        }
    }

    /// <summary>
    /// Gets a value indicating whether <see cref="Send"/> would queue a payload of some encoding now: something is negotiated for sending, an encoding
    /// is active and not suspended, the circuit breaker does not hold the sender, and the transport has keys.
    /// </summary>
    public bool CanSend
    {
        get
        {
            lock (gate)
            {
                return ConditionsAllowSendingLocked && AnyOnLocked;
            }
        }
    }

    /// <summary>
    /// Gets the bits per second the encoding resent over the last 5 seconds, counted as each resend leaves (header, extensions and protection included,
    /// padding not): what an encoder takes from its allocation before it encodes.
    /// </summary>
    /// <param name="encoding">The encoding's index.</param>
    /// <exception cref="ArgumentOutOfRangeException">The index is out of range.</exception>
    public long RetransmittedBitrate(int encoding) => Stream(encoding).RetransmittedBitrate;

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
    /// Gets a value indicating whether the negotiated header extensions let the sender write the dependency descriptor. The one that brings a
    /// structure is longer than 16 bytes, so it needs two-byte elements too (<c>extmap-allow-mixed</c>, RFC 8285 section 6).
    /// </summary>
    public bool SendsDependencyDescriptor => transport.ExtensionMap is { AllowMixed: true } map && map.CanSend(RtpHeaderExtensionKind.DependencyDescriptor);

    /// <summary>
    /// Gets an encoding as it is now, its SSRCs included (<see cref="RtpEncodingParameters.Ssrc"/>). Unlike <see cref="GetParameters"/> it does not
    /// start a parameters transaction, so it can be read at any time without ending the application's.
    /// </summary>
    /// <param name="encoding">The encoding's index.</param>
    /// <exception cref="ArgumentOutOfRangeException">The index is out of range.</exception>
    public RtpEncodingParameters CurrentEncoding(int encoding)
    {
        _ = Stream(encoding);
        lock (gate)
        {
            return encodings[encoding];
        }
    }

    /// <summary>Gets the statistics of one encoding.</summary>
    /// <param name="encoding">The encoding's index.</param>
    /// <exception cref="ArgumentOutOfRangeException">The index is out of range.</exception>
    public RtpSenderStatistics GetStatistics(int encoding) => Stream(encoding).Statistics;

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
    /// and <see cref="RtpEncodingParameters.MaxBitrate"/>. It never triggers renegotiation. The number of encodings, their order, their
    /// rids and their SSRCs cannot change; an encoding is switched off with <see cref="RtpEncodingParameters.Active"/>.
    /// </summary>
    /// <param name="parameters">The parameters <see cref="GetParameters"/> returned, with the encodings changed.</param>
    /// <exception cref="InvalidOperationException">The transaction identifier is stale, the number of encodings changed, the encodings were re-ordered or a rid changed, the codec changed, or an encoding's codec is not negotiated.</exception>
    /// <exception cref="NotSupportedException">An encoding sets a scalability mode.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A scale is below 1.0 or a frame rate is 0 or less.</exception>
    public void SetParameters(RtpSendParameters parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(parameters.Encodings);
        bool turned;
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

            turned = TakeEncodingsLocked(RtpEncodingValidation.ValidateForSetParameters(Kind, parameters.Encodings, encodings, codec));
        }

        if (turned)
        {
            TellNextAllocation();
        }

        // The encoding's active flag, maximum and priority are what the allocator shares by: it hears them outside the sender's lock.
        transport.UpdateAllocation(this);
    }

    /// <summary>
    /// Changes the encodings as they are now, in one step, by the rules of <see cref="SetParameters"/>. Between a
    /// <see cref="GetParameters"/> and its <see cref="SetParameters"/> a renegotiation or another caller can make what was read stale;
    /// here nothing comes in between. Parameters that were read before a change are stale after it.
    /// </summary>
    /// <param name="change">
    /// Returns what each encoding becomes, or the encoding itself. It is called under the sender's lock: it must not block or call the sender.
    /// </param>
    /// <exception cref="InvalidOperationException">A rid or an SSRC changed, or an encoding's codec is not negotiated.</exception>
    /// <exception cref="NotSupportedException">An encoding sets a scalability mode.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A scale is below 1.0 or a frame rate is 0 or less.</exception>
    public void UpdateEncodings(Func<RtpEncodingParameters, RtpEncodingParameters> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        bool turned;
        lock (gate)
        {
            RtpEncodingParameters[] changed = [.. encodings.Select(change)];
            if (changed.SequenceEqual(encodings))
            {
                return;
            }

            turned = TakeEncodingsLocked(RtpEncodingValidation.ValidateForSetParameters(Kind, changed, encodings, codec));
        }

        if (turned)
        {
            TellNextAllocation();
        }

        transport.UpdateAllocation(this);
    }

    /// <summary>
    /// Sends one payload of an encoding: writes its RTP header and queues the packet by <see cref="RtpOutgoingPayload.Priority"/>; the packet is
    /// numbered when it leaves. It never waits. The caller gives every encoding of one picture the same RTP timestamp: the sender adds no offset of
    /// its own, so all encodings lie on one timeline and their sender reports agree (RFC 3550 section 6.4.1).
    /// </summary>
    /// <param name="encoding">The encoding's index.</param>
    /// <param name="payload">The payload; it is copied before this returns. A header extension value of the other media kind is not written.</param>
    /// <returns>
    /// <see cref="RtpSendResult.Queued"/>, which does not promise delivery, or <see cref="RtpSendResult.Suppressed"/> while the sender cannot send or
    /// the encoding is off: the payload is counted in <see cref="RtpSenderStatistics.PacketsSuppressed"/>, takes no sequence number and leaves no gap.
    /// </returns>
    /// <exception cref="ArgumentException">The payload is larger than <see cref="MaxPayloadSize"/>, names a payload type that is not negotiated, or its priority is not one this sender may queue (retransmissions belong to the transport; video to a video sender).</exception>
    /// <exception cref="ArgumentOutOfRangeException">The index is out of range.</exception>
    /// <exception cref="InvalidOperationException">Nothing is negotiated for the sender yet (<see cref="RtpTransport.Apply"/>).</exception>
    /// <exception cref="ObjectDisposedException">The sender was removed or its transport disposed.</exception>
    public RtpSendResult Send(int encoding, in RtpOutgoingPayload payload)
    {
        RtpSendStream stream = Stream(encoding);
        RtpPacketPriority priority = payload.Priority;
        if (!Enum.IsDefined(priority) || priority == RtpPacketPriority.Retransmission || (priority == RtpPacketPriority.Video && Kind != RtpMediaKind.Video))
        {
            throw new ArgumentException($"A {Kind} sender cannot queue packets of priority {priority}.", nameof(payload));
        }

        int payloadLength = payload.Payload.Length;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(removed, this);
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

            return stream.Send(payload, payloadType, Kind == RtpMediaKind.Video && payload.IsKeyFrame);
        }
    }

    /// <summary>
    /// Removes everything of the encoding that waits in the pacer: new packets, and resends on the media and RTX SSRCs. No sequence number is
    /// skipped for them. The packet the send loop already holds still goes out. <b>The encoding's next frame sent must be a keyframe.</b>
    /// </summary>
    /// <param name="encoding">The encoding's index.</param>
    /// <returns>False, with nothing removed, while a keyframe of the encoding is queued (<see cref="RtpOutgoingPayload.IsKeyFrame"/>).</returns>
    /// <exception cref="ArgumentOutOfRangeException">The index is out of range.</exception>
    public bool DiscardQueued(int encoding) => Stream(encoding).DiscardQueued();

    /// <summary>
    /// Moves an encoding to a new SSRC with a new random sequence number, as RFC 9429 section 5.11 requires when the clock
    /// rate of the codec changes ("a new SSRC MUST be chosen", RFC 7160 section 4.1). The old SSRC is ended with an RTCP BYE,
    /// and the retransmission store starts over. Everything the encoding has queued, resends included, is discarded. The signaling that names the SSRC (<c>a=ssrc</c>) is the caller's to update.
    /// </summary>
    /// <param name="encoding">The encoding's index.</param>
    /// <param name="newSsrc">The new SSRC, or null for a random one. It must differ from the transport's other SSRCs.</param>
    /// <returns>The new SSRC.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The index is out of range.</exception>
    public uint ReplaceSsrc(int encoding, uint? newSsrc = null)
    {
        RtpSendStream stream = Stream(encoding);
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(removed, this);
        }

        return transport.ReplaceSsrc(stream, newSsrc);
    }

    /// <summary>Gets the stream of an encoding.</summary>
    internal RtpSendStream Stream(int encoding)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(encoding);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(encoding, streams.Length);
        return streams[encoding];
    }

    /// <summary>Gets the streams, one for each encoding.</summary>
    internal RtpSendStream[] Streams => streams;

    /// <summary>The sender's lock, which <see cref="RtpTransport.Apply"/> holds from its checks to the change, so nothing is queued between them. It guards the streams too.</summary>
    internal object Gate => gate;

    // What the streams read, under the gate.
    internal bool IsRemovedLocked => removed;

    internal RtpCodecParameters? CodecLocked => codec;

    internal RtpRtxParameters? RtxLocked => rtx;

    internal bool NegotiatedToSendLocked => canSend && negotiated;

    internal bool ConditionsAllowSendingLocked => !removed && negotiated && canSend && transport.HasKeys && transport.MaySend(Kind);

    internal RtpEncodingParameters EncodingLocked(int encoding) => encodings[encoding];

    internal byte[]? MidLocked => midBytes;

    internal int MidLength => midBytes?.Length ?? 0;

    /// <summary>
    /// Gets or sets a value indicating whether the congestion feedback in use reports the packets of this sender (<see cref="RtpFeedbackSet.Reports"/>).
    /// Only those take a transport-wide number. Written when negotiation is applied, read by the egress loop.
    /// </summary>
    internal bool FeedbackReportsPackets
    {
        get => Volatile.Read(ref feedbackReportsPackets);
        set => Volatile.Write(ref feedbackReportsPackets, value);
    }

    internal IRtpSenderClock? Clock => Volatile.Read(ref clock);

    internal IRtpSenderObserver? Observer => Volatile.Read(ref observer);

    // Only a sender with several encodings is one turn in the pacer's eyes; a lone stream keeps a turn of its own.
    internal object? PacerGroup => streams.Length > 1 ? this : null;

    internal int RidLengthLocked()
    {
        int length = 0;
        if (streams.Length > 1)
        {
            foreach (RtpSendStream stream in streams)
            {
                if (stream.WritesRid)
                {
                    length = Math.Max(length, stream.RidBytes?.Length ?? 0);
                }
            }
        }

        return length;
    }

    internal int PacketOverheadLocked() => transport.PacketOverheadBeyondHeader(Kind, MidLength, RidLengthLocked());

    internal void NoteLineLocked(uint rtpTimestamp, long now)
    {
        if (!haveLine || unchecked((int)(rtpTimestamp - lineRtpTimestamp)) > 0)
        {
            haveLine = true;
            lineRtpTimestamp = rtpTimestamp;
            lineTicks = now;
        }
    }

    // A lone encoding reports from its own last packet. Several report from one shared point, or their reports would disagree by the time
    // each packet waited in the pacer.
    internal (uint Rtp, long Ticks) LineLocked(uint ownRtp, long ownTicks) => streams.Length > 1 && haveLine ? (lineRtpTimestamp, lineTicks) : (ownRtp, ownTicks);

    private bool AnyOnLocked
    {
        get
        {
            foreach (RtpSendStream stream in streams)
            {
                if (stream.IsOnLocked)
                {
                    return true;
                }
            }

            return false;
        }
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

    /// <summary>Whether an encoding needs a new SSRC for <paramref name="next"/>: its clock rate is not the one of what was queued or sent on it.</summary>
    internal bool NeedsNewSsrc(RtpSendStream stream, RtpCodecParameters next)
    {
        lock (gate)
        {
            return stream.NeedsNewSsrcLocked(next);
        }
    }

    /// <summary>Applies the negotiated state. The transport has moved the encodings that <see cref="NeedsNewSsrc"/> to new SSRCs, while holding <see cref="Gate"/>.</summary>
    /// <param name="parameters">The negotiated state.</param>
    /// <param name="retransmission">How much each encoding keeps.</param>
    /// <param name="resendOnNack">Whether the codec negotiated <c>nack</c>.</param>
    /// <param name="newRtxSsrcs">An SSRC for each encoding's RTX stream, used when RTX is applied and it has none; the transport chose them under its lock, unique among its SSRCs.</param>
    internal void Apply(RtpSenderParameters parameters, RtpRetransmissionOptions retransmission, bool resendOnNack, ReadOnlySpan<uint> newRtxSsrcs)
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
            ApplySimulcastLocked(parameters.SendRids);
            for (int i = 0; i < streams.Length; i++)
            {
                streams[i].ApplyLocked(retransmission, next is not null && resendOnNack, newRtxSsrcs[i]);
            }

            UpdateEncodingSsrcsLocked();
            lastReturned = null;
        }
    }

    // Which encodings the negotiation sends, and with their rids (RFC 8853 section 5.3).
    private void ApplySimulcastLocked(IReadOnlyList<string>? rids)
    {
        if (streams.Length == 1)
        {
            return;
        }

        // No simulcast was agreed: the largest size is sent, as an ordinary stream.
        int lone = rids is { Count: 0 } ? LargestEncodingLocked() : -1;

        for (int i = 0; i < streams.Length; i++)
        {
            bool taken = rids is null || (rids.Count == 0 ? i == lone : rids.Contains(encodings[i].Rid!, StringComparer.Ordinal));
            streams[i].Negotiated = taken;
            streams[i].WritesRid = taken && lone < 0;
        }
    }

    // The encoding with the smallest scale; of equal ones the last, which the order makes the largest.
    private int LargestEncodingLocked()
    {
        int largest = 0;
        for (int i = 1; i < encodings.Length; i++)
        {
            if ((encodings[i].ScaleResolutionDownBy ?? 1) <= (encodings[largest].ScaleResolutionDownBy ?? 1))
            {
                largest = i;
            }
        }

        return largest;
    }

    /// <summary>
    /// Gets the index of the largest size: the encoding that is sent to a peer that takes no simulcast (<see cref="RtpSenderParameters.SendRids"/>),
    /// and so the one a description without simulcast names.
    /// </summary>
    public int LargestEncoding
    {
        get
        {
            lock (gate)
            {
                return LargestEncodingLocked();
            }
        }
    }

    /// <summary>
    /// Gives each encoding the SSRC of its RTX stream before RTX is applied, so the description that negotiates it can name it
    /// (<see cref="RtpTransport.ReserveRtxSsrc"/>). An apply that negotiates RTX keeps them; one that does not drops them.
    /// </summary>
    internal void ReserveRtx(RtpSendStream stream, uint newRtxSsrc)
    {
        lock (gate)
        {
            _ = stream.ReserveRtx(newRtxSsrc);
        }
    }

    /// <summary>Puts the SSRCs of each encoding into the encodings <see cref="GetParameters"/> returns. Under the sender's lock.</summary>
    internal void UpdateEncodingSsrcsLocked()
    {
        for (int i = 0; i < encodings.Length; i++)
        {
            uint media = streams[i].Ssrc;
            uint repair = streams[i].RtxSsrc;
            uint? wanted = repair == 0 ? null : repair;
            if (encodings[i].Ssrc != media || encodings[i].RtxSsrc != wanted)
            {
                encodings[i] = encodings[i] with { Ssrc = media, RtxSsrc = wanted };
                lastReturned = null;
            }
        }
    }

    internal void SwitchSsrc(RtpSendStream stream, uint newSsrc, uint newRtxSsrc)
    {
        lock (gate)
        {
            stream.SwitchSsrc(newSsrc, newRtxSsrc);
            haveLine = false;
            UpdateEncodingSsrcsLocked();
        }
    }

    internal void MarkRemoved()
    {
        lock (allocationGate)
        {
            allocationClosed = true;
            pendingAllocation = false;
        }

        lock (gate)
        {
            removed = true;
            canSend = false;
        }

        foreach (RtpSendStream stream in streams)
        {
            stream.MarkRemoved();
        }
    }

    internal bool HasSentSince(long sinceTicks)
    {
        foreach (RtpSendStream stream in streams)
        {
            if (stream.HasSentSince(sinceTicks))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Gets a value indicating whether a packet of any encoding was queued or sent.</summary>
    internal bool HasQueuedOrSent
    {
        get
        {
            foreach (RtpSendStream stream in streams)
            {
                if (stream.HasQueuedOrSent)
                {
                    return true;
                }
            }

            return false;
        }
    }

    // What the tests ask of the first encoding.
    internal ushort LastSequenceNumberForTesting => streams[0].LastSequenceNumber;

    internal ushort LastRtxSequenceNumberForTesting => streams[0].LastRtxSequenceNumber;

    internal int QueuedKeyFramePacketsForTesting => streams[0].QueuedKeyFramePackets;

    internal void SetNextSequenceNumberForTesting(ushort next) => streams[0].SetNextSequenceNumber(next);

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
        long? total;
        Span<bool> on = stackalloc bool[streams.Length];
        lock (gate)
        {
            current = encodings;
            sending = canSend && negotiated && !removed;
            total = maxTotalBitrate;
            for (int i = 0; i < streams.Length; i++)
            {
                on[i] = streams[i].IsOnLocked;
            }
        }

        var ranges = new EncodingRange[current.Length];
        long firstMinimum = 0;
        bool haveFirst = false;
        RtpPriority priority = current[0].Priority;
        RtpAllocationParameters allocationParameters = Volatile.Read(ref this.allocationParameters);
        for (int i = 0; i < current.Length; i++)
        {
            RtpLayerBitrates? own = allocationParameters.Layers is { } each ? each[i] : null;
            long max = current[i].MaxBitrate ?? own?.MaxBitrate ?? allocationParameters.MaxBitrate ??
                (Kind == RtpMediaKind.Audio ? RtpAllocationParameters.DefaultAudioMaxBitrate : RtpAllocationParameters.DefaultVideoMaxBitrate);
            long target = Math.Min(own?.TargetBitrate ?? max, max);
            bool active = sending && on[i];

            // The smallest encoding that is on needs no more than the sender does: it is what is left to scale down.
            bool first = !haveFirst && (active || i == current.Length - 1);
            long min = Math.Min(first ? allocationParameters.MinBitrate : own?.MinBitrate ?? allocationParameters.MinBitrate, target);
            ranges[i] = new EncodingRange(min, target, max, active);
            if (first)
            {
                haveFirst = true;
                firstMinimum = min;
            }

            // One sender competes with the others, at the priority of its most important encoding (W3C gives each its own).
            priority = current[i].Priority > priority ? current[i].Priority : priority;
        }

        return new AllocationConfig
        {
            Kind = Kind == RtpMediaKind.Audio ? AllocationKind.Audio : AllocationKind.Video,
            Priority = priority switch
            {
                RtpPriority.VeryLow => AllocationPriority.VeryLow,
                RtpPriority.Medium => AllocationPriority.Medium,
                RtpPriority.High => AllocationPriority.High,
                _ => AllocationPriority.Low
            },
            EnforceMinimum = allocationParameters.EnforceMinimum,
            PriorityBitrate = Math.Max(allocationParameters.PriorityBitrate ?? firstMinimum, firstMinimum),
            Elastic = allocationParameters.Elastic,
            ScreenContent = allocationParameters.ScreenContent,
            MaxTotalBitrate = total,
            Idle = IsIdle,
            Encodings = ranges
        };
    }

    /// <summary>Gets a value indicating whether the sender is left out when the target is divided (<see cref="FollowIdle"/>).</summary>
    internal bool IsIdle => Volatile.Read(ref idle);

    /// <summary>Gets or sets whether the target is divided before the sender could send for the first time. Only the process step uses it.</summary>
    internal bool AwaitsNegotiation { get; set; }

    /// <summary>Notes that the application gave the sender something to send, or asked something else of it.</summary>
    internal void NoteWork() => Volatile.Write(ref lastWork, transport.Time.GetTimestamp());

    /// <summary>
    /// Decides whether the sender is idle: it had a share for <see cref="RtpTransport.IdleAfter"/> and was given nothing to send. What it does not use
    /// goes to the others until its next packet; it keeps the share it had, to start with. A sender that is paused is not idle: the pause may be
    /// why nothing comes, and nothing would end it. Returns true when the answer changed.
    /// </summary>
    internal bool FollowIdle(long now, bool heldBack)
    {
        bool next = false;
        if (!heldBack && CanSendNow)
        {
            lock (allocationGate)
            {
                next = haveAllocation && !currentAllocation.Paused &&
                    transport.Time.GetElapsedTime(Math.Max(shareSince, Volatile.Read(ref lastWork)), now) >= RtpTransport.IdleAfter;
            }
        }

        if (next == idle)
        {
            return false;
        }

        Volatile.Write(ref idle, next);
        return true;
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

            if (!haveAllocation || currentAllocation.Paused)
            {
                shareSince = transport.Time.GetTimestamp();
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

    // An encoding of several that the allocator turns off is not sent any more: what of it waits in the pacer, resends included, would only
    // delay the sizes that stay on, on a path that is too full. It comes back with a key frame, so nothing refers to what is dropped.
    private void FollowPauses(in RtpSenderAllocation allocation)
    {
        if (streams.Length == 1)
        {
            return;
        }

        lock (gate)
        {
            for (int i = 0; i < streams.Length && i < allocation.EncodingCount; i++)
            {
                if (!allocation.GetLayer(new(i)).Paused)
                {
                    streams[i].Allocated = true;
                    streams[i].TurnedOff = false;
                }
                else if (streams[i].Allocated)
                {
                    // Only one that was on: a pause from before the sender could send says nothing about what waits now.
                    streams[i].Allocated = false;
                    streams[i].TurnedOff = true;
                    streams[i].DiscardQueuedLocked();
                    transport.ResetRetransmissionBudget();
                }
            }
        }
    }

    /// <summary>
    /// Gets a value indicating whether every key frame request the sender raised has reached its observer, on a pool thread, for tests on fake time:
    /// a timer that serves a held request only raises it.
    /// </summary>
    internal bool KeyFrameRequestsDelivered
    {
        get
        {
            foreach (RtpSendStream stream in streams)
            {
                if (!stream.KeyFrameRequestsDelivered)
                {
                    return false;
                }
            }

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

        FollowPauses(allocation);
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

        // The largest size that is on pads first: it is the one the rate is meant for.
        for (int i = streams.Length - 1; i >= 0; i--)
        {
            if (streams[i].TryCreatePadding(wantedBytes, clusterId, buffer, slab, now, out item))
            {
                return true;
            }
        }

        slab.Return(buffer);
        item = default;
        return false;
    }

    internal readonly record struct SenderReportInfo(uint Ssrc, uint RtpTimestamp, uint PacketCount, uint OctetCount);
}

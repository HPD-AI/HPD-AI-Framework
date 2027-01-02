#nullable enable

using HPD.Media.Rtcp;
using HPD.Media.Rtp;

namespace HPD.Media.RtpTransport;

/// <summary>The kind of media an <see cref="RtpSender"/> or <see cref="RtpReceiver"/> carries.</summary>
/// <remarks>
/// The kind is data, not a type split: the transport, negotiation, header extensions, and feedback are written once for
/// every kind.
/// </remarks>
public enum RtpMediaKind
{
    /// <summary>Audio.</summary>
    Audio = 0,

    /// <summary>Video.</summary>
    Video = 1
}

/// <summary>
/// The class of a queued RTP packet, in the pacer's release order: audio first, then retransmissions, then video, then
/// padding.
/// </summary>
public enum RtpPacketPriority
{
    /// <summary>Audio. Never limited by the pacer's budget; released at once, ahead of everything else.</summary>
    Audio = 0,

    /// <summary>A retransmission the transport sends for a NACK. Reserved for the transport: a sender cannot queue this class itself.</summary>
    Retransmission = 1,

    /// <summary>Video. Only a video sender may queue it.</summary>
    Video = 2,

    /// <summary>Padding. Released last, within the pacer's budget.</summary>
    Padding = 3
}

/// <summary>A condition an <see cref="RtpTransport"/> reports through <see cref="RtpTransportOptions.Alert"/>.</summary>
public enum RtpTransportAlert
{
    /// <summary>No inbound RTP arrived for the <see cref="RtpTransportOptions.Inactivity"/> timeout; the peer is presumably gone.</summary>
    MediaTimeout = 0,

    /// <summary>An SRTP master key reached its lifetime; new keys must be exchanged (<see cref="RtpTransport.UpdateKeyingAsync"/>).</summary>
    KeyExpired = 1,

    /// <summary>
    /// The RFC 8083 circuit breaker stopped the transport's RTP (design section 4.5): the peer's RTCP stopped, the peer received nothing, or the
    /// reported loss says the rate is far beyond what a TCP flow would get. Stopping is final for the transport; <see cref="RtpTransport.CircuitBreakerTrip"/>
    /// says which breaker tripped, and a restart on the same 5-tuple waits at least its triggering interval.
    /// </summary>
    CircuitBreaker = 2
}

/// <summary>
/// The audio level of one outbound RTP packet as RFC 6464 carries it in the <c>ssrc-audio-level</c> header extension:
/// the level of the audio in the packet in -dBov (0 is the loudest, 127 digital silence) and whether it is voice.
/// </summary>
/// <remarks>
/// The level is the root mean square of the packet's samples relative to the overload point of the format, rounded to
/// whole decibels (RFC 6465 appendix A): a full-scale square wave is 0, a full-scale sine wave 3, digital silence 127.
/// <see cref="None"/> marks a packet that carries no audio level, such as a telephone event.
/// </remarks>
public readonly struct RtpAudioLevel : IEquatable<RtpAudioLevel>
{
    private const byte PresentBit = 0x80;
    private readonly byte level;
    private readonly byte flags;

    /// <summary>Initializes a new instance of the <see cref="RtpAudioLevel"/> struct.</summary>
    /// <param name="level">The level in -dBov, 0-127.</param>
    /// <param name="voice">Whether the packet is voice (the RFC 6464 V bit).</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="level"/> is above 127.</exception>
    public RtpAudioLevel(byte level, bool voice)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(level, (byte)127);
        this.level = level;
        flags = (byte)(PresentBit | (voice ? 1 : 0));
    }

    /// <summary>Gets the value for a packet that carries no audio level.</summary>
    public static RtpAudioLevel None => default;

    /// <summary>Gets the value for digital silence: level 127, not voice.</summary>
    public static RtpAudioLevel Silence => new(127, voice: false);

    /// <summary>Gets a value indicating whether the packet carries an audio level.</summary>
    public bool HasValue => (flags & PresentBit) != 0;

    /// <summary>Gets the level in -dBov, 0-127; 127 when <see cref="HasValue"/> is false.</summary>
    public byte Level => HasValue ? level : (byte)127;

    /// <summary>Gets a value indicating whether the packet is voice (the RFC 6464 V bit).</summary>
    public bool Voice => (flags & 1) != 0;

    /// <summary>Gets the one-byte extension payload: the V bit in the most significant bit, the level in the other seven.</summary>
    public byte ToExtensionByte() => (byte)((Voice ? 0x80 : 0) | Level);

    /// <summary>Reads the one-byte extension payload of RFC 6464.</summary>
    public static RtpAudioLevel FromExtensionByte(byte value) => new((byte)(value & 0x7F), (value & 0x80) != 0);

    /// <inheritdoc />
    public bool Equals(RtpAudioLevel other) => level == other.level && flags == other.flags;

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is RtpAudioLevel other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => (level << 8) | flags;

    /// <inheritdoc />
    public override string ToString() => HasValue ? $"-{Level} dBov{(Voice ? " voice" : string.Empty)}" : "none";

    /// <summary>Compares two levels.</summary>
    public static bool operator ==(RtpAudioLevel left, RtpAudioLevel right) => left.Equals(right);

    /// <summary>Compares two levels.</summary>
    public static bool operator !=(RtpAudioLevel left, RtpAudioLevel right) => !left.Equals(right);
}

/// <summary>
/// The typed per-packet header extension values the egress writer puts into a packet when the extension is negotiated.
/// </summary>
/// <remarks>
/// Callers give values, never extension bytes, but for the dependency descriptor, whose meaning belongs to the codec's side.
/// These are the values that describe the media. The values that describe the moment of
/// sending (the media identifier, the transport sequence number, the absolute send time, the stream identifiers) belong to
/// the transport: the egress loop writes them, and a sender cannot set them.
/// </remarks>
public readonly struct RtpExtensionValues
{
    /// <summary>Gets the audio level written into <c>urn:ietf:params:rtp-hdrext:ssrc-audio-level</c> (RFC 6464), or <see cref="RtpAudioLevel.None"/>.</summary>
    public RtpAudioLevel AudioLevel { get; init; }

    /// <summary>
    /// Gets how the picture is to be turned for display (<c>urn:3gpp:video-orientation</c>), or null to write nothing. A video sender only. A receiver
    /// reads an absent value as no rotation.
    /// </summary>
    public RtpVideoOrientation? VideoOrientation { get; init; }

    /// <summary>
    /// Gets the playout delay the sender asks of the receiver (<c>http://www.webrtc.org/experiments/rtp-hdrext/playout-delay</c>), or null to write
    /// nothing. A video sender only. It stays in force at the receiver until another one arrives.
    /// </summary>
    public RtpPlayoutDelay? PlayoutDelay { get; init; }

    /// <summary>
    /// Gets the dependency descriptor of the packet, or an empty value to write nothing. A video sender only
    /// (<see cref="RtpSender.SendsDependencyDescriptor"/>). A received one is <see cref="RtpIncomingPacket.DependencyDescriptor"/>, which has no
    /// such limit on its length.
    /// </summary>
    public RtpExtensionBytes DependencyDescriptor { get; init; }
}

/// <summary>Up to 32 bytes of a header extension, held inline so that a queued packet needs no memory for them.</summary>
public readonly struct RtpExtensionBytes
{
    /// <summary>The most bytes.</summary>
    public const int Capacity = 32;

    private readonly Block block;
    private readonly byte length;

    /// <summary>Copies the bytes.</summary>
    /// <param name="bytes">The extension's data, at most <see cref="Capacity"/> long.</param>
    /// <exception cref="ArgumentOutOfRangeException">There are more.</exception>
    public RtpExtensionBytes(ReadOnlySpan<byte> bytes)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(bytes.Length, Capacity, nameof(bytes));
        bytes.CopyTo(block);
        length = (byte)bytes.Length;
    }

    /// <summary>Gets the number of bytes.</summary>
    public int Length => length;

    /// <summary>Copies the bytes out.</summary>
    /// <param name="destination">Receives <see cref="Length"/> bytes.</param>
    public void CopyTo(Span<byte> destination) => ((ReadOnlySpan<byte>)block)[..length].CopyTo(destination);

    [System.Runtime.CompilerServices.InlineArray(Capacity)]
    private struct Block
    {
        private byte element0;
    }
}

/// <summary>
/// The rotation to apply to a picture for display, clockwise (3GPP TS 26.114 section 7.4.5, coordination of video orientation). On the wire it is one byte,
/// <c>0000CFRR</c>; the camera and flip bits are written as 0 and ignored on receipt.
/// </summary>
public readonly record struct RtpVideoOrientation
{
    /// <summary>Creates the orientation.</summary>
    /// <param name="degrees">0, 90, 180 or 270, clockwise.</param>
    /// <exception cref="ArgumentOutOfRangeException">The angle is another one.</exception>
    public RtpVideoOrientation(int degrees)
    {
        if (degrees is not (0 or 90 or 180 or 270))
        {
            throw new ArgumentOutOfRangeException(nameof(degrees), degrees, "The rotation must be 0, 90, 180 or 270 degrees.");
        }

        Degrees = degrees;
    }

    /// <summary>Gets the clockwise rotation in degrees.</summary>
    public int Degrees { get; }

    internal byte ToExtensionByte() => (byte)(Degrees / 90);

    internal static RtpVideoOrientation FromExtensionByte(byte value) => new((value & 0x03) * 90);
}

/// <summary>
/// The bounds a sender asks of the receiver's playout delay. On the wire they are two 12-bit numbers of 10 ms units, so each is 0 to 40950 ms and is
/// rounded down to 10 ms.
/// </summary>
public readonly record struct RtpPlayoutDelay
{
    /// <summary>The largest delay the extension carries.</summary>
    public static readonly TimeSpan Limit = TimeSpan.FromMilliseconds(0xFFF * 10);

    /// <summary>Creates the bounds.</summary>
    /// <param name="min">The least delay.</param>
    /// <param name="max">The most delay, at least <paramref name="min"/>.</param>
    /// <exception cref="ArgumentOutOfRangeException">A bound is negative or above <see cref="Limit"/>, or <paramref name="min"/> is above <paramref name="max"/>.</exception>
    public RtpPlayoutDelay(TimeSpan min, TimeSpan max)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(min, TimeSpan.Zero, nameof(min));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(max, Limit, nameof(max));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(min, max, nameof(min));
        Min = Truncate(min);
        Max = Truncate(max);
    }

    /// <summary>Gets the least delay.</summary>
    public TimeSpan Min { get; }

    /// <summary>Gets the most delay.</summary>
    public TimeSpan Max { get; }

    private static TimeSpan Truncate(TimeSpan value) => TimeSpan.FromTicks(value.Ticks - (value.Ticks % (10 * TimeSpan.TicksPerMillisecond)));
}

/// <summary>What <see cref="RtpSender.Send"/> did with a payload.</summary>
public enum RtpSendResult
{
    /// <summary>The packet was given to the pacer. It does not promise delivery: a full queue or a failed path can still lose it, and then the peer sees the gap.</summary>
    Queued = 0,

    /// <summary>The sender may not send now (<see cref="RtpSender.CanSend"/>): the payload was not queued and takes no sequence number.</summary>
    Suppressed = 1
}

/// <summary>One payload a sender sends: the transport writes the RTP header around it.</summary>
public readonly struct RtpOutgoingPayload
{
    /// <summary>Gets the codec payload. It is copied before <see cref="RtpSender.Send"/> returns.</summary>
    public required ReadOnlyMemory<byte> Payload { get; init; }

    /// <summary>Gets the RTP timestamp, in the clock of the sender's negotiated codec.</summary>
    public required uint Timestamp { get; init; }

    /// <summary>Gets the RTP marker bit.</summary>
    public bool Marker { get; init; }

    /// <summary>Gets the header extension values the writer puts into the packet.</summary>
    public RtpExtensionValues Extensions { get; init; }

    /// <summary>
    /// Gets a value indicating whether the packet is part of a keyframe: set it on every packet of one. While such a packet waits in the pacer, a keyframe
    /// is queued: a picture loss indication is dropped and <see cref="RtpSender.DiscardQueued"/> does nothing.
    /// </summary>
    public bool IsKeyFrame { get; init; }

    /// <summary>Gets the packet's class. The default is <see cref="RtpPacketPriority.Audio"/>.</summary>
    public RtpPacketPriority Priority { get; init; }

    /// <summary>
    /// Gets the payload type, or null for the sender's negotiated codec. A sender also sends its negotiated auxiliary
    /// payload types on the same SSRC and sequence space, such as RFC 4733 telephone events and RFC 3389 comfort noise:
    /// name one of <see cref="RtpSenderParameters.AuxiliaryCodecs"/> here.
    /// </summary>
    public byte? PayloadType { get; init; }
}

/// <summary>The last RTCP sender report a remote sender sent (RFC 3550 section 6.4.1), for synchronization and round-trip time.</summary>
/// <param name="Ssrc">The sender's SSRC.</param>
/// <param name="NtpTimestamp">The wall-clock time of the report as a 64-bit NTP timestamp.</param>
/// <param name="RtpTimestamp">The RTP timestamp that corresponds to <paramref name="NtpTimestamp"/>.</param>
/// <param name="PacketCount">The sender's packet count.</param>
/// <param name="OctetCount">The sender's payload octet count.</param>
/// <param name="ReceivedAt">When the report arrived, by the transport's <see cref="TimeProvider"/>.</param>
public readonly record struct RtpRemoteSenderReport(uint Ssrc, ulong NtpTimestamp, uint RtpTimestamp, uint PacketCount, uint OctetCount, DateTimeOffset ReceivedAt)
{
    /// <summary>
    /// Gets the CNAME the sender's SDES gives the SSRC (RFC 3550 section 6.5.1), or empty when none was heard. The bytes do not
    /// change.
    /// </summary>
    public ReadOnlyMemory<byte> CanonicalName { get; init; }

    /// <summary>Gets when the report arrived, as a monotonic timestamp of the transport's <see cref="TimeProvider"/>.</summary>
    public long ArrivalTimestamp { get; init; }
}

/// <summary>Statistics of one <see cref="RtpSender"/>.</summary>
public readonly record struct RtpSenderStatistics
{
    /// <summary>Gets the sender's SSRC.</summary>
    public uint Ssrc { get; init; }

    /// <summary>Gets the RTP packets that left the pacer to be sent, retransmissions excluded, wrapping at 2^32 (the sender report's packet count). A queued packet is not counted yet, and one dropped from the queue never is.</summary>
    public uint PacketCount { get; init; }

    /// <summary>Gets the payload octets of those packets, wrapping at 2^32 (the sender report's octet count).</summary>
    public uint OctetCount { get; init; }

    /// <summary>Gets the RTP timestamp of the last packet sent.</summary>
    public uint LastRtpTimestamp { get; init; }

    /// <summary>Gets the payloads <see cref="RtpSender.Send"/> suppressed because the sender could not send (<see cref="RtpSender.CanSend"/>).</summary>
    public long PacketsSuppressed { get; init; }

    /// <summary>Gets the packets queued for resending after generic NACKs, as RTX packets or on the media SSRC.</summary>
    public long RetransmittedPackets { get; init; }

    /// <summary>
    /// Gets the requested retransmissions not resent: no longer stored (expired or overwritten), resent within the last round trip, 2^15 or more sequence
    /// numbers behind the latest packet (a resend on the media SSRC), not sent yet, or over the retransmission budget (design section 3.5, decision R14).
    /// </summary>
    public long RetransmissionsSkipped { get; init; }

    /// <summary>Gets the generic NACK feedback messages received about the sender's SSRC.</summary>
    public long NacksReceived { get; init; }

    /// <summary>Gets the picture loss indications received about the sender's SSRC. Audio has no consumer for them.</summary>
    public long PictureLossIndicationsReceived { get; init; }

    /// <summary>Gets the full intra requests received about the sender's SSRC. Audio has no consumer for them.</summary>
    public long FullIntraRequestsReceived { get; init; }

    /// <summary>Gets the receiver estimated maximum bitrate messages received that name the sender's SSRC.</summary>
    public long RembReceived { get; init; }

    /// <summary>Gets the key frame requests (picture loss indications and full intra requests) that made no key frame of their own: a repeated command, or a request that arrived while one was queued or on its way (design V-S6 section 8).</summary>
    public long KeyFrameRequestsCoalesced { get; init; }

    /// <summary>Gets the key frame requests the observer was told of (<see cref="IRtpSenderObserver.KeyFrameRequested"/>).</summary>
    public long KeyFrameRequestsServed { get; init; }

    /// <summary>Gets the RTP packets that left the pacer on the RTX SSRC, retransmissions of media (RFC 4588 section 4); zero without RTX.</summary>
    public long RtxPacketsSent { get; init; }

    /// <summary>Gets the latest round-trip time from the peer's report blocks about the sender's SSRC, or null before one arrived.</summary>
    public TimeSpan? RoundTripTime { get; init; }

    /// <summary>Gets the peer's latest reception report block about the sender's SSRC, or null before one arrived.</summary>
    public RtcpReceptionReportBlock? RemoteReport { get; init; }
}

/// <summary>Statistics of one <see cref="RtpReceiver"/>.</summary>
public readonly record struct RtpReceiverStatistics
{
    /// <summary>Gets the RTP packets delivered to the receiver.</summary>
    public long PacketsReceived { get; init; }

    /// <summary>Gets the RTP bytes delivered to the receiver (header, extension, and payload).</summary>
    public long BytesReceived { get; init; }

    /// <summary>Gets the delivered packets dropped because the reader fell behind (the queue is bounded; the oldest goes first).</summary>
    public long PacketsDropped { get; init; }

    /// <summary>Gets the RTCP sender reports received from the receiver's remote SSRCs.</summary>
    public long SenderReportsReceived { get; init; }

    /// <summary>
    /// Gets the packets the network lost on the way to the receiver, as the sequence numbers of its remote streams show (RFC 3550
    /// appendix A.3: packets expected less packets received), including the streams that ended. Zero until a stream is valid.
    /// </summary>
    public long PacketsLost { get; init; }

    /// <summary>Gets the generic NACK feedback messages the receiver's streams caused (RFC 4585 section 6.2.1); W3C <c>nackCount</c>.</summary>
    public long NacksSent { get; init; }

    /// <summary>Gets the packets requested in those NACKs, a packet requested again counting again.</summary>
    public long NackRequests { get; init; }

    /// <summary>Gets the picture loss indications sent for the receiver, repetitions included; W3C <c>pliCount</c>.</summary>
    public long PictureLossIndicationsSent { get; init; }

    /// <summary>Gets the full intra requests sent for the receiver, repetitions included; W3C <c>firCount</c>.</summary>
    public long FullIntraRequestsSent { get; init; }

    /// <summary>Gets the packets delivered after RTX recovered them (<see cref="RtpIncomingPacket.IsRecovered"/>); they are also in <see cref="PacketsReceived"/>.</summary>
    public long RecoveredPackets { get; init; }

    /// <summary>Gets the RTX packets dropped because the packet they carry had already arrived.</summary>
    public long RecoveredDuplicatesDropped { get; init; }
}

/// <summary>Statistics of one <see cref="RtpTransport"/>.</summary>
public readonly record struct RtpTransportStatistics
{
    /// <summary>Gets the authenticated RTP packets received.</summary>
    public long ReceivedRtpPackets { get; init; }

    /// <summary>Gets the RTCP compound packets that authenticated and were applied.</summary>
    public long ReceivedRtcpPackets { get; init; }

    /// <summary>Gets the RTP packets sent, retransmissions excluded.</summary>
    public long SentRtpPackets { get; init; }

    /// <summary>Gets the RTCP packets sent.</summary>
    public long SentRtcpPackets { get; init; }

    /// <summary>Gets the packets resent for generic NACKs.</summary>
    public long RetransmittedPackets { get; init; }

    /// <summary>Gets the inbound RTP packets dropped after authentication: not routable, wrong payload type, latching, or a full receive queue elsewhere.</summary>
    public long DroppedRtpPackets { get; init; }

    /// <summary>Gets the authenticated RTP packets dropped because nothing named their SSRC in time.</summary>
    public long DroppedUnknownSsrcPackets { get; init; }

    /// <summary>Gets the packets of unknown SSRCs held now.</summary>
    public int HeldUnknownSsrcPackets { get; init; }

    /// <summary>Gets the SRTP and SRTCP packets that failed authentication, replay, or the context limit.</summary>
    public long RejectedSrtpPackets { get; init; }

    /// <summary>Gets the packets not sent: before keys existed, after the transport ended, that failed protection, or that were discarded (<see cref="RtpSender.DiscardQueued"/>, a replaced SSRC, a removed sender).</summary>
    public long SendDroppedPackets { get; init; }

    /// <summary>Gets the packets the pacer dropped because a class's queue was full; the oldest goes first.</summary>
    public long PacerDroppedPackets { get; init; }

    /// <summary>Gets the header extension elements left out because they did not fit the negotiated form (RFC 8285 section 4.1.2).</summary>
    public long ExtensionElementsOmitted { get; init; }

    /// <summary>Gets the RTCP packets of types the transport does not know, ignored (RFC 8834 section 4.1).</summary>
    public long UnknownRtcpPackets { get; init; }

    /// <summary>Gets how many times latching changed the RTP or RTCP destination.</summary>
    public long RemoteSwitches { get; init; }

    /// <summary>Gets how many packets arrived from an address other than the current remote (with latching).</summary>
    public long PacketsFromUnexpectedSource { get; init; }

    /// <summary>Gets the datagrams that arrived before keys existed and were dropped because the early-media queue was full.</summary>
    public long EarlyMediaDropped { get; init; }

    /// <summary>
    /// Gets the receive-side estimate of what this side can receive, in bit/s (from the absolute send time of what arrives), or null while
    /// there is none. It is estimated only where <c>goog-remb</c> and the absolute send time are negotiated for what is received, and only
    /// from packets with no transport-wide sequence number.
    /// </summary>
    public long? ReceiveBandwidthEstimate { get; init; }

    /// <summary>
    /// Gets a value indicating whether the receive-side estimate says the path is limited now: an overload lasted, and no probe since has
    /// shown much more room. It stays true while nothing arrives.
    /// </summary>
    public bool IsReceiveBandwidthLimited { get; init; }

    /// <summary>Gets the congestion feedback packets sent: transport-cc and RFC 8888 reports, and REMB.</summary>
    public long FeedbackPacketsSent { get; init; }

    /// <summary>Gets the congestion feedback packets received and applied to the sender.</summary>
    public long FeedbackPacketsReceived { get; init; }

    /// <summary>Gets the transport-cc feedback packets that arrived late: their feedback packet count was not above the newest (draft-holmer-rmcat-transport-wide-cc-extensions-01 section 3.1).</summary>
    public long TransportFeedbackLate { get; init; }

    /// <summary>
    /// Gets a value indicating whether the transport stopped sending reduced-size RTCP (RFC 5506) for the rest of the session, because
    /// three consecutive NACK rounds got no retransmission although the peer got a report sent after each (RFC 5506 section 4.2.1).
    /// </summary>
    public bool ReducedSizeFallback { get; init; }

    /// <summary>
    /// Gets the feedback packets (congestion feedback and repair requests) the transport dropped because its buffer slab or its request
    /// queue was full. Zero in normal operation; a count means feedback is lost between the transport and the path.
    /// </summary>
    public long FeedbackPacketsDropped { get; init; }

    /// <summary>Gets the RTX packets received on an RTX SSRC (RFC 4588), padding-only ones included.</summary>
    public long RtxPacketsReceived { get; init; }

    /// <summary>Gets the padding-only packets received on an RTX SSRC (RFC 4588 section 4): they are recorded for feedback and never delivered.</summary>
    public long PaddingPacketsReceived { get; init; }

    /// <summary>Gets the RTX packets dropped after authentication: a payload of one byte, an unknown RTX payload type, an RTX stream nothing could associate with an original, or a recovered packet that was a duplicate.</summary>
    public long RtxPacketsDropped { get; init; }

    /// <summary>Gets the padding and probe packets sent (design section 5.3). Always zero on a transport with audio senders only.</summary>
    public long PaddingPacketsSent { get; init; }

    /// <summary>Gets the bytes of the padding and probe packets sent, as RTP packets before protection.</summary>
    public long PaddingBytesSent { get; init; }

    /// <summary>Gets the probe clusters whose first packet was sent.</summary>
    public long ProbeClustersSent { get; init; }
}

/// <summary>An RTP payload type and what the transport needs to know about it to route and report on it.</summary>
/// <remarks>Internal: derived from <see cref="RtpCodecParameters"/>.</remarks>
/// <param name="PayloadType">The payload type.</param>
/// <param name="ClockRate">The RTP clock rate.</param>
/// <param name="CountsForJitter">Whether packets of the type are interarrival jitter samples.</param>
/// <param name="Nack">Whether the codec negotiated <c>nack</c>.</param>
/// <param name="IsRtx">Whether the type is an RTX format (RFC 4588): its packets carry other packets again.</param>
/// <param name="AssociatedPayloadType">For an RTX format, the payload type its <c>apt</c> names.</param>
internal readonly record struct RtpPayloadInfo(byte PayloadType, int ClockRate, bool CountsForJitter, bool Nack = false, bool IsRtx = false, byte AssociatedPayloadType = 0, bool Remb = false);

/// <summary>The limits of one <see cref="RtpTransport"/>. Each is checked by a test.</summary>
public static class RtpTransportLimits
{
    /// <summary>The most remote sources one transport keeps reception statistics for: sized for a LiveKit room.</summary>
    public const int MaxRemoteSources = 64;

    /// <summary>The most report blocks one RTCP report carries (RFC 3550 section 6.4: the five-bit reception report count).</summary>
    public const int MaxReportBlocksPerReport = 31;

    /// <summary>The most SRTP contexts one transport keeps for inbound SSRCs, RTP and RTCP each; a context is kept only after a packet of its SSRC authenticates.</summary>
    public const int MaxInboundContexts = 256;

    /// <summary>The most SRTP contexts one transport keeps for its own SSRCs, RTP and RTCP each: a media SSRC and an RTX SSRC for each of the three encodings of <see cref="MaxSendersAndReceivers"/> senders.</summary>
    public const int MaxOutboundContexts = MaxSendersAndReceivers * 3 * 2;

    /// <summary>The most senders, and the most receivers, one transport holds.</summary>
    public const int MaxSendersAndReceivers = 64;

    /// <summary>The most packets one retransmission store keeps; a packet can be protected again while it is less than 2^15 sequence numbers behind the latest.</summary>
    public const int MaxRetransmissionPackets = 4096;

    /// <summary>The longest the transport waits to send the closing BYE when it is disposed.</summary>
    public static readonly TimeSpan ByeSendTimeout = TimeSpan.FromMilliseconds(250);

    /// <summary>How long a rekey keeps accepting inbound packets protected with the previous keys.</summary>
    public static readonly TimeSpan RekeyGrace = TimeSpan.FromSeconds(2);

    /// <summary>How long an SSRC stays routable after its BYE arrives, for straggler packets (RFC 3550 section 6.2.1).</summary>
    public static readonly TimeSpan ByeStragglerDelay = TimeSpan.FromSeconds(2);
}

#nullable enable

using System.Net;
using System.Net.Sockets;
using HPD.Audio.Rtp;
using HPD.Calls.Rtp;
using HPD.Media.RtpTransport;
using HPD.Media.Sdes;
using HPD.Media.Transport;

namespace HPD.Calls.Sip;

/// <summary>
/// The local media addresses a SIP call advertises in its SDP: the connection address of the <c>o=</c> and
/// <c>c=</c> lines, the RTP port of the m-line, and the RTCP port of <c>a=rtcp</c> (RFC 3605).
/// </summary>
public sealed record SipMediaAddresses
{
    /// <summary>Initializes the addresses.</summary>
    /// <param name="address">The address peers send media to: a unicast IPv4 or IPv6 address, not a wildcard.</param>
    /// <param name="rtpPort">The RTP port, from 1 to 65535.</param>
    /// <param name="rtcpPort">The RTCP port when RTCP is not multiplexed, from 1 to 65535 and different from the RTP port; normally the RTP port + 1.</param>
    /// <exception cref="ArgumentException">The address is a wildcard, multicast, or neither IPv4 nor IPv6, or the ports are equal.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A port is outside 1 to 65535.</exception>
    public SipMediaAddresses(IPAddress address, int rtpPort, int rtcpPort)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6))
        {
            throw new ArgumentException("The media address must be an IPv4 or IPv6 address.", nameof(address));
        }

        if (address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any) || address.Equals(IPAddress.None) || IsMulticast(address))
        {
            throw new ArgumentException("The media address must be a unicast address peers can send to, not a wildcard or multicast address.", nameof(address));
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(rtpPort, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(rtpPort, IPEndPoint.MaxPort);
        ArgumentOutOfRangeException.ThrowIfLessThan(rtcpPort, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(rtcpPort, IPEndPoint.MaxPort);
        if (rtpPort == rtcpPort)
        {
            throw new ArgumentException("The RTCP port must differ from the RTP port.", nameof(rtcpPort));
        }

        Address = address;
        RtpPort = rtpPort;
        RtcpPort = rtcpPort;
    }

    /// <summary>Gets the address peers send media to.</summary>
    public IPAddress Address { get; }

    /// <summary>Gets the RTP port.</summary>
    public int RtpPort { get; }

    /// <summary>Gets the RTCP port used while RTCP is not multiplexed.</summary>
    public int RtcpPort { get; }

    internal static bool IsMulticast(IPAddress address) => address.AddressFamily switch
    {
        AddressFamily.InterNetwork => (address.GetAddressBytes()[0] & 0xF0) == 0xE0,
        AddressFamily.InterNetworkV6 => address.IsIPv6Multicast,
        _ => false
    };
}

/// <summary>
/// Thrown when a SIP SDP offer or answer cannot be used; <see cref="Failure"/> says why, so the signaling can
/// answer with the right status (such as 488 Not Acceptable Here).
/// </summary>
public sealed class SipSdpException : Exception
{
    /// <summary>Initializes the exception.</summary>
    /// <param name="failure">Why the description cannot be used.</param>
    /// <param name="message">A message that names the offending line or value.</param>
    public SipSdpException(SipSdpFailure failure, string message)
        : base(message)
    {
        Failure = failure;
    }

    /// <summary>Initializes the exception with the error that caused it.</summary>
    /// <param name="failure">Why the description cannot be used.</param>
    /// <param name="message">A message that names the offending line or value.</param>
    /// <param name="innerException">The underlying error, such as a failed host name lookup.</param>
    public SipSdpException(SipSdpFailure failure, string message, Exception? innerException)
        : base(message, innerException)
    {
        Failure = failure;
    }

    /// <summary>Gets why the description cannot be used.</summary>
    public SipSdpFailure Failure { get; }
}

/// <summary>What changed in a <see cref="SipNegotiatedMedia"/> compared with the media the dialog negotiated before.</summary>
[Flags]
public enum SipMediaChange
{
    /// <summary>Nothing changed, as after an unchanged re-offer or a final answer equal to the provisional one.</summary>
    None = 0,

    /// <summary>The remote RTP or RTCP address changed, including a hold with <c>c=0.0.0.0</c> or its resume.</summary>
    Remote = 1,

    /// <summary>The local direction changed (hold, resume, <c>inactive</c>).</summary>
    Direction = 2,

    /// <summary>The codecs, payload types, telephone-event or comfort-noise formats, or the send packet time changed.</summary>
    Codecs = 4,

    /// <summary>The SRTP keys or suite changed, including a switch between plain RTP and SRTP.</summary>
    Keys = 8,

    /// <summary>RTCP multiplexing changed.</summary>
    Rtcp = 16,

    /// <summary>
    /// The audio stream was removed: the peer set its port to 0. The signaling ends the call (or keeps it
    /// without media); <see cref="SipRtpMedia.ApplyAsync"/> suspends sending.
    /// </summary>
    Removed = 32
}

/// <summary>
/// The audio media one SIP offer/answer exchange produced: the negotiated media map, the remote addresses,
/// RTCP multiplexing, SRTP keys, and the packet time to send with. <see cref="SipRtpMedia"/> runs it.
/// </summary>
/// <remarks>Instances are immutable and safe to share between threads.</remarks>
public sealed class SipNegotiatedMedia
{
    /// <summary>Gets the negotiated audio media map: codecs, payload types, telephone events, and the local direction.</summary>
    public required RtpAudioMediaMap MediaMap { get; init; }

    /// <summary>Gets the remote RTP address, or null while sending is suspended (<c>c=0.0.0.0</c>, or a removed stream).</summary>
    public IPEndPoint? RemoteRtp { get; init; }

    /// <summary>
    /// Gets the remote RTCP address: the <c>a=rtcp</c> address and port (RFC 3605), else the RTP address and
    /// port + 1; null with <see cref="RtcpMux"/> or while sending is suspended.
    /// </summary>
    public IPEndPoint? RemoteRtcp { get; init; }

    /// <summary>Gets a value indicating whether RTCP is multiplexed on the RTP port (RFC 5761).</summary>
    public bool RtcpMux { get; init; }

    /// <summary>Gets a value indicating whether the peer holds the call with the RFC 2543 form, <c>c=0.0.0.0</c> (or <c>::</c>).</summary>
    public bool RemoteLegacyHold { get; init; }

    /// <summary>Gets the SRTP keys (ours outbound, the peer's inbound), or null for plain RTP.</summary>
    public SrtpProtectionMaterial? Srtp { get; init; }

    /// <summary>Gets the negotiated SDES suite, or null for plain RTP.</summary>
    public SdesCryptoSuite? Suite { get; init; }

    /// <summary>
    /// Gets the packet time outbound audio is sent with: the peer's <c>a=ptime</c> (else
    /// <see cref="SipMediaOptions.PacketTime"/>), clamped to its <c>a=maxptime</c>, to what the codec can carry,
    /// and to a 1500-byte datagram.
    /// </summary>
    public TimeSpan SendPacketTime { get; init; }

    /// <summary>Gets a value indicating whether this media comes from a provisional answer (early media, such as a 183 Session Progress).</summary>
    public bool Provisional { get; init; }

    /// <summary>Gets what changed compared with the previously negotiated media; the first negotiation reports every flag but <see cref="SipMediaChange.Removed"/>.</summary>
    public SipMediaChange Changes { get; init; }

    internal SipNegotiatedMedia WithChanges(SipMediaChange changes) => new()
    {
        MediaMap = MediaMap,
        RemoteRtp = RemoteRtp,
        RemoteRtcp = RemoteRtcp,
        RtcpMux = RtcpMux,
        RemoteLegacyHold = RemoteLegacyHold,
        Srtp = Srtp,
        Suite = Suite,
        SendPacketTime = SendPacketTime,
        Provisional = Provisional,
        Changes = changes
    };
}

/// <summary>Value comparisons the negotiator and the media binding share.</summary>
internal static class SipMediaComparison
{
    public static bool SameEndPoint(IPEndPoint? left, IPEndPoint? right) =>
        left is null ? right is null : right is not null && left.Equals(right);

    public static bool SameMaterial(SrtpProtectionMaterial? left, SrtpProtectionMaterial? right)
    {
        if (left is not { } a || right is not { } b)
        {
            return left is null && right is null;
        }

        return a.Profile == b.Profile &&
            a.OutboundMasterKey.Span.SequenceEqual(b.OutboundMasterKey.Span) &&
            a.OutboundMasterSalt.Span.SequenceEqual(b.OutboundMasterSalt.Span) &&
            a.OutboundMki.Span.SequenceEqual(b.OutboundMki.Span) &&
            a.OutboundKeyLifetime == b.OutboundKeyLifetime &&
            a.InboundMasterKey.Span.SequenceEqual(b.InboundMasterKey.Span) &&
            a.InboundMasterSalt.Span.SequenceEqual(b.InboundMasterSalt.Span) &&
            a.InboundMki.Span.SequenceEqual(b.InboundMki.Span) &&
            a.InboundKeyLifetime == b.InboundKeyLifetime;
    }
}

#nullable enable

namespace HPD.Media.Transport;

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
/// A datagram path that carries one RTP stream of a bundled transport in plaintext: the path's owner (such as a WebRTC
/// peer connection) applies SRTP, adds the negotiated RTP header extensions, and routes received packets, so the stream
/// sees only its own RTP and RTCP, already authenticated.
/// </summary>
/// <remarks>
/// Received datagrams are plaintext RTP and RTCP (<see cref="DatagramProtocolHint.SrtpOrSrtcp"/>). <see cref="IDatagramPath.SendAsync"/>
/// takes plaintext RTP or RTCP; <see cref="SendRtpAsync"/> takes an RTP packet with the audio level the owner writes into
/// the <c>ssrc-audio-level</c> extension when that extension is negotiated.
/// </remarks>
public interface IRtpStreamPath : IDatagramPath
{
    /// <summary>
    /// Gets the CNAME signaling names for the stream's source (such as the <c>a=ssrc:&lt;ssrc&gt; cname:</c> line of a WebRTC
    /// description), or null when there is none. An RTP session on the path carries it in RTCP SDES unless its own options
    /// name one, so RTCP and signaling agree.
    /// </summary>
    string? CanonicalName { get; }

    /// <summary>Sends one plaintext RTP packet with its audio level.</summary>
    /// <param name="packet">The RTP packet, without SRTP protection.</param>
    /// <param name="audioLevel">The packet's audio level, or <see cref="RtpAudioLevel.None"/>.</param>
    /// <param name="cancellationToken">A token that cancels the send.</param>
    ValueTask SendRtpAsync(ReadOnlyMemory<byte> packet, RtpAudioLevel audioLevel, CancellationToken cancellationToken = default);
}

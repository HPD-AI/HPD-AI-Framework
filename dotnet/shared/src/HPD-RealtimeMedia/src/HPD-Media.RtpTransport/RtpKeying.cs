#nullable enable

using HPD.Media.Srtp;
using HPD.Media.Transport;

namespace HPD.Media.RtpTransport;

/// <summary>
/// Gives an <see cref="RtpTransport"/> its packet protection: SRTP keys from a DTLS handshake the peer connection ran
/// (<see cref="Srtp"/>), SRTP keys from signaling (<see cref="Sdes"/>), or none (<see cref="None"/>).
/// </summary>
public sealed class RtpKeying
{
    private RtpKeying(IPacketProtectorFactory factory, bool protects)
    {
        Factory = factory;
        Protects = protects;
    }

    /// <summary>Gets keying for plain, unprotected RTP and RTCP.</summary>
    public static RtpKeying None { get; } = new(new NoProtection(), protects: false);

    /// <summary>Gets the factory that creates the per-SSRC protectors.</summary>
    internal IPacketProtectorFactory Factory { get; }

    /// <summary>Gets a value indicating whether packets are protected (everything but <see cref="None"/>).</summary>
    internal bool Protects { get; }

    /// <summary>
    /// Gets keying from a packet protector factory, such as the one a DTLS-SRTP handshake yields. The peer connection hands a
    /// transport its first <see cref="Srtp"/> keying once DTLS completes, and a new one on every re-handshake.
    /// </summary>
    /// <param name="factory">The factory. One factory per keying, so everything it protects counts against the same master key lifetime.</param>
    /// <exception cref="ArgumentNullException"><paramref name="factory"/> is null.</exception>
    public static RtpKeying Srtp(IPacketProtectorFactory factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        return new RtpKeying(factory, protects: true);
    }

    /// <summary>
    /// Gets keying for SRTP with keys exchanged in signaling (SDES, RFC 4568): the material comes from the local and remote
    /// <c>a=crypto</c> lines, so the transport protects packets from the first one and runs no handshake.
    /// </summary>
    /// <param name="material">
    /// The SRTP keys: the local key outbound, the remote key inbound, each with its own MKI and lifetime. Any
    /// <see cref="SrtpProtectionProfile"/> works. The keying copies it.
    /// </param>
    /// <param name="options">
    /// The replay window (1 to 1024 packets); null for the default of 64. MKIs are always allowed, since SDES lines may carry them.
    /// </param>
    /// <remarks>
    /// SDES keys travel inside the SDP, so they are only as confidential as the signaling: they protect media against
    /// eavesdroppers on the media path only when SIP runs over TLS. When a key reaches its lifetime, its protectors report
    /// <see cref="PacketProtectionStatus.KeyExpired"/> and new keys must be exchanged with <see cref="RtpTransport.UpdateKeyingAsync"/>.
    /// </remarks>
    /// <exception cref="ArgumentException">The material's key or salt lengths do not match its profile, an MKI is longer than 128 bytes, a lifetime is zero, or the replay window is outside 1-1024.</exception>
    public static RtpKeying Sdes(SrtpProtectionMaterial material, SrtpPacketProtectionOptions? options = null)
    {
        var effective = new SrtpPacketProtectionOptions
        {
            ReplayWindowSize = options?.ReplayWindowSize ?? new SrtpPacketProtectionOptions().ReplayWindowSize,
            AllowMki = true
        };

        if (!SrtpPacketProtectorFactoryBuilder.IsSupported(material, effective))
        {
            throw new ArgumentException(
                "The SRTP material cannot key a transport: its key or salt lengths do not match its profile, an MKI is longer than 128 bytes, a lifetime is zero, or the replay window is outside 1-1024.",
                nameof(material));
        }

        SrtpProtectionMaterial copy = new()
        {
            Profile = material.Profile,
            OutboundMasterKey = material.OutboundMasterKey.ToArray(),
            OutboundMasterSalt = material.OutboundMasterSalt.ToArray(),
            OutboundMki = material.OutboundMki.ToArray(),
            OutboundKeyLifetime = material.OutboundKeyLifetime,
            InboundMasterKey = material.InboundMasterKey.ToArray(),
            InboundMasterSalt = material.InboundMasterSalt.ToArray(),
            InboundMki = material.InboundMki.ToArray(),
            InboundKeyLifetime = material.InboundKeyLifetime
        };

        return new RtpKeying(new SrtpPacketProtectorFactoryBuilder().Create(copy, effective), protects: true);
    }

    /// <summary>Passes every packet through unchanged.</summary>
    private sealed class NoProtection : IPacketProtectorFactory, IPacketProtector
    {
        public int MaximumExpansionBytes => 0;

        public IPacketProtector Create(PacketProtectionPurpose purpose, PacketDirection direction, uint ssrc) => this;

        public PacketProtectionStatus Protect(Span<byte> packet, int inputLength, out int outputLength)
        {
            outputLength = inputLength;
            return PacketProtectionStatus.Success;
        }

        public PacketProtectionStatus Unprotect(Span<byte> packet, int inputLength, out int outputLength)
        {
            outputLength = inputLength;
            return PacketProtectionStatus.Success;
        }
    }
}

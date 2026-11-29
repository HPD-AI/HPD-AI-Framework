#nullable enable

using HPD.Media.Srtp;
using HPD.Media.Transport;

namespace HPD.Audio.Rtp;

public static partial class RtpKeying
{
    /// <summary>
    /// Gets keying for SRTP with keys exchanged in signaling (SDES, RFC 4568): the material comes
    /// from the local and remote <c>a=crypto</c> lines, so the session protects packets from the
    /// first one and runs no handshake (the keying path is ignored).
    /// </summary>
    /// <param name="material">
    /// The SRTP keys: the local key outbound, the remote key inbound, each with its own MKI and
    /// lifetime. Any <see cref="SrtpProtectionProfile"/> works. The keying copies it.
    /// </param>
    /// <param name="options">
    /// The replay window; null for the default of 64 packets. MKIs are always allowed, since SDES
    /// lines may carry them.
    /// </param>
    /// <remarks>
    /// SDES keys travel inside the SDP, so they are only as confidential as the signaling: they
    /// protect media against eavesdroppers on the media path only when SIP runs over TLS. When a key
    /// reaches its lifetime, its protectors report <see cref="PacketProtectionStatus.KeyExpired"/>
    /// and new keys must be exchanged.
    /// </remarks>
    /// <exception cref="ArgumentException">The material's key or salt lengths do not match its profile, an MKI is longer than 128 bytes, a lifetime is zero, or the replay window is outside 1-64.</exception>
    public static IRtpKeying Sdes(SrtpProtectionMaterial material, SrtpPacketProtectionOptions? options = null)
    {
        var effective = new SrtpPacketProtectionOptions
        {
            ReplayWindowSize = options?.ReplayWindowSize ?? new SrtpPacketProtectionOptions().ReplayWindowSize,
            AllowMki = true
        };

        if (!SrtpPacketProtectorFactoryBuilder.IsSupported(material, effective))
        {
            throw new ArgumentException(
                "The SRTP material cannot key a session: its key or salt lengths do not match its profile, an MKI is longer than 128 bytes, a lifetime is zero, or the replay window is outside 1-64.",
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

        return new SdesKeying(new SrtpPacketProtectorFactoryBuilder().Create(copy, effective));
    }

    /// <summary>
    /// Hands the session protectors built from signaled keys. One factory per keying, so every
    /// session keyed by it counts packets against the same master key lifetimes.
    /// </summary>
    private sealed class SdesKeying(IPacketProtectorFactory protectors) : IRtpKeying
    {
        public ValueTask<IPacketProtectorFactory> EstablishAsync(IDatagramPath keyingPath, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(protectors);
        }
    }
}

#nullable enable

using HPD.Audio.Calls;
using HPD.Audio.Rtp;
using HPD.Media.Srtp;
using HPD.Media.Transport;
using HPD.Media.WebRTC;

namespace HPD.Audio.WebRTC;

/// <summary>
/// Keys an <see cref="RtpAudioSession"/> with DTLS-SRTP (RFC 5764): runs the handshake on the
/// session's keying view of the path, checks the peer's certificate against the fingerprint from
/// signaling, and derives the SRTP keys.
/// </summary>
/// <remarks>
/// The fingerprint check always runs: <see cref="ExpectedPeerIdentity"/> is required, so a session
/// cannot be keyed by a peer whose certificate signaling did not vouch for.
/// </remarks>
public sealed class DtlsSrtpKeying : IRtpKeying
{
    private readonly object gate = new();
    private SecureHandshakeResult? result;

    /// <summary>Gets the DTLS-SRTP handshake provider.</summary>
    public required ISecureHandshake Handshake { get; init; }

    /// <summary>Gets the local certificate; its fingerprint is in the local description.</summary>
    public required LocalCertificate Certificate { get; init; }

    /// <summary>Gets the handshake options: the DTLS role from the SDP setup attribute and the SRTP profiles.</summary>
    public required SecureHandshakeOptions Options { get; init; }

    /// <summary>Gets the fingerprint from the remote description that the peer's certificate must match.</summary>
    public required ExpectedPeerIdentity ExpectedPeerIdentity { get; init; }

    /// <summary>Gets the verifier that matches the peer's certificate to <see cref="ExpectedPeerIdentity"/>.</summary>
    public IPeerIdentityVerifier Verifier { get; init; } = new CertificateFingerprintPeerIdentityVerifier();

    /// <summary>Gets the key schedule that derives SRTP keys from the handshake.</summary>
    public ISrtpKeySchedule KeySchedule { get; init; } = new WebRtcSrtpKeySchedule();

    /// <summary>Gets the completed handshake, or null before it completes.</summary>
    public SecureHandshakeResult? Result
    {
        get
        {
            lock (gate)
            {
                return result;
            }
        }
    }

    /// <inheritdoc />
    /// <exception cref="AudioCallException">With <see cref="AudioCallFailure.DtlsFailed"/>: the handshake, the fingerprint check, or key derivation failed.</exception>
    public async ValueTask<IPacketProtectorFactory> EstablishAsync(IDatagramPath keyingPath, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(keyingPath);
        ArgumentNullException.ThrowIfNull(Handshake);
        ArgumentNullException.ThrowIfNull(Certificate?.Certificate, nameof(Certificate));
        ArgumentNullException.ThrowIfNull(Options);

        SecureHandshakeResult handshake;
        try
        {
            handshake = await Handshake.HandshakeAsync(keyingPath, Certificate, Options, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new AudioCallException(AudioCallFailure.DtlsFailed, "The DTLS-SRTP handshake failed: " + ex.Message);
        }

        if (!Verifier.Verify(handshake.PeerProof, ExpectedPeerIdentity).IsVerified)
        {
            throw new AudioCallException(AudioCallFailure.DtlsFailed, "The peer's certificate does not match the fingerprint in its description.");
        }

        IPacketProtectorFactory protectors;
        try
        {
            SrtpProtectionMaterial material = KeySchedule.Derive(handshake);
            protectors = new AesCmSha1SrtpPacketProtectorFactoryBuilder().Create(material, new SrtpPacketProtectionOptions());
        }
        catch (Exception ex)
        {
            throw new AudioCallException(AudioCallFailure.DtlsFailed, "The SRTP keys could not be derived: " + ex.Message);
        }

        lock (gate)
        {
            result = handshake;
        }

        return protectors;
    }
}

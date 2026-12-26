#nullable enable

using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using HPD.Media.Rtp;
using HPD.Media.RtpTransport;
using HPD.Media.Rtp.Audio.Sdp;
using HPD.Media.Sdp;
using HPD.Media.Tests.Shared;
using HPD.Media.Transport;
using HPD.Media.WebRTC;

namespace HPD.Media.WebRTC.Tests.AotSmoke;

/// <summary>
/// The bundled peer connection with this package alone: two connections negotiate three transceivers, connect over ICE
/// (directly, and relay-only through TURN over TCP and TLS), and route each m-line's RTP to its stream. DTLS and SRTP come
/// from stand-ins (the real providers live in other packages): the handshake presents the peer's certificate, so the
/// fingerprint check runs, and packets pass unprotected.
/// </summary>
public sealed class WebRtcPeerConnectionSmokeTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task ThreeTransceivers_RouteEachMLinesRtpToItsStream()
    {
        await RunAsync(iceServer: null);
    }

    [Theory]
    [InlineData("tcp")]
    [InlineData("tls")]
    public async Task RelayOnlyThroughTurnOverTcpAndTls_ConnectsAndCarriesRtp(string transport)
    {
        await using var turn = new RelayingTurnServer(streams: true);
        await RunAsync(transport == "tcp" ? turn.TcpOptions : turn.TlsOptions);
        Assert.All(turn.PeerSources, source => Assert.Contains(source, turn.RelayedEndPoints));
    }

    private static async Task RunAsync(IceServerOptions? iceServer)
    {
        using X509Certificate2 offererCertificate = Certificate("CN=offerer");
        using X509Certificate2 answererCertificate = Certificate("CN=answerer");
        await using WebRtcPeerConnection offerer = WebRtcPeerConnection.Create(Options(offererCertificate, answererCertificate, iceServer));
        await using WebRtcPeerConnection answerer = WebRtcPeerConnection.Create(Options(answererCertificate, offererCertificate, iceServer));
        WebRtcTransceiver[] local = [AddAudio(offerer), AddAudio(offerer), AddAudio(offerer)];
        await Task.WhenAll(offerer.WaitForGatheringCompleteAsync(), answerer.WaitForGatheringCompleteAsync()).WaitAsync(Timeout);

        WebRtcLocalOffer offer = await offerer.CreateOfferAsync();
        if (iceServer is not null)
        {
            Assert.DoesNotContain("typ host", offer.Description.Sdp, StringComparison.Ordinal);
            Assert.Contains("typ relay", offer.Description.Sdp, StringComparison.Ordinal);
        }

        WebRtcRemoteOfferResult remote = await answerer.SetRemoteOfferAsync(offer.Description.Sdp);
        Assert.Equal(3, remote.Added.Count);
        foreach (WebRtcTransceiver added in remote.Added)
        {
            added.Direction = SdpMediaDirection.SendRecv;
        }

        WebRtcSessionDescription answer = await answerer.CreateAnswerAsync();
        Assert.Equal(WebRtcSessionStatus.Success, await offerer.SetRemoteAnswerAsync(answer.Sdp, offer.OfferId));
        await Task.WhenAll(offerer.WaitForConnectedAsync(), answerer.WaitForConnectedAsync()).WaitAsync(Timeout);

        for (int i = 0; i < 3; i++)
        {
            local[i].Sender.Send(0, Payload((uint)(i + 1) * 160, (byte)(i + 1), new RtpAudioLevel((byte)(10 + i), voice: true)));
        }

        for (int i = 0; i < 3; i++)
        {
            using RtpIncomingPacket packet = await ReceiveAsync(remote.Added[i].Receiver);
            Assert.Equal(local[i].Sender.CurrentEncoding(0).Ssrc.GetValueOrDefault(), packet.Header.Ssrc);
            Assert.Equal(0, packet.Header.PayloadType);
            Assert.Equal((uint)(i + 1) * 160, packet.Header.Timestamp);
            Assert.Equal(new byte[160].Select(_ => (byte)(i + 1)), packet.Payload.ToArray());
            Assert.Equal(new RtpAudioLevel((byte)(10 + i), voice: true), packet.Extensions.AudioLevel);
        }
    }

    private static WebRtcTransceiver AddAudio(WebRtcPeerConnection connection) =>
        connection.AddTransceiver(new WebRtcTransceiverInit { Kind = RtpMediaKind.Audio });

    private static RtpOutgoingPayload Payload(uint timestamp, byte fill, RtpAudioLevel level) => new()
    {
        Payload = Enumerable.Repeat(fill, 160).ToArray(),
        Timestamp = timestamp,
        Extensions = new RtpExtensionValues { AudioLevel = level }
    };

    internal static WebRtcPeerConnectionOptions Options(X509Certificate2 own, X509Certificate2 peer, IceServerOptions? iceServer) => new()
    {
        Dtls = role => new PresentingHandshake(role, peer.RawData),
        Srtp = new PlainProtectors(),
        Certificate = own,
        FormatRules = AudioSdpFormatRules.Default,
        Codecs = new RtpCodecCapabilities
        {
            Audio = [new RtpCodecCapability { Kind = RtpMediaKind.Audio, MimeType = "audio/PCMU", ClockRate = 8000 }]
        },
        BindAddress = IPAddress.Loopback,
        IceServers = iceServer is null ? ReadOnlyMemory<IceServerOptions>.Empty : new[] { iceServer },
        IcePolicy = iceServer is null ? IceGatheringPolicy.All : IceGatheringPolicy.RelayOnly
    };

    internal static X509Certificate2 Certificate(string subject)
    {
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return new CertificateRequest(subject, key, HashAlgorithmName.SHA256).CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
    }

    private static async Task<RtpIncomingPacket> ReceiveAsync(RtpReceiver receiver)
    {
        using var timeout = new CancellationTokenSource(Timeout);
        RtpIncomingPacket? packet = await receiver.ReadAsync(timeout.Token);
        Assert.NotNull(packet);
        return packet.Value;
    }

    /// <summary>A handshake stand-in that completes at once and presents the peer's certificate.</summary>
    internal sealed class PresentingHandshake(DtlsRole role, byte[] peerCertificate) : ISecureHandshake
    {
        public ValueTask<SecureHandshakeResult> HandshakeAsync(IDatagramPath path, LocalCertificate localCertificate, SecureHandshakeOptions options, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new SecureHandshakeResult
            {
                PeerProof = new PeerProofMaterial { CertificateDer = peerCertificate },
                LocalRole = role,
                NegotiatedSrtpProfile = SrtpProtectionProfile.Aes128CmHmacSha1_80,
                KeyExporter = new ZeroExporter()
            });
    }

    internal sealed class ZeroExporter : IKeyExporter
    {
        public bool TryExport(string label, ReadOnlySpan<byte> context, Span<byte> destination)
        {
            destination.Clear();
            return true;
        }
    }

    /// <summary>SRTP stand-in: packets pass unchanged.</summary>
    internal sealed class PlainProtectors : IWebRtcPacketProtectorFactoryProvider, IPacketProtectorFactory, IPacketProtector
    {
        public int MaximumExpansionBytes => 0;

        public IPacketProtectorFactory Create(SrtpProtectionMaterial material, int replayWindowSize) => this;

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

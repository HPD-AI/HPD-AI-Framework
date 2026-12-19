#nullable enable

using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using HPD.Media.Rtp;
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
        WebRtcTransceiver[] local = [offerer.AddTransceiver(), offerer.AddTransceiver(), offerer.AddTransceiver()];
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
            await local[i].Stream.SendRtpAsync(Rtp(local[i].LocalSsrc, (ushort)(i + 1)), new RtpAudioLevel((byte)(10 + i), voice: true));
        }

        for (int i = 0; i < 3; i++)
        {
            byte[] packet = await ReceiveAsync(remote.Added[i].Stream);
            Assert.Equal(local[i].LocalSsrc, BinaryPrimitives.ReadUInt32BigEndian(packet.AsSpan(8, 4)));
            Assert.Equal(i + 1, BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(2, 2)));
            Assert.Equal(RtpPacketStatus.Success, RtpPacketReader.TryParse(packet, out RtpPacketView view));
            RtpHeaderExtensionEnumerator extensions = view.GetHeaderExtensions();
            bool level = false;
            while (extensions.MoveNext())
            {
                if (extensions.Current.Id == WebRtcHeaderExtensions.OfferedAudioLevelId)
                {
                    Assert.Equal(0x80 | (10 + i), extensions.Current.Data[0]);
                    level = true;
                }
            }

            Assert.True(level, "The audio level extension is missing.");
        }
    }

    private static WebRtcPeerConnectionOptions Options(X509Certificate2 own, X509Certificate2 peer, IceServerOptions? iceServer) => new()
    {
        Dtls = role => new PresentingHandshake(role, peer.RawData),
        Srtp = new PlainProtectors(),
        Certificate = own,
        FormatRules = AudioSdpFormatRules.Default,
        Audio = new SdpMediaOfferOptions
        {
            Kind = SdpMediaKind.Audio,
            Formats = new[]
            {
                new SdpMediaFormat { RtpMap = new SdpRtpMap { PayloadType = 0, EncodingName = "PCMU", ClockRate = 8000 } }
            }
        },
        BindAddress = IPAddress.Loopback,
        IceServers = iceServer is null ? ReadOnlyMemory<IceServerOptions>.Empty : new[] { iceServer },
        IcePolicy = iceServer is null ? IceGatheringPolicy.All : IceGatheringPolicy.RelayOnly
    };

    private static X509Certificate2 Certificate(string subject)
    {
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return new CertificateRequest(subject, key, HashAlgorithmName.SHA256).CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
    }

    private static byte[] Rtp(uint ssrc, ushort sequence)
    {
        byte[] packet = new byte[12 + 160];
        Assert.Equal(RtpPacketStatus.Success, RtpPacketWriter.TryWrite(
            new RtpHeader { PayloadType = 0, SequenceNumber = sequence, Timestamp = sequence * 160u, Ssrc = ssrc },
            ReadOnlySpan<uint>.Empty,
            new byte[160],
            ReadOnlySpan<byte>.Empty,
            packet,
            out _));
        return packet;
    }

    private static async Task<byte[]> ReceiveAsync(WebRtcMediaStream stream)
    {
        byte[] buffer = new byte[2048];
        using var timeout = new CancellationTokenSource(Timeout);
        while (true)
        {
            DatagramReceiveResult result = await stream.ReceiveAsync(buffer, timeout.Token);
            Assert.True(result.HasDatagram);
            if ((buffer[1] & 0x7F) is not (>= 64 and <= 95))
            {
                return buffer[..result.BytesWritten];
            }
        }
    }

    /// <summary>A handshake stand-in that completes at once and presents the peer's certificate.</summary>
    private sealed class PresentingHandshake(DtlsRole role, byte[] peerCertificate) : ISecureHandshake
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

    private sealed class ZeroExporter : IKeyExporter
    {
        public bool TryExport(string label, ReadOnlySpan<byte> context, Span<byte> destination)
        {
            destination.Clear();
            return true;
        }
    }

    /// <summary>SRTP stand-in: packets pass unchanged.</summary>
    private sealed class PlainProtectors : IWebRtcPacketProtectorFactoryProvider, IPacketProtectorFactory, IPacketProtector
    {
        public int MaximumExpansionBytes => 0;

        public IPacketProtectorFactory Create(SrtpProtectionMaterial material) => this;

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

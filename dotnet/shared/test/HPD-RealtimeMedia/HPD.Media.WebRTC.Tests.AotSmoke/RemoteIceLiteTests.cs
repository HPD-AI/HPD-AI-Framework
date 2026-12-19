#nullable enable

using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using HPD.Media.Rtp.Audio.Sdp;
using HPD.Media.Sdp;
using HPD.Media.Stun;
using HPD.Media.Tests.Shared;
using HPD.Media.Transport;
using HPD.Media.WebRTC;

namespace HPD.Media.WebRTC.Tests.AotSmoke;

/// <summary>
/// A full agent facing an ICE-lite peer (RFC 8445 sections 6.1.1 and 8.1): it is controlling whatever its offer/answer
/// role, nominates with regular nomination, and makes pairs valid from its own checks, since a lite peer sends none.
/// </summary>
public sealed class RemoteIceLiteTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task ControlledByOfferAnswer_ButFacingALitePeer_TheFullAgentControlsAndConnects()
    {
        // The answerer of an offer is normally controlled; a lite peer never nominates, so it must control.
        await using var full = new PublicHostFullIceDatagramPathFactory(Options(IceRole.Controlled, IceMode.PublicHostFull));
        await using var lite = new IceLiteDatagramPathFactory(Options(IceRole.Controlled, IceMode.IceLite));
        IceCandidate liteCandidate = await ReadLocalCandidateAsync(lite);
        _ = await ReadLocalCandidateAsync(full);
        await full.SetRemoteCredentialsAsync(lite.LocalCredentials);
        await full.SetRemoteIceLiteAsync(true);
        await lite.SetRemoteCredentialsAsync(full.LocalCredentials);
        await full.AddRemoteCandidateAsync(liteCandidate);

        IDatagramPath[] paths = await Task.WhenAll(full.ConnectAsync().AsTask(), lite.ConnectAsync().AsTask()).WaitAsync(TestTimeout);
        await using (paths[0])
        await using (paths[1])
        {
            Assert.Equal(liteCandidate.EndPoint, paths[0].RemoteEndPoint);
            await AssertDatagramFlowsAsync(paths[0], paths[1], [0x80, 0x60, 0x00, 0x01]);
            await AssertDatagramFlowsAsync(paths[1], paths[0], [0x80, 0x60, 0x00, 0x02]);
        }
    }

    [Fact]
    public async Task WithoutKnowingThePeerIsLite_TwoControlledAgentsNeverConnect()
    {
        IceDatagramPathOptions shortTimeouts = Options(IceRole.Controlled, IceMode.PublicHostFull, failedAfter: TimeSpan.FromSeconds(2));
        await using var full = new PublicHostFullIceDatagramPathFactory(shortTimeouts);
        await using var lite = new IceLiteDatagramPathFactory(Options(IceRole.Controlled, IceMode.IceLite, failedAfter: TimeSpan.FromSeconds(2)));
        IceCandidate liteCandidate = await ReadLocalCandidateAsync(lite);
        await full.SetRemoteCredentialsAsync(lite.LocalCredentials);
        await lite.SetRemoteCredentialsAsync(full.LocalCredentials);
        await full.AddRemoteCandidateAsync(liteCandidate);

        await Assert.ThrowsAsync<InvalidOperationException>(() => full.ConnectAsync().AsTask().WaitAsync(TestTimeout));
    }

    [Fact]
    public async Task AgainstASimulatedLitePeer_ChecksAreOursAloneAndNominationIsRegular()
    {
        using Socket peerSocket = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        peerSocket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var peerCredentials = new IceCredentials { UsernameFragment = "litepeer", Password = "lite-peer-password-0123" };
        await using var full = new PublicHostFullIceDatagramPathFactory(Options(IceRole.Controlled, IceMode.PublicHostFull));
        await full.SetRemoteCredentialsAsync(peerCredentials);
        await full.SetRemoteIceLiteAsync(true);
        await full.AddRemoteCandidateAsync(new IceCandidate
        {
            Foundation = "1",
            ComponentId = 1,
            Transport = "UDP",
            Priority = 2_130_706_431,
            EndPoint = (IPEndPoint)peerSocket.LocalEndPoint!,
            CandidateType = IceCandidateType.Host
        });

        await using var peer = new SimulatedLitePeer(peerSocket, peerCredentials, full.LocalCredentials);
        IDatagramPath path = await full.ConnectAsync().AsTask().WaitAsync(TestTimeout);
        await using (path)
        {
            Assert.Equal(peerSocket.LocalEndPoint, path.RemoteEndPoint);
        }

        StunRequest[] requests = peer.Requests;
        Assert.NotEmpty(requests);

        // Every check claims the controlling role; the first is an ordinary check, and nomination repeats a check
        // that already succeeded with USE-CANDIDATE (regular nomination, RFC 8445 section 8.1.1).
        Assert.All(requests, request => Assert.NotNull(request.IceControlling));
        Assert.All(requests, request => Assert.Null(request.IceControlled));
        Assert.False(requests[0].UseCandidate);
        Assert.Contains(requests, request => request.UseCandidate);
    }

    [Fact]
    public async Task BothAgentsLite_IsRefused()
    {
        await using var lite = new IceLiteDatagramPathFactory(Options(IceRole.Controlled, IceMode.IceLite));

        await Assert.ThrowsAsync<InvalidOperationException>(() => lite.SetRemoteIceLiteAsync(true).AsTask());
        await lite.SetRemoteIceLiteAsync(false);
    }

    [Fact]
    public void Description_WithIceLite_IsParsedAsLite_AndTheGenerationCarriesIt()
    {
        var state = new WebRtcSessionState(new WebRtcSessionStateOptions { SdpParser = new SdpParser() });
        var offer = new WebRtcSessionDescription { Type = WebRtcSessionDescriptionType.Offer, Sdp = AudioSdp(iceLite: true) };

        Assert.Equal(WebRtcSessionStatus.Success, state.ApplyRemoteOffer(offer, null, out WebRtcParsedSessionDescription parsed));
        Assert.True(parsed.IceLite);
        Assert.True(WebRtcSessionDescriptionBuilder.TryCreateAnswer(parsed, DescriptionOptions(), new SdpWriter(), out WebRtcSessionDescription answer, out _));
        Assert.Equal(WebRtcSessionStatus.Success, state.ApplyLocalAnswer(answer, out WebRtcMediaGeneration? generation));
        Assert.True(generation!.RemoteIceLite);

        Assert.True(WebRtcSdpNegotiation.TryParse(
            new WebRtcSessionDescription { Type = WebRtcSessionDescriptionType.Offer, Sdp = AudioSdp(iceLite: false) },
            new SdpParser(),
            out WebRtcParsedSessionDescription full,
            out _));
        Assert.False(full.IceLite);
    }

    private static IceDatagramPathOptions Options(IceRole role, IceMode mode, TimeSpan? failedAfter = null) => new()
    {
        Mode = mode,
        BindEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
        Role = role,
        DegradedTimeout = (failedAfter ?? TimeSpan.FromSeconds(16)) / 2,
        FailedTimeout = failedAfter ?? TimeSpan.FromSeconds(16)
    };

    private static async Task<IceCandidate> ReadLocalCandidateAsync(IIceDatagramPathFactory factory)
    {
        using var timeout = new CancellationTokenSource(TestTimeout);
        IceCandidate? found = null;
        while (await factory.ReadCandidateEventAsync(timeout.Token) is { } candidateEvent &&
            candidateEvent.Kind != IceCandidateEventKind.LocalCandidateGatheringComplete)
        {
            if (candidateEvent.Kind == IceCandidateEventKind.LocalCandidateDiscovered)
            {
                found = candidateEvent.Candidate;
            }
        }

        return found ?? throw new InvalidOperationException("No local candidate.");
    }

    private static async Task AssertDatagramFlowsAsync(IDatagramPath sender, IDatagramPath receiver, byte[] payload)
    {
        byte[] buffer = new byte[1500];
        ValueTask<DatagramReceiveResult> pending = receiver.ReceiveAsync(buffer);
        await sender.SendAsync(payload);
        DatagramReceiveResult received = await pending.AsTask().WaitAsync(TestTimeout);
        Assert.True(received.HasDatagram);
        Assert.Equal(payload, buffer.AsSpan(0, received.BytesWritten).ToArray());
    }

    private static string AudioSdp(bool iceLite) => $"""
v=0
o=- 1 1 IN IP4 127.0.0.1
s=-
t=0 0
{(iceLite ? "a=ice-lite\r\n" : string.Empty)}a=group:BUNDLE 0
a=ice-ufrag:remoteUfrag1
a=ice-pwd:remotePassword1
a=fingerprint:sha-256 01:23:45:67:89:AB:CD:EF
m=audio 9 UDP/TLS/RTP/SAVPF 111 0
c=IN IP4 0.0.0.0
a=mid:0
a=sendrecv
a=rtcp-mux
a=rtpmap:111 opus/48000/2
a=rtpmap:0 PCMU/8000
a=setup:actpass

""".ReplaceLineEndings("\r\n");

    private static WebRtcDescriptionOptions DescriptionOptions()
    {
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=HPD Lite Test", key, HashAlgorithmName.SHA256);
        return new WebRtcDescriptionOptions
        {
            LocalIceCredentials = new IceCredentials { UsernameFragment = "localUfrag1", Password = "localPassword1" },
            LocalCertificate = new LocalCertificate
            {
                Certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1))
            },
            FormatRules = AudioSdpFormatRules.Default,
            Audio = new SdpMediaOfferOptions
            {
                Kind = SdpMediaKind.Audio,
                Formats = new[]
                {
                    new SdpMediaFormat { RtpMap = new SdpRtpMap { PayloadType = 111, EncodingName = "opus", ClockRate = 48000, ChannelCount = 2 } },
                    new SdpMediaFormat { RtpMap = new SdpRtpMap { PayloadType = 0, EncodingName = "PCMU", ClockRate = 8000 } }
                }
            }
        };
    }

    private sealed record StunRequest(bool UseCandidate, ulong? IceControlling, ulong? IceControlled);

    /// <summary>
    /// An ICE-lite peer over a raw socket: it answers authenticated checks and never sends one of its own, like a lite
    /// media server.
    /// </summary>
    private sealed class SimulatedLitePeer : IAsyncDisposable
    {
        private readonly Socket socket;
        private readonly byte[] localKey;
        private readonly string expectedUsername;
        private readonly ConcurrentQueue<StunRequest> requests = new();
        private readonly CancellationTokenSource stop = new();
        private readonly Task loop;

        public SimulatedLitePeer(Socket socket, IceCredentials local, IceCredentials remote)
        {
            this.socket = socket;
            localKey = IceStunMessage.CreateShortTermKey(local.Password);
            expectedUsername = local.UsernameFragment + ":" + remote.UsernameFragment;
            loop = Task.Run(() => RunAsync(stop.Token));
        }

        public StunRequest[] Requests => [.. requests];

        public async ValueTask DisposeAsync()
        {
            await stop.CancelAsync();
            try
            {
                await loop;
            }
            catch (OperationCanceledException)
            {
            }
        }

        private async Task RunAsync(CancellationToken cancellationToken)
        {
            byte[] buffer = new byte[2048];
            byte[] response = new byte[IceStunMessage.MaxMessageLength];
            while (!cancellationToken.IsCancellationRequested)
            {
                SocketReceiveFromResult result = await socket.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), cancellationToken);
                ReadOnlySpan<byte> packet = buffer.AsSpan(0, result.ReceivedBytes);
                if (!IceStunMessage.TryParse(packet, out IceStunMessageView message) ||
                    message.Class != StunMessageClass.Request ||
                    message.Username != expectedUsername ||
                    !IceStunMessage.VerifyIntegrity(packet, message, localKey))
                {
                    continue;
                }

                requests.Enqueue(new StunRequest(message.UseCandidate, message.IceControlling, message.IceControlled));
                var source = (IPEndPoint)result.RemoteEndPoint;
                if (IceStunMessage.TryWriteBindingSuccessResponse(response, message.TransactionId, source, localKey, out int length))
                {
                    await socket.SendToAsync(response.AsMemory(0, length), SocketFlags.None, source, cancellationToken);
                }
            }
        }
    }
}

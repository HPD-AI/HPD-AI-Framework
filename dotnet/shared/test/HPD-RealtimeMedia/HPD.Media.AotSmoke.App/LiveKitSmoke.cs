#nullable enable

using System.Buffers.Text;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HPD.Media.Dtls.BouncyCastle;
using HPD.Media.LiveKit;
using HPD.Media.LiveKit.Protocol;
using HPD.Media.LiveKit.Signal;
using HPD.Media.LiveKit.Tests.Fakes;
using HPD.Media.Rtp.Audio.Sdp;
using HPD.Media.Sdp;
using HPD.Media.Srtp;
using HPD.Media.Transport;
using HPD.Media.WebRTC;

/// <summary>
/// The LiveKit block of the AOT smoke app: an access token minted and checked like the server does, a protobuf round
/// trip of the signal messages, the signal client against an in-process server (join request, keepalive, framing), and a
/// room connection that joins, offers, and leaves.
/// </summary>
internal static class LiveKitSmoke
{
    public static void Run() => RunAsync().GetAwaiter().GetResult();

    private static async Task RunAsync()
    {
        SmokeToken();
        SmokeProtobufRoundTrip();
        await SmokeSignalClientAsync();
        await SmokeRoomConnectionAsync();
    }

    private static void SmokeToken()
    {
        const string secret = "smoke-secret-of-thirty-two-characters!";
        string token = LiveKitAccessToken.Create(new LiveKitApiCredentials("APIsmoke", secret), new LiveKitTokenOptions
        {
            Identity = LiveKitAccessToken.CreateIdentity("hpd-agent"),
            Kind = LiveKitParticipantKind.Agent,
            Attributes = new Dictionary<string, string> { ["lang"] = "en" },
            Video = new LiveKitVideoGrant { RoomJoin = true, Room = "smoke", CanPublish = true, CanSubscribe = true }
        });
        string[] parts = token.Split('.');
        byte[] expected = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]));
        Require(CryptographicOperations.FixedTimeEquals(expected, Base64Url.DecodeFromChars(parts[2])), "LiveKit token signature does not verify.");
        using JsonDocument claims = JsonDocument.Parse(Base64Url.DecodeFromChars(parts[1]));
        Require(claims.RootElement.GetProperty("iss").GetString() == "APIsmoke", "LiveKit token issuer is wrong.");
        Require(claims.RootElement.GetProperty("kind").GetString() == "agent", "LiveKit token kind is wrong.");
        Require(claims.RootElement.GetProperty("video").GetProperty("roomJoin").GetBoolean(), "LiveKit token has no room join grant.");
        Require(claims.RootElement.TryGetProperty("exp", out _) && claims.RootElement.TryGetProperty("nbf", out _), "LiveKit token lacks exp or nbf.");
    }

    private static void SmokeProtobufRoundTrip()
    {
        SignalResponse join = FakeRoom.JoinMessage(5, 15, FakeRoom.Participant("PA_b", "bob", tracks: FakeRoom.AudioTrack("TR_b")));
        SignalResponse parsed = SignalResponse.Parse(join.ToByteArray());
        Require(parsed.Join?.OtherParticipants.Single().Tracks.Single().Sid == "TR_b", "LiveKit protobuf round trip lost the track.");

        var request = new JoinRequest { ClientInfo = LiveKitJoinRequestEncoding.CreateClientInfo(), Metadata = new string('m', 5000) };
        JoinRequest decoded = LiveKitJoinRequestEncoding.Decode(LiveKitJoinRequestEncoding.Encode(request));
        Require(decoded.Metadata == request.Metadata && decoded.ClientInfo!.Sdk == ClientInfo.Types.SDK.Dotnet, "LiveKit gzip join request round trip failed.");
    }

    private static async Task SmokeSignalClientAsync()
    {
        await using var server = new FakeLiveKitServer();
        Task<LiveKitSignalClient> connecting = LiveKitSignalClient.ConnectAsync(
            new LiveKitSignalOptions { Url = server.Url, Token = "smoke.token.value" },
            new JoinRequest { ClientInfo = LiveKitJoinRequestEncoding.CreateClientInfo() },
            CancellationToken.None);
        FakeSignalSession session = await server.AcceptAsync();
        await session.SendAsync(FakeRoom.JoinMessage(pingInterval: 1, pingTimeout: 5));
        await using LiveKitSignalClient client = await connecting;
        Require(session.Request.Header("authorization") == "Bearer smoke.token.value", "LiveKit signal client sent no bearer token.");

        Require(await client.SendAsync(new SignalRequest { Mute = new MuteTrackRequest { Sid = "TR_x", Muted = true } }), "LiveKit signal send failed.");
        Require((await session.NextAsync(SignalRequest.MessageOneofCase.Mute)).Mute!.Sid == "TR_x", "LiveKit signal request did not arrive.");
        await session.SendAsync(new SignalResponse { RoomUpdate = new RoomUpdate { Room = new Room { Metadata = "smoke" } } });
        SignalResponse update = await client.Responses.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Require(update.RoomUpdate?.Room?.Metadata == "smoke", "LiveKit signal response did not arrive.");

        var started = System.Diagnostics.Stopwatch.StartNew();
        while (client.RoundTripTime is null && started.Elapsed < TimeSpan.FromSeconds(5))
        {
            await Task.Delay(50);
        }

        Require(client.RoundTripTime is not null, "LiveKit keepalive measured no round trip.");
        await client.CloseAsync();
        Require(client.Closure?.Reason == LiveKitSignalCloseReason.ClientClosed, "LiveKit signal close failed.");
    }

    private static async Task SmokeRoomConnectionAsync()
    {
        await using var server = new FakeLiveKitServer();
        Task<LiveKitRoomConnection> connecting = LiveKitRoomConnection.ConnectAsync(new LiveKitRoomOptions
        {
            Url = server.Url,
            Token = "smoke.token.value",
            PeerConnection = new WebRtcPeerConnectionOptions
            {
                Dtls = BouncyCastleDtlsSrtpHandshake.ForCalls(),
                Srtp = new SmokeSrtp(),
                FormatRules = AudioSdpFormatRules.Default,
                Audio = new SdpMediaOfferOptions
                {
                    Kind = SdpMediaKind.Audio,
                    Formats = new[]
                    {
                        new SdpMediaFormat { RtpMap = new SdpRtpMap { PayloadType = 111, EncodingName = "opus", ClockRate = 48000, ChannelCount = 2 } }
                    }
                },
                BindAddress = IPAddress.Loopback
            },
            SubscribeAudio = _ => true,

            // Without data the first offer is one receive-only audio m-line (LiveKitDataSmoke covers data).
            Data = false
        });
        FakeSignalSession session = await server.AcceptAsync();
        await session.SendAsync(FakeRoom.JoinMessage(0, 0, FakeRoom.Participant("PA_b", "bob", tracks: FakeRoom.AudioTrack("TR_b"))));
        await using LiveKitRoomConnection room = await connecting;
        Require(room.Participants.Single().Identity == "bob", "LiveKit room did not report the participant present at join.");
        Require((await session.NextAsync(SignalRequest.MessageOneofCase.Subscription)).Subscription!.TrackSids.Single() == "TR_b", "LiveKit room did not subscribe.");
        Require((await session.NextAsync(SignalRequest.MessageOneofCase.Offer)).Offer!.Sdp.Contains("a=recvonly", StringComparison.Ordinal), "LiveKit room sent no offer.");
        await room.LeaveAsync();
        Require((await session.NextAsync(SignalRequest.MessageOneofCase.Leave)).Leave!.Reason == DisconnectReason.ClientInitiated, "LiveKit room sent no leave.");
        Require(room.Disconnect?.Kind == LiveKitRoomDisconnectKind.Left, "LiveKit room did not end as left.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private sealed class SmokeSrtp : IWebRtcPacketProtectorFactoryProvider
    {
        public IPacketProtectorFactory Create(SrtpProtectionMaterial material) =>
            new SrtpPacketProtectorFactoryBuilder().Create(material, new SrtpPacketProtectionOptions());
    }
}

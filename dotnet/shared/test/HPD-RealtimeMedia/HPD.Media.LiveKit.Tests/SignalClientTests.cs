#nullable enable

using System.Net.WebSockets;
using HPD.Media.LiveKit.Protocol;
using HPD.Media.LiveKit.Signal;
using HPD.Media.LiveKit.Tests.Fakes;

namespace HPD.Media.LiveKit.Tests;

/// <summary>
/// The signal connection (design T-S9 section 6.2) against an in-process server: the join request's encoding and
/// headers, the validate-endpoint diagnosis, the first message, the keepalive, binary-only framing, and the size limit.
/// </summary>
public sealed class SignalClientTests
{
    private const string Token = "header.payload.signature";

    [Fact]
    public void JoinRequest_IsBase64UrlWithPadding_AndUncompressedUpTo4KiB()
    {
        JoinRequest request = SmallRequest();
        string encoded = LiveKitJoinRequestEncoding.Encode(request);

        Assert.DoesNotContain('+', encoded);
        Assert.DoesNotContain('/', encoded);
        Assert.Equal(0, encoded.Length % 4);
        byte[] wrappedBytes = Convert.FromBase64String(encoded.Replace('-', '+').Replace('_', '/'));
        WrappedJoinRequest wrapped = WrappedJoinRequest.Parse(wrappedBytes);
        Assert.Equal(WrappedJoinRequest.Types.Compression.None, wrapped.Compression);
        Assert.Equal(request.ToByteArray(), wrapped.JoinRequest.ToArray());
        Assert.Equal(request.ToByteArray(), LiveKitJoinRequestEncoding.Decode(encoded).ToByteArray());
    }

    [Fact]
    public void JoinRequest_Padding_IsKept_WhenTheLengthNeedsIt()
    {
        // Metadata lengths 0..2 cover every base64 remainder, so padding appears at least once and is never stripped.
        bool padded = false;
        for (int extra = 0; extra < 3; extra++)
        {
            JoinRequest request = SmallRequest();
            request.Metadata = new string('m', extra + 1);
            string encoded = LiveKitJoinRequestEncoding.Encode(request);
            Assert.Equal(0, encoded.Length % 4);
            padded |= encoded.EndsWith('=');
        }

        Assert.True(padded);
    }

    [Fact]
    public void JoinRequest_Above4KiB_IsGzipped_AndDecodesAsTheServerDoes()
    {
        JoinRequest request = SmallRequest();
        for (int i = 0; i < 200; i++)
        {
            request.ParticipantAttributes[$"attribute-{i:D3}"] = new string((char)('a' + (i % 26)), 40);
        }

        Assert.True(request.CalculateSize() > LiveKitJoinRequestEncoding.CompressionThreshold);
        string encoded = LiveKitJoinRequestEncoding.Encode(request);
        WrappedJoinRequest wrapped = WrappedJoinRequest.Parse(Convert.FromBase64String(encoded.Replace('-', '+').Replace('_', '/')));
        Assert.Equal(WrappedJoinRequest.Types.Compression.Gzip, wrapped.Compression);
        Assert.Equal(0x1F, wrapped.JoinRequest.Span[0]);
        Assert.Equal(0x8B, wrapped.JoinRequest.Span[1]);
        Assert.True(wrapped.JoinRequest.Length < request.CalculateSize());
        JoinRequest decoded = LiveKitJoinRequestEncoding.Decode(encoded);
        Assert.Equal(request.ToByteArray(), decoded.ToByteArray());
    }

    [Fact]
    public void ClientInfo_ClaimsDotnetProtocol18()
    {
        ClientInfo info = LiveKitJoinRequestEncoding.CreateClientInfo();
        Assert.Equal(ClientInfo.Types.SDK.Dotnet, info.Sdk);
        Assert.Equal(15, (int)info.Sdk);
        Assert.Equal(18, info.Protocol);
        Assert.Equal(0, info.ClientProtocol);
        Assert.False(string.IsNullOrEmpty(info.Version));
        Assert.DoesNotContain('+', info.Version);
        Assert.False(string.IsNullOrEmpty(info.Os));
        Assert.False(string.IsNullOrEmpty(info.OsVersion));
    }

    [Theory]
    [InlineData("wss://lk.example.test", "wss://lk.example.test/rtc/v1", "https://lk.example.test/rtc/v1/validate")]
    [InlineData("https://lk.example.test/", "wss://lk.example.test/rtc/v1", "https://lk.example.test/rtc/v1/validate")]
    [InlineData("http://127.0.0.1:7880", "ws://127.0.0.1:7880/rtc/v1", "http://127.0.0.1:7880/rtc/v1/validate")]
    [InlineData("ws://host:7880/prefix", "ws://host:7880/prefix/rtc/v1", "http://host:7880/prefix/rtc/v1/validate")]
    public void Urls_MapSchemesAndKeepPathPrefixes(string url, string signal, string validate)
    {
        Uri signalUri = LiveKitSignalClient.CreateSignalUri(new Uri(url), "AB==");
        Uri validateUri = LiveKitSignalClient.CreateValidateUri(new Uri(url), "AB==");
        Assert.Equal(signal, signalUri.GetLeftPart(UriPartial.Path));
        Assert.Equal(validate, validateUri.GetLeftPart(UriPartial.Path));
        Assert.Equal("?join_request=AB%3D%3D", signalUri.Query);
    }

    [Fact]
    public async Task Connect_SendsBearerTokenAndJoinRequest_InTheQueryOfRtcV1()
    {
        await using var server = new FakeLiveKitServer();
        Task<LiveKitSignalClient> connecting = LiveKitSignalClient.ConnectAsync(Options(server), SmallRequest(), CancellationToken.None);
        FakeSignalSession session = await server.AcceptAsync();
        await session.SendAsync(FakeRoom.JoinMessage());
        await using LiveKitSignalClient client = await connecting;

        Assert.Equal("Bearer " + Token, session.Request.Header("authorization"));
        Assert.Equal("/rtc/v1", session.Request.Path);
        Assert.DoesNotContain(Token, session.Request.Query, StringComparison.Ordinal);
        Assert.Equal(ClientInfo.Types.SDK.Dotnet, session.Join.ClientInfo!.Sdk);
        Assert.Equal(18, session.Join.ClientInfo.Protocol);
        Assert.False(session.Join.ConnectionSettings!.AutoSubscribe);
        Assert.Equal("meta", session.Join.Metadata);
        Assert.Equal(FakeRoom.RoomSid, client.FirstResponse.Join!.Room!.Sid);
        Assert.Null(client.Closure);
    }

    [Theory]
    [InlineData(401, "invalid token", LiveKitJoinFailure.Unauthorized)]
    [InlineData(403, "permission denied", LiveKitJoinFailure.Unauthorized)]
    [InlineData(404, "requested room does not exist", LiveKitJoinFailure.RoomNotFound)]
    [InlineData(429, "rate limited", LiveKitJoinFailure.ServerLimit)]
    [InlineData(503, "limit exceeded", LiveKitJoinFailure.ServerLimit)]
    [InlineData(400, "cannot unmarshal join request", LiveKitJoinFailure.Refused)]
    [InlineData(500, "could not start session", LiveKitJoinFailure.Refused)]
    public async Task FailedUpgrade_IsDiagnosedByTheValidateEndpoint(int status, string reason, LiveKitJoinFailure expected)
    {
        await using var server = new FakeLiveKitServer
        {
            RejectUpgrade = _ => new FakeHttpReply(status, reason),
            Validate = _ => new FakeHttpReply(status, reason)
        };

        LiveKitJoinException failure = await Assert.ThrowsAsync<LiveKitJoinException>(
            () => LiveKitSignalClient.ConnectAsync(Options(server), SmallRequest(), CancellationToken.None));

        Assert.Equal(expected, failure.Failure);
        Assert.Equal(status, failure.StatusCode);
        Assert.Contains(reason, failure.Message, StringComparison.Ordinal);
        FakeHttpRequest validate = server.Requests.Single(r => r.Path == "/rtc/v1/validate");
        Assert.Equal("Bearer " + Token, validate.Header("authorization"));
        Assert.NotNull(validate.JoinRequestParameter);
        Assert.Equal(SmallRequest().ToByteArray(), validate.DecodeJoinRequest().ToByteArray());
    }

    [Fact]
    public async Task FailedUpgrade_WithSuccessfulValidation_UsesTheUpgradeStatus()
    {
        await using var server = new FakeLiveKitServer { RejectUpgrade = _ => new FakeHttpReply(503, "busy") };
        LiveKitJoinException failure = await Assert.ThrowsAsync<LiveKitJoinException>(
            () => LiveKitSignalClient.ConnectAsync(Options(server), SmallRequest(), CancellationToken.None));
        Assert.Equal(LiveKitJoinFailure.ServerLimit, failure.Failure);
    }

    [Fact]
    public async Task NoServer_IsUnreachable()
    {
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        int port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        LiveKitJoinException failure = await Assert.ThrowsAsync<LiveKitJoinException>(() => LiveKitSignalClient.ConnectAsync(
            new LiveKitSignalOptions { Url = new Uri($"ws://127.0.0.1:{port}"), Token = Token, ValidateTimeout = TimeSpan.FromSeconds(2) },
            SmallRequest(),
            CancellationToken.None));
        Assert.Equal(LiveKitJoinFailure.Unreachable, failure.Failure);
    }

    [Fact]
    public async Task NoFirstMessage_TimesOut_AsUnreachable()
    {
        await using var server = new FakeLiveKitServer();
        LiveKitSignalOptions options = Options(server) with { JoinTimeout = TimeSpan.FromMilliseconds(400) };
        Task<LiveKitSignalClient> connecting = LiveKitSignalClient.ConnectAsync(options, SmallRequest(), CancellationToken.None);
        FakeSignalSession session = await server.AcceptAsync();

        LiveKitJoinException failure = await Assert.ThrowsAsync<LiveKitJoinException>(() => connecting);
        Assert.Equal(LiveKitJoinFailure.Unreachable, failure.Failure);
        Assert.Contains("no join response", failure.Message, StringComparison.Ordinal);
        await session.Completion.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task LeaveAsTheFirstMessage_IsARefusedJoin()
    {
        await using var server = new FakeLiveKitServer();
        Task<LiveKitSignalClient> connecting = LiveKitSignalClient.ConnectAsync(Options(server), SmallRequest(), CancellationToken.None);
        FakeSignalSession session = await server.AcceptAsync();
        await session.SendAsync(new SignalResponse { Leave = new LeaveRequest { Reason = DisconnectReason.JoinFailure, Action = LeaveRequest.Types.Action.Disconnect } });

        LiveKitJoinException failure = await Assert.ThrowsAsync<LiveKitJoinException>(() => connecting);
        Assert.Equal(LiveKitJoinFailure.Refused, failure.Failure);
        Assert.Contains("JoinFailure", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnotherFirstMessage_IsARefusedJoin()
    {
        await using var server = new FakeLiveKitServer();
        Task<LiveKitSignalClient> connecting = LiveKitSignalClient.ConnectAsync(Options(server), SmallRequest(), CancellationToken.None);
        FakeSignalSession session = await server.AcceptAsync();
        await session.SendAsync(FakeRoom.Update(FakeRoom.Participant("PA_x", "x")));

        LiveKitJoinException failure = await Assert.ThrowsAsync<LiveKitJoinException>(() => connecting);
        Assert.Equal(LiveKitJoinFailure.Refused, failure.Failure);
    }

    [Fact]
    public async Task ClosedBeforeTheJoinResponse_IsARefusedJoin()
    {
        await using var server = new FakeLiveKitServer();
        Task<LiveKitSignalClient> connecting = LiveKitSignalClient.ConnectAsync(Options(server), SmallRequest(), CancellationToken.None);
        FakeSignalSession session = await server.AcceptAsync();
        await session.CloseAsync();

        LiveKitJoinException failure = await Assert.ThrowsAsync<LiveKitJoinException>(() => connecting);
        Assert.Equal(LiveKitJoinFailure.Refused, failure.Failure);
    }

    [Fact]
    public async Task Keepalive_PingsAtTheServerInterval_WithTheRoundTripTime()
    {
        await using var server = new FakeLiveKitServer();
        (LiveKitSignalClient client, FakeSignalSession session) = await ConnectAsync(server, pingInterval: 1, pingTimeout: 3);
        await using (client)
        {
            await WaitUntilAsync(() => session.Pings >= 3, TimeSpan.FromSeconds(6));
            Assert.Null(client.Closure);
            Assert.NotNull(client.RoundTripTime);
            Assert.True(session.LastPing!.Timestamp > 0);
            Assert.True(session.LastPing.Rtt > 0, "Pings after the first pong carry the round-trip time.");
        }
    }

    [Fact]
    public async Task Keepalive_WithoutPongs_ClosesAfterThePingTimeout()
    {
        await using var server = new FakeLiveKitServer { AnswerPings = false };
        (LiveKitSignalClient client, FakeSignalSession session) = await ConnectAsync(server, pingInterval: 1, pingTimeout: 2);
        await using (client)
        {
            var started = System.Diagnostics.Stopwatch.StartNew();
            LiveKitSignalClosure closure = await client.Completion.WaitAsync(TimeSpan.FromSeconds(6));
            Assert.Equal(LiveKitSignalCloseReason.PingTimeout, closure.Reason);
            Assert.InRange(started.Elapsed, TimeSpan.FromSeconds(1.5), TimeSpan.FromSeconds(4));
            Assert.True(session.Pings >= 1);
            await DrainAsync(client);
        }
    }

    [Fact]
    public async Task TextFrame_IsAProtocolError_AndClosesTheConnection()
    {
        await using var server = new FakeLiveKitServer();
        (LiveKitSignalClient client, FakeSignalSession session) = await ConnectAsync(server);
        await using (client)
        {
            await session.SendRawAsync("{\"roomUpdate\":{}}"u8.ToArray(), WebSocketMessageType.Text);
            LiveKitSignalClosure closure = await client.Completion.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(LiveKitSignalCloseReason.TextFrame, closure.Reason);
            Assert.True(closure.IsProtocolError);
            Assert.Empty(await DrainAsync(client));
            Assert.False(await client.SendAsync(new SignalRequest { Leave = new LeaveRequest() }));
        }
    }

    [Fact]
    public async Task MessageAboveTheLimit_ClosesTheConnection_AndOneAtTheLimitIsAccepted()
    {
        await using var server = new FakeLiveKitServer();
        LiveKitSignalOptions options = Options(server) with { MaxMessageBytes = 4096 };
        Task<LiveKitSignalClient> connecting = LiveKitSignalClient.ConnectAsync(options, SmallRequest(), CancellationToken.None);
        FakeSignalSession session = await server.AcceptAsync();
        await session.SendAsync(FakeRoom.JoinMessage());
        await using LiveKitSignalClient client = await connecting;

        SignalResponse atLimit = RoomUpdateOfSize(4096);
        Assert.Equal(4096, atLimit.CalculateSize());
        await session.SendAsync(atLimit);
        SignalResponse received = await client.Responses.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(atLimit.RoomUpdate!.Room!.Metadata, received.RoomUpdate!.Room!.Metadata);

        await session.SendAsync(RoomUpdateOfSize(4097));
        LiveKitSignalClosure closure = await client.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(LiveKitSignalCloseReason.MessageTooLarge, closure.Reason);
        Assert.Empty(await DrainAsync(client));
    }

    [Fact]
    public async Task MalformedMessage_ClosesTheConnection()
    {
        await using var server = new FakeLiveKitServer();
        (LiveKitSignalClient client, FakeSignalSession session) = await ConnectAsync(server);
        await using (client)
        {
            // Field 1 (join), length-delimited, claiming 100 bytes that are not there.
            await session.SendRawAsync([0x0A, 100, 1, 2], WebSocketMessageType.Binary);
            LiveKitSignalClosure closure = await client.Completion.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(LiveKitSignalCloseReason.MalformedMessage, closure.Reason);
        }
    }

    [Fact]
    public async Task Messages_ArriveInOrder_AndTheServerCloseEndsTheStream()
    {
        await using var server = new FakeLiveKitServer();
        (LiveKitSignalClient client, FakeSignalSession session) = await ConnectAsync(server);
        await using (client)
        {
            for (int i = 0; i < 50; i++)
            {
                await session.SendAsync(new SignalResponse { RoomUpdate = new RoomUpdate { Room = new Room { Metadata = i.ToString() } } });
            }

            await session.CloseAsync();
            List<SignalResponse> received = await DrainAsync(client);
            Assert.Equal(Enumerable.Range(0, 50).Select(i => i.ToString()), received.Select(r => r.RoomUpdate!.Room!.Metadata));
            Assert.Equal(LiveKitSignalCloseReason.ServerClosed, client.Closure!.Reason);
        }
    }

    [Fact]
    public async Task Requests_AreWrittenOneAtATime_InOrder()
    {
        await using var server = new FakeLiveKitServer();
        (LiveKitSignalClient client, FakeSignalSession session) = await ConnectAsync(server);
        await using (client)
        {
            await Task.WhenAll(Enumerable.Range(0, 40).Select(i => Task.Run(async () =>
                Assert.True(await client.SendAsync(new SignalRequest { Mute = new MuteTrackRequest { Sid = $"TR_{i}" } })))));
            var sids = new HashSet<string>();
            for (int i = 0; i < 40; i++)
            {
                sids.Add((await session.NextAsync(SignalRequest.MessageOneofCase.Mute)).Mute!.Sid);
            }

            Assert.Equal(40, sids.Count);
        }
    }

    [Fact]
    public async Task CloseAsync_PerformsTheCloseHandshake()
    {
        await using var server = new FakeLiveKitServer();
        (LiveKitSignalClient client, FakeSignalSession session) = await ConnectAsync(server);
        await using (client)
        {
            await client.CloseAsync();
            Assert.Equal(WebSocketCloseStatus.NormalClosure, await session.Completion.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(LiveKitSignalCloseReason.ClientClosed, client.Closure!.Reason);
        }
    }

    [Theory]
    [InlineData(401, LiveKitJoinFailure.Unauthorized)]
    [InlineData(403, LiveKitJoinFailure.Unauthorized)]
    [InlineData(404, LiveKitJoinFailure.RoomNotFound)]
    [InlineData(429, LiveKitJoinFailure.ServerLimit)]
    [InlineData(503, LiveKitJoinFailure.ServerLimit)]
    [InlineData(502, LiveKitJoinFailure.Unreachable)]
    [InlineData(400, LiveKitJoinFailure.Refused)]
    [InlineData(500, LiveKitJoinFailure.Refused)]
    public void Classify_MapsStatuses(int status, LiveKitJoinFailure expected) => Assert.Equal(expected, LiveKitSignalClient.Classify(status));

    internal static JoinRequest SmallRequest() => new()
    {
        ClientInfo = LiveKitJoinRequestEncoding.CreateClientInfo(),
        ConnectionSettings = new ConnectionSettings { AutoSubscribe = false },
        Metadata = "meta"
    };

    private static LiveKitSignalOptions Options(FakeLiveKitServer server) => new() { Url = server.Url, Token = Token };

    private static async Task<(LiveKitSignalClient, FakeSignalSession)> ConnectAsync(FakeLiveKitServer server, int pingInterval = 0, int pingTimeout = 0)
    {
        Task<LiveKitSignalClient> connecting = LiveKitSignalClient.ConnectAsync(Options(server), SmallRequest(), CancellationToken.None);
        FakeSignalSession session = await server.AcceptAsync();
        await session.SendAsync(FakeRoom.JoinMessage(pingInterval, pingTimeout));
        return (await connecting, session);
    }

    private static async Task<List<SignalResponse>> DrainAsync(LiveKitSignalClient client)
    {
        var all = new List<SignalResponse>();
        await foreach (SignalResponse response in client.Responses.ReadAllAsync().WithCancellation(new CancellationTokenSource(TimeSpan.FromSeconds(5)).Token))
        {
            all.Add(response);
        }

        return all;
    }

    private static SignalResponse RoomUpdateOfSize(int size)
    {
        for (int metadata = size; metadata > 0; metadata--)
        {
            var response = new SignalResponse { RoomUpdate = new RoomUpdate { Room = new Room { Metadata = new string('x', metadata) } } };
            if (response.CalculateSize() == size)
            {
                return response;
            }
        }

        throw new InvalidOperationException($"No room update of {size} bytes.");
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(started.Elapsed < timeout, "The condition did not hold in time.");
            await Task.Delay(20);
        }
    }
}

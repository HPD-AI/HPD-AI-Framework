#nullable enable

using System.Collections.Concurrent;
using System.Net;
using HPD.Media.LiveKit.Protocol;
using HPD.Media.LiveKit.Tests.Fakes;
using Microsoft.Extensions.Logging;

namespace HPD.Media.LiveKit.Tests;

/// <summary>
/// The server API client (design T-S9 section 6.6) against an in-process Twirp server: routes, protobuf bodies, the grants of
/// each method's admin token, error mapping, retries only where they are safe, the token cache, cancellation, timeouts, and
/// that tokens, the secret and payloads never reach the logs.
/// </summary>
public sealed class ServerClientTests : IDisposable
{
    private readonly FakeTwirpServer server = new();
    private readonly ServerLogs logs = new();

    public void Dispose() => server.Dispose();

    private LiveKitServerClient Client(Func<LiveKitServerOptions, LiveKitServerOptions>? configure = null, string url = "wss://livekit.example.com")
    {
        var options = new LiveKitServerOptions
        {
            Url = new Uri(url),
            ApiKey = FakeTwirpServer.ApiKey,
            ApiSecret = FakeTwirpServer.ApiSecret,
            HttpClient = server.Client,
            RetryDelay = TimeSpan.FromMilliseconds(1),
            LoggerFactory = logs
        };
        return new LiveKitServerClient(configure?.Invoke(options) ?? options);
    }

    [Fact]
    public async Task CreateRoom_PostsProtobufToTheTwirpRoute_WithARoomCreateToken()
    {
        using LiveKitServerClient client = Client();
        LiveKitRoomInfo room = await client.CreateRoomAsync(new LiveKitCreateRoom
        {
            Name = "support-42",
            EmptyTimeout = TimeSpan.FromMinutes(5),
            DepartureTimeout = TimeSpan.FromSeconds(20.2),
            MaxParticipants = 3,
            Metadata = "{\"a\":1}",
            MinPlayoutDelay = TimeSpan.FromMilliseconds(100),
            SyncStreams = true
        });

        TwirpCall call = Assert.Single(server.Calls);
        Assert.Equal("/twirp/livekit.RoomService/CreateRoom", call.Path);
        Assert.Equal("application/protobuf", call.ContentType);
        CreateRoomRequest sent = call.Decode<CreateRoomRequest>();
        Assert.Equal("support-42", sent.Name);
        Assert.Equal(300u, sent.EmptyTimeout);
        Assert.Equal(21u, sent.DepartureTimeout);
        Assert.Equal(3u, sent.MaxParticipants);
        Assert.Equal("{\"a\":1}", sent.Metadata);
        Assert.Equal(100u, sent.MinPlayoutDelay);
        Assert.True(sent.SyncStreams);

        // The token is an admin token with only the grant CreateRoom needs.
        Assert.True(call.Grant("video", "roomCreate"));
        Assert.False(call.Grant("video", "roomJoin"));
        Assert.False(call.Grant("video", "roomAdmin"));
        Assert.False(call.Claims.TryGetProperty("sub", out _));
        Assert.False(call.Claims.TryGetProperty("sip", out _));
        Assert.Equal(FakeTwirpServer.ApiKey, call.Claims.GetProperty("iss").GetString());
        long ttl = call.Claims.GetProperty("exp").GetInt64() - call.Claims.GetProperty("iat").GetInt64();
        Assert.Equal(600, ttl);

        Assert.Equal("support-42", room.Name);
        Assert.Equal("RM_support-42", room.Sid);
        Assert.Equal(300u, room.EmptyTimeout);
        Assert.Equal(21u, room.DepartureTimeout);
    }

    [Theory]
    [InlineData("wss://lk.example.com", "https://lk.example.com/")]
    [InlineData("ws://127.0.0.1:7880", "http://127.0.0.1:7880/")]
    [InlineData("https://lk.example.com/prefix", "https://lk.example.com/prefix/")]
    [InlineData("http://lk.example.com:8080/a/b/", "http://lk.example.com:8080/a/b/")]
    [InlineData("wss://lk.example.com:443/?x=1", "https://lk.example.com/")]
    public void HttpBase_SwapsTheSchemeForHttp_AndKeepsAPathPrefix(string url, string expected) =>
        Assert.Equal(expected, LiveKitServerClient.HttpBase(new Uri(url)));

    [Fact]
    public async Task PathPrefix_IsKeptBeforeTwirp()
    {
        using LiveKitServerClient client = Client(url: "https://lk.example.com/livekit");
        await client.ListRoomsAsync();
        Assert.Equal("/livekit/twirp/livekit.RoomService/ListRooms", Assert.Single(server.Calls).Path);
    }

    [Fact]
    public async Task EachMethod_CarriesTheGrantsTheServerChecks()
    {
        server.AddParticipant("r1", new ParticipantInfo { Sid = "PA_a", Identity = "alice", Tracks = { new TrackInfo { Sid = "TR_a", Type = TrackType.Audio } } });
        server.AddParticipant("r1", new ParticipantInfo { Sid = "PA_s", Identity = "phone", Kind = ParticipantInfo.Types.Kind.Sip, Attributes = { ["sip.callID"] = "SCL_1" } });
        using LiveKitServerClient client = Client();

        await client.ListRoomsAsync(["r1"]);
        await client.ListParticipantsAsync("r1");
        await client.GetParticipantAsync("r1", "alice");
        await client.UpdateParticipantAsync(new LiveKitUpdateParticipant { Room = "r1", Identity = "alice", Name = "Alice" });
        await client.MutePublishedTrackAsync("r1", "alice", "TR_a", muted: true);
        await client.UpdateSubscriptionsAsync(new LiveKitUpdateSubscriptions { Room = "r1", Identity = "alice", TrackSids = ["TR_x"] });
        await client.SendDataAsync(new LiveKitSendData { Room = "r1", Data = new byte[] { 1, 2 } });
        await client.UpdateRoomMetadataAsync("r1", "m");
        await client.CreateSipParticipantAsync(new LiveKitCreateSipParticipant { TrunkId = "ST_1", CallTo = "+15551234567", Room = "r1" });
        await client.TransferSipParticipantAsync(new LiveKitTransferSipParticipant { Room = "r1", Identity = "phone", TransferTo = "tel:+15557654321" });
        await client.RemoveParticipantAsync("r1", "alice");
        await client.DeleteRoomAsync("r1");

        Dictionary<string, TwirpCall> byMethod = server.Calls.ToDictionary(call => call.Method);
        Assert.True(byMethod["ListRooms"].Grant("video", "roomList"));
        Assert.False(byMethod["ListRooms"].Grant("video", "roomAdmin"));
        foreach (string method in new[] { "ListParticipants", "GetParticipant", "UpdateParticipant", "MutePublishedTrack", "UpdateSubscriptions", "SendData", "UpdateRoomMetadata", "RemoveParticipant" })
        {
            Assert.True(byMethod[method].Grant("video", "roomAdmin"), method);
            Assert.Equal("r1", byMethod[method].GrantRoom);
            Assert.False(byMethod[method].Grant("sip", "call"), method);
        }

        Assert.True(byMethod["CreateSIPParticipant"].Grant("sip", "call"));
        Assert.False(byMethod["CreateSIPParticipant"].Grant("video", "roomAdmin"));
        Assert.True(byMethod["TransferSIPParticipant"].Grant("sip", "call"));
        Assert.True(byMethod["TransferSIPParticipant"].Grant("video", "roomAdmin"));
        Assert.Equal("r1", byMethod["TransferSIPParticipant"].GrantRoom);
        Assert.Equal("/twirp/livekit.SIP/CreateSIPParticipant", byMethod["CreateSIPParticipant"].Path);
        Assert.True(byMethod["DeleteRoom"].Grant("video", "roomCreate"));
    }

    [Fact]
    public async Task RoomServiceReads_MapTheServersModels()
    {
        var alice = new ParticipantInfo
        {
            Sid = "PA_a",
            Identity = "alice",
            Name = "Alice",
            Kind = ParticipantInfo.Types.Kind.Sip,
            State = ParticipantInfo.Types.State.Active,
            Attributes = { ["sip.phoneNumber"] = "+15551234567" },
            Tracks = { new TrackInfo { Sid = "TR_a", Type = TrackType.Audio, Source = TrackSource.Microphone } }
        };
        server.AddParticipant("r1", alice);
        server.AddRoom("r2");
        using LiveKitServerClient client = Client();

        IReadOnlyList<LiveKitRoomInfo> all = await client.ListRoomsAsync();
        Assert.Equal(["r1", "r2"], all.Select(r => r.Name).Order());
        Assert.Equal(["r2"], (await client.ListRoomsAsync(["r2", "missing"])).Select(r => r.Name));
        Assert.Empty(server.Calls.First().Decode<ListRoomsRequest>().Names);

        LiveKitParticipantInfo listed = Assert.Single(await client.ListParticipantsAsync("r1"));
        Assert.Equal("alice", listed.Identity);
        Assert.Equal(LiveKitParticipantKind.Sip, listed.Kind);
        Assert.Equal("+15551234567", listed.Attributes["sip.phoneNumber"]);
        Assert.Equal(LiveKitTrackSource.Microphone, Assert.Single(listed.Tracks).Source);
        Assert.Equal("Alice", (await client.GetParticipantAsync("r1", "alice")).Name);

        LiveKitParticipantInfo updated = await client.UpdateParticipantAsync(new LiveKitUpdateParticipant
        {
            Room = "r1",
            Identity = "alice",
            Metadata = "meta",
            Attributes = new Dictionary<string, string> { ["lang"] = "fr", ["sip.phoneNumber"] = "" },
            Permission = new LiveKitParticipantPermission(true, false, true, false, false, false, false, [LiveKitTrackSource.Microphone])
        });
        Assert.Equal("meta", updated.Metadata);
        Assert.Equal("fr", updated.Attributes["lang"]);
        Assert.False(updated.Attributes.ContainsKey("sip.phoneNumber"));
        UpdateParticipantRequest sentUpdate = server.CallsTo("UpdateParticipant").Single().Decode<UpdateParticipantRequest>();
        Assert.Equal("", sentUpdate.Name);
        Assert.False(sentUpdate.Permission!.CanPublish);
        Assert.Equal([TrackSource.Microphone], sentUpdate.Permission.CanPublishSources);

        LiveKitTrackInfo muted = await client.MutePublishedTrackAsync("r1", "alice", "TR_a", muted: true);
        Assert.True(muted.Muted);
        Assert.Equal("TR_a", muted.Sid);

        Assert.Equal("new", (await client.UpdateRoomMetadataAsync("r1", "new")).Metadata);

        await client.UpdateSubscriptionsAsync(new LiveKitUpdateSubscriptions
        {
            Room = "r1",
            Identity = "alice",
            TrackSids = ["TR_1"],
            ParticipantTracks = [new LiveKitParticipantTracks("PA_b", ["TR_2", "TR_3"])],
            Subscribe = false
        });
        UpdateSubscriptionsRequest subscriptions = server.CallsTo("UpdateSubscriptions").Single().Decode<UpdateSubscriptionsRequest>();
        Assert.False(subscriptions.Subscribe);
        Assert.Equal(["TR_1"], subscriptions.TrackSids);
        Assert.Equal(["TR_2", "TR_3"], Assert.Single(subscriptions.ParticipantTracks).TrackSids);
    }

    [Fact]
    public async Task SendData_CarriesKindTopicDestinationsAndA16ByteNonce_AndNeverLogsThePayload()
    {
        server.AddRoom("r1");
        using LiveKitServerClient client = Client();
        await client.SendDataAsync(new LiveKitSendData { Room = "r1", Data = "secret-payload"u8.ToArray(), Topic = "agent.state", DestinationIdentities = ["bob"] });
        await client.SendDataAsync(new LiveKitSendData { Room = "r1", Data = new byte[] { 9 }, Reliable = false });

        IReadOnlyList<TwirpCall> calls = server.CallsTo("SendData");
        SendDataRequest first = calls[0].Decode<SendDataRequest>();
        SendDataRequest second = calls[1].Decode<SendDataRequest>();
        Assert.Equal("secret-payload"u8.ToArray(), first.Data.ToArray());
        Assert.Equal(DataPacket.Types.Kind.Reliable, first.Kind);
        Assert.Equal("agent.state", first.Topic);
        Assert.Equal(["bob"], first.DestinationIdentities);
        Assert.Equal(16, first.Nonce.Length);
        Assert.Equal(DataPacket.Types.Kind.Lossy, second.Kind);
        Assert.Null(second.Topic);
        Assert.NotEqual(first.Nonce.ToArray(), second.Nonce.ToArray());
        Assert.DoesNotContain("secret-payload", logs.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-payload", new LiveKitSendData { Room = "r1", Data = "secret-payload"u8.ToArray() }.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task CreateSipParticipant_SendsEveryField()
    {
        using LiveKitServerClient client = Client();
        LiveKitSipParticipant created = await client.CreateSipParticipantAsync(new LiveKitCreateSipParticipant
        {
            TrunkId = "ST_trunk",
            CallTo = "+15551234567",
            Number = "+15550000000",
            Room = "call-1",
            ParticipantIdentity = "sip-1",
            ParticipantName = "Callee",
            ParticipantMetadata = "md",
            ParticipantAttributes = new Dictionary<string, string> { ["customer"] = "42" },
            Dtmf = "1234#",
            Dialtone = LiveKitSipDialtone.Disabled,
            HidePhoneNumber = true,
            Headers = new Dictionary<string, string> { ["X-Tag"] = "t" },
            RingingTimeout = TimeSpan.FromSeconds(30.5),
            MaxCallDuration = TimeSpan.FromHours(1),
            DisplayName = ""
        });

        CreateSIPParticipantRequest sent = Assert.Single(server.Calls).Decode<CreateSIPParticipantRequest>();
        Assert.Equal("ST_trunk", sent.SipTrunkId);
        Assert.Equal("+15551234567", sent.SipCallTo);
        Assert.Equal("+15550000000", sent.SipNumber);
        Assert.Equal("call-1", sent.RoomName);
        Assert.Equal("sip-1", sent.ParticipantIdentity);
        Assert.Equal("Callee", sent.ParticipantName);
        Assert.Equal("md", sent.ParticipantMetadata);
        Assert.Equal("42", sent.ParticipantAttributes["customer"]);
        Assert.Equal("1234#", sent.Dtmf);
        Assert.Equal(SIPDialtone.Disabled, sent.Dialtone);
        Assert.False(sent.PlayDialtone);
        Assert.False(sent.PlayRingtone);
        Assert.True(sent.HidePhoneNumber);
        Assert.Equal("t", sent.Headers["X-Tag"]);
        Assert.Equal(30, sent.RingingTimeout!.Seconds);
        Assert.Equal(500_000_000, sent.RingingTimeout.Nanos);
        Assert.Equal(3600, sent.MaxCallDuration!.Seconds);
        Assert.False(sent.KrispEnabled);
        Assert.False(sent.WaitUntilAnswered);
        Assert.Equal("", sent.DisplayName);
        Assert.Equal(new LiveKitSipParticipant("PA_sip1", "sip-1", "call-1", "SCL_1"), created);
    }

    [Fact]
    public async Task TransferSipParticipant_SendsTheTarget_AndReportsTheOutcome()
    {
        server.AddParticipant("r1", new ParticipantInfo { Sid = "PA_s", Identity = "phone", Kind = ParticipantInfo.Types.Kind.Sip, Attributes = { ["sip.callID"] = "SCL_1" } });
        using LiveKitServerClient client = Client();
        LiveKitSipTransfer done = await client.TransferSipParticipantAsync(new LiveKitTransferSipParticipant
        {
            Room = "r1",
            Identity = "phone",
            TransferTo = "sip:200@pbx.example.com",
            Dialtone = LiveKitSipDialtone.Etsi,
            RingingTimeout = TimeSpan.FromSeconds(20),
            Headers = new Dictionary<string, string> { ["X-Why"] = "escalation" }
        });

        TransferSIPParticipantRequest sent = Assert.Single(server.Calls).Decode<TransferSIPParticipantRequest>();
        Assert.Equal("r1", sent.RoomName);
        Assert.Equal("phone", sent.ParticipantIdentity);
        Assert.Equal("sip:200@pbx.example.com", sent.TransferTo);
        Assert.Equal(SIPDialtone.Etsi, sent.Dialtone);
        Assert.Equal(20, sent.RingingTimeout!.Seconds);
        Assert.Equal("escalation", sent.Headers["X-Why"]);
        Assert.Equal(LiveKitSipTransferReason.Completed, done.Reason);
        Assert.Equal("TR_x", done.TransferId);

        // A server whose protocol predates the transfer outcome answers an empty message: the transfer completed.
        server.Respond = (call, _) => Task.FromResult<HttpResponseMessage?>(FakeTwirpServer.Ok(new TransferSIPParticipantResponse()));
        Assert.Equal(LiveKitSipTransferReason.Completed, (await client.TransferSipParticipantAsync(new LiveKitTransferSipParticipant { Room = "r1", Identity = "phone", TransferTo = "tel:+1" })).Reason);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "not_found", LiveKitServerErrorCode.NotFound)]
    [InlineData(HttpStatusCode.Conflict, "already_exists", LiveKitServerErrorCode.AlreadyExists)]
    [InlineData(HttpStatusCode.Forbidden, "permission_denied", LiveKitServerErrorCode.PermissionDenied)]
    [InlineData(HttpStatusCode.Unauthorized, "unauthenticated", LiveKitServerErrorCode.Unauthenticated)]
    [InlineData(HttpStatusCode.ServiceUnavailable, "unavailable", LiveKitServerErrorCode.Unavailable)]
    [InlineData(HttpStatusCode.BadRequest, "invalid_argument", LiveKitServerErrorCode.InvalidArgument)]
    [InlineData(HttpStatusCode.TooManyRequests, "resource_exhausted", LiveKitServerErrorCode.ResourceExhausted)]
    [InlineData(HttpStatusCode.RequestTimeout, "deadline_exceeded", LiveKitServerErrorCode.DeadlineExceeded)]
    [InlineData(HttpStatusCode.InternalServerError, "internal", LiveKitServerErrorCode.Internal)]
    [InlineData(HttpStatusCode.InternalServerError, "some_new_code", LiveKitServerErrorCode.Unknown)]
    public async Task TwirpErrors_MapToTheirCode(HttpStatusCode status, string code, LiveKitServerErrorCode expected)
    {
        server.Respond = (_, _) => Task.FromResult<HttpResponseMessage?>(FakeTwirpServer.Error(status, code, "the server says no", new Dictionary<string, string> { ["k"] = "v" }));
        using LiveKitServerClient client = Client(options => options with { MaxAttempts = 1 });
        LiveKitServerException error = await Assert.ThrowsAsync<LiveKitServerException>(() => client.RemoveParticipantAsync("r1", "alice"));
        Assert.Equal(expected, error.Code);
        Assert.Equal("RoomService/RemoveParticipant", error.Method);
        Assert.Equal((int)status, error.StatusCode);
        Assert.Equal("the server says no", error.ServerMessage);
        Assert.Equal("v", error.Metadata["k"]);
        Assert.Equal(expected == LiveKitServerErrorCode.NotFound, error.IsNotFound);
        Assert.Equal(expected == LiveKitServerErrorCode.AlreadyExists, error.IsAlreadyExists);
        Assert.Equal(expected == LiveKitServerErrorCode.PermissionDenied, error.IsPermissionDenied);
        Assert.Equal(expected == LiveKitServerErrorCode.Unauthenticated, error.IsUnauthenticated);
        Assert.Equal(expected == LiveKitServerErrorCode.Unavailable, error.IsUnavailable);
        Assert.Contains("the server says no", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, LiveKitServerErrorCode.Unauthenticated)]
    [InlineData(HttpStatusCode.BadGateway, LiveKitServerErrorCode.Unavailable)]
    [InlineData(HttpStatusCode.ServiceUnavailable, LiveKitServerErrorCode.Unavailable)]
    [InlineData(HttpStatusCode.GatewayTimeout, LiveKitServerErrorCode.DeadlineExceeded)]
    [InlineData(HttpStatusCode.NotFound, LiveKitServerErrorCode.BadRoute)]
    [InlineData(HttpStatusCode.InternalServerError, LiveKitServerErrorCode.Internal)]
    public async Task NonTwirpAnswers_MapByTheirStatus(HttpStatusCode status, LiveKitServerErrorCode expected)
    {
        server.Respond = (_, _) => Task.FromResult<HttpResponseMessage?>(FakeTwirpServer.Text(status, "{not json at all"));
        using LiveKitServerClient client = Client(options => options with { MaxAttempts = 1 });
        LiveKitServerException error = await Assert.ThrowsAsync<LiveKitServerException>(() => client.DeleteRoomAsync("r1"));
        Assert.Equal(expected, error.Code);
        Assert.Equal("{not json at all", error.ServerMessage);
    }

    [Fact]
    public async Task ABadToken_IsUnauthenticated_FromThePlainTextAnswer()
    {
        using var client = new LiveKitServerClient(new LiveKitServerOptions
        {
            Url = new Uri("ws://127.0.0.1:7880"),
            ApiKey = FakeTwirpServer.ApiKey,
            ApiSecret = "a-different-secret-that-is-long-enough!!",
            HttpClient = server.Client
        });
        LiveKitServerException error = await Assert.ThrowsAsync<LiveKitServerException>(() => client.ListRoomsAsync());
        Assert.True(error.IsUnauthenticated);
        Assert.Equal(401, error.StatusCode);
        Assert.Single(server.Calls);
    }

    [Fact]
    public async Task IdempotentMethods_RetryUnavailable_UpToMaxAttempts()
    {
        int failures = 2;
        server.Respond = (_, _) => Task.FromResult(Interlocked.Decrement(ref failures) >= 0
            ? FakeTwirpServer.Error(HttpStatusCode.ServiceUnavailable, "unavailable", "busy node")
            : null);
        using LiveKitServerClient client = Client();
        await client.ListRoomsAsync();
        Assert.Equal(3, server.Calls.Count);
        Assert.Equal(2, logs.Count(5498));

        server.Respond = (_, _) => Task.FromResult<HttpResponseMessage?>(FakeTwirpServer.Error(HttpStatusCode.ServiceUnavailable, "unavailable", "down"));
        LiveKitServerException error = await Assert.ThrowsAsync<LiveKitServerException>(() => client.ListRoomsAsync());
        Assert.True(error.IsUnavailable);
        Assert.Equal(6, server.Calls.Count);
        Assert.Equal(1, logs.Count(5497));
    }

    [Fact]
    public async Task IdempotentMethods_RetryTransportFailures()
    {
        int failures = 1;
        server.Respond = (_, _) => Interlocked.Decrement(ref failures) >= 0
            ? throw new HttpRequestException("connection refused")
            : Task.FromResult<HttpResponseMessage?>(null);
        server.AddRoom("r1");
        using LiveKitServerClient client = Client();
        Assert.Empty(await client.ListParticipantsAsync("r1"));
        Assert.Equal(2, server.CallsTo("ListParticipants").Count);
    }

    [Fact]
    public async Task ATimedOutAttempt_IsRetried_ForIdempotentMethods_AndReportedAsDeadlineExceeded()
    {
        server.Respond = async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return null;
        };
        using LiveKitServerClient client = Client(options => options with { RequestTimeout = TimeSpan.FromMilliseconds(100), MaxAttempts = 2 });
        LiveKitServerException error = await Assert.ThrowsAsync<LiveKitServerException>(() => client.ListRoomsAsync());
        Assert.Equal(LiveKitServerErrorCode.DeadlineExceeded, error.Code);
        Assert.Null(error.StatusCode);
        Assert.Equal(2, server.Calls.Count);

        error = await Assert.ThrowsAsync<LiveKitServerException>(() => client.DeleteRoomAsync("r1"));
        Assert.Equal(LiveKitServerErrorCode.DeadlineExceeded, error.Code);
        Assert.Equal(3, server.Calls.Count);
    }

    [Fact]
    public async Task NonIdempotentMethods_AreAttemptedOnce()
    {
        server.Respond = (_, _) => Task.FromResult<HttpResponseMessage?>(FakeTwirpServer.Error(HttpStatusCode.ServiceUnavailable, "unavailable", "down"));
        using LiveKitServerClient client = Client();
        await Assert.ThrowsAsync<LiveKitServerException>(() => client.DeleteRoomAsync("r1"));
        await Assert.ThrowsAsync<LiveKitServerException>(() => client.RemoveParticipantAsync("r1", "a"));
        await Assert.ThrowsAsync<LiveKitServerException>(() => client.CreateSipParticipantAsync(new LiveKitCreateSipParticipant { TrunkId = "ST", CallTo = "1", Room = "r" }));
        await Assert.ThrowsAsync<LiveKitServerException>(() => client.TransferSipParticipantAsync(new LiveKitTransferSipParticipant { Room = "r", Identity = "a", TransferTo = "tel:1" }));
        Assert.Equal(4, server.Calls.Count);

        server.Respond = (_, _) => throw new HttpRequestException("refused");
        await Assert.ThrowsAsync<LiveKitServerException>(() => client.CreateSipParticipantAsync(new LiveKitCreateSipParticipant { TrunkId = "ST", CallTo = "1", Room = "r" }));
        Assert.Equal(5, server.Calls.Count);
    }

    [Fact]
    public async Task OtherErrors_AreNotRetried()
    {
        server.Respond = (_, _) => Task.FromResult<HttpResponseMessage?>(FakeTwirpServer.Error(HttpStatusCode.NotFound, "not_found", "room"));
        using LiveKitServerClient client = Client();
        await Assert.ThrowsAsync<LiveKitServerException>(() => client.ListParticipantsAsync("r1"));
        server.Respond = (_, _) => Task.FromResult<HttpResponseMessage?>(FakeTwirpServer.Error(HttpStatusCode.InternalServerError, "internal", "sip not connected (redis required)"));
        await Assert.ThrowsAsync<LiveKitServerException>(() => client.ListParticipantsAsync("r1"));
        Assert.Equal(2, server.Calls.Count);
    }

    [Fact]
    public async Task Cancellation_ThrowsOperationCanceled_AndIsNotRetried()
    {
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.Respond = async (_, ct) =>
        {
            arrived.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return null;
        };
        using LiveKitServerClient client = Client();
        using var cts = new CancellationTokenSource();
        Task listing = client.ListRoomsAsync(cancellationToken: cts.Token);
        await arrived.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => listing);
        Assert.Single(server.Calls);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.ListRoomsAsync(cancellationToken: cts.Token));
    }

    [Fact]
    public async Task AdminTokens_AreCachedPerGrantSet_AndRenewedAMinuteBeforeTheyExpire()
    {
        var time = new SteppedTimeProvider();
        server.AddRoom("a");
        server.AddRoom("b");
        using LiveKitServerClient client = Client(options => options with { TimeProvider = time });
        await client.ListParticipantsAsync("a");
        await client.ListParticipantsAsync("a");
        await client.ListParticipantsAsync("b");
        await client.ListRoomsAsync();
        string?[] tokens = [.. server.Calls.Select(call => call.Token)];
        Assert.Equal(tokens[0], tokens[1]);
        Assert.NotEqual(tokens[0], tokens[2]);
        Assert.NotEqual(tokens[2], tokens[3]);
        Assert.Equal(3, client.CachedTokens);
        Assert.Equal(3, logs.Count(5499));

        time.Advance(TimeSpan.FromMinutes(8.9));
        await client.ListParticipantsAsync("a");
        Assert.Equal(tokens[0], server.Calls.Last().Token);

        time.Advance(TimeSpan.FromMinutes(0.2));
        await client.ListParticipantsAsync("a");
        Assert.NotEqual(tokens[0], server.Calls.Last().Token);
        Assert.Equal(4, logs.Count(5499));
    }

    [Fact]
    public async Task TokensAndTheSecret_NeverReachTheLogs()
    {
        server.Respond = (_, _) => Task.FromResult<HttpResponseMessage?>(FakeTwirpServer.Error(HttpStatusCode.ServiceUnavailable, "unavailable", "down"));
        using LiveKitServerClient client = Client();
        await Assert.ThrowsAsync<LiveKitServerException>(() => client.ListRoomsAsync());
        Assert.True(logs.Count(5497) == 1 && logs.Count(5498) == 2 && logs.Count(5499) == 1);
        foreach (TwirpCall call in server.Calls)
        {
            Assert.DoesNotContain(call.Token!, logs.Text, StringComparison.Ordinal);
            Assert.DoesNotContain(call.Token!.Split('.')[2], logs.Text, StringComparison.Ordinal);
        }

        Assert.DoesNotContain(FakeTwirpServer.ApiSecret, logs.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(FakeTwirpServer.ApiSecret, client.Options.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Metrics_CountCallsByMethodAndOutcome()
    {
        using var meters = new TestMeterFactory();
        using var recorder = new MethodRecorder(meters);
        server.AddRoom("r1");
        using LiveKitServerClient client = Client(options => options with { MeterFactory = meters });
        await client.ListRoomsAsync();
        await Assert.ThrowsAsync<LiveKitServerException>(() => client.DeleteRoomAsync("missing"));
        Assert.Equal(1, recorder.Count("RoomService/ListRooms", "ok"));
        Assert.Equal(1, recorder.Count("RoomService/DeleteRoom", "not_found"));
    }

    [Fact]
    public void CreateToken_MintsAUserToken_ForTheRoom()
    {
        using LiveKitServerClient client = Client();
        string token = client.CreateToken(new LiveKitTokenRequest
        {
            Identity = "user-42",
            Room = "support-42",
            Name = "User",
            TimeToLive = TimeSpan.FromHours(1),
            CanPublishData = false,
            CanPublishSources = [LiveKitTrackSource.Microphone]
        });
        var call = new TwirpCall("livekit.RoomService", "x", "/", null, token, []);
        Assert.Equal("user-42", call.Claims.GetProperty("sub").GetString());
        Assert.Equal("User", call.Claims.GetProperty("name").GetString());
        Assert.True(call.Grant("video", "roomJoin"));
        Assert.True(call.Grant("video", "canPublish"));
        Assert.True(call.Grant("video", "canSubscribe"));
        Assert.False(call.Grant("video", "canPublishData"));
        Assert.False(call.Grant("video", "roomAdmin"));
        Assert.Equal("support-42", call.GrantRoom);
        Assert.Equal(3600, call.Claims.GetProperty("exp").GetInt64() - call.Claims.GetProperty("iat").GetInt64());
        Assert.Equal("microphone", call.Claims.GetProperty("video").GetProperty("canPublishSources")[0].GetString());
        Assert.Throws<ArgumentException>(() => client.CreateToken(new LiveKitTokenRequest { Identity = "", Room = "r" }));
        Assert.Throws<ArgumentException>(() => client.CreateToken(new LiveKitTokenRequest { Identity = "u", Room = " " }));
    }

    [Fact]
    public async Task Disposed_Throws()
    {
        LiveKitServerClient client = Client();
        client.Dispose();
        client.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => client.ListRoomsAsync());
    }

    [Fact]
    public void Options_AreValidated()
    {
        LiveKitServerOptions valid = new() { Url = new Uri("wss://x"), ApiKey = "k", ApiSecret = "s" };
        valid.Validate();
        Assert.Throws<ArgumentException>(() => (valid with { Url = new Uri("ftp://x") }).Validate());
        Assert.Throws<ArgumentException>(() => (valid with { ApiKey = " " }).Validate());
        Assert.Throws<ArgumentException>(() => (valid with { ApiSecret = "" }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (valid with { MaxAttempts = 0 }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (valid with { RequestTimeout = TimeSpan.Zero }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (valid with { RetryDelay = TimeSpan.FromMilliseconds(-1) }).Validate());
    }

    [Fact]
    public async Task RequestValues_AreValidatedBeforeAnythingIsSent()
    {
        using LiveKitServerClient client = Client();
        await Assert.ThrowsAsync<ArgumentException>(() => client.CreateRoomAsync(new LiveKitCreateRoom { Name = "" }));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.CreateRoomAsync(new LiveKitCreateRoom { Name = "r", EmptyTimeout = TimeSpan.FromSeconds(-1) }));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.CreateRoomAsync(new LiveKitCreateRoom { Name = "r", MaxParticipants = -1 }));
        await Assert.ThrowsAsync<ArgumentException>(() => client.RemoveParticipantAsync("r", ""));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.CreateSipParticipantAsync(new LiveKitCreateSipParticipant { TrunkId = "ST", CallTo = "1", Room = "r", RingingTimeout = TimeSpan.Zero }));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.TransferSipParticipantAsync(new LiveKitTransferSipParticipant { Room = "r", Identity = "a", TransferTo = "tel:1", Dialtone = (LiveKitSipDialtone)99 }));
        Assert.Empty(server.Calls);
    }

    /// <summary>Records <c>hpd.livekit.server.requests</c> by method and outcome.</summary>
    private sealed class MethodRecorder : IDisposable
    {
        private readonly System.Diagnostics.Metrics.MeterListener listener = new();
        private readonly ConcurrentQueue<(string Method, string Outcome)> seen = new();

        public MethodRecorder(TestMeterFactory factory)
        {
            listener.InstrumentPublished = (instrument, l) =>
            {
                if (instrument.Name == "hpd.livekit.server.requests" && ReferenceEquals(instrument.Meter.Scope, factory))
                {
                    l.EnableMeasurementEvents(instrument);
                }
            };
            listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
            {
                string? method = null;
                string? outcome = null;
                foreach (KeyValuePair<string, object?> tag in tags)
                {
                    if (tag.Key == "method")
                    {
                        method = tag.Value as string;
                    }
                    else if (tag.Key == "outcome")
                    {
                        outcome = tag.Value as string;
                    }
                }

                seen.Enqueue((method ?? "", outcome ?? ""));
            });
            listener.Start();
        }

        public int Count(string method, string outcome) => seen.Count(entry => entry.Method == method && entry.Outcome == outcome);

        public void Dispose() => listener.Dispose();
    }

    /// <summary>Captures every log line with its event id.</summary>
    private sealed class ServerLogs : ILoggerFactory, ILoggerProvider
    {
        private readonly ConcurrentQueue<(int Id, string Text)> lines = new();

        public string Text => string.Join("\n", lines.Select(line => line.Text));

        public int Count(int eventId) => lines.Count(line => line.Id == eventId);

        public ILogger CreateLogger(string categoryName) => new Logger(this);

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }

        private sealed class Logger(ServerLogs owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                owner.lines.Enqueue((eventId.Id, formatter(state, exception) + (exception is null ? "" : " " + exception)));
        }
    }
}

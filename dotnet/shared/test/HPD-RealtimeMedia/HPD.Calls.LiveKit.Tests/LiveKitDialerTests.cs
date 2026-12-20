#nullable enable

using System.Net;
using HPD.Calls;
using HPD.Media.LiveKit;
using HPD.Media.LiveKit.Protocol;
using HPD.Media.LiveKit.Tests.Fakes;

namespace HPD.Calls.LiveKit.Tests;

/// <summary>
/// Dialing through LiveKit SIP (design T-S9 section 7.6) against the in-process signal and Twirp servers: the room, admission
/// before anything is sent, the CreateSIPParticipant request, the SIP participant bound to the call, every
/// <c>sip.callStatus</c> path and leave reason, refusals, the watchdog, hanging up while dialing, cancellation, and room
/// cleanup.
/// </summary>
public sealed class LiveKitDialerTests
{
    private const string Trunk = "ST_trunk";

    private static CallsHarness Harness(Func<CallHostOptions, CallHostOptions>? host = null, TimeSpan? ringing = null) =>
        CallsHarness.Create(
            o => o with { Sip = new LiveKitSipOptions { TrunkId = Trunk, From = "+15550000000", RingingTimeout = ringing ?? TimeSpan.FromSeconds(30) } },
            host);

    private static ParticipantInfo Leg(string callId, string status, uint version)
    {
        ParticipantInfo info = FakeRoom.Participant("PA_sip", "sip-" + callId, version, ParticipantInfo.Types.Kind.Sip);
        info.Attributes["sip.callStatus"] = status;
        info.Attributes["sip.phoneNumber"] = "+15551234567";
        info.Attributes["sip.callID"] = "SCL_1";
        return info;
    }

    /// <summary>Dials and serves the room join; returns the call once LiveKit SIP was asked to place it.</summary>
    private static async Task<(LiveKitDialer Dialer, ScriptedSfu Sfu, LiveKitCall Call)> DialAsync(CallsHarness harness, CallDialRequest request, string room)
    {
        var dialer = new LiveKitDialer(harness.Rooms) { LeaveWaitOverride = TimeSpan.FromSeconds(5) };
        Task<Call> dialing = dialer.DialAsync(request).AsTask();
        ScriptedSfu sfu = await harness.AcceptRoomAsync(room, waitForRoom: false);
        var call = (LiveKitCall)await dialing.WaitAsync(CallsHarness.Timeout);
        sfu.Room = call.Room;
        await CallsHarness.EventuallyAsync(() => harness.Twirp.CallsTo("CreateSIPParticipant").Count == 1, "LiveKit SIP was not asked to place the call.");
        return (dialer, sfu, call);
    }

    [Fact]
    public async Task Dial_CreatesARoom_Joins_AsksLiveKitSip_AndConnectsWhenTheCallIsActive()
    {
        await using CallsHarness harness = Harness();
        (LiveKitDialer dialer, ScriptedSfu sfu, LiveKitCall call) = await DialAsync(harness, new CallDialRequest
        {
            To = "+15551234567",
            Id = "d1",
            DigitsAfterAnswer = "12w3,#",
            RingingTimeout = TimeSpan.FromSeconds(45),
            Parameters = new Dictionary<string, string> { ["customer"] = "42" }
        }, "hpd-call-d1");

        Assert.Equal(["livekit"], dialer.Routes);
        Assert.Equal(CallDirection.Outbound, call.Direction);
        Assert.Equal("livekit", call.Route);
        Assert.Equal("+15551234567", call.To!.Number);
        Assert.Equal("sip-d1", call.To.UserId);
        Assert.Equal("+15550000000", call.From!.Number);
        Assert.Equal(CallState.Connecting, call.State);

        // The room was created for the call (with the empty timeout), then LiveKit SIP was asked to dial into it.
        CreateRoomRequest room = Assert.Single(harness.Twirp.CallsTo("CreateRoom")).Decode<CreateRoomRequest>();
        Assert.Equal("hpd-call-d1", room.Name);
        Assert.Equal(60u, room.EmptyTimeout);
        Assert.Empty(harness.Twirp.CallsTo("ListRooms"));
        CreateSIPParticipantRequest sent = Assert.Single(harness.Twirp.CallsTo("CreateSIPParticipant")).Decode<CreateSIPParticipantRequest>();
        Assert.Equal(Trunk, sent.SipTrunkId);
        Assert.Equal("+15551234567", sent.SipCallTo);
        Assert.Equal("+15550000000", sent.SipNumber);
        Assert.Equal("hpd-call-d1", sent.RoomName);
        Assert.Equal("sip-d1", sent.ParticipantIdentity);
        Assert.Equal("12w3w#", sent.Dtmf);
        Assert.Equal(SIPDialtone.Disabled, sent.Dialtone);
        Assert.False(sent.PlayDialtone || sent.PlayRingtone);
        Assert.Equal(45, sent.RingingTimeout!.Seconds);
        Assert.False(sent.KrispEnabled);
        Assert.False(sent.WaitUntilAnswered);
        Assert.Equal(new Dictionary<string, string> { ["customer"] = "42" }, sent.ParticipantAttributes);

        // The call's track exists and is private to the SIP participant before it joins.
        await CallsHarness.EventuallyAsync(() => sfu.LastPermission?.TrackPermissions.Any(p => p.ParticipantIdentity == "sip-d1") == true, "The call's track is not granted to the SIP participant.");

        await sfu.UpdateAsync(Leg("d1", "dialing", 1));
        await sfu.UpdateAsync(Leg("d1", "ringing", 2));
        await Task.Delay(400);
        Assert.Equal(CallState.Connecting, call.State);
        await sfu.UpdateAsync(Leg("d1", "active", 3));
        await call.WaitForConnectedAsync().WaitAsync(CallsHarness.Timeout);

        // Bound to the call, not admitted again.
        Assert.Equal(1, harness.Host.ActiveCalls);
        Assert.Empty(harness.Logs.WithEvent(5510));
        Assert.Equal("PA_sip", call.Participant.Sid);
        Assert.Equal(["dialing", "ringing", "active"], harness.Logs.WithEvent(5556).Select(log => log.Message.Split(' ')[^1].TrimEnd('.')));
        Assert.Single(harness.Logs.WithEvent(5553));
        Assert.Single(harness.Logs.WithEvent(5555));
        Assert.Single(harness.Logs.WithEvent(5557));

        // Hanging up removes the phone leg; the room, made for the call, is left and deleted.
        await call.HangUpAsync();
        Assert.Single(harness.Twirp.CallsTo("RemoveParticipant"));
        await dialer.Background.WaitAsync(CallsHarness.Timeout);
        Assert.Single(harness.Twirp.CallsTo("DeleteRoom"));
        Assert.DoesNotContain("hpd-call-d1", harness.Twirp.RoomNames);
        Assert.Equal(LiveKitRoomState.Left, sfu.Room.State);
    }

    [Theory]
    [InlineData(LiveKitDisconnectReason.UserUnavailable, CallFailure.NoAnswer)]
    [InlineData(LiveKitDisconnectReason.UserRejected, CallFailure.RemoteBusy)]
    [InlineData(LiveKitDisconnectReason.SipTrunkFailure, CallFailure.Unreachable)]
    [InlineData(LiveKitDisconnectReason.MediaFailure, CallFailure.MediaTimeout)]
    public async Task ALegThatLeavesBeforeItIsActive_FailsTheCall(LiveKitDisconnectReason reason, CallFailure expected)
    {
        await using CallsHarness harness = Harness();
        (LiveKitDialer dialer, ScriptedSfu sfu, LiveKitCall call) = await DialAsync(harness, new CallDialRequest { To = "+15551234567", Id = "d2" }, "hpd-call-d2");
        await sfu.UpdateAsync(Leg("d2", "dialing", 1));
        await sfu.UpdateAsync(Leg("d2", "ringing", 2));
        await sfu.LeaveAsync("PA_sip", "sip-d2", (DisconnectReason)reason);

        CallException failure = await Assert.ThrowsAsync<CallException>(() => call.WaitForConnectedAsync().WaitAsync(CallsHarness.Timeout));
        Assert.Equal(expected, failure.Reason);
        Assert.Equal(CallEnd.Failed, call.End);
        Assert.Equal(expected, call.Failure);
        await dialer.Background.WaitAsync(CallsHarness.Timeout);
        Assert.Empty(harness.Twirp.CallsTo("RemoveParticipant"));
        Assert.Single(harness.Twirp.CallsTo("DeleteRoom"));
    }

    [Fact]
    public async Task ALegThatLeavesBeforeTheRoomHeardOfIt_StillFailsTheCallWithItsReason()
    {
        // A leg that never published is batched by the server; its rejection can be the first update the room gets.
        await using CallsHarness harness = Harness();
        (_, ScriptedSfu sfu, LiveKitCall call) = await DialAsync(harness, new CallDialRequest { To = "+15551234567", Id = "d12" }, "hpd-call-d12");
        await sfu.LeaveAsync("PA_sip", "sip-d12", DisconnectReason.UserRejected);
        CallException failure = await Assert.ThrowsAsync<CallException>(() => call.WaitForConnectedAsync().WaitAsync(CallsHarness.Timeout));
        Assert.Equal(CallFailure.RemoteBusy, failure.Reason);
        Assert.Empty(harness.Twirp.CallsTo("RemoveParticipant"));
    }

    [Fact]
    public async Task ALegThatHangsUpBeforeItIsActive_EndsTheCallAsTheTableSays()
    {
        await using CallsHarness harness = Harness();
        (_, ScriptedSfu sfu, LiveKitCall call) = await DialAsync(harness, new CallDialRequest { To = "+15551234567", Id = "d3" }, "hpd-call-d3");
        await sfu.UpdateAsync(Leg("d3", "ringing", 1));
        await sfu.LeaveAsync("PA_sip", "sip-d3", DisconnectReason.ClientInitiated);
        await Assert.ThrowsAsync<CallException>(() => call.WaitForConnectedAsync().WaitAsync(CallsHarness.Timeout));
        await CallsHarness.EventuallyAsync(() => call.State == CallState.Closed, "The call did not end.");
        Assert.Equal(CallEnd.RemoteHungUp, call.End);
    }

    [Fact]
    public async Task AnAnsweredCallEndedByThePhone_IsHungUpRemotely_WithoutRemovingTheLeg()
    {
        await using CallsHarness harness = Harness();
        (LiveKitDialer dialer, ScriptedSfu sfu, LiveKitCall call) = await DialAsync(harness, new CallDialRequest { To = "+15551234567", Id = "d4" }, "hpd-call-d4");
        await sfu.UpdateAsync(Leg("d4", "active", 1));
        await call.WaitForConnectedAsync().WaitAsync(CallsHarness.Timeout);
        await sfu.LeaveAsync("PA_sip", "sip-d4", DisconnectReason.ClientInitiated);
        await CallsHarness.EventuallyAsync(() => call.State == CallState.Closed, "The call did not end.");
        Assert.Equal(CallEnd.RemoteHungUp, call.End);
        await dialer.Background.WaitAsync(CallsHarness.Timeout);
        Assert.Empty(harness.Twirp.CallsTo("RemoveParticipant"));
    }

    [Fact]
    public async Task ACallThatRingsTooLong_FailsWithNoAnswer_AndItsLegIsRemoved()
    {
        await using CallsHarness harness = Harness(ringing: TimeSpan.FromMilliseconds(300));
        var dialer = new LiveKitDialer(harness.Rooms) { AnswerGraceOverride = TimeSpan.FromMilliseconds(300), LeaveWaitOverride = TimeSpan.FromSeconds(5) };
        Task<Call> dialing = dialer.DialAsync(new CallDialRequest { To = "+15551234567", Id = "d5" }).AsTask();
        ScriptedSfu sfu = await harness.AcceptRoomAsync("hpd-call-d5", waitForRoom: false);
        var call = (LiveKitCall)await dialing.WaitAsync(CallsHarness.Timeout);
        sfu.Room = call.Room;
        await CallsHarness.EventuallyAsync(() => harness.Twirp.CallsTo("CreateSIPParticipant").Count == 1, "Not dialed.");
        await sfu.UpdateAsync(Leg("d5", "ringing", 1));

        CallException failure = await Assert.ThrowsAsync<CallException>(() => call.WaitForConnectedAsync().WaitAsync(CallsHarness.Timeout));
        Assert.Equal(CallFailure.NoAnswer, failure.Reason);
        Assert.Single(harness.Logs.WithEvent(5560));
        await CallsHarness.EventuallyAsync(() => harness.Twirp.CallsTo("RemoveParticipant").Count == 1, "The ringing leg was not removed.");
    }

    [Fact]
    public async Task AHostAtMaxCalls_RefusesTheDial_BeforeAnythingIsCreatedOrDialed()
    {
        await using CallsHarness harness = Harness(host: h => h with { MaxCalls = 1 });
        await harness.JoinAsync(FakeRoom.Join(0, 0, FakeRoom.Participant("PA_b", "bob")));
        await harness.CallAsync("bob");
        var dialer = new LiveKitDialer(harness.Rooms);

        CallException refused = await Assert.ThrowsAsync<CallException>(() => dialer.DialAsync(new CallDialRequest { To = "+15551234567" }).AsTask());
        Assert.Equal(CallFailure.Busy, refused.Reason);
        Assert.Empty(harness.Twirp.Calls);
        Assert.Single(harness.Rooms.Rooms);
    }

    // Design 7.1: a request for a kind of media the route does not carry is refused before anything is created or dialed.
    [Fact]
    public async Task ARequestForVideo_IsRefusedWithMediaNotSupported_BeforeAnythingIsCreatedOrDialed()
    {
        await using CallsHarness harness = Harness();
        var dialer = new LiveKitDialer(harness.Rooms);

        Assert.Equal(CallMediaKinds.Audio, dialer.Media);
        CallException refused = await Assert.ThrowsAsync<CallException>(() =>
            dialer.DialAsync(new CallDialRequest { To = "+15551234567", Media = CallMediaKinds.Audio | CallMediaKinds.Video }).AsTask());
        Assert.Equal(CallFailure.MediaNotSupported, refused.Reason);
        Assert.Empty(harness.Twirp.Calls);
        Assert.Empty(harness.Rooms.Rooms);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "not_found", CallFailure.InvalidRequest, 5559)]
    [InlineData(HttpStatusCode.Unauthorized, "unauthenticated", CallFailure.AuthenticationFailed, 5559)]
    [InlineData(HttpStatusCode.BadRequest, "invalid_argument", CallFailure.InvalidRequest, 5558)]
    [InlineData(HttpStatusCode.InternalServerError, "internal", CallFailure.Unreachable, 5558)]
    [InlineData(HttpStatusCode.ServiceUnavailable, "unavailable", CallFailure.Unreachable, 5558)]
    public async Task ARefusedDial_FailsTheCall_AndCleansUpTheRoom(HttpStatusCode status, string code, CallFailure expected, int logEvent)
    {
        await using CallsHarness harness = Harness();
        harness.Twirp.Respond = (call, _) => Task.FromResult(call.Method == "CreateSIPParticipant" ? FakeTwirpServer.Error(status, code, "requested sip trunk does not exist") : null);
        (LiveKitDialer dialer, ScriptedSfu sfu, LiveKitCall call) = await DialAsync(harness, new CallDialRequest { To = "+15551234567", Id = "d6" }, "hpd-call-d6");

        CallException failure = await Assert.ThrowsAsync<CallException>(() => call.WaitForConnectedAsync().WaitAsync(CallsHarness.Timeout));
        Assert.Equal(expected, failure.Reason);
        Assert.Single(harness.Twirp.CallsTo("CreateSIPParticipant"));
        Assert.Single(harness.Logs.WithEvent(logEvent));
        await dialer.Background.WaitAsync(CallsHarness.Timeout);
        Assert.Empty(harness.Twirp.CallsTo("RemoveParticipant"));
        Assert.Single(harness.Twirp.CallsTo("DeleteRoom"));
        Assert.Equal(LiveKitRoomState.Left, sfu.Room.State);
    }

    [Fact]
    public async Task HangingUpWhileTheCallIsBeingPlaced_RemovesTheLegOnceItExists()
    {
        await using CallsHarness harness = Harness();
        var placed = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        harness.Twirp.Respond = async (call, _) =>
        {
            if (call.Method == "CreateSIPParticipant")
            {
                placed.TrySetResult();
                await release.Task;
            }

            return null;
        };
        var dialer = new LiveKitDialer(harness.Rooms) { LeaveWaitOverride = TimeSpan.FromSeconds(5) };
        Task<Call> dialing = dialer.DialAsync(new CallDialRequest { To = "+15551234567", Id = "d7" }).AsTask();
        ScriptedSfu sfu = await harness.AcceptRoomAsync("hpd-call-d7", waitForRoom: false);
        Call call = await dialing.WaitAsync(CallsHarness.Timeout);
        sfu.Room = ((LiveKitCall)call).Room;
        await placed.Task.WaitAsync(CallsHarness.Timeout);

        await call.HangUpAsync();
        Assert.Empty(harness.Twirp.CallsTo("RemoveParticipant"));
        release.SetResult();
        await CallsHarness.EventuallyAsync(() => harness.Twirp.CallsTo("RemoveParticipant").Count == 1, "The leg created after the hang-up was not removed.");
        Assert.Equal("sip-d7", harness.Twirp.CallsTo("RemoveParticipant")[0].Decode<RoomParticipantIdentity>().Identity);
        await dialer.Background.WaitAsync(CallsHarness.Timeout);
        Assert.Equal(LiveKitRoomState.Left, sfu.Room.State);
    }

    [Fact]
    public async Task CancelingBeforeAdmission_ThrowsAndAbandonsTheRoom()
    {
        await using CallsHarness harness = Harness();
        var dialer = new LiveKitDialer(harness.Rooms);
        using var cts = new CancellationTokenSource();
        Task<Call> dialing = dialer.DialAsync(new CallDialRequest { To = "+15551234567", Id = "d8" }, cts.Token).AsTask();
        FakeSignalSession session = await harness.Server.AcceptAsync(CallsHarness.Timeout);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => dialing);
        Assert.Equal(0, harness.Host.ActiveCalls);
        Assert.False(harness.Host.TryGetCall("d8", out _));

        // The join completes later: the room, which has no call, is left and deleted.
        var sfu = new ScriptedSfu(session);
        sfu.Start();
        JoinResponse join = FakeRoom.Join();
        join.Room!.Name = "hpd-call-d8";
        await session.SendAsync(new SignalResponse { Join = join });
        await CallsHarness.EventuallyAsync(() => harness.Twirp.CallsTo("DeleteRoom").Count == 1, "The abandoned room was not deleted.");
        Assert.Empty(harness.Twirp.CallsTo("CreateSIPParticipant"));
        await CallsHarness.EventuallyAsync(() => harness.Rooms.Rooms.Count == 0, "The abandoned room was not left.");
        await sfu.DisposeAsync();
    }

    [Fact]
    public async Task ANamedRoomThatExists_IsUsed_NotCreated_AndNotDeleted()
    {
        await using CallsHarness harness = Harness();
        harness.Twirp.AddRoom("support");
        (LiveKitDialer dialer, ScriptedSfu sfu, LiveKitCall call) = await DialAsync(harness, new CallDialRequest
        {
            To = "tel:+15551234567",
            Id = "d9",
            Parameters = new Dictionary<string, string> { ["livekit.room"] = "support", ["ticket"] = "7" }
        }, "support");

        Assert.Single(harness.Twirp.CallsTo("ListRooms"));
        Assert.Empty(harness.Twirp.CallsTo("CreateRoom"));
        CreateSIPParticipantRequest sent = harness.Twirp.CallsTo("CreateSIPParticipant")[0].Decode<CreateSIPParticipantRequest>();
        Assert.Equal("support", sent.RoomName);
        Assert.Equal("+15551234567", sent.SipCallTo);
        Assert.Equal(new Dictionary<string, string> { ["ticket"] = "7" }, sent.ParticipantAttributes);
        await call.HangUpAsync();
        await dialer.Background.WaitAsync(CallsHarness.Timeout);
        Assert.Empty(harness.Twirp.CallsTo("DeleteRoom"));
        _ = sfu;
    }

    [Fact]
    public async Task ANamedRoomThatDoesNotExist_IsCreated_AndARoomAlreadyJoinedIsReused()
    {
        await using CallsHarness harness = Harness();
        (LiveKitDialer dialer, ScriptedSfu sfu, LiveKitCall first) = await DialAsync(harness, new CallDialRequest
        {
            To = "+15551234567",
            Id = "d10",
            Parameters = new Dictionary<string, string> { ["livekit.room"] = "conference" }
        }, "conference");
        Assert.Single(harness.Twirp.CallsTo("CreateRoom"));
        await sfu.UpdateAsync(Leg("d10", "active", 1));
        await first.WaitForConnectedAsync().WaitAsync(CallsHarness.Timeout);

        // A second call into the same room: the room this side is in is used as it is.
        Call second = await dialer.DialAsync(new CallDialRequest { To = "+15557654321", Id = "d11", Parameters = new Dictionary<string, string> { ["livekit.room"] = "conference" } });
        await CallsHarness.EventuallyAsync(() => harness.Twirp.CallsTo("CreateSIPParticipant").Count == 2, "The second call was not placed.");
        Assert.Single(harness.Twirp.CallsTo("CreateRoom"));
        Assert.Single(harness.Twirp.CallsTo("ListRooms"));
        Assert.Single(harness.Rooms.Rooms);
        Assert.Equal(2, sfu.Room.Calls.Count);
        await second.HangUpAsync();
        await first.HangUpAsync();
        await dialer.Background.WaitAsync(CallsHarness.Timeout);
        Assert.Single(harness.Twirp.CallsTo("DeleteRoom"));
    }

    [Fact]
    public async Task InvalidRequests_AreRefused_BeforeAnythingIsSent()
    {
        await using CallsHarness harness = Harness();
        var dialer = new LiveKitDialer(harness.Rooms);
        await Assert.ThrowsAsync<ArgumentException>(() => dialer.DialAsync(new CallDialRequest { To = "+1555", Route = "sip:trunk" }).AsTask());
        await Assert.ThrowsAsync<ArgumentException>(() => dialer.DialAsync(new CallDialRequest { To = "sip:bob@example.com" }).AsTask());
        await Assert.ThrowsAsync<ArgumentException>(() => dialer.DialAsync(new CallDialRequest { To = " " }).AsTask());
        await Assert.ThrowsAsync<ArgumentException>(() => dialer.DialAsync(new CallDialRequest { To = "+1555", DigitsAfterAnswer = "12x" }).AsTask());
        await Assert.ThrowsAsync<ArgumentException>(() => dialer.DialAsync(new CallDialRequest { To = "+1555", Parameters = new Dictionary<string, string> { ["livekit.rooom"] = "x" } }).AsTask());
        await Assert.ThrowsAsync<ArgumentException>(() => dialer.DialAsync(new CallDialRequest { To = "+1555", Id = " " }).AsTask());
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => dialer.DialAsync(new CallDialRequest { To = "+1555", RingingTimeout = TimeSpan.Zero }).AsTask());
        Assert.Empty(harness.Twirp.Calls);
        Assert.Equal(0, harness.Host.ActiveCalls);

        // The route's own name, in any case, is accepted.
        Assert.Equal(["livekit"], dialer.Routes);
    }

    [Fact]
    public void ADialer_NeedsSipOptions_AndTheServerApi()
    {
        var host = new CallHost(static (_, _) => Task.CompletedTask);
        var options = new LiveKitOptions { Url = new Uri("ws://127.0.0.1:1"), Calls = HPD.RealtimeMedia.RealtimeMediaDefaults.LiveKit };
        Assert.Throws<InvalidOperationException>(() => new LiveKitDialer(new LiveKitRooms(host, options)));
        Assert.Throws<ArgumentException>(() => new LiveKitRooms(host, options with { Sip = new LiveKitSipOptions { TrunkId = "ST" } }));
        Assert.Throws<ArgumentException>(() => new LiveKitRooms(host, options with { ApiKey = "k", ApiSecret = "s", Sip = new LiveKitSipOptions { TrunkId = " " } }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new LiveKitRooms(host, options with { ApiKey = "k", ApiSecret = "s", Sip = new LiveKitSipOptions { TrunkId = "ST", RingingTimeout = TimeSpan.Zero } }));
        Assert.Throws<ArgumentException>(() => new LiveKitRooms(host, options with { ApiKey = "k", ApiSecret = "s", Sip = new LiveKitSipOptions { TrunkId = "ST", DialRoomPrefix = "" } }));
        var rooms = new LiveKitRooms(host, options with { ApiKey = "k", ApiSecret = "s", Sip = new LiveKitSipOptions { TrunkId = "ST" } });
        Assert.NotNull(rooms.Server);
        Assert.Equal(["livekit"], new LiveKitDialer(rooms).Routes);
        Assert.DoesNotContain("\"s\"", rooms.Options.ToString(), StringComparison.Ordinal);
    }
}

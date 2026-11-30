#nullable enable

using System.Net;
using HPD.Audio.Calls;
using HPD.Media.LiveKit;
using HPD.Media.LiveKit.Protocol;
using HPD.Media.LiveKit.Tests.Fakes;

namespace HPD.Audio.LiveKit.Tests;

/// <summary>
/// SIP participants' calls (design T-S9 sections 7.5 and 7.1): hanging up removes the phone leg through the server API
/// (<see cref="LiveKitOptions.RemoveSipOnHangUp"/>) unless it already left, and <see cref="LiveKitAudioCall.TransferAsync"/>
/// transfers the leg through <c>TransferSIPParticipant</c>, ending the call as transferred when the participant leaves.
/// </summary>
public sealed class LiveKitSipTests
{
    private static readonly TimeSpan Quiet = TimeSpan.FromMilliseconds(500);

    private static ParticipantInfo Phone(string identity = "phone", uint version = 1)
    {
        ParticipantInfo info = FakeRoom.Participant("PA_" + identity, identity, version, ParticipantInfo.Types.Kind.Sip);
        info.Attributes["sip.callID"] = "SCL_" + identity;
        info.Attributes["sip.phoneNumber"] = "+15551234567";
        info.Attributes["sip.callStatus"] = "active";
        return info;
    }

    private static async Task<(CallsHarness Harness, ScriptedSfu Sfu, LiveKitAudioCall Call)> PhoneCallAsync(Func<LiveKitOptions, LiveKitOptions>? configure = null)
    {
        CallsHarness harness = CallsHarness.Create(configure);
        ScriptedSfu sfu = await harness.JoinAsync(FakeRoom.Join(0, 0, Phone(), FakeRoom.Participant("PA_c", "carol")));
        harness.Twirp.AddParticipant(FakeRoom.RoomName, Phone());
        harness.Twirp.AddParticipant(FakeRoom.RoomName, FakeRoom.Participant("PA_c", "carol"));
        LiveKitAudioCall call = await harness.CallAsync("phone");
        await call.WaitForConnectedAsync().WaitAsync(CallsHarness.Timeout);
        return (harness, sfu, call);
    }

    [Fact]
    public async Task HangingUpASipParticipant_RemovesItFromTheRoom_WhichEndsThePhoneLeg()
    {
        (CallsHarness harness, _, LiveKitAudioCall call) = await PhoneCallAsync();
        await using CallsHarness owned = harness;
        Assert.Equal("+15551234567", call.From!.Number);
        Assert.True(call.CanTransfer);

        await call.HangUpAsync();
        TwirpCall removal = Assert.Single(harness.Twirp.CallsTo("RemoveParticipant"));
        RoomParticipantIdentity sent = removal.Decode<RoomParticipantIdentity>();
        Assert.Equal(FakeRoom.RoomName, sent.Room);
        Assert.Equal("phone", sent.Identity);
        Assert.True(removal.Grant("video", "roomAdmin"));
        Assert.False(harness.Twirp.HasParticipant(FakeRoom.RoomName, "phone"));
        Assert.Equal(AudioCallEnd.HungUp, call.End);
        Assert.Contains(harness.Logs.WithEvent(5546), log => (string?)log.Scope["CallId"] == call.Id);
    }

    [Fact]
    public async Task HangingUpAStandardParticipant_LeavesThemInTheRoom()
    {
        (CallsHarness harness, _, _) = await PhoneCallAsync();
        await using CallsHarness owned = harness;
        LiveKitAudioCall carol = await harness.CallAsync("carol");
        await carol.WaitForConnectedAsync().WaitAsync(CallsHarness.Timeout);
        Assert.False(carol.CanTransfer);
        await carol.HangUpAsync();
        Assert.Empty(harness.Twirp.CallsTo("RemoveParticipant"));
    }

    [Fact]
    public async Task TheHandlerReturning_AndTheHostStopping_AlsoRemoveTheLeg()
    {
        var release = new TaskCompletionSource();
        await using CallsHarness harness = CallsHarness.Create(handler: async (call, ct) =>
        {
            if (((LiveKitAudioCall)call).Participant.Identity == "phone")
            {
                await release.Task;
            }
            else
            {
                await call.WaitForEndAsync(CancellationToken.None);
            }
        });
        ScriptedSfu sfu = await harness.JoinAsync(FakeRoom.Join(0, 0, Phone(), Phone("phone2")));
        harness.Twirp.AddParticipant(FakeRoom.RoomName, Phone());
        harness.Twirp.AddParticipant(FakeRoom.RoomName, Phone("phone2"));
        LiveKitAudioCall first = await harness.CallAsync("phone");
        LiveKitAudioCall second = await harness.CallAsync("phone2");
        await Task.WhenAll(first.WaitForConnectedAsync(), second.WaitForConnectedAsync()).WaitAsync(CallsHarness.Timeout);

        release.SetResult();
        await first.WaitForEndAsync().WaitAsync(CallsHarness.Timeout);
        await CallsHarness.EventuallyAsync(() => !harness.Twirp.HasParticipant(FakeRoom.RoomName, "phone"), "The handler's return did not remove the leg.");

        await harness.Rooms.StopAsync();
        Assert.Equal(AudioCallEnd.HostStopped, second.End);
        Assert.False(harness.Twirp.HasParticipant(FakeRoom.RoomName, "phone2"));
        _ = sfu;
    }

    [Theory]
    [InlineData(LiveKitDisconnectReason.ClientInitiated)]
    [InlineData(LiveKitDisconnectReason.UserUnavailable)]
    public async Task AParticipantThatLeft_IsNotRemoved(LiveKitDisconnectReason reason)
    {
        (CallsHarness harness, ScriptedSfu sfu, LiveKitAudioCall call) = await PhoneCallAsync();
        await using CallsHarness owned = harness;
        await sfu.LeaveAsync("PA_phone", "phone", (DisconnectReason)reason);
        await call.WaitForEndAsync().WaitAsync(CallsHarness.Timeout);
        await CallsHarness.EventuallyAsync(() => call.State == AudioCallState.Closed, "The call did not close.");
        Assert.Empty(harness.Twirp.CallsTo("RemoveParticipant"));
    }

    [Fact]
    public async Task ADeletedRoom_RemovesNobody()
    {
        (CallsHarness harness, ScriptedSfu sfu, LiveKitAudioCall call) = await PhoneCallAsync();
        await using CallsHarness owned = harness;
        await sfu.SendAsync(new SignalResponse { Leave = new LeaveRequest { Reason = DisconnectReason.RoomDeleted, Action = LeaveRequest.Types.Action.Disconnect } });
        await CallsHarness.EventuallyAsync(() => call.State == AudioCallState.Closed, "The call did not close.");
        Assert.Equal(AudioCallEnd.RemoteHungUp, call.End);
        Assert.Empty(harness.Twirp.CallsTo("RemoveParticipant"));
    }

    [Fact]
    public async Task RemoveSipOnHangUpOff_LeavesThePhoneLeg()
    {
        (CallsHarness harness, _, LiveKitAudioCall call) = await PhoneCallAsync(o => o with { RemoveSipOnHangUp = false });
        await using CallsHarness owned = harness;
        await call.HangUpAsync();
        Assert.Empty(harness.Twirp.CallsTo("RemoveParticipant"));
    }

    [Fact]
    public async Task RemovalFailures_AreLogged_AndTheCallStillEnds()
    {
        (CallsHarness harness, _, LiveKitAudioCall call) = await PhoneCallAsync();
        await using CallsHarness owned = harness;
        harness.Twirp.Respond = (twirp, _) => Task.FromResult(twirp.Method == "RemoveParticipant"
            ? FakeTwirpServer.Error(HttpStatusCode.InternalServerError, "internal", "operation cannot be completed")
            : null);
        await call.HangUpAsync().AsTask().WaitAsync(CallsHarness.Timeout);
        Assert.Equal(AudioCallState.Closed, call.State);
        Assert.Contains(harness.Logs.WithEvent(5547), log => log.Message.Contains("internal", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AParticipantAlreadyGone_IsNotAWarning()
    {
        (CallsHarness harness, _, LiveKitAudioCall call) = await PhoneCallAsync();
        await using CallsHarness owned = harness;
        harness.Twirp.Respond = (twirp, _) => Task.FromResult(twirp.Method == "RemoveParticipant"
            ? FakeTwirpServer.Error(HttpStatusCode.NotFound, "not_found", "participant does not exist")
            : null);
        await call.HangUpAsync();
        Assert.Single(harness.Twirp.CallsTo("RemoveParticipant"));
        Assert.Empty(harness.Logs.WithEvent(5547));
        Assert.Empty(harness.Logs.WithEvent(5546));
    }

    [Fact]
    public async Task WithoutCredentials_TheLegStays_TheStartWarns_AndTransferIsUnavailable()
    {
        await using CallsHarness harness = CallsHarness.Create(o => o with { ApiKey = null, ApiSecret = null });
        Assert.Null(harness.Rooms.Server);
        await harness.Rooms.StartAsync();
        Assert.Single(harness.Logs.WithEvent(5551));

        string token = LiveKitAccessToken.Create(new LiveKitApiCredentials("APItest", FakeTwirpServer.ApiSecret), new LiveKitTokenOptions
        {
            Identity = "agent",
            Video = new LiveKitVideoGrant { RoomJoin = true, Room = FakeRoom.RoomName }
        });
        await harness.JoinAsync(FakeRoom.Join(0, 0, Phone()), new LiveKitJoinOptions { Token = token });
        LiveKitAudioCall call = await harness.CallAsync("phone");
        await call.WaitForConnectedAsync().WaitAsync(CallsHarness.Timeout);
        Assert.False(call.CanTransfer);
        await Assert.ThrowsAsync<InvalidOperationException>(() => call.TransferAsync("+15557654321").AsTask());
        await call.HangUpAsync();
        Assert.Empty(harness.Twirp.Calls);
    }

    [Fact]
    public async Task NoWarning_WhenSipParticipantsAreNotSelected_OrRemovalIsOff()
    {
        await using CallsHarness notSelected = CallsHarness.Create(o => o with
        {
            ApiKey = null,
            ApiSecret = null,
            Participants = new LiveKitParticipantSelection { Kinds = [LiveKitParticipantKind.Standard] }
        });
        await notSelected.Rooms.StartAsync();
        Assert.Empty(notSelected.Logs.WithEvent(5551));

        await using CallsHarness off = CallsHarness.Create(o => o with { ApiKey = null, ApiSecret = null, RemoveSipOnHangUp = false });
        await off.Rooms.StartAsync();
        Assert.Empty(off.Logs.WithEvent(5551));
    }

    [Theory]
    [InlineData("+15557654321", "tel:+15557654321")]
    [InlineData("tel:+15557654321", "tel:+15557654321")]
    [InlineData("sip:200@pbx.example.com", "sip:200@pbx.example.com")]
    [InlineData("sips:200@pbx.example.com;transport=tls", "sips:200@pbx.example.com;transport=tls")]
    public void TransferTargets_AreNumbersOrUris(string target, string referTo) =>
        Assert.Equal(referTo, LiveKitAudioCall.TransferTarget(target));

    [Theory]
    [InlineData("support desk")]
    [InlineData("sip:")]
    [InlineData("mailto:x@example.com")]
    public void OtherTransferTargets_AreRefused(string target) =>
        Assert.Throws<ArgumentException>(() => LiveKitAudioCall.TransferTarget(target));

    [Fact]
    public async Task Transfer_SendsTransferSipParticipant_AndEndsTheCallTransferred_WhenTheLegLeaves()
    {
        (CallsHarness harness, ScriptedSfu sfu, LiveKitAudioCall call) = await PhoneCallAsync(o => o with
        {
            Sip = new LiveKitSipOptions { TrunkId = "ST_t", RingingTimeout = TimeSpan.FromSeconds(25) }
        });
        await using CallsHarness owned = harness;
        harness.Twirp.Respond = async (twirp, _) =>
        {
            if (twirp.Method == "TransferSIPParticipant")
            {
                // LiveKit SIP ends the phone leg right after the target answered, often before the API answers.
                await sfu.LeaveAsync("PA_phone", "phone", DisconnectReason.ClientInitiated);
                await Task.Delay(200);
            }

            return null;
        };

        await call.TransferAsync("+15557654321").AsTask().WaitAsync(CallsHarness.Timeout);
        TransferSIPParticipantRequest sent = Assert.Single(harness.Twirp.CallsTo("TransferSIPParticipant")).Decode<TransferSIPParticipantRequest>();
        Assert.Equal("tel:+15557654321", sent.TransferTo);
        Assert.Equal("phone", sent.ParticipantIdentity);
        Assert.Equal(FakeRoom.RoomName, sent.RoomName);
        Assert.Equal(25, sent.RingingTimeout!.Seconds);
        Assert.Equal(AudioCallEnd.Transferred, call.End);
        Assert.Equal(AudioCallState.Closed, call.State);
        Assert.Empty(harness.Twirp.CallsTo("RemoveParticipant"));
        Assert.Single(harness.Logs.WithEvent(5548));
        Assert.Single(harness.Logs.WithEvent(5549));
    }

    [Fact]
    public async Task Transfer_WhereTheLegLeavesAfterTheAnswer_EndsTheCallTransferred()
    {
        (CallsHarness harness, ScriptedSfu sfu, LiveKitAudioCall call) = await PhoneCallAsync();
        await using CallsHarness owned = harness;
        Task transfer = call.TransferAsync("sip:200@pbx.example.com").AsTask();
        await CallsHarness.EventuallyAsync(() => harness.Twirp.CallsTo("TransferSIPParticipant").Count == 1, "No transfer was requested.");
        await Task.Delay(200);
        Assert.False(transfer.IsCompleted);
        await sfu.LeaveAsync("PA_phone", "phone", DisconnectReason.ClientInitiated);
        await transfer.WaitAsync(CallsHarness.Timeout);
        Assert.Equal(AudioCallEnd.Transferred, call.End);
        Assert.Empty(harness.Logs.WithEvent(5552));
    }

    [Fact]
    public async Task Transfer_WhoseLegLingers_EndsTheCallTransferredAfterTheWait()
    {
        (CallsHarness harness, _, LiveKitAudioCall call) = await PhoneCallAsync();
        await using CallsHarness owned = harness;
        harness.Rooms.TransferHangUpWait = TimeSpan.FromMilliseconds(300);
        await call.TransferAsync("+15557654321").AsTask().WaitAsync(CallsHarness.Timeout);
        Assert.Equal(AudioCallEnd.Transferred, call.End);
        Assert.Single(harness.Logs.WithEvent(5552));
        Assert.Empty(harness.Twirp.CallsTo("RemoveParticipant"));
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, "resource_exhausted", AudioCallFailure.RemoteBusy)]
    [InlineData(HttpStatusCode.RequestTimeout, "deadline_exceeded", AudioCallFailure.NoAnswer)]
    [InlineData(HttpStatusCode.NotFound, "not_found", AudioCallFailure.NotFound)]
    [InlineData(HttpStatusCode.Forbidden, "permission_denied", AudioCallFailure.Declined)]
    [InlineData(HttpStatusCode.NotImplemented, "unimplemented", AudioCallFailure.Declined)]
    [InlineData(HttpStatusCode.Unauthorized, "unauthenticated", AudioCallFailure.AuthenticationFailed)]
    [InlineData(HttpStatusCode.BadRequest, "invalid_argument", AudioCallFailure.InvalidRequest)]
    [InlineData(HttpStatusCode.InternalServerError, "internal", AudioCallFailure.Unreachable)]
    [InlineData(HttpStatusCode.ServiceUnavailable, "unavailable", AudioCallFailure.Unreachable)]
    public async Task AFailedTransfer_ThrowsItsFailure_AndTheCallGoesOn(HttpStatusCode status, string code, AudioCallFailure expected)
    {
        (CallsHarness harness, _, LiveKitAudioCall call) = await PhoneCallAsync();
        await using CallsHarness owned = harness;
        harness.Twirp.Respond = (twirp, _) => Task.FromResult(twirp.Method == "TransferSIPParticipant" ? FakeTwirpServer.Error(status, code, "transfer failed") : null);

        AudioCallException failure = await Assert.ThrowsAsync<AudioCallException>(() => call.TransferAsync("+15557654321").AsTask());
        Assert.Equal(expected, failure.Reason);
        Assert.Contains("transfer failed", failure.Message, StringComparison.Ordinal);
        Assert.Equal(AudioCallState.Connected, call.State);
        Assert.Single(harness.Logs.WithEvent(5550));

        // Another transfer may follow.
        harness.Twirp.Respond = null;
        harness.Rooms.TransferHangUpWait = TimeSpan.FromMilliseconds(100);
        await call.TransferAsync("+15557654321").AsTask().WaitAsync(CallsHarness.Timeout);
        Assert.Equal(AudioCallEnd.Transferred, call.End);
    }

    [Fact]
    public async Task ALeaveDuringAFailedTransfer_EndsTheCallAsTheLeaveSays()
    {
        (CallsHarness harness, ScriptedSfu sfu, LiveKitAudioCall call) = await PhoneCallAsync();
        await using CallsHarness owned = harness;
        harness.Twirp.Respond = async (twirp, _) =>
        {
            if (twirp.Method != "TransferSIPParticipant")
            {
                return null;
            }

            await sfu.LeaveAsync("PA_phone", "phone", DisconnectReason.ClientInitiated);
            await Task.Delay(300);
            return FakeTwirpServer.Error(HttpStatusCode.RequestTimeout, "canceled", "call ended before the transfer completed");
        };

        // Held while the transfer runs, the leave ends the call once the transfer failed.
        Task transfer = call.TransferAsync("+15557654321").AsTask();
        await Assert.ThrowsAsync<AudioCallException>(() => transfer);
        await CallsHarness.EventuallyAsync(() => call.State == AudioCallState.Closed, "The call did not end.");
        Assert.Equal(AudioCallEnd.RemoteHungUp, call.End);
    }

    [Fact]
    public async Task Transfer_IsRefused_ForStandardParticipants_TwiceAtOnce_AndAfterTheEnd()
    {
        (CallsHarness harness, _, LiveKitAudioCall call) = await PhoneCallAsync();
        await using CallsHarness owned = harness;
        LiveKitAudioCall carol = await harness.CallAsync("carol");
        await carol.WaitForConnectedAsync().WaitAsync(CallsHarness.Timeout);
        Assert.Equal(AudioCallFailure.InvalidState, (await Assert.ThrowsAsync<AudioCallException>(() => carol.TransferAsync("+15557654321").AsTask())).Reason);
        await Assert.ThrowsAsync<ArgumentException>(() => call.TransferAsync("not a target").AsTask());

        var hold = new TaskCompletionSource();
        harness.Twirp.Respond = async (twirp, _) =>
        {
            if (twirp.Method == "TransferSIPParticipant")
            {
                await hold.Task;
            }

            return null;
        };
        harness.Rooms.TransferHangUpWait = TimeSpan.FromMilliseconds(100);
        Task first = call.TransferAsync("+15557654321").AsTask();
        await CallsHarness.EventuallyAsync(() => harness.Twirp.CallsTo("TransferSIPParticipant").Count == 1, "No transfer was requested.");
        Assert.Equal(AudioCallFailure.InvalidState, (await Assert.ThrowsAsync<AudioCallException>(() => call.TransferAsync("+15550000001").AsTask())).Reason);
        hold.SetResult();
        await first.WaitAsync(CallsHarness.Timeout);
        Assert.Equal(AudioCallFailure.InvalidState, (await Assert.ThrowsAsync<AudioCallException>(() => call.TransferAsync("+15557654321").AsTask())).Reason);
        Assert.Single(harness.Twirp.CallsTo("TransferSIPParticipant"));
        await Task.Delay(Quiet);
    }
}

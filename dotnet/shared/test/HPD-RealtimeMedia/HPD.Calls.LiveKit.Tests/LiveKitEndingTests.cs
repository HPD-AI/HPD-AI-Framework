#nullable enable

using System.Runtime.CompilerServices;
using System.Threading.Channels;
using HPD.Calls;
using HPD.Media.LiveKit;
using HPD.Media.RtpTransport;
using HPD.Media.LiveKit.Protocol;
using HPD.Media.LiveKit.Tests.Fakes;

namespace HPD.Calls.LiveKit.Tests;

/// <summary>
/// How LiveKit calls end (design T-S9 section 7.5) and how room states reach them (7.7): participants leaving, the membership
/// ending, hanging up, leaving the room, the host stopping, leaving empty rooms, and a recovering membership.
/// </summary>
public sealed class LiveKitEndingTests
{
    private static readonly TimeSpan Quiet = TimeSpan.FromMilliseconds(700);

    [Theory]
    [InlineData(LiveKitDisconnectReason.ClientInitiated, CallEnd.RemoteHungUp, null)]
    [InlineData(LiveKitDisconnectReason.ParticipantRemoved, CallEnd.RemoteHungUp, null)]
    [InlineData(LiveKitDisconnectReason.Unknown, CallEnd.RemoteHungUp, null)]
    [InlineData(LiveKitDisconnectReason.DuplicateIdentity, CallEnd.RemoteHungUp, null)]
    [InlineData(LiveKitDisconnectReason.ServerShutdown, CallEnd.RemoteHungUp, null)]
    [InlineData(LiveKitDisconnectReason.UserUnavailable, CallEnd.Failed, CallFailure.NoAnswer)]
    [InlineData(LiveKitDisconnectReason.UserRejected, CallEnd.Failed, CallFailure.RemoteBusy)]
    [InlineData(LiveKitDisconnectReason.SipTrunkFailure, CallEnd.Failed, CallFailure.Unreachable)]
    [InlineData(LiveKitDisconnectReason.ConnectionTimeout, CallEnd.Failed, CallFailure.MediaTimeout)]
    [InlineData(LiveKitDisconnectReason.MediaFailure, CallEnd.Failed, CallFailure.MediaTimeout)]
    public void ParticipantLeaving_EndsTheCall_AsTheTableSays(LiveKitDisconnectReason reason, CallEnd end, CallFailure? failure) =>
        Assert.Equal(new LiveKitCallEnding(end, failure), LiveKitCallEndings.ForParticipantLeft(reason));

    [Theory]
    [InlineData(LiveKitRoomDisconnectKind.ServerLeave, LiveKitDisconnectReason.RoomDeleted, CallEnd.RemoteHungUp, null)]
    [InlineData(LiveKitRoomDisconnectKind.ServerLeave, LiveKitDisconnectReason.RoomClosed, CallEnd.RemoteHungUp, null)]
    [InlineData(LiveKitRoomDisconnectKind.ServerLeave, LiveKitDisconnectReason.DuplicateIdentity, CallEnd.Failed, CallFailure.ConnectionLost)]
    [InlineData(LiveKitRoomDisconnectKind.ServerLeave, LiveKitDisconnectReason.ParticipantRemoved, CallEnd.Failed, CallFailure.ConnectionLost)]
    [InlineData(LiveKitRoomDisconnectKind.ServerLeave, LiveKitDisconnectReason.ServerShutdown, CallEnd.Failed, CallFailure.ConnectionLost)]
    [InlineData(LiveKitRoomDisconnectKind.ReconnectFailed, LiveKitDisconnectReason.Unknown, CallEnd.Failed, CallFailure.ConnectionLost)]
    [InlineData(LiveKitRoomDisconnectKind.ProtocolError, LiveKitDisconnectReason.Unknown, CallEnd.Failed, CallFailure.ConnectionLost)]
    public void MembershipEnding_EndsEveryCall_AsTheTableSays(LiveKitRoomDisconnectKind kind, LiveKitDisconnectReason reason, CallEnd end, CallFailure? failure) =>
        Assert.Equal(new LiveKitCallEnding(end, failure), LiveKitCallEndings.ForMembershipEnded(new LiveKitRoomDisconnect(kind, reason, LiveKitLeaveAction.Disconnect, "test")));

    [Theory]
    [InlineData(LiveKitDisconnectReason.ClientInitiated, CallEnd.RemoteHungUp, null)]
    [InlineData(LiveKitDisconnectReason.UserRejected, CallEnd.Failed, CallFailure.RemoteBusy)]
    [InlineData(LiveKitDisconnectReason.UserUnavailable, CallEnd.Failed, CallFailure.NoAnswer)]
    [InlineData(LiveKitDisconnectReason.SipTrunkFailure, CallEnd.Failed, CallFailure.Unreachable)]
    [InlineData(LiveKitDisconnectReason.MediaFailure, CallEnd.Failed, CallFailure.MediaTimeout)]
    public async Task ParticipantLeaving_EndsTheirCall(LiveKitDisconnectReason reason, CallEnd end, CallFailure? failure)
    {
        await using CallsHarness harness = CallsHarness.Create();
        ScriptedSfu sfu = await harness.JoinAsync(FakeRoom.Join(0, 0,
            FakeRoom.Participant("PA_s", "phone", kind: ParticipantInfo.Types.Kind.Sip),
            FakeRoom.Participant("PA_c", "carol")));
        LiveKitCall call = await harness.CallAsync("phone");
        LiveKitCall carol = await harness.CallAsync("carol");
        await call.WaitForConnectedAsync().WaitAsync(CallsHarness.Timeout);
        string track = sfu.PublishedSids[call.Id];

        await sfu.LeaveAsync("PA_s", "phone", (DisconnectReason)reason);
        Call ended = await harness.EndedCallAsync("phone");
        Assert.Equal(end, ended.End);
        Assert.Equal(failure, ended.Failure);

        // The call's track goes away; the other call goes on.
        await CallsHarness.EventuallyAsync(() => sfu.LastPermission!.TrackPermissions.All(p => p.ParticipantIdentity != "phone"), "The departed participant kept a grant.");
        Assert.NotEqual(CallState.Closed, carol.State);
        Assert.Contains(harness.Logs.WithEvent(5519), log => (string?)log.Scope["CallId"] == call.Id);
        _ = track;
    }

    [Theory]
    [InlineData(LiveKitDisconnectReason.RoomDeleted, CallEnd.RemoteHungUp, null)]
    [InlineData(LiveKitDisconnectReason.RoomClosed, CallEnd.RemoteHungUp, null)]
    [InlineData(LiveKitDisconnectReason.DuplicateIdentity, CallEnd.Failed, CallFailure.ConnectionLost)]
    [InlineData(LiveKitDisconnectReason.ServerShutdown, CallEnd.Failed, CallFailure.ConnectionLost)]
    public async Task ServerEndingTheMembership_EndsEveryCall(LiveKitDisconnectReason reason, CallEnd end, CallFailure? failure)
    {
        await using CallsHarness harness = CallsHarness.Create();
        ScriptedSfu sfu = await harness.JoinAsync(FakeRoom.Join(0, 0, FakeRoom.Participant("PA_b", "bob"), FakeRoom.Participant("PA_c", "carol")));
        LiveKitCall bob = await harness.CallAsync("bob");
        LiveKitCall carol = await harness.CallAsync("carol");
        await Task.WhenAll(bob.WaitForConnectedAsync(), carol.WaitForConnectedAsync()).WaitAsync(CallsHarness.Timeout);

        await sfu.SendAsync(new SignalResponse { Leave = new LeaveRequest { Reason = (DisconnectReason)reason, Action = LeaveRequest.Types.Action.Disconnect } });
        foreach (string identity in new[] { "bob", "carol" })
        {
            Call ended = await harness.EndedCallAsync(identity);
            Assert.Equal(end, ended.End);
            Assert.Equal(failure, ended.Failure);
        }

        await CallsHarness.EventuallyAsync(() => sfu.Room.State == LiveKitRoomState.Left, "The room was not left.");
        Assert.Equal(reason, sfu.Room.Disconnect!.Reason);
        Assert.Empty(sfu.Room.Calls);
        await CallsHarness.EventuallyAsync(() => harness.Rooms.Rooms.Count == 0, "The ended room was not forgotten.");
    }

    [Fact]
    public async Task SessionNotRecoveredWithinTheReconnectTimeout_FailsEveryCallWithConnectionLost()
    {
        await using CallsHarness harness = CallsHarness.Create(o => o with { ReconnectTimeout = TimeSpan.FromSeconds(2) });
        ScriptedSfu sfu = await harness.JoinAsync(FakeRoom.Join(0, 0, FakeRoom.Participant("PA_b", "bob")));
        LiveKitCall bob = await harness.CallAsync("bob");
        await bob.WaitForConnectedAsync().WaitAsync(CallsHarness.Timeout);

        harness.Server.RejectUpgrade = _ => new FakeHttpReply(502, "bad gateway");
        sfu.Session.Abort();
        await CallsHarness.EventuallyAsync(() => bob.State == CallState.Disconnected, "The call did not become disconnected.");
        Call ended = await harness.EndedCallAsync("bob");
        Assert.Equal(CallEnd.Failed, ended.End);
        Assert.Equal(CallFailure.ConnectionLost, ended.Failure);
        Assert.Contains(harness.Logs.WithEvent(5520), log => log.Message.Contains("ReconnectFailed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task HangingUp_UnpublishesAndUnsubscribes_TheParticipantStays_AndIsNotCalledAgainUntilTheyRejoin()
    {
        await using CallsHarness harness = CallsHarness.Create();
        ScriptedSfu sfu = await harness.JoinAsync(
            FakeRoom.Join(0, 0, FakeRoom.Participant("PA_b", "bob", tracks: FakeRoom.AudioTrack("TR_bob"))),
            new LiveKitJoinOptions { LeaveWhenEmpty = false });
        LiveKitCall call = await harness.CallAsync("bob");
        await call.WaitForConnectedAsync().WaitAsync(CallsHarness.Timeout);
        await sfu.MidOfAsync("TR_bob");
        string mid = call.PublishedTrack!.Mid;

        await call.HangUpAsync();
        Assert.Equal(CallEnd.HungUp, call.End);

        // The track's m-line is rejected in the next offer, bob's track unsubscribed, and his grant dropped.
        await sfu.NextAsync(r => r.Offer is { } offer && offer.Sdp.Contains($"a=mid:{mid}", StringComparison.Ordinal) &&
            RoomHarnessSections(offer.Sdp).Contains(mid));
        await sfu.NextAsync(r => r.Subscription is { Subscribe: false } s && s.TrackSids.Contains("TR_bob"));
        await CallsHarness.EventuallyAsync(() => sfu.LastPermission!.TrackPermissions.Count == 0, "bob kept his grant.");
        Assert.True(call.PublishedTrack.IsUnpublished);
        Assert.Contains(sfu.Room.Participants, p => p.Identity == "bob");
        Assert.Empty(sfu.Room.Calls);

        // An update does not call him again; leaving and rejoining does.
        await sfu.UpdateAsync(FakeRoom.Participant("PA_b", "bob", version: 5, name: "Bob", tracks: FakeRoom.AudioTrack("TR_bob")));
        await Task.Delay(Quiet);
        Assert.False(harness.Host.TryGetCall(call.Id, out _));
        await sfu.LeaveAsync("PA_b", "bob", DisconnectReason.ClientInitiated, version: 6);
        await sfu.UpdateAsync(FakeRoom.Participant("PA_b2", "bob"));
        LiveKitCall again = await harness.CallAsync("bob");
        Assert.NotSame(call, again);
        await again.WaitForConnectedAsync().WaitAsync(CallsHarness.Timeout);
    }

    [Fact]
    public async Task HostStopping_EndsEveryCallHostStopped_AndLeavesTheRoom()
    {
        await using CallsHarness harness = CallsHarness.Create();
        ScriptedSfu sfu = await harness.JoinAsync(FakeRoom.Join(0, 0, FakeRoom.Participant("PA_b", "bob")));
        LiveKitCall bob = await harness.CallAsync("bob");
        await bob.WaitForConnectedAsync().WaitAsync(CallsHarness.Timeout);

        await harness.Rooms.StopAsync().WaitAsync(CallsHarness.Timeout);
        Assert.Equal(CallEnd.HostStopped, bob.End);
        LeaveRequest leave = (await sfu.NextAsync(r => r.Leave is not null)).Leave!;
        Assert.Equal(DisconnectReason.ClientInitiated, leave.Reason);
        Assert.Equal(LiveKitRoomState.Left, sfu.Room.State);
        Assert.Equal(LiveKitRoomDisconnectKind.Left, sfu.Room.Disconnect!.Kind);
        Assert.Empty(harness.Rooms.Rooms);
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await harness.Rooms.JoinAsync("another"));
    }

    [Fact]
    public async Task LeavingTheRoom_HangsUpEveryCall()
    {
        await using CallsHarness harness = CallsHarness.Create();
        ScriptedSfu sfu = await harness.JoinAsync(FakeRoom.Join(0, 0, FakeRoom.Participant("PA_b", "bob")));
        LiveKitCall bob = await harness.CallAsync("bob");
        await sfu.Room.LeaveAsync().AsTask().WaitAsync(CallsHarness.Timeout);
        Assert.Equal(CallEnd.HungUp, bob.End);
        Assert.Equal(LiveKitRoomState.Left, sfu.Room.State);
        await sfu.Room.LeaveAsync();
    }

    [Fact]
    public async Task RoomJoinedOnDemand_IsLeftWhenItsLastCallEnds()
    {
        await using CallsHarness harness = CallsHarness.Create();
        ScriptedSfu sfu = await harness.JoinAsync(FakeRoom.Join(0, 0, FakeRoom.Participant("PA_b", "bob"), FakeRoom.Participant("PA_c", "carol")));
        LiveKitCall bob = await harness.CallAsync("bob");
        LiveKitCall carol = await harness.CallAsync("carol");

        await bob.HangUpAsync();
        await Task.Delay(Quiet);
        Assert.Equal(LiveKitRoomState.Joined, sfu.Room.State);

        await sfu.LeaveAsync("PA_c", "carol", DisconnectReason.ClientInitiated);
        await CallsHarness.EventuallyAsync(() => sfu.Room.State == LiveKitRoomState.Left, "The empty room was not left.");
        Assert.Equal(LiveKitRoomDisconnectKind.Left, sfu.Room.Disconnect!.Kind);
        Assert.Single(harness.Logs.WithEvent(5506));
        Assert.Equal(CallEnd.RemoteHungUp, carol.End);
    }

    [Fact]
    public async Task RoomWithoutLeaveWhenEmpty_StaysAfterItsLastCall()
    {
        await using CallsHarness harness = CallsHarness.Create();
        ScriptedSfu sfu = await harness.JoinAsync(FakeRoom.Join(0, 0, FakeRoom.Participant("PA_b", "bob")), new LiveKitJoinOptions { LeaveWhenEmpty = false });
        LiveKitCall bob = await harness.CallAsync("bob");
        await bob.HangUpAsync();
        await Task.Delay(Quiet);
        Assert.Equal(LiveKitRoomState.Joined, sfu.Room.State);
    }

    [Fact]
    public async Task RecoveringMembership_DisconnectsTheCalls_AndConnectsThemAgain()
    {
        await using CallsHarness harness = CallsHarness.Create();
        InjectingMembership? membership = null;
        harness.Rooms.Connect = async (options, ct) => membership = new InjectingMembership(await LiveKitConnectionMembership.ConnectAsync(options, ct));
        ScriptedSfu sfu = await harness.JoinAsync(FakeRoom.Join(0, 0, FakeRoom.Participant("PA_b", "bob")));
        LiveKitCall bob = await harness.CallAsync("bob");
        await bob.WaitForConnectedAsync().WaitAsync(CallsHarness.Timeout);
        var states = new List<LiveKitRoomState>();
        Task watching = Task.Run(async () =>
        {
            await foreach (LiveKitRoomEvent next in sfu.Room.ReadEventsAsync())
            {
                if (next is LiveKitRoomStateChangedEvent changed)
                {
                    lock (states)
                    {
                        states.Add(changed.State);
                    }
                }
            }
        });
        await Task.Delay(100);

        membership!.Inject(new LiveKitMembershipRecoveringEvent());
        await CallsHarness.EventuallyAsync(() => bob.State == CallState.Disconnected, "The call did not become disconnected.");
        Assert.Equal(LiveKitRoomState.Reconnecting, sfu.Room.State);
        Assert.NotNull(sfu.Room.ReconnectingSince);

        membership.Inject(new LiveKitMembershipRecoveredEvent());
        await CallsHarness.EventuallyAsync(() => bob.State == CallState.Connected, "The call did not connect again.");
        Assert.Equal(LiveKitRoomState.Joined, sfu.Room.State);
        Assert.Null(sfu.Room.ReconnectingSince);
        Assert.Single(harness.Logs.WithEvent(5504));
        Assert.Single(harness.Logs.WithEvent(5505));

        await sfu.Room.LeaveAsync();
        await watching.WaitAsync(CallsHarness.Timeout);
        Assert.Equal([LiveKitRoomState.Reconnecting, LiveKitRoomState.Joined, LiveKitRoomState.Left], states);
    }

    [Fact]
    public async Task EveryCallLine_CarriesTheCallScope()
    {
        await using CallsHarness harness = CallsHarness.Create();
        ScriptedSfu sfu = await harness.JoinAsync(FakeRoom.Join(0, 0, FakeRoom.Participant("PA_b", "bob", tracks: FakeRoom.AudioTrack("TR_bob"))));
        LiveKitCall bob = await harness.CallAsync("bob");
        await bob.WaitForConnectedAsync().WaitAsync(CallsHarness.Timeout);
        await CallsHarness.EventuallyAsync(() => harness.Logs.WithEvent(5517).Any(), "The call never received bob's track.");
        await sfu.LeaveAsync("PA_b", "bob", DisconnectReason.ClientInitiated);
        await harness.EndedCallAsync("bob");
        await Task.Delay(200);

        int[] callEvents = [5510, 5512, 5513, 5514, 5515, 5516, 5517, 5518, 5519, 5521, 5522, 5523, 5524, 5525, 5526];
        CapturedLog[] lines = [.. harness.Logs.Entries.Where(entry => callEvents.Contains(entry.Event.Id))];
        Assert.Contains(lines, line => line.Event.Id == 5513);
        Assert.All(lines, line =>
        {
            Assert.Equal(bob.Id, line.Scope["CallId"]);
            Assert.Equal("livekit", line.Scope["Route"]);
            Assert.Equal(CallDirection.Inbound, line.Scope["Direction"]);
        });

        // The call's RTP sessions log inside the call's scope too, and room lines carry the room.
        Assert.All(harness.Logs.Entries.Where(entry => entry.Category == "HPD.Audio.Rtp.AudioPipeline"), line => Assert.Equal(bob.Id, line.Scope["CallId"]));
        Assert.All(harness.Logs.WithEvent(5500), line => Assert.Equal(FakeRoom.RoomName, line.Scope["Room"]));
    }

    private static HashSet<string> RoomHarnessSections(string sdp)
    {
        // The mids of rejected (port 0) m-lines.
        var rejected = new HashSet<string>(StringComparer.Ordinal);
        bool portZero = false;
        foreach (string line in sdp.Split('\n').Select(l => l.TrimEnd('\r')))
        {
            if (line.StartsWith("m=", StringComparison.Ordinal))
            {
                portZero = line.Split(' ')[1] == "0";
            }
            else if (line.StartsWith("a=mid:", StringComparison.Ordinal) && portZero)
            {
                rejected.Add(line[6..]);
            }
        }

        return rejected;
    }

    /// <summary>A real membership whose event stream also carries events the test injects (the room client's recovery states).</summary>
    private sealed class InjectingMembership(ILiveKitMembership inner) : ILiveKitMembership
    {
        private readonly Channel<LiveKitRoomEvent> injected = Channel.CreateUnbounded<LiveKitRoomEvent>();

        public void Inject(LiveKitRoomEvent next) => injected.Writer.TryWrite(next);

        public LiveKitRoomInfo Room => inner.Room;

        public LiveKitParticipantInfo LocalParticipant => inner.LocalParticipant;

        public IReadOnlyList<LiveKitRemoteTrack> RemoteTracks => inner.RemoteTracks;

        public IReadOnlyList<LiveKitLocalTrack> PublishedTracks => inner.PublishedTracks;

        public LiveKitRoomDisconnect? Disconnect => inner.Disconnect;

        public RtpBandwidthEstimate? Bandwidth => inner.Bandwidth;

        public bool IsReceiveBandwidthLimited => inner.IsReceiveBandwidthLimited;

        public Task<LiveKitRoomDisconnect> Completion => inner.Completion;

        public async IAsyncEnumerable<LiveKitRoomEvent> ReadEventsAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var merged = Channel.CreateUnbounded<LiveKitRoomEvent>();
            Task real = Task.Run(async () =>
            {
                await foreach (LiveKitRoomEvent next in inner.ReadEventsAsync(cancellationToken))
                {
                    merged.Writer.TryWrite(next);
                }

                merged.Writer.TryComplete();
            }, cancellationToken);
            Task extra = Task.Run(async () =>
            {
                await foreach (LiveKitRoomEvent next in injected.Reader.ReadAllAsync(cancellationToken))
                {
                    merged.Writer.TryWrite(next);
                }
            }, cancellationToken);
            await foreach (LiveKitRoomEvent next in merged.Reader.ReadAllAsync(cancellationToken))
            {
                yield return next;
            }

            injected.Writer.TryComplete();
            await real;
            await extra;
        }

        public Task WaitForMediaConnectedAsync(CancellationToken cancellationToken) => inner.WaitForMediaConnectedAsync(cancellationToken);

        public Task<LiveKitLocalTrack> PublishTrackAsync(LiveKitTrackOptions options, CancellationToken cancellationToken) => inner.PublishTrackAsync(options, cancellationToken);

        public Task SetTrackSettingsAsync(string trackSid, LiveKitTrackSettings settings, CancellationToken cancellationToken) => inner.SetTrackSettingsAsync(trackSid, settings, cancellationToken);

        public Task SetTrackMutedAsync(LiveKitLocalTrack track, bool muted, CancellationToken cancellationToken) => inner.SetTrackMutedAsync(track, muted, cancellationToken);

        public Task UnpublishTrackAsync(LiveKitLocalTrack track, CancellationToken cancellationToken) => inner.UnpublishTrackAsync(track, cancellationToken);

        public Task SetSubscriptionPermissionsAsync(LiveKitSubscriptionPermissions? permissions, CancellationToken cancellationToken) => inner.SetSubscriptionPermissionsAsync(permissions, cancellationToken);

        public Task RefreshSubscriptionsAsync(CancellationToken cancellationToken) => inner.RefreshSubscriptionsAsync(cancellationToken);

        public Task UpdateAttributesAsync(IReadOnlyDictionary<string, string> attributes, CancellationToken cancellationToken) => inner.UpdateAttributesAsync(attributes, cancellationToken);

        public Task SendDataAsync(ReadOnlyMemory<byte> payload, string? topic, IReadOnlyList<string>? destinationIdentities, bool reliable, CancellationToken cancellationToken) =>
            inner.SendDataAsync(payload, topic, destinationIdentities, reliable, cancellationToken);

        public Task SendSipDtmfAsync(int code, string digit, IReadOnlyList<string>? destinationIdentities, CancellationToken cancellationToken) =>
            inner.SendSipDtmfAsync(code, digit, destinationIdentities, cancellationToken);

        public Task LeaveAsync(CancellationToken cancellationToken) => inner.LeaveAsync(cancellationToken);

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    [Fact]
    public async Task StoppingTheRooms_WaitsUntilTheHostHasReportedACallThatWasAlreadyEnding()
    {
        using var reporting = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        await using CallsHarness harness = CallsHarness.Create(host: options => options with
        {
            CallEnded = _ =>
            {
                reporting.Set();
                release.Wait(CallsHarness.Timeout);
            }
        });
        await harness.JoinAsync(FakeRoom.Join(0, 0, FakeRoom.Participant("PA_b", "bob", tracks: FakeRoom.AudioTrack("TR_bob"))));
        LiveKitCall bob = await harness.CallAsync("bob");
        await bob.WaitForConnectedAsync().WaitAsync(CallsHarness.Timeout);
        _ = bob.HangUpAsync().AsTask();
        Assert.True(reporting.Wait(CallsHarness.Timeout));

        // The call ends on its own and the host is still reporting it: stopping the route waits for that report, so that
        // the CallEnded order across routes is the order the routes stopped in. A second is far longer than a stop that
        // does not wait takes.
        Task stopping = harness.Rooms.StopAsync();
        try
        {
            Assert.NotSame(stopping, await Task.WhenAny(stopping, Task.Delay(TimeSpan.FromSeconds(1))));
        }
        finally
        {
            release.Set();
        }

        await stopping.WaitAsync(CallsHarness.Timeout);
    }
}

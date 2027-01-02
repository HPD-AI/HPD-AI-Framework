#nullable enable

using HPD.Audio.Primitives;
using HPD.Calls;
using HPD.Media.Dtls.BouncyCastle.Tests;
using HPD.Media.LiveKit;
using HPD.Media.LiveKit.Protocol;
using HPD.Media.LiveKit.Tests.Fakes;

namespace HPD.Calls.LiveKit.Tests;

// The broadcast to the room (design V-S6 section 4.3).
public sealed partial class LiveKitVideoTests
{
    [Fact]
    public async Task ABroadcast_PublishesItsSoundAtOnce_PermittedFirst_AndIsNoCall()
    {
        await using CallsHarness harness = WithVideo(new FakeVideoCodecs());
        ScriptedSfu sfu = await harness.JoinAsync(FakeRoom.Join(0, 0, Bob(1, Voice())));
        LiveKitCall bob = await ConnectedAsync(harness);

        await using LiveKitRoomBroadcast everyone = await sfu.Room.OpenBroadcastAsync().WaitAsync(CallsHarness.Timeout);

        Assert.Equal(CallState.Connected, everyone.State);
        Assert.Equal([bob], sfu.Room.Calls);
        Assert.False(everyone.Audio.State.CanReceive);
        Assert.True(everyone.Audio.State.CanSend);
        Assert.False(everyone.Video.State.CanReceive);
        Assert.True(everyone.Video.State.CanSend);
        Assert.True(everyone.Screen.State.CanSend);
        AddTrackRequest voice = sfu.AddedTracks.Last();
        Assert.Equal(
            (LiveKitRoomBroadcast.TrackName, LiveKitRoomBroadcast.StreamName, TrackType.Audio),
            (voice.Name, voice.Stream, voice.Type));
        Assert.Equal(2, sfu.AddedTracks.Count());

        // Who may subscribe was sent before the track was asked for.
        List<SignalRequest> requests = [.. sfu.Requests];
        int asked = requests.FindIndex(r => r.AddTrack?.Cid == voice.Cid);
        Assert.Contains(requests.Take(asked), r => r.SubscriptionPermission is not null);
        await PermittedAsync(sfu, "bob", voice.Cid);
        await PermittedAsync(sfu, "bob", bob.Cid);

        Task<AudioPlaybackResult> playing = everyone.Audio.PlayAsync(
            AudioSources.Tone(700, everyone.Audio.Outbound.PreferredFormat!.Value, TimeSpan.FromMilliseconds(200)));
        Assert.Equal(AudioPlaybackOutcome.Completed, (await playing.WaitAsync(CallsHarness.Timeout)).Outcome);
    }

    [Fact]
    public async Task ABroadcast_IsOpenOnce_AndCanBeOpenedAgainAfterItIsHungUp()
    {
        await using CallsHarness harness = WithVideo(new FakeVideoCodecs());
        ScriptedSfu sfu = await harness.JoinAsync(FakeRoom.Join(0, 0, Bob(1, Voice())));
        LiveKitCall bob = await ConnectedAsync(harness);
        LiveKitRoomBroadcast first = await sfu.Room.OpenBroadcastAsync().WaitAsync(CallsHarness.Timeout);
        await Assert.ThrowsAsync<InvalidOperationException>(() => sfu.Room.OpenBroadcastAsync());
        Assert.Equal(CallState.Connected, first.State);
        Assert.True(first.Video.Outbound.TryWrite(Picture(5, 1280, 720)));
        string cid = (await sfu.NextAsync(r => r.AddTrack is { Type: TrackType.Video })).AddTrack!.Cid;
        await PublishedAsync(sfu, cid);
        await PermittedAsync(sfu, "bob", cid);

        await first.HangUpAsync().AsTask().WaitAsync(CallsHarness.Timeout);

        await CallsHarness.EventuallyAsync(() => sfu.Room.Membership.PublishedTracks.Count == 1, "Tracks of the broadcast stayed published.");
        await CallsHarness.EventuallyAsync(
            () => sfu.LastPermission!.TrackPermissions.Single().TrackSids.SequenceEqual([sfu.PublishedSids[bob.Cid]]),
            "The permissions kept the broadcast.");
        Assert.Equal(CallState.Connected, bob.State);

        await using LiveKitRoomBroadcast second = await sfu.Room.OpenBroadcastAsync().WaitAsync(CallsHarness.Timeout);
        Assert.NotEqual(first.Id, second.Id);
        Assert.Equal(2, sfu.Room.Membership.PublishedTracks.Count);
    }

    [Fact]
    public async Task ABroadcast_IsForEverySelectedParticipantAndRecorder_AsTheyComeAndGo()
    {
        await using CallsHarness harness = CallsHarness.Create(host: h => h with { MaxCalls = 1 });
        ScriptedSfu sfu = await harness.JoinAsync(FakeRoom.Join(0, 0, Bob(1, Voice())));
        LiveKitCall bob = await ConnectedAsync(harness);
        await using LiveKitRoomBroadcast everyone = await sfu.Room.OpenBroadcastAsync().WaitAsync(CallsHarness.Timeout);
        string cid = sfu.AddedTracks.Last().Cid;

        // carol is refused a call, the host being full, and watches the broadcast; the recorder may have all.
        await sfu.UpdateAsync(FakeRoom.Participant("PA_c", "carol"));
        await PermittedAsync(sfu, "carol", cid);
        await sfu.UpdateAsync(FakeRoom.Participant("PA_r", "recorder", kind: ParticipantInfo.Types.Kind.Egress));
        await CallsHarness.EventuallyAsync(
            () => sfu.LastPermission!.TrackPermissions.Any(p => p.ParticipantIdentity == "recorder"), "The recorder was not permitted.");
        TrackPermission carol = sfu.LastPermission!.TrackPermissions.Single(p => p.ParticipantIdentity == "carol");
        Assert.False(carol.AllTracks);
        Assert.Equal([sfu.PublishedSids[cid]], carol.TrackSids);
        Assert.True(sfu.LastPermission.TrackPermissions.Single(p => p.ParticipantIdentity == "recorder").AllTracks);
        Assert.Equal([bob], sfu.Room.Calls);

        await sfu.LeaveAsync("PA_c", "carol", DisconnectReason.ClientInitiated);
        await CallsHarness.EventuallyAsync(
            () => sfu.LastPermission!.TrackPermissions.All(p => p.ParticipantIdentity != "carol"), "carol kept the grant.");
    }

    [Fact]
    public async Task ABroadcast_EndsWithTheRoom()
    {
        await using CallsHarness harness = WithVideo(new FakeVideoCodecs());
        ScriptedSfu sfu = await harness.JoinAsync(FakeRoom.Join(0, 0, Bob(1, Voice())));
        await ConnectedAsync(harness);
        LiveKitRoomBroadcast everyone = await sfu.Room.OpenBroadcastAsync().WaitAsync(CallsHarness.Timeout);
        Assert.True(everyone.Video.Outbound.TryWrite(Picture(5, 640, 360)));
        await sfu.NextAsync(r => r.AddTrack is { Type: TrackType.Video });

        await sfu.Room.LeaveAsync().AsTask().WaitAsync(CallsHarness.Timeout);

        Assert.Equal((CallState.Closed, CallEnd.HungUp), (everyone.State, everyone.End));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => sfu.Room.OpenBroadcastAsync());
    }

    [Fact]
    public async Task ABroadcast_EndsWhenTheServerDeletesTheRoom()
    {
        await using CallsHarness harness = WithVideo(new FakeVideoCodecs());
        ScriptedSfu sfu = await harness.JoinAsync(FakeRoom.Join(0, 0, Bob(1, Voice())));
        await ConnectedAsync(harness);
        LiveKitRoomBroadcast everyone = await sfu.Room.OpenBroadcastAsync().WaitAsync(CallsHarness.Timeout);

        await sfu.SendAsync(new SignalResponse { Leave = new LeaveRequest { Action = LeaveRequest.Types.Action.Disconnect, Reason = DisconnectReason.RoomDeleted } });

        await everyone.WaitForEndAsync().WaitAsync(CallsHarness.Timeout);
        await CallsHarness.EventuallyAsync(() => everyone.State == CallState.Closed, "The broadcast was not closed.");
        Assert.Equal(CallEnd.RemoteHungUp, everyone.End);
    }

    [Fact]
    public async Task ABroadcast_SurvivesARejoin_WithTheSameTracksAndSizes()
    {
        var codecs = new FakeVideoCodecs();
        await using CallsHarness harness = WithVideo(codecs);
        ScriptedSfu sfu = await harness.JoinAsync(FakeRoom.Join(0, 0, Bob(1, Voice())));
        await ConnectedAsync(harness);
        await using LiveKitRoomBroadcast everyone = await sfu.Room.OpenBroadcastAsync().WaitAsync(CallsHarness.Timeout);
        string voice = sfu.AddedTracks.Last().Cid;
        Assert.True(everyone.Video.Outbound.TryWrite(Picture(5, 1280, 720)));
        AddTrackRequest first = (await sfu.NextAsync(r => r.AddTrack is { Type: TrackType.Video })).AddTrack!;
        await PublishedAsync(sfu, first.Cid);

        await using ScriptedSfu replacement = await RejoinAsync(harness, sfu);

        AddTrackRequest again = (await replacement.NextAsync(r => r.AddTrack is { Type: TrackType.Video })).AddTrack!;
        Assert.Equal((first.Cid, Layers(first)), (again.Cid, Layers(again)));
        await replacement.NextAsync(r => r.AddTrack?.Cid == voice);
        await CallsHarness.EventuallyAsync(() => everyone.State == CallState.Connected, "The broadcast did not connect again.");
        await PermittedAsync(replacement, "bob", voice);
        await PermittedAsync(replacement, "bob", again.Cid);
        Assert.Null(everyone.End);
    }

    [Fact]
    public async Task ABroadcast_SurvivesAResume()
    {
        await using CallsHarness harness = WithVideo(new FakeVideoCodecs());
        ScriptedSfu sfu = await harness.JoinAsync(FakeRoom.Join(0, 0, Bob(1, Voice())));
        await ConnectedAsync(harness);
        await using LiveKitRoomBroadcast everyone = await sfu.Room.OpenBroadcastAsync().WaitAsync(CallsHarness.Timeout);
        Assert.True(everyone.Video.Outbound.TryWrite(Picture(5, 640, 360)));
        LiveKitLocalTrack picture = await PublishedAsync(sfu, (await sfu.NextAsync(r => r.AddTrack is { Type: TrackType.Video })).AddTrack!.Cid);
        await sfu.SendAsync(Qualities(picture.Sid, 0b001));
        await CallsHarness.EventuallyAsync(() => picture.Sender.IsSuspended(new(1)), "The large size stayed on.");

        sfu.Session.Abort();
        await CallsHarness.EventuallyAsync(() => everyone.State == CallState.Disconnected, "The broadcast did not become disconnected.");
        FakeSignalSession resumed = await harness.Server.AcceptAsync(CallsHarness.Timeout);
        sfu.Resume(resumed);
        await resumed.SendAsync(new SignalResponse { Reconnect = new ReconnectResponse() });

        await CallsHarness.EventuallyAsync(() => everyone.State == CallState.Connected, "The broadcast did not connect again.");
        SyncState sync = (await sfu.NextAsync(r => r.SyncState is not null)).SyncState!;
        Assert.Contains(sync.PublishTracks, t => t.Track!.Sid == picture.Sid);
        Assert.Equal(2, sfu.AddedTracks.Count(add => add.Name == LiveKitRoomBroadcast.TrackName));
        Assert.True(picture.Sender.IsSuspended(new(1)));
    }

    private static Task PermittedAsync(ScriptedSfu sfu, string identity, string cid) => CallsHarness.EventuallyAsync(
        () => sfu.PublishedSids.TryGetValue(cid, out string? sid) &&
            sfu.LastPermission?.TrackPermissions.FirstOrDefault(p => p.ParticipantIdentity == identity)?.TrackSids.Contains(sid) == true,
        identity + " was not permitted.");
}

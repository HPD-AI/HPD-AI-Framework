#nullable enable

using HPD.Calls;
using HPD.Media.Congestion;
using HPD.Media.LiveKit;
using HPD.Media.LiveKit.Tests.Fakes;
using HPD.Media.RtpTransport;
using HPD.Media.WebRTC;

namespace HPD.Calls.LiveKit.Tests;

/// <summary>
/// The room's bandwidth estimate in <see cref="CallStatistics"/> (Q8a): a LiveKit call reports the target of its room's one peer connection, and an available
/// rate only once feedback measured it. LiveKit negotiates transport-wide congestion control for video only, so on an audio-only room the available rate stays null.
/// </summary>
public sealed class LiveKitBandwidthTests
{
    private static RtpBandwidthEstimate Estimate(BandwidthState state, long target) => new() { State = state, TargetBitrate = target, StableTargetBitrate = target, PacingBitrate = target * 2 };

    /// <summary>A real membership whose bandwidth the test scripts, to hold the states a real room passes through only briefly.</summary>
    internal sealed class ScriptedBandwidthMembership(ILiveKitMembership inner) : ILiveKitMembership
    {
        private RtpBandwidthEstimate? scripted;
        private bool useScript;

        /// <summary>Makes the membership report <paramref name="estimate"/> (null for no peer) in place of the room client's.</summary>
        public void Script(RtpBandwidthEstimate? estimate)
        {
            scripted = estimate;
            useScript = true;
        }

        public void Unscript() => useScript = false;

        public ILiveKitMembership Inner => inner;

        public RtpBandwidthEstimate? Bandwidth => useScript ? scripted : inner.Bandwidth;

        /// <summary>Gets or sets a value indicating whether the path to this side counts as limited, whatever the room client finds.</summary>
        public bool ReceiveLimited { get; set; }

        public bool IsReceiveBandwidthLimited => ReceiveLimited || inner.IsReceiveBandwidthLimited;

        public LiveKitRoomInfo Room => inner.Room;

        public LiveKitParticipantInfo LocalParticipant => inner.LocalParticipant;

        public IReadOnlyList<LiveKitRemoteTrack> RemoteTracks => inner.RemoteTracks;

        public IReadOnlyList<LiveKitLocalTrack> PublishedTracks => inner.PublishedTracks;

        public LiveKitRoomDisconnect? Disconnect => inner.Disconnect;

        public Task<LiveKitRoomDisconnect> Completion => inner.Completion;

        public IAsyncEnumerable<LiveKitRoomEvent> ReadEventsAsync(CancellationToken cancellationToken) => inner.ReadEventsAsync(cancellationToken);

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

    private static (CallsHarness Harness, Func<ScriptedBandwidthMembership> Membership) Create()
    {
        CallsHarness harness = CallsHarness.Create();
        ScriptedBandwidthMembership? membership = null;
        harness.Rooms.Connect = async (options, ct) => membership = new ScriptedBandwidthMembership(await LiveKitConnectionMembership.ConnectAsync(options, ct));
        return (harness, () => membership!);
    }

    [Fact]
    public async Task ACallBeforeTheRoomHasAConnectedPeer_ReportsNullForBoth()
    {
        (CallsHarness harness, Func<ScriptedBandwidthMembership> membership) = Create();
        await using CallsHarness owned = harness;
        await harness.JoinAsync(FakeRoom.Join(0, 0, FakeRoom.Participant("PA_b", "bob")));
        LiveKitCall bob = await harness.CallAsync("bob");

        membership().Script(null);

        CallStatistics statistics = bob.Statistics;
        Assert.Null(statistics.AvailableBitrate);
        Assert.Null(statistics.TargetBitrate);
    }

    [Fact]
    public async Task OnAnAudioOnlyRoom_TheTargetIsThereAndTheAvailableRateIsNull_UntilFeedbackMeasuresIt()
    {
        (CallsHarness harness, Func<ScriptedBandwidthMembership> membership) = Create();
        await using CallsHarness owned = harness;
        await harness.JoinAsync(FakeRoom.Join(0, 0, FakeRoom.Participant("PA_b", "bob"), FakeRoom.Participant("PA_c", "carol")));
        LiveKitCall bob = await harness.CallAsync("bob");
        LiveKitCall carol = await harness.CallAsync("carol");

        // The room negotiated no congestion feedback: its estimate is the start rate and says NoFeedback.
        membership().Script(Estimate(BandwidthState.NoFeedback, 300_000));
        Assert.Null(bob.Statistics.AvailableBitrate);
        Assert.Equal(300_000, bob.Statistics.TargetBitrate);

        // The estimate is the room's: every call in it reports the same one.
        membership().Script(Estimate(BandwidthState.Increasing, 850_000));
        Assert.Equal(850_000, bob.Statistics.AvailableBitrate);
        Assert.Equal(850_000, bob.Statistics.TargetBitrate);
        Assert.Equal(bob.Statistics.AvailableBitrate, carol.Statistics.AvailableBitrate);
        Assert.Equal(bob.Statistics.TargetBitrate, carol.Statistics.TargetBitrate);

        foreach (BandwidthState state in new[] { BandwidthState.Holding, BandwidthState.Decreasing, BandwidthState.Probing })
        {
            membership().Script(Estimate(state, 400_000));
            Assert.Equal(400_000, bob.Statistics.AvailableBitrate);
        }
    }

    /// <summary>Whether the room's estimate is present exactly while its peer connection is connected (or disconnected and may recover), read twice around the state so a change between reads is skipped.</summary>
    private static void AssertEstimateFollowsThePeerState(LiveKitRoomConnection connection)
    {
        WebRtcPeerConnectionState before = connection.MediaState;
        RtpBandwidthEstimate? estimate = connection.Bandwidth;
        WebRtcPeerConnectionState after = connection.MediaState;
        if (before == after)
        {
            bool usable = before is WebRtcPeerConnectionState.Connected or WebRtcPeerConnectionState.Disconnected;
            Assert.True(usable == estimate.HasValue, $"The peer connection is {before} and the estimate is {(estimate.HasValue ? "present" : "null")}.");
        }
    }

    [Fact]
    public async Task AcrossARejoin_TheRoomHasNoEstimateWhileItsNewPeerConnects_AndTheCallReportsTheNewPeersValueAfter()
    {
        (CallsHarness harness, Func<ScriptedBandwidthMembership> membership) = Create();
        await using CallsHarness owned = harness;
        ScriptedSfu sfu = await harness.JoinAsync(FakeRoom.Join(0, 0, FakeRoom.Participant("PA_b", "bob", tracks: FakeRoom.AudioTrack("TR_bob"))));
        LiveKitCall bob = await harness.CallAsync("bob");
        await bob.WaitForConnectedAsync().WaitAsync(CallsHarness.Timeout);
        LiveKitRoomConnection connection = ((LiveKitConnectionMembership)GetInner(membership())).Connection;
        WebRtcPeerConnection oldPeer = connection.Peer;
        Assert.True(bob.Statistics.TargetBitrate > 0, "The connected room reported no target.");

        // A full rejoin: the old peer connection is closed and the new one connects.
        await sfu.SendAsync(new HPD.Media.LiveKit.Protocol.SignalResponse { Leave = new HPD.Media.LiveKit.Protocol.LeaveRequest { Action = HPD.Media.LiveKit.Protocol.LeaveRequest.Types.Action.Reconnect, Reason = HPD.Media.LiveKit.Protocol.DisconnectReason.StateMismatch, CanReconnect = true } });
        FakeSignalSession rejoin = await harness.Server.AcceptAsync(CallsHarness.Timeout);
        await using var replacement = new ScriptedSfu(rejoin) { HoldPublishes = true, Room = sfu.Room };
        replacement.Start();
        HPD.Media.LiveKit.Protocol.JoinResponse join = FakeRoom.Join(0, 0, FakeRoom.Participant("PA_b", "bob", tracks: FakeRoom.AudioTrack("TR_bob")));
        join.Participant = FakeRoom.Participant("PA_local2", FakeRoom.LocalIdentity);
        await rejoin.SendAsync(new HPD.Media.LiveKit.Protocol.SignalResponse { Join = join });
        await CallsHarness.EventuallyAsync(() => bob.State == CallState.Disconnected, "The call did not become disconnected.");

        // Between the peers the call has no estimate (the room reports none: the new peer connection is not connected yet, or the peer is gone).
        membership().Script(null);
        Assert.Null(bob.Statistics.TargetBitrate);
        Assert.Null(bob.Statistics.AvailableBitrate);
        membership().Unscript();

        // Whatever state the new peer connection passes through, the room's estimate is present exactly while it is connected.
        using var limit = new CancellationTokenSource(CallsHarness.Timeout);
        while (connection.Peer == oldPeer || connection.MediaState != WebRtcPeerConnectionState.Connected)
        {
            AssertEstimateFollowsThePeerState(connection);
            await Task.Delay(1, limit.Token);
        }

        replacement.ReleasePublish(bob.Cid);
        await CallsHarness.EventuallyAsync(() => bob.State == CallState.Connected, "The call did not connect again.");
        Assert.Equal(WebRtcPeerConnectionState.Closed, oldPeer.State);
        Assert.NotSame(oldPeer, connection.Peer);
        AssertEstimateFollowsThePeerState(connection);
        Assert.True(bob.Statistics.TargetBitrate > 0, "The new peer's estimate was never reported.");
    }

    private static ILiveKitMembership GetInner(ScriptedBandwidthMembership membership) => membership.Inner;

    [Fact]
    public async Task TheRoomConnectionsBandwidth_IsTheRoomPeerConnectionsTransportEstimate_AndEndsWithTheMembership()
    {
        (CallsHarness harness, Func<ScriptedBandwidthMembership> membership) = Create();
        await using CallsHarness owned = harness;
        await harness.JoinAsync(FakeRoom.Join(0, 0, FakeRoom.Participant("PA_b", "bob")));
        LiveKitCall bob = await harness.CallAsync("bob");
        await bob.WaitForConnectedAsync().WaitAsync(CallsHarness.Timeout);
        LiveKitRoomConnection connection = ((LiveKitConnectionMembership)GetInner(membership())).Connection;

        RtpBandwidthEstimate estimate = connection.Bandwidth!.Value;
        Assert.True(estimate.TargetBitrate > 0);
        Assert.True(bob.Statistics.TargetBitrate > 0);

        // An audio-only room negotiates no congestion feedback, so the estimate measures nothing and the call reports no available rate.
        Assert.Equal(BandwidthState.NoFeedback, estimate.State);
        Assert.Equal(RtpFeedbackMechanism.None, estimate.FeedbackMechanism);
        Assert.Null(bob.Statistics.AvailableBitrate);

        // The membership ended: the peer connection is closed and the room has no estimate.
        await connection.LeaveAsync();
        await CallsHarness.EventuallyAsync(() => connection.Bandwidth is null, "A left room still reported an estimate.");
        AssertEstimateFollowsThePeerState(connection);
    }
}

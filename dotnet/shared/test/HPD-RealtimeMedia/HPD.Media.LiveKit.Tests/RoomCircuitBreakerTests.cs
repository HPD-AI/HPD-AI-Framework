#nullable enable

using HPD.Media.Congestion;
using HPD.Media.LiveKit.Protocol;
using HPD.Media.LiveKit.Tests.Fakes;
using HPD.Media.RtpTransport;
using HPD.Media.WebRTC;

namespace HPD.Media.LiveKit.Tests;

public sealed partial class RoomReconnectionTests
{
    private static readonly TimeSpan BreakerInterval = TimeSpan.FromSeconds(20);

    /// <summary>Delivers the stop the way the peer connection reports it (its own raising is covered with a real transport in the WebRTC tests).</summary>
    private static void Stop(RoomHarness harness, WebRtcPeerConnection peer, CircuitBreakerReason reason) =>
        harness.Room.SimulatePeerEvent(peer, new WebRtcPeerConnectionEvent
        {
            Kind = WebRtcPeerConnectionEventKind.CircuitBreakerStopped,
            CircuitBreakerTrip = new RtpCircuitBreakerTrip(reason, CircuitBreakerAction.Stop, BreakerInterval)
        });

    /// <summary>
    /// The RFC 8083 circuit breaker stopped the room peer's RTP, which is final for its transport (V-S2 design section 4.5): a resume would reuse the
    /// stopped transport, so the room rejoins on a new peer connection, and no sooner than the trip's triggering interval (here on a stepped clock).
    /// A second report of the same stop is no second rejoin. The stop is delivered as the peer connection reports it.
    /// </summary>
    [Fact]
    public async Task CircuitBreakerStop_RejoinsOnANewPeerConnection_NotBeforeTheTriggeringInterval_AndNeverResumes()
    {
        var time = new SteppedTimeProvider();
        (RoomHarness harness, _, _) = await JoinWithTrackAsync(o => o with { TimeProvider = time });
        await using RoomHarness owned = harness;
        int Upgrades() => harness.Server.Requests.Count(r => r.Path.EndsWith("/rtc/v1", StringComparison.Ordinal));
        int before = Upgrades();
        WebRtcPeerConnection old = harness.Room.Peer;

        Stop(harness, old, CircuitBreakerReason.RtcpTimeout);

        Assert.Equal(WebRtcPeerConnectionState.Failed, (await harness.NextEventAsync<LiveKitMediaStateChangedEvent>(e => e.State == WebRtcPeerConnectionState.Failed)).State);
        await harness.NextEventAsync<LiveKitConnectionStateChangedEvent>(e => e.State == LiveKitRoomConnectionState.Reconnecting);

        // The same stop reported again for the same peer connection starts nothing.
        Stop(harness, old, CircuitBreakerReason.RtcpTimeout);

        // Nothing starts while the interval has not passed (the back-off alone would start the first attempt at once).
        await Task.Delay(Quiet);
        time.Advance(BreakerInterval - TimeSpan.FromMilliseconds(100));
        await Task.Delay(Quiet);
        Assert.Equal(before, Upgrades());
        Assert.Same(old, harness.Room.Peer);

        time.Advance(TimeSpan.FromMilliseconds(100));
        FakeSignalSession rejoin = await harness.NextSessionAsync();
        Assert.False(rejoin.Join.Reconnect);
        Assert.Equal("", rejoin.Join.ParticipantSid);
        Assert.Equal(before + 1, Upgrades());
        LiveKitReconnectingEvent attempt = await harness.NextEventAsync<LiveKitReconnectingEvent>();
        Assert.Equal((LiveKitReconnectKind.Rejoin, 1), (attempt.Kind, attempt.Attempt));

        // The join answers it with a new peer connection; the stopped one is gone.
        await harness.ReplaceSfuAsync();
        JoinResponse join = FakeRoom.Join(0, 0, FakeRoom.Participant("PA_b", "bob", tracks: FakeRoom.AudioTrack("TR_b")));
        join.Participant = FakeRoom.Participant("PA_local2", FakeRoom.LocalIdentity);
        await rejoin.SendAsync(new SignalResponse { Join = join });
        await EventuallyAsync(() => !ReferenceEquals(harness.Room.Peer, old), "the new peer connection");
        Assert.NotSame(old.Transport, harness.Room.Peer.Transport);

        // One stop, one rejoin: no resume at any time, and no second attempt.
        Assert.Equal(before + 1, Upgrades());
        Assert.DoesNotContain(harness.Seen, e => e is LiveKitReconnectingEvent { Kind: LiveKitReconnectKind.Resume });
    }

    /// <summary>A stop reported while a resume is in flight fails that attempt: the next one rejoins, after the interval.</summary>
    [Fact]
    public async Task CircuitBreakerStop_DuringAResume_FailsItAndRejoinsAfterTheInterval()
    {
        var time = new SteppedTimeProvider();
        (RoomHarness harness, _, _) = await JoinWithTrackAsync(o => o with { TimeProvider = time });
        await using RoomHarness owned = harness;
        WebRtcPeerConnection old = harness.Room.Peer;
        int Upgrades() => harness.Server.Requests.Count(r => r.Path.EndsWith("/rtc/v1", StringComparison.Ordinal));

        harness.Session.Abort();
        FakeSignalSession resumed = await harness.NextSessionAsync();
        Assert.True(resumed.Join.Reconnect);
        int before = Upgrades();

        Stop(harness, old, CircuitBreakerReason.Congestion);

        await Task.Delay(Quiet);
        time.Advance(BreakerInterval - TimeSpan.FromMilliseconds(100));
        await Task.Delay(Quiet);
        Assert.Equal(before, Upgrades());

        time.Advance(TimeSpan.FromMilliseconds(100));
        FakeSignalSession rejoin = await harness.NextSessionAsync();
        Assert.False(rejoin.Join.Reconnect);
        LiveKitReconnectingEvent first = await harness.NextEventAsync<LiveKitReconnectingEvent>();
        Assert.Equal(LiveKitReconnectKind.Resume, first.Kind);
        LiveKitReconnectingEvent second = await harness.NextEventAsync<LiveKitReconnectingEvent>();
        Assert.Equal((LiveKitReconnectKind.Rejoin, 2), (second.Kind, second.Attempt));
    }

    /// <summary>When the recovery gives up, the membership ends as for any media failure: <see cref="LiveKitRoomDisconnectKind.ReconnectFailed"/>.</summary>
    [Fact]
    public async Task CircuitBreakerStop_WhenTheReconnectTimeoutPassesFirst_EndsTheMembership()
    {
        var time = new SteppedTimeProvider();
        (RoomHarness harness, _, _) = await JoinWithTrackAsync(o => o with { TimeProvider = time, ReconnectTimeout = TimeSpan.FromSeconds(10) });
        await using RoomHarness owned = harness;

        Stop(harness, harness.Room.Peer, CircuitBreakerReason.MediaTimeout);
        await harness.NextEventAsync<LiveKitConnectionStateChangedEvent>(e => e.State == LiveKitRoomConnectionState.Reconnecting);
        await Task.Delay(Quiet);
        time.Advance(TimeSpan.FromSeconds(10));

        LiveKitRoomDisconnect disconnect = await harness.Room.Completion.WaitAsync(RoomHarness.Timeout);
        Assert.Equal(LiveKitRoomDisconnectKind.ReconnectFailed, disconnect.Kind);
    }
}

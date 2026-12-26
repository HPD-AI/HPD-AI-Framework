#nullable enable

using System.Text.RegularExpressions;
using HPD.Media.LiveKit.Protocol;
using HPD.Media.LiveKit.Tests.Fakes;
using HPD.Media.WebRTC;

namespace HPD.Media.LiveKit.Tests;

/// <summary>
/// Session recovery (design T-S9 section 6.4) against the scripted signal server, with a real peer connection as the SFU:
/// every trigger (signal loss, keepalive timeout, media disconnected, a failed peer connection, the server's RESUME,
/// RECONNECT and DISCONNECT, RoomMoved, a refused resume), the resume sequence (reconnect response first, sync state, ICE
/// restart with new credentials), the full rejoin (republished tracks with the same cid, rebuilt permissions and
/// subscriptions, participants matched by identity), requests deferred during recovery, the back-off schedule with its
/// jitter bounds on a stepped clock, the reconnect timeout, and the one-track-per-source subscription.
/// </summary>
public sealed partial class RoomReconnectionTests
{
    private static readonly TimeSpan Quiet = TimeSpan.FromMilliseconds(600);

    [Fact]
    public void Backoff_FollowsTheSchedule_WithTwentyPercentJitter()
    {
        double[] seconds = [0, 0.3, 1.2, 2.7, 4.8, 7, 7, 7];
        for (int attempt = 0; attempt < seconds.Length; attempt++)
        {
            TimeSpan delay = TimeSpan.FromSeconds(seconds[attempt]);
            Assert.Equal(delay, LiveKitReconnectBackoff.BaseDelay(attempt));
            AssertClose(delay * 0.8, LiveKitReconnectBackoff.Delay(attempt, 0));
            AssertClose(delay, LiveKitReconnectBackoff.Delay(attempt, 0.5));
            AssertClose(delay * 1.2, LiveKitReconnectBackoff.Delay(attempt, 1));
        }

        var random = new Random(7);
        for (int i = 0; i < 1000; i++)
        {
            int attempt = random.Next(0, 12);
            TimeSpan delay = LiveKitReconnectBackoff.Delay(attempt, random.NextDouble());
            TimeSpan baseDelay = LiveKitReconnectBackoff.BaseDelay(attempt);
            Assert.InRange(delay, baseDelay * 0.8, baseDelay * 1.2);
        }
    }

    [Fact]
    public async Task SignalLoss_Resumes_ReconnectResponseFirst_SyncState_IceRestart_AndDeferredRequestsRunAfter()
    {
        (RoomHarness harness, LiveKitLocalTrack track, SessionDescription lastOffer) = await JoinWithTrackAsync();
        await using RoomHarness owned = harness;
        WebRtcTransceiver transceiver = track.Transceiver;
        LiveKitRemoteTrack remote = Assert.Single(harness.Room.RemoteTracks);

        harness.Session.Abort();
        FakeSignalSession resumed = await harness.NextSessionAsync();
        Assert.True(resumed.Join.Reconnect);
        Assert.Equal(FakeRoom.LocalSid, resumed.Join.ParticipantSid);
        Assert.Equal(ReconnectReason.RrSignalDisconnected, resumed.Join.ReconnectReason);
        Assert.Equal("Bearer test.token.value", resumed.Request.Header("authorization"));

        // A request made while the session is being recovered waits for it.
        Task<LiveKitLocalTrack> deferred = harness.Room.PublishTrackAsync(new LiveKitTrackOptions { Cid = "c2" });
        Assert.Equal(LiveKitRoomConnectionState.Reconnecting, harness.Room.State);

        // Anything before the reconnect response belongs to the old connection and is dropped.
        await resumed.SendAsync(FakeRoom.Update(FakeRoom.Participant("PA_z", "zed")));
        var reconnect = new ReconnectResponse { LastMessageSeq = 0 };
        reconnect.IceServers.Add(new ICEServer { Urls = { "turn:127.0.0.1:3478?transport=udp" }, Username = "fresh-user", Credential = "fresh-credential" });
        await resumed.SendAsync(new SignalResponse { Reconnect = reconnect });

        SyncState sync = (await resumed.NextAsync(SignalRequest.MessageOneofCase.SyncState)).SyncState!;
        Assert.Equal("offer", sync.Offer!.Type);
        Assert.Equal(lastOffer.Id, sync.Offer.Id);
        Assert.Equal(lastOffer.Sdp, sync.Offer.Sdp);
        Assert.Equal("answer", sync.Answer!.Type);
        Assert.Equal(lastOffer.Id, sync.Answer.Id);
        Assert.True(sync.Subscription!.Subscribe);
        Assert.Equal(["TR_b"], sync.Subscription.TrackSids);
        Assert.Equal("PA_b", Assert.Single(sync.Subscription.ParticipantTracks).ParticipantSid);
        TrackPublishedResponse published = Assert.Single(sync.PublishTracks);
        Assert.Equal("c1", published.Cid);
        Assert.Equal("TR_c1", published.Track!.Sid);
        Assert.Empty(sync.DataChannels);
        Assert.Empty(sync.DatachannelReceiveStates);
        Assert.False(deferred.IsCompleted);

        // The ICE restart offer: new credentials, the same m-lines.
        SessionDescription restart = await harness.NextOfferAsync();
        Assert.Equal(lastOffer.Id + 1, restart.Id);
        Assert.NotEqual(Attribute(lastOffer.Sdp, "ice-ufrag"), Attribute(restart.Sdp, "ice-ufrag"));
        Assert.NotEqual(Attribute(lastOffer.Sdp, "ice-pwd"), Attribute(restart.Sdp, "ice-pwd"));
        Assert.Equal(RoomHarness.Directions(lastOffer.Sdp), RoomHarness.Directions(restart.Sdp));
        await harness.AnswerAsync(restart, new Dictionary<string, string> { ["0"] = "TR_b" });

        await harness.NextEventAsync<LiveKitConnectionStateChangedEvent>(e => e.State == LiveKitRoomConnectionState.Reconnecting);
        LiveKitReconnectingEvent attempt = await harness.NextEventAsync<LiveKitReconnectingEvent>();
        Assert.Equal((LiveKitReconnectKind.Resume, 1), (attempt.Kind, attempt.Attempt));
        await harness.NextEventAsync<LiveKitConnectionStateChangedEvent>(e => e.State == LiveKitRoomConnectionState.Connected);
        LiveKitReconnectedEvent recovered = await harness.NextEventAsync<LiveKitReconnectedEvent>();
        Assert.Equal((LiveKitReconnectKind.Resume, 1), (recovered.Kind, recovered.Attempts));
        Assert.Equal(LiveKitRoomConnectionState.Connected, harness.Room.State);
        Assert.DoesNotContain(harness.Room.Participants, p => p.Identity == "zed");
        Assert.Same(transceiver, track.Transceiver);
        Assert.Equal("TR_c1", track.Sid);

        // The subscribed track stays as it was: sequence numbers and timestamps that start over after the resume are the
        // receiver's to resynchronize (RFC 3550 appendix A.1), not a new subscription.
        Assert.Same(remote, Assert.Single(harness.Room.RemoteTracks));
        Assert.DoesNotContain(harness.Seen, e => e is LiveKitRemoteTrackUnsubscribedEvent);
        Assert.Single(harness.Seen, e => e is LiveKitRemoteTrackSubscribedEvent);
        Assert.Equal(WebRtcPeerConnectionState.Connected, harness.Room.MediaState);

        // The deferred publish runs once the session is back.
        Assert.Equal("c2", (await resumed.NextAsync(SignalRequest.MessageOneofCase.AddTrack)).AddTrack!.Cid);
        await harness.AnswerAsync(await harness.NextOfferAsync(), new Dictionary<string, string> { ["0"] = "TR_b" });
        await resumed.SendAsync(new SignalResponse { TrackPublished = new TrackPublishedResponse { Cid = "c2", Track = new TrackInfo { Sid = "TR_c2" } } });
        Assert.Equal("TR_c2", (await deferred.WaitAsync(RoomHarness.Timeout)).Sid);
    }

    [Fact]
    public async Task ServerResume_ResumesAtOnce_OnANewConnection()
    {
        (RoomHarness harness, _, _) = await JoinWithTrackAsync();
        await using RoomHarness owned = harness;
        FakeSignalSession old = harness.Session;
        await old.SendAsync(new SignalResponse { Leave = new LeaveRequest { Action = LeaveRequest.Types.Action.Resume, Reason = DisconnectReason.SignalClose, CanReconnect = true } });

        FakeSignalSession resumed = await harness.NextSessionAsync();
        Assert.True(resumed.Join.Reconnect);
        Assert.Equal(FakeRoom.LocalSid, resumed.Join.ParticipantSid);
        await old.Completion.WaitAsync(RoomHarness.Timeout);
        await CompleteResumeAsync(harness, resumed);

        LiveKitServerLeaveEvent leave = await harness.NextEventAsync<LiveKitServerLeaveEvent>();
        Assert.Equal(LiveKitLeaveAction.Resume, leave.Action);
        Assert.Equal(LiveKitReconnectKind.Resume, (await harness.NextEventAsync<LiveKitReconnectedEvent>()).Kind);
    }

    [Fact]
    public async Task KeepaliveTimeout_Resumes()
    {
        await using RoomHarness harness = await RoomHarness.StartAsync(join: FakeRoom.Join(pingInterval: 1, pingTimeout: 2));
        harness.Server.AnswerPings = false;
        FakeSignalSession resumed = await harness.NextSessionAsync(TimeSpan.FromSeconds(10));
        Assert.True(resumed.Join.Reconnect);
        Assert.Equal(ReconnectReason.RrSignalDisconnected, resumed.Join.ReconnectReason);
    }

    [Fact]
    public async Task MediaDisconnected_LongerThanResumeAfter_Resumes()
    {
        (RoomHarness harness, _, _) = await JoinWithTrackAsync(o => o with { ResumeAfter = TimeSpan.FromMilliseconds(500) });
        await using RoomHarness owned = harness;

        // The SFU stops answering ICE consent: the peer connection becomes disconnected, and half a second later resumes.
        await harness.Sfu.DisposeAsync();
        LiveKitMediaStateChangedEvent down = await harness.NextEventAsync<LiveKitMediaStateChangedEvent>(e => e.State == WebRtcPeerConnectionState.Disconnected, TimeSpan.FromSeconds(20));
        Assert.NotNull(down);
        FakeSignalSession resumed = await harness.NextSessionAsync(TimeSpan.FromSeconds(10));
        Assert.True(resumed.Join.Reconnect);
        Assert.Equal(ReconnectReason.RrPublisherFailed, resumed.Join.ReconnectReason);
    }

    [Fact]
    public async Task FailedPeerConnection_IsReplacedByAFullRejoin()
    {
        await using RoomHarness harness = await RoomHarness.StartAsync();
        SessionDescription offer = await harness.NextOfferAsync();

        // An answer whose DTLS fingerprint is not the SFU's: the handshake's identity check fails the peer connection.
        WebRtcRemoteOfferResult result = await harness.Sfu.SetRemoteOfferAsync(offer.Sdp);
        Assert.Equal(WebRtcSessionStatus.Success, result.Status);
        foreach (WebRtcTransceiver added in result.Added)
        {
            added.Direction = HPD.Media.Sdp.SdpMediaDirection.SendOnly;
        }

        string answer = (await harness.Sfu.CreateAnswerAsync()).Sdp;
        string forged = FingerprintPattern().Replace(answer, m => m.Groups[1].Value + (m.Groups[2].Value == "00" ? "11" : "00"), 1);
        Assert.NotEqual(answer, forged);
        await harness.Session.SendAsync(new SignalResponse { Answer = new SessionDescription { Type = "answer", Sdp = forged, Id = offer.Id } });

        Assert.Equal(WebRtcPeerConnectionState.Failed, (await harness.NextEventAsync<LiveKitMediaStateChangedEvent>(e => e.State == WebRtcPeerConnectionState.Failed)).State);
        FakeSignalSession rejoin = await harness.NextSessionAsync();
        Assert.False(rejoin.Join.Reconnect);
        Assert.Equal("", rejoin.Join.ParticipantSid);
        Assert.Equal(LiveKitReconnectKind.Rejoin, (await harness.NextEventAsync<LiveKitReconnectingEvent>()).Kind);
    }

    [Fact]
    public async Task StateMismatch_Rejoins_RepublishingWithTheSameCid_RebuildingPermissionsAndSubscriptions_MatchingParticipantsByIdentity()
    {
        (RoomHarness harness, LiveKitLocalTrack track, _) = await JoinWithTrackAsync(
            others: [FakeRoom.Participant("PA_c", "carol")],
            permissions: new LiveKitSubscriptionPermissions(false, [new LiveKitTrackPermission("bob", AllTracks: false, ["c1"])]));
        await using RoomHarness owned = harness;
        WebRtcTransceiver before = track.Transceiver;
        Task server = Task.Run(async () =>
        {
            UpdateParticipantMetadata update = (await harness.Session.NextAsync(SignalRequest.MessageOneofCase.UpdateMetadata)).UpdateMetadata!;
            await harness.Session.SendAsync(new SignalResponse { RequestResponse = new RequestResponse { RequestId = update.RequestId, UpdateMetadata = update } });
            ParticipantInfo self = FakeRoom.Participant(FakeRoom.LocalSid, FakeRoom.LocalIdentity, version: 2);
            self.Attributes["mood"] = "calm";
            await harness.Session.SendAsync(FakeRoom.Update(self));
        });
        await harness.Room.UpdateLocalParticipantAsync(new Dictionary<string, string> { ["mood"] = "calm" }).WaitAsync(RoomHarness.Timeout);
        await server.WaitAsync(RoomHarness.Timeout);
        await harness.NextEventAsync<LiveKitLocalParticipantUpdatedEvent>(e => e.Participant.Attributes.ContainsKey("mood"));

        await harness.Session.SendAsync(new SignalResponse { Leave = new LeaveRequest { Action = LeaveRequest.Types.Action.Reconnect, Reason = DisconnectReason.StateMismatch, CanReconnect = true } });
        FakeSignalSession rejoin = await harness.NextSessionAsync();
        Assert.False(rejoin.Join.Reconnect);
        Assert.Equal("calm", rejoin.Join.ParticipantAttributes["mood"]);
        await harness.ReplaceSfuAsync();

        // The new participant: bob is still here, carol left meanwhile, dave joined.
        JoinResponse join = FakeRoom.Join(0, 0,
            FakeRoom.Participant("PA_b", "bob", tracks: FakeRoom.AudioTrack("TR_b")),
            FakeRoom.Participant("PA_d", "dave"));
        join.Participant = FakeRoom.Participant("PA_local2", FakeRoom.LocalIdentity);
        await rejoin.SendAsync(new SignalResponse { Join = join });

        AddTrackRequest add = (await rejoin.NextAsync(SignalRequest.MessageOneofCase.AddTrack)).AddTrack!;
        Assert.Equal("c1", add.Cid);
        Assert.True(add.DisableRed);
        SubscriptionPermission rebuilt = (await rejoin.NextAsync(SignalRequest.MessageOneofCase.SubscriptionPermission)).SubscriptionPermission!;
        Assert.Equal("bob", Assert.Single(rebuilt.TrackPermissions).ParticipantIdentity);
        Assert.Empty(rebuilt.TrackPermissions[0].TrackSids);
        UpdateSubscription resubscribed = (await rejoin.NextAsync(SignalRequest.MessageOneofCase.Subscription)).Subscription!;
        Assert.True(resubscribed.Subscribe);
        Assert.Equal(["TR_b"], resubscribed.TrackSids);

        SessionDescription offer = await harness.NextOfferAsync();
        Assert.Equal(1u, offer.Id);
        Assert.Matches(new Regex(@"a=msid:c1 c1\r?\n"), offer.Sdp);
        await harness.AnswerAsync(offer);
        await rejoin.SendAsync(new SignalResponse { TrackPublished = new TrackPublishedResponse { Cid = "c1", Track = new TrackInfo { Sid = "TR_c1b", Type = TrackType.Audio } } });
        SubscriptionPermission resolved = (await rejoin.NextAsync(SignalRequest.MessageOneofCase.SubscriptionPermission)).SubscriptionPermission!;
        Assert.Equal(["TR_c1b"], resolved.TrackPermissions[0].TrackSids);

        Assert.Equal(LiveKitLeaveAction.Reconnect, (await harness.NextEventAsync<LiveKitServerLeaveEvent>()).Action);
        await harness.NextEventAsync<LiveKitConnectionStateChangedEvent>(e => e.State == LiveKitRoomConnectionState.Reconnecting);
        Assert.Equal(LiveKitReconnectKind.Rejoin, (await harness.NextEventAsync<LiveKitReconnectingEvent>()).Kind);
        await harness.NextEventAsync<LiveKitMediaStateChangedEvent>(e => e.State == WebRtcPeerConnectionState.Closed);
        await harness.NextEventAsync<LiveKitLocalParticipantUpdatedEvent>(e => e.Participant.Sid == "PA_local2");
        LiveKitRemoteTrackUnsubscribedEvent unsubscribed = await harness.NextEventAsync<LiveKitRemoteTrackUnsubscribedEvent>(e => e.Reason == LiveKitTrackEndReason.Rejoined);
        Assert.Equal("TR_b", unsubscribed.Track.TrackSid);
        await harness.NextEventAsync<LiveKitParticipantJoinedEvent>(e => e.Participant.Identity == "dave");
        LiveKitParticipantLeftEvent carol = await harness.NextEventAsync<LiveKitParticipantLeftEvent>();
        Assert.Equal("carol", carol.Participant.Identity);
        Assert.Equal(LiveKitDisconnectReason.Unknown, carol.Reason);
        LiveKitLocalTrackRepublishedEvent republished = await harness.NextEventAsync<LiveKitLocalTrackRepublishedEvent>();
        Assert.Same(track, republished.Track);
        Assert.Equal("TR_c1", republished.PreviousSid);
        await harness.NextEventAsync<LiveKitConnectionStateChangedEvent>(e => e.State == LiveKitRoomConnectionState.Connected);
        LiveKitReconnectedEvent recovered = await harness.NextEventAsync<LiveKitReconnectedEvent>();
        Assert.Equal((LiveKitReconnectKind.Rejoin, 1), (recovered.Kind, recovered.Attempts));

        Assert.Equal("TR_c1b", track.Sid);
        Assert.NotSame(before, track.Transceiver);
        Assert.NotNull(track.Transceiver.Negotiation);
        Assert.Equal("PA_local2", harness.Room.LocalParticipant.Sid);
        Assert.Equal(["bob", "dave"], harness.Room.Participants.Select(p => p.Identity).Order());
        Assert.Equal(WebRtcPeerConnectionState.Connected, harness.Room.MediaState);

        // bob's track is subscribed again on the new peer connection once the server sends it on a receive m-line.
        await rejoin.SendAsync(new SignalResponse { MediaSectionsRequirement = new MediaSectionsRequirement { NumAudios = 1 } });
        await harness.AnswerAsync(await harness.NextOfferAsync(), new Dictionary<string, string> { ["1"] = "TR_b" });
        Assert.Equal("TR_b", (await harness.NextEventAsync<LiveKitRemoteTrackSubscribedEvent>()).Track.TrackSid);
    }

    [Fact]
    public async Task RefusedResume_ByAStateMismatchLeave_IsFollowedByARejoin()
    {
        (RoomHarness harness, _, _) = await JoinWithTrackAsync();
        await using RoomHarness owned = harness;
        harness.Session.Abort();
        FakeSignalSession resumed = await harness.NextSessionAsync();
        Assert.True(resumed.Join.Reconnect);
        await resumed.SendAsync(new SignalResponse { Leave = new LeaveRequest { Action = LeaveRequest.Types.Action.Reconnect, Reason = DisconnectReason.StateMismatch, CanReconnect = true } });

        FakeSignalSession rejoin = await harness.NextSessionAsync();
        Assert.False(rejoin.Join.Reconnect);
        LiveKitReconnectingEvent second = await harness.NextEventAsync<LiveKitReconnectingEvent>(e => e.Attempt == 2);
        Assert.Equal(LiveKitReconnectKind.Rejoin, second.Kind);
    }

    [Fact]
    public async Task RoomMoved_RejoinsWithTheTokenItCarries()
    {
        await using RoomHarness harness = await RoomHarness.StartAsync();
        await harness.Session.SendAsync(new SignalResponse { RoomMoved = new RoomMovedResponse { Token = "moved.token.value", Room = new Room { Name = "room-b", Sid = "RM_b" } } });
        FakeSignalSession rejoin = await harness.NextSessionAsync();
        Assert.False(rejoin.Join.Reconnect);
        Assert.Equal("Bearer moved.token.value", rejoin.Request.Header("authorization"));
    }

    [Fact]
    public async Task RefreshedToken_IsUsedToResume()
    {
        await using RoomHarness harness = await RoomHarness.StartAsync();
        await harness.Session.SendAsync(new SignalResponse { RefreshToken = "refreshed.token.value" });
        await harness.NextEventAsync<LiveKitTokenRefreshedEvent>();
        harness.Session.Abort();
        FakeSignalSession resumed = await harness.NextSessionAsync();
        Assert.Equal("Bearer refreshed.token.value", resumed.Request.Header("authorization"));
    }

    [Fact]
    public async Task ServerDisconnect_AnsweringAResume_EndsTheMembership()
    {
        await using RoomHarness harness = await RoomHarness.StartAsync();
        harness.Session.Abort();
        FakeSignalSession resumed = await harness.NextSessionAsync();
        await resumed.SendAsync(new SignalResponse { Leave = new LeaveRequest { Action = LeaveRequest.Types.Action.Disconnect, Reason = DisconnectReason.RoomDeleted } });
        LiveKitRoomDisconnect disconnect = await harness.Room.Completion.WaitAsync(RoomHarness.Timeout);
        Assert.Equal(LiveKitRoomDisconnectKind.ServerLeave, disconnect.Kind);
        Assert.Equal(LiveKitDisconnectReason.RoomDeleted, disconnect.Reason);
    }

    [Fact]
    public async Task UnauthorizedWhileRecovering_EndsTheMembership_AndAPendingPublishFails()
    {
        await using RoomHarness harness = await RoomHarness.StartAsync();
        await harness.AnswerAsync(await harness.NextOfferAsync());
        Task<LiveKitLocalTrack> publishing = harness.Room.PublishTrackAsync(new LiveKitTrackOptions { Cid = "c" });
        await harness.Session.NextAsync(SignalRequest.MessageOneofCase.AddTrack);
        harness.Server.RejectUpgrade = _ => new FakeHttpReply(401, "token expired");
        harness.Server.Validate = _ => new FakeHttpReply(401, "token expired");
        harness.Session.Abort();

        LiveKitRoomDisconnect disconnect = await harness.Room.Completion.WaitAsync(RoomHarness.Timeout);
        Assert.Equal(LiveKitRoomDisconnectKind.ReconnectFailed, disconnect.Kind);
        Assert.Contains("token expired", disconnect.Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => publishing);
    }

    [Fact]
    public async Task Leave_WhileRecovering_EndsAtOnce()
    {
        await using RoomHarness harness = await RoomHarness.StartAsync();
        harness.Server.RejectUpgrade = _ => new FakeHttpReply(502, "bad gateway");
        harness.Session.Abort();
        await harness.NextEventAsync<LiveKitConnectionStateChangedEvent>(e => e.State == LiveKitRoomConnectionState.Reconnecting);
        await harness.Room.LeaveAsync().WaitAsync(RoomHarness.Timeout);
        Assert.Equal(LiveKitRoomDisconnectKind.Left, harness.Room.Disconnect!.Kind);
        Assert.Equal(WebRtcPeerConnectionState.Closed, harness.Room.MediaState);
    }

    [Fact]
    public async Task Attempts_BackOffWithJitterBounds_OnAFakeClock_UntilTheReconnectTimeoutEndsTheMembership()
    {
        var time = new SteppedTimeProvider();
        var scheduled = new ScheduledAttempts();
        using var meters = new TestMeterFactory();
        using TestMeterFactory.CounterRecorder reconnects = meters.Record("hpd.livekit.reconnects");
        await using RoomHarness harness = await RoomHarness.StartAsync(o => o with
        {
            TimeProvider = time,
            MeterFactory = meters,
            ReconnectTimeout = TimeSpan.FromSeconds(30),
            LoggerFactory = scheduled
        });
        harness.Server.RejectUpgrade = _ => new FakeHttpReply(502, "bad gateway");
        int Upgrades() => harness.Server.Requests.Count(r => r.Path.EndsWith("/rtc/v1", StringComparison.Ordinal));
        Assert.Equal(1, Upgrades());

        // The first attempt starts at once; each later one between 0.8 and 1.2 times its scheduled delay after the failure.
        // Driven by the fake clock alone, with no wall-clock wait: the test waits until the room has handled the failed
        // attempt and scheduled the next one (event 5485, logged on the room's loop just before it arms the back-off timer),
        // finds that timer among the armed ones by the logged delay (an attempt in flight arms its own join and validate
        // timeouts, 10 s and 5 s, so "two timers armed" alone does not say the attempt is over), and fires exactly it.
        harness.Session.Abort();
        await EventuallyAsync(() => Upgrades() == 2, "the first attempt");
        for (int attempt = 1; attempt <= 6; attempt++)
        {
            TimeSpan expected = LiveKitReconnectBackoff.BaseDelay(attempt);
            TimeSpan delay = TimeSpan.Zero;
            await EventuallyAsync(() =>
            {
                if (scheduled.Delays.Count < attempt + 1)
                {
                    return false;
                }

                TimeSpan logged = scheduled.Delays[attempt];
                foreach (TimeSpan due in time.DueIn)
                {
                    if ((due - logged).Duration() <= TimeSpan.FromMilliseconds(1))
                    {
                        delay = due;
                        return true;
                    }
                }

                return false;
            }, $"the back-off timer before attempt {attempt + 1}");
            Assert.InRange(delay, expected * 0.8 - TimeSpan.FromMilliseconds(1), expected * 1.2 + TimeSpan.FromMilliseconds(1));

            // Nothing fires before the timer is due; at its due time the next attempt starts.
            time.Advance(delay - TimeSpan.FromTicks(1));
            Assert.Equal(attempt + 1, Upgrades());
            time.Advance(TimeSpan.FromTicks(1));
            await EventuallyAsync(() => Upgrades() == attempt + 2, $"attempt {attempt + 1}");
        }

        List<LiveKitReconnectingEvent> attempts = [];
        for (int number = 1; number <= 7; number++)
        {
            attempts.Add(await harness.NextEventAsync<LiveKitReconnectingEvent>());
        }

        Assert.Equal(Enumerable.Range(1, 7), attempts.Select(a => a.Attempt));
        Assert.All(attempts, a => Assert.Equal(LiveKitReconnectKind.Resume, a.Kind));
        Assert.False(harness.Room.Completion.IsCompleted);

        // The server has the seventh request; the timeout must not overtake the room's handling of its refusal.
        await EventuallyAsync(() => reconnects.Count("resume", "failure") == 7, "the seventh failure");
        time.Advance(TimeSpan.FromSeconds(30) - time.Elapsed);
        LiveKitRoomDisconnect disconnect = await harness.Room.Completion.WaitAsync(RoomHarness.Timeout);
        Assert.Equal(LiveKitRoomDisconnectKind.ReconnectFailed, disconnect.Kind);
        Assert.Equal(7, reconnects.Count("resume", "failure"));
        Assert.Equal(1, reconnects.Count("resume", "timeout"));
        Assert.Equal(0, reconnects.Count("resume", "success"));
    }

    [Fact]
    public async Task UnsubscribesMadeDuringTheGap_AreSentAfterTheResume()
    {
        (RoomHarness harness, _, _) = await JoinWithTrackAsync();
        await using RoomHarness owned = harness;
        harness.Session.Abort();
        FakeSignalSession resumed = await harness.NextSessionAsync();
        await harness.Room.SetSubscriptionsAsync(null).WaitAsync(RoomHarness.Timeout);

        await resumed.SendAsync(new SignalResponse { Reconnect = new ReconnectResponse() });
        SyncState sync = (await resumed.NextAsync(SignalRequest.MessageOneofCase.SyncState)).SyncState!;
        Assert.Empty(sync.Subscription!.TrackSids);
        UpdateSubscription unsubscribe = (await resumed.NextAsync(SignalRequest.MessageOneofCase.Subscription)).Subscription!;
        Assert.False(unsubscribe.Subscribe);
        Assert.Equal(["TR_b"], unsubscribe.TrackSids);
    }

    [Fact]
    public async Task EveryTrackSelection_SubscribesEveryMicrophoneTrack()
    {
        JoinResponse join = FakeRoom.Join(0, 0, FakeRoom.Participant("PA_a", "agent", kind: ParticipantInfo.Types.Kind.Agent,
            tracks: [FakeRoom.AudioTrack("TR_call1"), FakeRoom.AudioTrack("TR_call2")]));
        await using RoomHarness harness = await RoomHarness.StartAsync(o => o with { Subscriptions = new() { Audio = new() { Participants = _ => true } } }, join);
        Assert.Equal(["TR_call1", "TR_call2"], (await harness.Session.NextAsync(SignalRequest.MessageOneofCase.Subscription)).Subscription!.TrackSids.Order());
    }

    [Fact]
    public async Task FirstPerSourceSelection_SubscribesTheFirstMicrophoneTrack_AndALaterOneReplacesItOnlyOnceItIsUnpublished()
    {
        JoinResponse join = FakeRoom.Join(0, 0, FakeRoom.Participant("PA_b", "bob", tracks: [FakeRoom.AudioTrack("TR_first"), FakeRoom.AudioTrack("TR_second")]));
        await using RoomHarness harness = await RoomHarness.StartAsync(o => o with { Subscriptions = new() { Audio = new() { Participants = _ => true, Selection = LiveKitTrackSelection.FirstPerSource } } }, join);
        Assert.Equal(["TR_first"], (await harness.Session.NextAsync(SignalRequest.MessageOneofCase.Subscription)).Subscription!.TrackSids);

        // A third microphone track changes nothing.
        await harness.Session.SendAsync(FakeRoom.Update(FakeRoom.Participant("PA_b", "bob", version: 2,
            tracks: [FakeRoom.AudioTrack("TR_first"), FakeRoom.AudioTrack("TR_second"), FakeRoom.AudioTrack("TR_third")])));
        Assert.False(await harness.Session.ArrivesAsync(SignalRequest.MessageOneofCase.Subscription, Quiet));

        // The first one is unpublished: the earliest remaining one is subscribed.
        await harness.Session.SendAsync(FakeRoom.Update(FakeRoom.Participant("PA_b", "bob", version: 3,
            tracks: [FakeRoom.AudioTrack("TR_second"), FakeRoom.AudioTrack("TR_third")])));
        UpdateSubscription next = (await harness.Session.NextAsync(SignalRequest.MessageOneofCase.Subscription)).Subscription!;
        Assert.True(next.Subscribe);
        Assert.Equal(["TR_second"], next.TrackSids);
    }

    // ---- helpers ----

    /// <summary>
    /// Joins with bob (track <c>TR_b</c>, subscribed and mapped to m-line 0) and publishes track <c>c1</c> (<c>TR_c1</c>);
    /// returns once media is connected, with the last offer sent.
    /// </summary>
    private static async Task<(RoomHarness Harness, LiveKitLocalTrack Track, SessionDescription LastOffer)> JoinWithTrackAsync(
        Func<LiveKitRoomOptions, LiveKitRoomOptions>? configure = null,
        ParticipantInfo[]? others = null,
        LiveKitSubscriptionPermissions? permissions = null)
    {
        ParticipantInfo[] present = [FakeRoom.Participant("PA_b", "bob", tracks: FakeRoom.AudioTrack("TR_b")), .. others ?? []];
        RoomHarness harness = await RoomHarness.StartAsync(
            o => (configure?.Invoke(o) ?? o) with { Subscriptions = new() { Audio = new() { Participants = p => p.Identity == "bob" } } },
            FakeRoom.Join(0, 0, present));
        await harness.Session.NextAsync(SignalRequest.MessageOneofCase.Subscription);
        await harness.AnswerAsync(await harness.NextOfferAsync(), new Dictionary<string, string> { ["0"] = "TR_b" });
        if (permissions is not null)
        {
            await harness.Room.SetSubscriptionPermissionsAsync(permissions);
        }

        Task<LiveKitLocalTrack> publishing = harness.Room.PublishTrackAsync(new LiveKitTrackOptions { Cid = "c1", Name = "hpd:bob" });
        await harness.Session.NextAsync(SignalRequest.MessageOneofCase.AddTrack);
        SessionDescription offer = await harness.NextOfferAsync();
        await harness.AnswerAsync(offer, new Dictionary<string, string> { ["0"] = "TR_b" });
        await harness.Session.SendAsync(new SignalResponse { TrackPublished = new TrackPublishedResponse { Cid = "c1", Track = new TrackInfo { Sid = "TR_c1", Type = TrackType.Audio } } });
        LiveKitLocalTrack track = await publishing.WaitAsync(RoomHarness.Timeout);
        await Task.WhenAll(harness.Room.WaitForMediaConnectedAsync(), harness.Sfu.WaitForConnectedAsync()).WaitAsync(RoomHarness.Timeout);
        return (harness, track, offer);
    }

    /// <summary>Answers a resume: the reconnect response, then the ICE restart offer.</summary>
    private static async Task CompleteResumeAsync(RoomHarness harness, FakeSignalSession resumed)
    {
        await resumed.SendAsync(new SignalResponse { Reconnect = new ReconnectResponse() });
        await resumed.NextAsync(SignalRequest.MessageOneofCase.SyncState);
        await harness.AnswerAsync(await harness.NextOfferAsync(), new Dictionary<string, string> { ["0"] = "TR_b" });
    }

    private static void AssertClose(TimeSpan expected, TimeSpan actual) =>
        Assert.True(Math.Abs((expected - actual).Ticks) <= 1, $"{actual} is not {expected}.");

    private static string Attribute(string sdp, string name) =>
        sdp.Split('\n').Select(l => l.TrimEnd('\r')).First(l => l.StartsWith($"a={name}:", StringComparison.Ordinal));

    private static async Task EventuallyAsync(Func<bool> condition, string what)
    {
        using var timeout = new CancellationTokenSource(RoomHarness.Timeout);
        while (!condition())
        {
            try
            {
                await Task.Delay(10, timeout.Token);
            }
            catch (OperationCanceledException)
            {
                Assert.Fail($"Timed out waiting for {what}.");
            }
        }
    }

    [GeneratedRegex(@"(a=fingerprint:sha-256 )([0-9A-Fa-f]{2})")]
    private static partial Regex FingerprintPattern();

    /// <summary>Records the delay of every scheduled reconnect attempt (event 5485, <c>DelayMilliseconds</c>), in order.</summary>
    private sealed class ScheduledAttempts : Microsoft.Extensions.Logging.ILoggerFactory, Microsoft.Extensions.Logging.ILogger
    {
        private readonly List<TimeSpan> delays = [];

        public IReadOnlyList<TimeSpan> Delays
        {
            get
            {
                lock (delays)
                {
                    return [.. delays];
                }
            }
        }

        public Microsoft.Extensions.Logging.ILogger CreateLogger(string categoryName) => this;

        public void AddProvider(Microsoft.Extensions.Logging.ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (eventId.Id != 5485 || state is not IEnumerable<KeyValuePair<string, object?>> values)
            {
                return;
            }

            foreach (KeyValuePair<string, object?> value in values)
            {
                if (value.Key == "DelayMilliseconds" && value.Value is double milliseconds)
                {
                    lock (delays)
                    {
                        delays.Add(TimeSpan.FromMilliseconds(milliseconds));
                    }
                }
            }
        }
    }
}

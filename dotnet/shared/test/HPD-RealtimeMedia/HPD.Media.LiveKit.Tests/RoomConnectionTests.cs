#nullable enable

using System.Text.RegularExpressions;
using HPD.Media.RtpTransport;
using HPD.Media.LiveKit.Protocol;
using HPD.Media.LiveKit.Tests.Fakes;
using HPD.Media.Rtp;
using HPD.Media.Transport;
using HPD.Media.WebRTC;

namespace HPD.Media.LiveKit.Tests;

/// <summary>
/// The room engine (design T-S9 section 6.3) against a scripted signal server, with a real peer connection standing in
/// for the SFU where SDP matters: the join snapshot, renegotiation (including 0/0 and coalescing), <c>mid_to_track_id</c>
/// mapping with media flowing, version ordering, identity rejoin, permission sync, publishing, encrypted-track refusal,
/// the server's disconnect, and idempotent leave. Session recovery is in <see cref="RoomReconnectionTests"/>.
/// </summary>
public sealed class RoomConnectionTests
{
    private static readonly TimeSpan Quiet = TimeSpan.FromMilliseconds(600);

    [Fact]
    public async Task Join_ReportsTheRoom_AndParticipantsAlreadyPresentAsJoins()
    {
        JoinResponse join = FakeRoom.Join(0, 0,
            FakeRoom.Participant("PA_b", "bob", kind: ParticipantInfo.Types.Kind.Sip, name: "Bob", tracks: FakeRoom.AudioTrack("TR_b")),
            FakeRoom.Participant("PA_c", "carol", kind: ParticipantInfo.Types.Kind.Agent),
            FakeRoom.Participant("PA_gone", "gone", state: ParticipantInfo.Types.State.Disconnected));
        join.Participant!.Attributes["role"] = "agent";

        await using RoomHarness harness = await RoomHarness.StartAsync(join: join);
        LiveKitRoomConnection room = harness.Room;

        Assert.Equal(LiveKitRoomConnectionState.Connected, room.State);
        Assert.Equal(FakeRoom.RoomName, room.Room.Name);
        Assert.Equal(FakeRoom.RoomSid, room.Room.Sid);
        Assert.Equal(FakeRoom.LocalIdentity, room.LocalParticipant.Identity);
        Assert.Equal("agent", room.LocalParticipant.Attributes["role"]);
        Assert.Equal(["bob", "carol"], room.Participants.Select(p => p.Identity).Order());

        Assert.Equal(LiveKitRoomConnectionState.Connected, (await harness.NextEventAsync<LiveKitConnectionStateChangedEvent>()).State);
        LiveKitParticipantJoinedEvent bob = await harness.NextEventAsync<LiveKitParticipantJoinedEvent>();
        LiveKitParticipantJoinedEvent carol = await harness.NextEventAsync<LiveKitParticipantJoinedEvent>();
        Assert.True(bob.AlreadyPresent);
        Assert.True(carol.AlreadyPresent);
        Assert.Equal(LiveKitParticipantKind.Sip, bob.Participant.Kind);
        Assert.Equal("Bob", bob.Participant.Name);
        Assert.Equal("TR_b", Assert.Single(bob.Participant.Tracks).Sid);
        Assert.Equal(LiveKitParticipantKind.Agent, carol.Participant.Kind);
    }

    [Fact]
    public async Task FirstOffer_HasOneReceiveSlotAndNoDataSection_WhenDataIsOff()
    {
        await using RoomHarness harness = await RoomHarness.StartAsync();
        SessionDescription offer = await harness.NextOfferAsync();

        Assert.Equal("offer", offer.Type);
        Assert.Equal(1u, offer.Id);
        Assert.Equal((1, 0), RoomHarness.Sections(offer.Sdp, "audio"));
        Assert.Equal((0, 0), RoomHarness.Sections(offer.Sdp, "application"));
        Assert.Equal(HPD.Media.Sdp.SdpMediaDirection.RecvOnly, RoomHarness.Directions(offer.Sdp)["0"]);
    }

    [Fact]
    public async Task FirstOffer_CarriesTheDataSection_WhenTheOptionIsOn_AndNoAudio()
    {
        await using RoomHarness harness = await RoomHarness.StartAsync(options => options with { Data = true });
        SessionDescription offer = await harness.NextOfferAsync();

        Assert.Equal((0, 0), RoomHarness.Sections(offer.Sdp, "audio"));
        Assert.Equal((1, 0), RoomHarness.Sections(offer.Sdp, "application"));
        Assert.Contains("webrtc-datachannel", offer.Sdp, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MediaSectionsRequirement_AddsReceiveSlots_AndReoffers_AlsoOnZeroZero()
    {
        await using RoomHarness harness = await RoomHarness.StartAsync();
        SessionDescription first = await harness.NextOfferAsync();
        await harness.AnswerAsync(first);

        await harness.Session.SendAsync(new SignalResponse { MediaSectionsRequirement = new MediaSectionsRequirement { NumAudios = 2 } });
        SessionDescription second = await harness.NextOfferAsync();
        Assert.Equal(2u, second.Id);
        Assert.Equal((3, 0), RoomHarness.Sections(second.Sdp, "audio"));
        Assert.All(RoomHarness.Directions(second.Sdp).Values, d => Assert.Equal(HPD.Media.Sdp.SdpMediaDirection.RecvOnly, d));
        await harness.AnswerAsync(second);

        await harness.Session.SendAsync(new SignalResponse { MediaSectionsRequirement = new MediaSectionsRequirement() });
        SessionDescription third = await harness.NextOfferAsync();
        Assert.Equal(3u, third.Id);
        Assert.Equal((3, 0), RoomHarness.Sections(third.Sdp, "audio"));
        await harness.AnswerAsync(third);
    }

    [Fact]
    public async Task Requirements_WhileAnOfferIsOutstanding_AreCoalescedIntoOneOffer()
    {
        await using RoomHarness harness = await RoomHarness.StartAsync();
        SessionDescription first = await harness.NextOfferAsync();

        await harness.Session.SendAsync(new SignalResponse { MediaSectionsRequirement = new MediaSectionsRequirement { NumAudios = 1 } });
        await harness.Session.SendAsync(new SignalResponse { MediaSectionsRequirement = new MediaSectionsRequirement { NumAudios = 1 } });
        await harness.Session.SendAsync(new SignalResponse { MediaSectionsRequirement = new MediaSectionsRequirement() });
        Assert.False(await harness.OfferArrivesAsync(Quiet), "No offer while one is outstanding.");

        await harness.AnswerAsync(first);
        SessionDescription second = await harness.NextOfferAsync();
        Assert.Equal(2u, second.Id);
        Assert.Equal((3, 0), RoomHarness.Sections(second.Sdp, "audio"));
        await harness.AnswerAsync(second);
        Assert.False(await harness.OfferArrivesAsync(Quiet), "The requests were coalesced into one offer.");
    }

    [Fact]
    public async Task StaleAnswer_IsIgnored_AndTheCurrentOneApplies()
    {
        await using RoomHarness harness = await RoomHarness.StartAsync();
        SessionDescription first = await harness.NextOfferAsync();
        await harness.AnswerAsync(first);
        await harness.Session.SendAsync(new SignalResponse { MediaSectionsRequirement = new MediaSectionsRequirement { NumAudios = 1 } });
        SessionDescription second = await harness.NextOfferAsync();

        // An answer that names the first offer again is stale.
        string answer = await harness.AnswerAsync(second);
        await harness.Session.SendAsync(new SignalResponse { Answer = new SessionDescription { Type = "answer", Sdp = answer, Id = first.Id } });
        await harness.Session.SendAsync(new SignalResponse { MediaSectionsRequirement = new MediaSectionsRequirement() });
        SessionDescription third = await harness.NextOfferAsync();
        Assert.Equal(3u, third.Id);
        Assert.Equal(LiveKitRoomConnectionState.Connected, harness.Room.State);
    }

    [Fact]
    public async Task MidToTrackId_MapsSelectedTracks_ToTheirMLines_AndMediaArrivesOnTheStream()
    {
        JoinResponse join = FakeRoom.Join(0, 0, FakeRoom.Participant("PA_b", "bob", tracks: FakeRoom.AudioTrack("TR_b")));
        await using RoomHarness harness = await RoomHarness.StartAsync(o => o with { Subscriptions = new() { Audio = new() { Participants = p => p.Identity == "bob" } } }, join);

        SignalRequest subscription = await harness.Session.NextAsync(SignalRequest.MessageOneofCase.Subscription);
        Assert.True(subscription.Subscription!.Subscribe);
        Assert.Equal(["TR_b"], subscription.Subscription.TrackSids);
        Assert.Equal("PA_b", Assert.Single(subscription.Subscription.ParticipantTracks).ParticipantSid);

        SessionDescription offer = await harness.NextOfferAsync();
        await harness.AnswerAsync(offer, new Dictionary<string, string> { ["0"] = "TR_b" });
        LiveKitRemoteTrackSubscribedEvent subscribed = await harness.NextEventAsync<LiveKitRemoteTrackSubscribedEvent>();
        Assert.Equal("bob", subscribed.Track.ParticipantIdentity);
        Assert.Equal("PA_b", subscribed.Track.ParticipantSid);
        Assert.Equal("TR_b", subscribed.Track.TrackSid);
        Assert.Equal("0", subscribed.Track.Mid);
        Assert.Same(subscribed.Track, Assert.Single(harness.Room.RemoteTracks));

        // The SFU's send-only m-line carries the track; its packets come out of the mapped stream.
        await Task.WhenAll(harness.Room.WaitForMediaConnectedAsync(), harness.Sfu.WaitForConnectedAsync()).WaitAsync(RoomHarness.Timeout);
        WebRtcTransceiver sender = harness.Sfu.Transceivers.Single(t => t.Mid == "0");
        byte[] sent = Enumerable.Range(0, 160).Select(i => (byte)i).ToArray();
        sender.Sender.Send(0, new RtpOutgoingPayload { Payload = sent, Timestamp = 7 * 160u });
        using RtpIncomingPacket received = await ReceiveAsync(subscribed.Track.Receiver);
        Assert.Equal(sender.Sender.CurrentEncoding(0).Ssrc.GetValueOrDefault(), received.Header.Ssrc);
        Assert.Equal(sent, received.Payload.ToArray());

        // The server moves another track onto the m-line: the first ends as replaced, the second starts.
        await harness.Session.SendAsync(FakeRoom.Update(FakeRoom.Participant("PA_b", "bob", version: 2, tracks: [FakeRoom.AudioTrack("TR_b"), FakeRoom.AudioTrack("TR_b2")])));
        await harness.Session.SendAsync(new SignalResponse { MediaSectionsRequirement = new MediaSectionsRequirement() });
        SessionDescription second = await harness.NextOfferAsync();
        await harness.AnswerAsync(second, new Dictionary<string, string> { ["0"] = "TR_b2" });
        LiveKitRemoteTrackUnsubscribedEvent replaced = await harness.NextEventAsync<LiveKitRemoteTrackUnsubscribedEvent>();
        Assert.Equal("TR_b", replaced.Track.TrackSid);
        Assert.Equal(LiveKitTrackEndReason.Replaced, replaced.Reason);
        Assert.Equal("TR_b2", (await harness.NextEventAsync<LiveKitRemoteTrackSubscribedEvent>()).Track.TrackSid);

        // An answer without the m-line ends the track.
        await harness.Session.SendAsync(new SignalResponse { MediaSectionsRequirement = new MediaSectionsRequirement() });
        SessionDescription third = await harness.NextOfferAsync();
        await harness.AnswerAsync(third, new Dictionary<string, string>());
        LiveKitRemoteTrackUnsubscribedEvent ended = await harness.NextEventAsync<LiveKitRemoteTrackUnsubscribedEvent>();
        Assert.Equal(LiveKitTrackEndReason.Unsubscribed, ended.Reason);
        Assert.Empty(harness.Room.RemoteTracks);
    }

    [Fact]
    public async Task WhoHearsOfAParticipant_FindsTheRoomSo()
    {
        var heard = new ManualResetEventSlim();
        var log = new SecondJoinLog(heard);
        await using RoomHarness harness = await RoomHarness.StartAsync(o => o with { LoggerFactory = log });

        // Two come with one update. The room is held between them: nobody may hear of the first yet, who is not in the list either.
        await harness.Session.SendAsync(FakeRoom.Update(FakeRoom.Participant("PA_a", "alice"), FakeRoom.Participant("PA_b", "bob")));
        await harness.NextEventAsync<LiveKitParticipantJoinedEvent>();
        IReadOnlyList<LiveKitParticipantInfo> found = harness.Room.Participants;
        heard.Set();

        Assert.Equal(["alice", "bob"], found.Select(p => p.Identity).Order());
        Assert.False(log.HeardTooEarly);
    }

    /// <summary>Holds the room's loop where it notes that bob joined: for 200 ms, or until somebody heard of alice.</summary>
    private sealed class SecondJoinLog(ManualResetEventSlim heard) : Microsoft.Extensions.Logging.ILoggerFactory, Microsoft.Extensions.Logging.ILogger
    {
        public bool HeardTooEarly { get; private set; }

        public Microsoft.Extensions.Logging.ILogger CreateLogger(string categoryName) => this;

        public void AddProvider(Microsoft.Extensions.Logging.ILoggerProvider provider)
        {
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(
            Microsoft.Extensions.Logging.LogLevel logLevel,
            Microsoft.Extensions.Logging.EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (eventId.Id == 5480 && formatter(state, exception).Contains("bob", StringComparison.Ordinal))
            {
                HeardTooEarly = heard.Wait(200);
            }
        }

        public void Dispose()
        {
        }
    }

    [Fact]
    public async Task Subscriptions_FollowTheSelection_AndTheSource()
    {
        JoinResponse join = FakeRoom.Join(0, 0,
            FakeRoom.Participant("PA_b", "bob", tracks: [FakeRoom.AudioTrack("TR_mic"), FakeRoom.AudioTrack("TR_screen", TrackSource.ScreenShareAudio)]),
            FakeRoom.Participant("PA_c", "carol", kind: ParticipantInfo.Types.Kind.Agent, tracks: FakeRoom.AudioTrack("TR_c")));
        await using RoomHarness harness = await RoomHarness.StartAsync(
            o => o with { Subscriptions = new() { Audio = new() { Participants = p => p.Kind == LiveKitParticipantKind.Standard } } }, join);

        SignalRequest first = await harness.Session.NextAsync(SignalRequest.MessageOneofCase.Subscription);
        Assert.Equal(["TR_mic"], first.Subscription!.TrackSids);

        // A track published later by a selected participant is subscribed.
        await harness.Session.SendAsync(FakeRoom.Update(FakeRoom.Participant("PA_c", "carol", version: 2, kind: ParticipantInfo.Types.Kind.Standard, tracks: FakeRoom.AudioTrack("TR_c"))));
        SignalRequest second = await harness.Session.NextAsync(SignalRequest.MessageOneofCase.Subscription);
        Assert.True(second.Subscription!.Subscribe);
        Assert.Equal(["TR_c"], second.Subscription.TrackSids);

        // A new selection unsubscribes.
        await harness.Room.SetSubscriptionsAsync(new() { Audio = new() { Participants = p => p.Identity == "carol" } });
        SignalRequest third = await harness.Session.NextAsync(SignalRequest.MessageOneofCase.Subscription);
        Assert.False(third.Subscription!.Subscribe);
        Assert.Equal(["TR_mic"], third.Subscription.TrackSids);
    }

    [Fact]
    public async Task FailedSubscription_IsNotRetriedOnUpdates_OnlyOnARefresh()
    {
        JoinResponse join = FakeRoom.Join(0, 0, FakeRoom.Participant("PA_b", "bob", tracks: FakeRoom.AudioTrack("TR_b")));
        await using RoomHarness harness = await RoomHarness.StartAsync(o => o with { Subscriptions = new() { Audio = new() { Participants = _ => true } } }, join);
        Assert.Equal(["TR_b"], (await harness.Session.NextAsync(SignalRequest.MessageOneofCase.Subscription)).Subscription!.TrackSids);

        await harness.Session.SendAsync(new SignalResponse { SubscriptionResponse = new SubscriptionResponse { TrackSid = "TR_b", Err = SubscriptionError.SeTrackNotfound } });
        Assert.Equal(LiveKitSubscriptionError.TrackNotFound, (await harness.NextEventAsync<LiveKitSubscriptionFailedEvent>()).Error);
        await harness.Session.SendAsync(FakeRoom.Update(FakeRoom.Participant("PA_b", "bob", version: 2, name: "renamed", tracks: FakeRoom.AudioTrack("TR_b"))));
        Assert.False(await harness.Session.ArrivesAsync(SignalRequest.MessageOneofCase.Subscription, Quiet));

        await harness.Room.RefreshSubscriptionsAsync();
        SignalRequest again = await harness.Session.NextAsync(SignalRequest.MessageOneofCase.Subscription);
        Assert.True(again.Subscription!.Subscribe);
        Assert.Equal(["TR_b"], again.Subscription.TrackSids);
    }

    [Fact]
    public async Task EncryptedTracks_AreRefused_AndNotSubscribed()
    {
        JoinResponse join = FakeRoom.Join(0, 0, FakeRoom.Participant("PA_b", "bob",
            tracks: [FakeRoom.AudioTrack("TR_e2ee", encryption: Encryption.Types.Type.Gcm), FakeRoom.AudioTrack("TR_plain")]));
        await using RoomHarness harness = await RoomHarness.StartAsync(o => o with { Subscriptions = new() { Audio = new() { Participants = _ => true } } }, join);

        LiveKitTrackRefusedEvent refused = await harness.NextEventAsync<LiveKitTrackRefusedEvent>();
        Assert.Equal("bob", refused.ParticipantIdentity);
        Assert.Equal("TR_e2ee", refused.Track.Sid);
        Assert.Equal(LiveKitTrackEncryption.Gcm, refused.Track.Encryption);
        Assert.Equal(LiveKitTrackRefusal.Encrypted, refused.Refusal);
        SignalRequest subscription = await harness.Session.NextAsync(SignalRequest.MessageOneofCase.Subscription);
        Assert.Equal(["TR_plain"], subscription.Subscription!.TrackSids);

        // A later update of the same track is not refused twice.
        await harness.Session.SendAsync(FakeRoom.Update(FakeRoom.Participant("PA_b", "bob", version: 2,
            tracks: [FakeRoom.AudioTrack("TR_e2ee", encryption: Encryption.Types.Type.Gcm), FakeRoom.AudioTrack("TR_plain")])));
        Assert.DoesNotContain(await harness.CollectAsync(Quiet), e => e is LiveKitTrackRefusedEvent);
    }

    [Fact]
    public async Task ParticipantUpdates_FollowVersions_AndJoinsAndLeavesAreReported()
    {
        await using RoomHarness harness = await RoomHarness.StartAsync();
        await harness.Session.SendAsync(FakeRoom.Update(FakeRoom.Participant("PA_b", "bob", version: 3, name: "first")));
        LiveKitParticipantJoinedEvent joined = await harness.NextEventAsync<LiveKitParticipantJoinedEvent>();
        Assert.False(joined.AlreadyPresent);

        await harness.Session.SendAsync(FakeRoom.Update(FakeRoom.Participant("PA_b", "bob", version: 5, name: "fifth")));
        LiveKitParticipantUpdatedEvent updated = await harness.NextEventAsync<LiveKitParticipantUpdatedEvent>();
        Assert.Equal("fifth", updated.Participant.Name);
        Assert.Equal("first", updated.Previous.Name);

        // Older and repeated versions are dropped.
        await harness.Session.SendAsync(FakeRoom.Update(FakeRoom.Participant("PA_b", "bob", version: 4, name: "fourth")));
        await harness.Session.SendAsync(FakeRoom.Update(FakeRoom.Participant("PA_b", "bob", version: 5, name: "fifth again")));
        Assert.DoesNotContain(await harness.CollectAsync(Quiet), e => e is LiveKitParticipantUpdatedEvent);
        Assert.Equal("fifth", harness.Room.Participants.Single().Name);

        var gone = FakeRoom.Participant("PA_b", "bob", version: 6, state: ParticipantInfo.Types.State.Disconnected);
        gone.DisconnectReason = DisconnectReason.ParticipantRemoved;
        await harness.Session.SendAsync(FakeRoom.Update(gone));
        LiveKitParticipantLeftEvent left = await harness.NextEventAsync<LiveKitParticipantLeftEvent>();
        Assert.Equal("bob", left.Participant.Identity);
        Assert.Equal(LiveKitDisconnectReason.ParticipantRemoved, left.Reason);
        Assert.Empty(harness.Room.Participants);

        // A late update of the departed participant id does not bring it back.
        await harness.Session.SendAsync(FakeRoom.Update(FakeRoom.Participant("PA_b", "bob", version: 7)));
        Assert.DoesNotContain(await harness.CollectAsync(Quiet), e => e is LiveKitParticipantJoinedEvent);
        Assert.Empty(harness.Room.Participants);
    }

    [Fact]
    public async Task ADepartureOfAParticipantNeverSeen_IsReportedAsALeave_Once()
    {
        // The server batches a non-publisher's join for up to 3 s; a removal inside that window replaces the join, so the
        // departure is the first the room hears of the participant (livekit pkg/rtc/room.go PushAndDequeueUpdates).
        await using RoomHarness harness = await RoomHarness.StartAsync();
        var gone = FakeRoom.Participant("PA_q", "quick", version: 2, state: ParticipantInfo.Types.State.Disconnected);
        gone.DisconnectReason = DisconnectReason.ParticipantRemoved;
        await harness.Session.SendAsync(FakeRoom.Update(gone));
        LiveKitParticipantLeftEvent left = await harness.NextEventAsync<LiveKitParticipantLeftEvent>();
        Assert.Equal("quick", left.Participant.Identity);
        Assert.Equal("PA_q", left.Participant.Sid);
        Assert.Equal(LiveKitDisconnectReason.ParticipantRemoved, left.Reason);
        Assert.Empty(harness.Room.Participants);

        // A repeat, or a late update of the same id, reports nothing more.
        await harness.Session.SendAsync(FakeRoom.Update(gone));
        await harness.Session.SendAsync(FakeRoom.Update(FakeRoom.Participant("PA_q", "quick", version: 3)));
        List<LiveKitRoomEvent> later = await harness.CollectAsync(Quiet);
        Assert.DoesNotContain(later, e => e is LiveKitParticipantLeftEvent or LiveKitParticipantJoinedEvent);
        Assert.Empty(harness.Room.Participants);
    }

    [Fact]
    public async Task ANewSidForAKnownIdentity_IsARejoin_AndLateUpdatesOfTheOldSidAreIgnored()
    {
        JoinResponse join = FakeRoom.Join(0, 0, FakeRoom.Participant("PA_old", "bob", version: 9, tracks: FakeRoom.AudioTrack("TR_old")));
        await using RoomHarness harness = await RoomHarness.StartAsync(o => o with { Subscriptions = new() { Audio = new() { Participants = _ => true } } }, join);
        Assert.Equal(["TR_old"], (await harness.Session.NextAsync(SignalRequest.MessageOneofCase.Subscription)).Subscription!.TrackSids);

        await harness.Session.SendAsync(FakeRoom.Update(FakeRoom.Participant("PA_new", "bob", version: 1, tracks: FakeRoom.AudioTrack("TR_new"))));
        LiveKitParticipantRejoinedEvent rejoined = await harness.NextEventAsync<LiveKitParticipantRejoinedEvent>();
        Assert.Equal("PA_new", rejoined.Participant.Sid);
        Assert.Equal("PA_old", rejoined.PreviousSid);
        SignalRequest subscription = await harness.Session.NextAsync(SignalRequest.MessageOneofCase.Subscription);
        Assert.Equal(["TR_new"], subscription.Subscription!.TrackSids);
        Assert.Equal("PA_new", subscription.Subscription.ParticipantTracks.Single().ParticipantSid);

        // The old id's departure arrives late: the participant stays.
        await harness.Session.SendAsync(FakeRoom.Update(FakeRoom.Participant("PA_old", "bob", version: 10, state: ParticipantInfo.Types.State.Disconnected)));
        List<LiveKitRoomEvent> later = await harness.CollectAsync(Quiet);
        Assert.DoesNotContain(later, e => e is LiveKitParticipantLeftEvent);
        Assert.Equal("PA_new", harness.Room.Participants.Single().Sid);
    }

    [Fact]
    public async Task Publish_SendsAddTrack_AndASendOnlyMLineWhoseMsidIsTheCid_AndCompletesOnTrackPublished()
    {
        await using RoomHarness harness = await RoomHarness.StartAsync();
        await harness.AnswerAsync(await harness.NextOfferAsync());

        Task<LiveKitLocalTrack> publishing = harness.Room.PublishTrackAsync(new LiveKitTrackOptions { Cid = "call-1", Name = "hpd:bob", Dtx = false });
        AddTrackRequest add = (await harness.Session.NextAsync(SignalRequest.MessageOneofCase.AddTrack)).AddTrack!;
        Assert.Equal("call-1", add.Cid);
        Assert.Equal("hpd:bob", add.Name);
        Assert.Equal(TrackType.Audio, add.Type);
        Assert.Equal(TrackSource.Microphone, add.Source);
        Assert.True(add.DisableRed);
        Assert.True(add.DisableDtx);
        Assert.Equal(Encryption.Types.Type.None, add.Encryption);
        Assert.Equal([AudioTrackFeature.TfNoDtx], add.AudioFeatures);

        SessionDescription offer = await harness.NextOfferAsync();
        Assert.Matches(new Regex(@"a=msid:call-1 call-1\r?\n"), offer.Sdp);
        Assert.Equal(HPD.Media.Sdp.SdpMediaDirection.SendOnly, RoomHarness.Directions(offer.Sdp)["1"]);
        await harness.AnswerAsync(offer);
        Assert.False(publishing.IsCompleted);

        await harness.Session.SendAsync(new SignalResponse { TrackPublished = new TrackPublishedResponse { Cid = "call-1", Track = new TrackInfo { Sid = "TR_pub", Type = TrackType.Audio, Source = TrackSource.Microphone } } });
        LiveKitLocalTrack track = await publishing.WaitAsync(RoomHarness.Timeout);
        Assert.Equal("TR_pub", track.Sid);
        Assert.Equal("1", track.Mid);
        Assert.Same(track, Assert.Single(harness.Room.PublishedTracks));

        await harness.Room.SetTrackMutedAsync(track, true);
        MuteTrackRequest mute = (await harness.Session.NextAsync(SignalRequest.MessageOneofCase.Mute)).Mute!;
        Assert.Equal("TR_pub", mute.Sid);
        Assert.True(mute.Muted);

        await harness.Room.UnpublishTrackAsync(track);
        SessionDescription unpublished = await harness.NextOfferAsync();
        Assert.Equal((1, 1), RoomHarness.Sections(unpublished.Sdp, "audio"));
        Assert.True(track.IsUnpublished);
        Assert.Empty(harness.Room.PublishedTracks);
    }

    [Fact]
    public async Task Publish_RefusedByTheServer_FailsWithTheReason_AndATimeoutFailsToo()
    {
        await using RoomHarness harness = await RoomHarness.StartAsync(o => o with { PublishTimeout = TimeSpan.FromMilliseconds(500) });
        await harness.AnswerAsync(await harness.NextOfferAsync());

        Task<LiveKitLocalTrack> refused = harness.Room.PublishTrackAsync(new LiveKitTrackOptions { Cid = "denied" });
        AddTrackRequest add = (await harness.Session.NextAsync(SignalRequest.MessageOneofCase.AddTrack)).AddTrack!;
        await harness.Session.SendAsync(new SignalResponse { RequestResponse = new RequestResponse { Reason = RequestResponse.Types.Reason.NotAllowed, Message = "no publish permission", AddTrack = add } });
        LiveKitRequestException exception = await Assert.ThrowsAsync<LiveKitRequestException>(() => refused);
        Assert.Equal(LiveKitRequestError.NotAllowed, exception.Error);
        Assert.Contains("no publish permission", exception.Message, StringComparison.Ordinal);

        Task<LiveKitLocalTrack> unanswered = harness.Room.PublishTrackAsync(new LiveKitTrackOptions { Cid = "silent" });
        await Assert.ThrowsAsync<TimeoutException>(() => unanswered.WaitAsync(RoomHarness.Timeout));
        Assert.Empty(harness.Room.PublishedTracks);

        await Assert.ThrowsAsync<ArgumentException>(() => harness.Room.PublishTrackAsync(new LiveKitTrackOptions { Cid = "has space" }));
    }

    [Fact]
    public async Task Permissions_NameTracksByCid_AndAreResentAfterEveryPublishAndUnpublish()
    {
        await using RoomHarness harness = await RoomHarness.StartAsync();
        await harness.AnswerAsync(await harness.NextOfferAsync());

        await harness.Room.SetSubscriptionPermissionsAsync(new LiveKitSubscriptionPermissions(false,
        [
            new LiveKitTrackPermission("bob", AllTracks: false, ["call-bob"]),
            new LiveKitTrackPermission("recorder", AllTracks: true, [])
        ]));
        SubscriptionPermission before = (await harness.Session.NextAsync(SignalRequest.MessageOneofCase.SubscriptionPermission)).SubscriptionPermission!;
        Assert.False(before.AllParticipants);
        Assert.Equal(["bob", "recorder"], before.TrackPermissions.Select(p => p.ParticipantIdentity));
        Assert.Empty(before.TrackPermissions[0].TrackSids);
        Assert.True(before.TrackPermissions[1].AllTracks);

        Task<LiveKitLocalTrack> publishing = harness.Room.PublishTrackAsync(new LiveKitTrackOptions { Cid = "call-bob" });
        await harness.Session.NextAsync(SignalRequest.MessageOneofCase.AddTrack);
        await harness.AnswerAsync(await harness.NextOfferAsync());
        await harness.Session.SendAsync(new SignalResponse { TrackPublished = new TrackPublishedResponse { Cid = "call-bob", Track = new TrackInfo { Sid = "TR_bob" } } });
        LiveKitLocalTrack track = await publishing.WaitAsync(RoomHarness.Timeout);

        SubscriptionPermission after = (await harness.Session.NextAsync(SignalRequest.MessageOneofCase.SubscriptionPermission)).SubscriptionPermission!;
        Assert.Equal(["TR_bob"], after.TrackPermissions[0].TrackSids);

        await harness.Room.UnpublishTrackAsync(track);
        SubscriptionPermission removed = (await harness.Session.NextAsync(SignalRequest.MessageOneofCase.SubscriptionPermission)).SubscriptionPermission!;
        Assert.Empty(removed.TrackPermissions[0].TrackSids);

        await harness.Room.SetSubscriptionPermissionsAsync(null);
        Assert.True((await harness.Session.NextAsync(SignalRequest.MessageOneofCase.SubscriptionPermission)).SubscriptionPermission!.AllParticipants);
    }

    [Fact]
    public async Task ServerUnpublishAndMute_OfOurTracks_AreReported()
    {
        await using RoomHarness harness = await RoomHarness.StartAsync();
        await harness.AnswerAsync(await harness.NextOfferAsync());
        Task<LiveKitLocalTrack> publishing = harness.Room.PublishTrackAsync(new LiveKitTrackOptions { Cid = "c1" });
        await harness.Session.NextAsync(SignalRequest.MessageOneofCase.AddTrack);
        await harness.AnswerAsync(await harness.NextOfferAsync());
        await harness.Session.SendAsync(new SignalResponse { TrackPublished = new TrackPublishedResponse { Cid = "c1", Track = new TrackInfo { Sid = "TR_1" } } });
        LiveKitLocalTrack track = await publishing.WaitAsync(RoomHarness.Timeout);

        await harness.Session.SendAsync(new SignalResponse { Mute = new MuteTrackRequest { Sid = "TR_1", Muted = true } });
        LiveKitLocalTrackMutedEvent muted = await harness.NextEventAsync<LiveKitLocalTrackMutedEvent>();
        Assert.Same(track, muted.Track);
        Assert.True(track.Muted);

        await harness.Session.SendAsync(new SignalResponse { TrackUnpublished = new TrackUnpublishedResponse { TrackSid = "TR_1" } });
        Assert.Same(track, (await harness.NextEventAsync<LiveKitLocalTrackUnpublishedEvent>()).Track);
        Assert.True(track.IsUnpublished);

        // Stopping a transceiver ends its m-line with the next exchange: it is stopping now, and stopped once that is answered.
        Assert.True(track.Transceiver.IsStopping || track.Transceiver.IsStopped);
        await harness.AnswerAsync(await harness.NextOfferAsync());
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (!track.Transceiver.IsStopped && waited.Elapsed < RoomHarness.Timeout)
        {
            await Task.Delay(10);
        }

        Assert.True(track.Transceiver.IsStopped);
    }

    [Fact]
    public async Task RoomSignals_AreSurfacedAsEvents()
    {
        JoinResponse join = FakeRoom.Join(0, 0, FakeRoom.Participant("PA_b", "bob", tracks: FakeRoom.AudioTrack("TR_b")));
        await using RoomHarness harness = await RoomHarness.StartAsync(o => o with { Subscriptions = new() { Audio = new() { Participants = _ => true } } }, join);

        var speakers = new SpeakersChanged();
        speakers.Speakers.Add(new SpeakerInfo { Sid = "PA_b", Level = 0.5f, Active = true });
        speakers.Speakers.Add(new SpeakerInfo { Sid = FakeRoom.LocalSid, Level = 0f, Active = false });
        await harness.Session.SendAsync(new SignalResponse { SpeakersChanged = speakers });
        LiveKitActiveSpeakersChangedEvent speaking = await harness.NextEventAsync<LiveKitActiveSpeakersChangedEvent>();
        Assert.Equal(("bob", 0.5f, true), (speaking.Speakers[0].Identity, speaking.Speakers[0].Level, speaking.Speakers[0].Active));
        Assert.Equal(FakeRoom.LocalIdentity, speaking.Speakers[1].Identity);

        var quality = new ConnectionQualityUpdate();
        quality.Updates.Add(new ConnectionQualityInfo { ParticipantSid = "PA_b", Quality = ConnectionQuality.Poor, Score = 1.5f });
        await harness.Session.SendAsync(new SignalResponse { ConnectionQuality = quality });
        LiveKitParticipantQuality poor = Assert.Single((await harness.NextEventAsync<LiveKitConnectionQualityChangedEvent>()).Updates);
        Assert.Equal(("bob", LiveKitConnectionQuality.Poor), (poor.Identity, poor.Quality));

        await harness.Session.SendAsync(new SignalResponse { RoomUpdate = new RoomUpdate { Room = new Room { Sid = FakeRoom.RoomSid, Name = FakeRoom.RoomName, Metadata = "m2", ActiveRecording = true } } });
        LiveKitRoomUpdatedEvent roomUpdated = await harness.NextEventAsync<LiveKitRoomUpdatedEvent>();
        Assert.Equal("m2", roomUpdated.Room.Metadata);
        Assert.True(harness.Room.Room.ActiveRecording);

        await harness.Session.SendAsync(new SignalResponse { RefreshToken = "refreshed.jwt.token" });
        await harness.NextEventAsync<LiveKitTokenRefreshedEvent>();

        await harness.Session.SendAsync(new SignalResponse { SubscriptionResponse = new SubscriptionResponse { TrackSid = "TR_b", Err = SubscriptionError.SeCodecUnsupported } });
        LiveKitSubscriptionFailedEvent failed = await harness.NextEventAsync<LiveKitSubscriptionFailedEvent>();
        Assert.Equal(("bob", "TR_b", LiveKitSubscriptionError.CodecUnsupported), (failed.ParticipantIdentity, failed.TrackSid, failed.Error));

        await harness.Session.SendAsync(new SignalResponse { SubscriptionPermissionUpdate = new SubscriptionPermissionUpdate { ParticipantSid = "PA_b", TrackSid = "TR_b", Allowed = false } });
        LiveKitSubscriptionPermissionChangedEvent permission = await harness.NextEventAsync<LiveKitSubscriptionPermissionChangedEvent>();
        Assert.Equal(("bob", "TR_b", false), (permission.ParticipantIdentity, permission.TrackSid, permission.Allowed));

        await harness.Session.SendAsync(new SignalResponse { RequestResponse = new RequestResponse { Reason = RequestResponse.Types.Reason.NotFound, Message = "no track", Mute = new MuteTrackRequest { Sid = "TR_x" } } });
        LiveKitRequestFailedEvent requestFailed = await harness.NextEventAsync<LiveKitRequestFailedEvent>();
        Assert.Equal(("Mute", LiveKitRequestError.NotFound, "no track"), (requestFailed.Request, requestFailed.Error, requestFailed.Message));

        var self = FakeRoom.Participant(FakeRoom.LocalSid, FakeRoom.LocalIdentity, version: 2, name: "renamed");
        await harness.Session.SendAsync(FakeRoom.Update(self));
        Assert.Equal("renamed", (await harness.NextEventAsync<LiveKitLocalParticipantUpdatedEvent>()).Participant.Name);
        Assert.Equal("renamed", harness.Room.LocalParticipant.Name);
    }

    [Theory]
    [InlineData(LiveKitLeaveAction.Disconnect, LiveKitDisconnectReason.RoomDeleted)]
    [InlineData(LiveKitLeaveAction.Disconnect, LiveKitDisconnectReason.DuplicateIdentity)]
    public async Task ServerDisconnect_IsSurfacedWithItsAction_AndEndsTheMembership(LiveKitLeaveAction publicAction, LiveKitDisconnectReason publicReason)
    {
        var action = (LeaveRequest.Types.Action)publicAction;
        var reason = (DisconnectReason)publicReason;
        await using RoomHarness harness = await RoomHarness.StartAsync();
        await harness.Session.SendAsync(new SignalResponse { Leave = new LeaveRequest { Action = action, Reason = reason, CanReconnect = action != LeaveRequest.Types.Action.Disconnect } });

        LiveKitServerLeaveEvent leave = await harness.NextEventAsync<LiveKitServerLeaveEvent>();
        Assert.Equal((LiveKitLeaveAction)action, leave.Action);
        Assert.Equal((LiveKitDisconnectReason)reason, leave.Reason);
        Assert.Equal(action != LeaveRequest.Types.Action.Disconnect, leave.CanReconnect);
        LiveKitConnectionStateChangedEvent ended = await harness.NextEventAsync<LiveKitConnectionStateChangedEvent>(e => e.State == LiveKitRoomConnectionState.Disconnected);
        Assert.Equal(LiveKitRoomDisconnectKind.ServerLeave, ended.Disconnect!.Kind);
        Assert.Equal((LiveKitLeaveAction)action, ended.Disconnect.Action);
        Assert.Equal((LiveKitDisconnectReason)reason, ended.Disconnect.Reason);
        Assert.Equal(ended.Disconnect, await harness.Room.Completion.WaitAsync(RoomHarness.Timeout));
        Assert.Equal(LiveKitRoomConnectionState.Disconnected, harness.Room.State);
        Assert.Equal(WebRtcPeerConnectionState.Closed, harness.Room.MediaState);
    }

    [Fact]
    public async Task Leave_SendsOneClientInitiatedLeave_AndIsIdempotent()
    {
        await using RoomHarness harness = await RoomHarness.StartAsync();
        await Task.WhenAll(harness.Room.LeaveAsync(), harness.Room.LeaveAsync(), harness.Room.LeaveAsync()).WaitAsync(RoomHarness.Timeout);
        await harness.Room.LeaveAsync();

        LeaveRequest leave = (await harness.Session.NextAsync(SignalRequest.MessageOneofCase.Leave)).Leave!;
        Assert.Equal(DisconnectReason.ClientInitiated, leave.Reason);
        Assert.Equal(LeaveRequest.Types.Action.Disconnect, leave.Action);
        Assert.False(leave.CanReconnect);
        Assert.Equal(System.Net.WebSockets.WebSocketCloseStatus.NormalClosure, await harness.Session.Completion.WaitAsync(RoomHarness.Timeout));
        Assert.False(await harness.Session.ArrivesAsync(SignalRequest.MessageOneofCase.Leave, Quiet));

        Assert.Equal(LiveKitRoomDisconnectKind.Left, harness.Room.Disconnect!.Kind);
        LiveKitConnectionStateChangedEvent ended = await harness.NextEventAsync<LiveKitConnectionStateChangedEvent>(e => e.State == LiveKitRoomConnectionState.Disconnected);
        Assert.Equal(LiveKitDisconnectReason.ClientInitiated, ended.Disconnect!.Reason);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => harness.Room.PublishTrackAsync(new LiveKitTrackOptions()));
        await harness.Room.DisposeAsync();
    }

    [Fact]
    public async Task TextFrameFromTheServer_EndsTheMembershipAsAProtocolError()
    {
        await using RoomHarness harness = await RoomHarness.StartAsync();
        await harness.Session.SendRawAsync("{}"u8.ToArray(), System.Net.WebSockets.WebSocketMessageType.Text);
        LiveKitRoomDisconnect disconnect = await harness.Room.Completion.WaitAsync(RoomHarness.Timeout);
        Assert.Equal(LiveKitRoomDisconnectKind.ProtocolError, disconnect.Kind);
    }

    [Fact]
    public async Task ForceRelay_AndTheServersIceServers_ShapeThePeerConnection()
    {
        JoinResponse join = FakeRoom.Join();
        join.IceServers.Add(new ICEServer { Urls = { "turn:127.0.0.1:3478?transport=udp", "turns:turn.example.test:443?transport=tcp", "not a url" }, Username = "u", Credential = "c" });
        join.ClientConfiguration = new ClientConfiguration { ForceRelay = ClientConfigSetting.Enabled };
        await using RoomHarness harness = await RoomHarness.StartAsync(join: join);

        // Relay only: no host candidate is ever offered or trickled (there is no reachable TURN server here).
        SessionDescription offer = await harness.NextOfferAsync();
        Assert.DoesNotContain("typ host", offer.Sdp, StringComparison.Ordinal);
        await Task.Delay(Quiet);
        Assert.DoesNotContain(harness.Session.Skipped, r => r.Trickle is { } t && t.CandidateInit.Contains("typ host", StringComparison.Ordinal));
        Assert.Equal(LiveKitRoomConnectionState.Connected, harness.Room.State);
    }

    [Fact]
    public async Task HostCandidates_AreKnownOnceThePeerConnectionExists_SoTheFirstOfferCarriesThem()
    {
        // Read at once, without a wait: an offer written before the candidate pump ran must still have them.
        for (int i = 0; i < 20; i++)
        {
            await using var peer = HPD.Media.WebRTC.WebRtcPeerConnection.Create(RoomHarness.PeerOptions());
            Assert.Contains(peer.LocalCandidates, c => c.CandidateType == HPD.Media.WebRTC.IceCandidateType.Host);
        }
    }

    [Fact]
    public async Task AStunServerThatNeverAnswers_DelaysNeitherTheOfferNorTheChecks()
    {
        // The server hands out a STUN server that drops every request, as a network that blocks public STUN does. Gathering
        // waits for it until its timeout; the offer, the checks, and media do not. The timeout is 30 s here, so that a wait is told
        // from a slow machine: 5 s is far more than either takes and far less than a wait.
        using var silent = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Dgram, System.Net.Sockets.ProtocolType.Udp);
        silent.Bind(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0));
        JoinResponse join = FakeRoom.Join();
        join.IceServers.Add(new ICEServer { Urls = { $"stun:127.0.0.1:{((System.Net.IPEndPoint)silent.LocalEndPoint!).Port}" } });
        var clock = System.Diagnostics.Stopwatch.StartNew();
        await using RoomHarness harness = await RoomHarness.StartAsync(
            o => o with { PeerConnection = o.PeerConnection with { GatheringTimeout = TimeSpan.FromSeconds(30) } }, join);
        TimeSpan joined = clock.Elapsed;

        SessionDescription offer = await harness.NextOfferAsync();
        TimeSpan offered = clock.Elapsed;
        Assert.Contains("typ host", offer.Sdp, StringComparison.Ordinal);
        Assert.Contains("a=ice-options:trickle", offer.Sdp, StringComparison.Ordinal);
        Assert.DoesNotContain("a=end-of-candidates", offer.Sdp, StringComparison.Ordinal);
        await harness.AnswerAsync(offer);
        await Task.WhenAll(harness.Room.WaitForMediaConnectedAsync(), harness.Sfu.WaitForConnectedAsync()).WaitAsync(RoomHarness.Timeout);
        TimeSpan connected = clock.Elapsed;

        Assert.False(harness.Room.Peer.WaitForGatheringCompleteAsync().IsCompleted, "Gathering completed although the STUN server never answered.");
        Assert.True(offered - joined < TimeSpan.FromSeconds(5), $"The offer went out {(offered - joined).TotalMilliseconds:F0} ms after the join.");
        Assert.True(connected - joined < TimeSpan.FromSeconds(5), $"Media connected {(connected - joined).TotalMilliseconds:F0} ms after the join.");
    }

    [Fact]
    public async Task Selector_ThatThrows_IsTreatedAsNotSelected()
    {
        JoinResponse join = FakeRoom.Join(0, 0, FakeRoom.Participant("PA_b", "bob", tracks: FakeRoom.AudioTrack("TR_b")));
        await using RoomHarness harness = await RoomHarness.StartAsync(o => o with { Subscriptions = new() { Audio = new() { Participants = _ => throw new InvalidOperationException("boom") } } }, join);
        Assert.False(await harness.Session.ArrivesAsync(SignalRequest.MessageOneofCase.Subscription, Quiet));
        Assert.Equal(LiveKitRoomConnectionState.Connected, harness.Room.State);
    }

    [Fact]
    public async Task EventQueue_WhenFull_DropsAndCounts_WithoutStallingTheProtocol()
    {
        await using RoomHarness harness = await RoomHarness.StartAsync(o => o with { EventCapacity = 4 }, readEvents: false);
        for (int i = 0; i < 200; i++)
        {
            await harness.Session.SendAsync(new SignalResponse { RoomUpdate = new RoomUpdate { Room = new Room { Metadata = i.ToString() } } });
        }

        // The protocol keeps running: a requirement still produces an offer.
        await harness.AnswerAsync(await harness.NextOfferAsync());
        await harness.Session.SendAsync(new SignalResponse { MediaSectionsRequirement = new MediaSectionsRequirement() });
        await harness.NextOfferAsync();
        Assert.Equal("199", harness.Room.Room.Metadata);
        Assert.True(harness.Room.DroppedEvents >= 190, $"{harness.Room.DroppedEvents} events dropped.");
    }

    private static async Task<RtpIncomingPacket> ReceiveAsync(RtpReceiver receiver)
    {
        using var timeout = new CancellationTokenSource(RoomHarness.Timeout);
        RtpIncomingPacket? packet = await receiver.ReadAsync(timeout.Token);
        Assert.NotNull(packet);
        return packet.Value;
    }
}

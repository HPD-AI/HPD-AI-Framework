#nullable enable

using HPD.Audio.Rtp;
using HPD.Calls;
using HPD.Audio.Primitives;
using HPD.Media.LiveKit;
using HPD.Media.LiveKit.Protocol;
using HPD.Media.LiveKit.Tests.Fakes;

namespace HPD.Calls.LiveKit.Tests;

/// <summary>
/// Participants becoming calls (design T-S9 sections 7.2 and 7.3) against the scripted SFU: selection, identity mapping,
/// the Connected rule, the subscribed track, refusal at <c>MaxCalls</c>, and who may hear each call's track.
/// </summary>
public sealed class LiveKitCallTests
{
    private static readonly TimeSpan Quiet = TimeSpan.FromMilliseconds(700);

    [Fact]
    public async Task StandardAndSipParticipants_BecomeInboundCalls_AgentsRecordersAndIngressDoNot()
    {
        await using CallsHarness harness = CallsHarness.Create();
        await harness.JoinAsync(FakeRoom.Join(0, 0,
            FakeRoom.Participant("PA_b", "bob"),
            FakeRoom.Participant("PA_s", "phone", kind: ParticipantInfo.Types.Kind.Sip),
            FakeRoom.Participant("PA_a", "other-agent", kind: ParticipantInfo.Types.Kind.Agent),
            FakeRoom.Participant("PA_e", "recorder", kind: ParticipantInfo.Types.Kind.Egress),
            FakeRoom.Participant("PA_i", "stream", kind: ParticipantInfo.Types.Kind.Ingress)));

        LiveKitCall bob = await harness.CallAsync("bob");
        LiveKitCall phone = await harness.CallAsync("phone");
        Assert.Equal("lk:room-a:bob", bob.Id);
        Assert.Equal(CallDirection.Inbound, bob.Direction);
        Assert.Equal("livekit", bob.Route);
        Assert.Equal(LiveKitParticipantKind.Sip, phone.Participant.Kind);
        await Task.Delay(Quiet);
        Assert.Equal(2, harness.Host.ActiveCalls);
        Assert.False(harness.Host.TryGetCall("lk:room-a:other-agent", out _));
        Assert.False(harness.Host.TryGetCall("lk:room-a:recorder", out _));
        Assert.False(harness.Host.TryGetCall("lk:room-a:stream", out _));
        Assert.Equal(5, harness.Rooms.Rooms.Single().Participants.Count);
        Assert.Equal(["bob", "phone"], harness.Rooms.Rooms.Single().Calls.Select(c => c.Participant.Identity).Order());
    }

    [Fact]
    public async Task Predicate_FurtherSelects_AndAParticipantSelectedByALaterChange_BecomesACall()
    {
        await using CallsHarness harness = CallsHarness.Create(o => o with
        {
            Participants = new LiveKitParticipantSelection { Predicate = p => p.Attribute("role") == "caller" }
        });
        ScriptedSfu sfu = await harness.JoinAsync(FakeRoom.Join(0, 0, FakeRoom.Participant("PA_b", "bob")));
        await Task.Delay(Quiet);
        Assert.Equal(0, harness.Host.ActiveCalls);

        ParticipantInfo updated = FakeRoom.Participant("PA_b", "bob", version: 2);
        updated.Attributes["role"] = "caller";
        await sfu.UpdateAsync(updated);
        LiveKitCall call = await harness.CallAsync("bob");
        Assert.Equal("caller", call.Participant.Attribute("role"));
    }

    [Fact]
    public async Task FromAndTo_CarryTheIdentities_AndASipParticipantsNumbers()
    {
        ParticipantInfo phone = FakeRoom.Participant("PA_s", "sip_+15551234567", kind: ParticipantInfo.Types.Kind.Sip, name: "Phone Caller");
        phone.Attributes[LiveKitSipAttributes.PhoneNumber] = "+1 (555) 123-4567";
        phone.Attributes[LiveKitSipAttributes.TrunkPhoneNumber] = "+15557654321";
        ParticipantInfo bob = FakeRoom.Participant("PA_b", "bob", name: "Bob");
        bob.Attributes[LiveKitSipAttributes.PhoneNumber] = "+15550000000";
        await using CallsHarness harness = CallsHarness.Create();
        await harness.JoinAsync(FakeRoom.Join(0, 0, phone, bob));

        LiveKitCall sip = await harness.CallAsync("sip_+15551234567");
        Assert.Equal("sip_+15551234567", sip.From!.UserId);
        Assert.Equal("Phone Caller", sip.From.DisplayName);
        Assert.Equal("+15551234567", sip.From.Number);
        Assert.Equal(FakeRoom.LocalIdentity, sip.To!.UserId);
        Assert.Equal("livekit:room-a", sip.To.Uri);
        Assert.Equal("+15557654321", sip.To.Number);

        LiveKitCall standard = await harness.CallAsync("bob");
        Assert.Equal("Bob", standard.From!.DisplayName);
        Assert.Null(standard.From.Number);
        Assert.Null(standard.To!.Number);
    }

    [Fact]
    public async Task Call_ConnectsOnlyOnceItsTrackIsPublishedAndPermitted()
    {
        await using CallsHarness harness = CallsHarness.Create();
        ScriptedSfu sfu = await harness.JoinAsync(FakeRoom.Join(0, 0, FakeRoom.Participant("PA_b", "bob")), setup: s => s.HoldPublishes = true);
        LiveKitCall call = await harness.CallAsync("bob");

        AddTrackRequest add = (await sfu.NextAsync(r => r.AddTrack is not null)).AddTrack!;
        Assert.Equal("lk:room-a:bob", add.Cid);
        Assert.Equal("hpd:bob", add.Name);
        Assert.Equal(TrackType.Audio, add.Type);
        Assert.Equal(TrackSource.Microphone, add.Source);
        Assert.True(add.DisableRed);
        Assert.False(add.DisableDtx);
        Assert.Empty(add.AudioFeatures);

        // The grant is in place before the track exists; the track's id is filled in once it is published.
        SubscriptionPermission before = sfu.LastPermission!;
        Assert.False(before.AllParticipants);
        Assert.Equal("bob", Assert.Single(before.TrackPermissions).ParticipantIdentity);
        await Task.Delay(Quiet);
        Assert.Equal(CallState.Connecting, call.State);

        sfu.ReleasePublish(add.Cid);
        await call.WaitForConnectedAsync().WaitAsync(CallsHarness.Timeout);
        string sid = sfu.PublishedSids[add.Cid];
        await CallsHarness.EventuallyAsync(() => sfu.Permissions.Any(p => p.TrackPermissions.Any(t => t.ParticipantIdentity == "bob" && t.TrackSids.Contains(sid))),
            "bob was never permitted the published track.");
        Assert.Equal(sid, call.PublishedTrack!.Sid);
        Assert.Contains(harness.Logs.WithEvent(5515), log => log.Scope.TryGetValue("CallId", out object? id) && (string?)id == call.Id);
    }

    [Fact]
    public async Task DtxOff_DeclaresNoDtx_OnTheCallsTrack()
    {
        await using CallsHarness harness = CallsHarness.Create(o => o with { Calls = o.Calls with { Dtx = false } });
        ScriptedSfu sfu = await harness.JoinAsync(FakeRoom.Join(0, 0, FakeRoom.Participant("PA_b", "bob")));
        AddTrackRequest add = (await sfu.NextAsync(r => r.AddTrack is not null)).AddTrack!;
        Assert.True(add.DisableDtx);
        Assert.Equal([AudioTrackFeature.TfNoDtx], add.AudioFeatures);
    }

    [Fact]
    public async Task OnlyTheMicrophone_IsSubscribed_AndOnlyForParticipantsThatAreCalls()
    {
        await using CallsHarness harness = CallsHarness.Create();
        ScriptedSfu sfu = await harness.JoinAsync(FakeRoom.Join(0, 0,
            FakeRoom.Participant("PA_b", "bob", tracks: [FakeRoom.AudioTrack("TR_mic"), FakeRoom.AudioTrack("TR_screen", TrackSource.ScreenShareAudio)]),
            FakeRoom.Participant("PA_a", "other-agent", kind: ParticipantInfo.Types.Kind.Agent, tracks: FakeRoom.AudioTrack("TR_agent"))));
        LiveKitCall call = await harness.CallAsync("bob");
        await call.WaitForConnectedAsync().WaitAsync(CallsHarness.Timeout);

        UpdateSubscription subscription = (await sfu.NextAsync(r => r.Subscription is { Subscribe: true })).Subscription!;
        Assert.Equal(["TR_mic"], subscription.TrackSids);
        await Task.Delay(Quiet);
        Assert.DoesNotContain(sfu.Subscriptions, s => s.Subscribe && s.TrackSids.Contains("TR_screen"));
        Assert.DoesNotContain(sfu.Subscriptions, s => s.Subscribe && s.TrackSids.Contains("TR_agent"));
    }

    [Fact]
    public async Task Audio_FlowsBothWays_AndNothingIsMadeUpBeforeTheTrackArrives()
    {
        var heard = new TaskCompletionSource<double>(TaskCreationOptions.RunContinuationsAsynchronously);
        var noAudioYet = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using CallsHarness harness = CallsHarness.Create();
        ScriptedSfu sfu = await harness.JoinAsync(FakeRoom.Join(0, 0, FakeRoom.Participant("PA_b", "bob")));
        LiveKitCall call = await harness.CallAsync("bob");
        await call.WaitForConnectedAsync().WaitAsync(CallsHarness.Timeout);

        // Bob publishes nothing yet: the call hears nothing, not silence.
        using (var quiet = new CancellationTokenSource(Quiet))
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            {
                await foreach (AudioFrame frame in call.Audio.ReadAsync(quiet.Token))
                {
                    Assert.Fail("A frame arrived before bob published a track.");
                }
            });
        }

        // Bob publishes his microphone: the call subscribes, and his audio arrives.
        await sfu.UpdateAsync(FakeRoom.Participant("PA_b", "bob", version: 2, tracks: FakeRoom.AudioTrack("TR_bob")));
        string mid = await sfu.MidOfAsync("TR_bob");
        await CallsHarness.EventuallyAsync(() => sfu.TransceiverOf(mid).Negotiation is not null, "The SFU's m-line for bob's track was never negotiated.");
        await using AudioPipeline bobSends = Media.Start(sfu.TransceiverOf(mid), null);
        Task speaking = Media.StreamToneAsync(bobSends.OutboundAudio!, 600, 50);
        double energy = 0;
        using (var listen = new CancellationTokenSource(CallsHarness.Timeout))
        {
            await foreach (AudioFrame frame in call.Audio.ReadAsync(listen.Token))
            {
                Assert.Equal(48000, frame.Format.SampleRate);
                energy = Math.Max(energy, Media.Rms(frame));
                if (energy > 1000)
                {
                    break;
                }
            }
        }

        Assert.True(energy > 1000, $"bob's audio did not arrive (RMS {energy:F0}).");
        await speaking;

        // The call's audio reaches the SFU on the call's own track, with the RFC 6464 audio level on every packet.
        var capture = new Media.Capture();
        await using AudioPipeline sfuHears = Media.Start(sfu.TransceiverOf(call.PublishedTrack!.Mid), capture);
        await Media.StreamToneAsync(call.Audio.Outbound, 900, 50);
        await CallsHarness.EventuallyAsync(() => capture.Peak > 1000, $"The call's audio did not reach the SFU (peak {capture.Peak}).");
        Assert.True(call.Audio.Statistics.ReceivedPackets > 0);
        Assert.Equal(CallMediaKinds.Audio, call.Media);
        Assert.Equal(AudioPlaybackAccuracy.Sent, call.Audio.Playback.Accuracy);
        Assert.True(call.Audio.Playback.Played > TimeSpan.Zero);
    }

    [Fact]
    public async Task PlayAsync_PausedAndResumed_KeepsTheSentTimelineContinuous_AndFinishesWhole()
    {
        await using CallsHarness harness = CallsHarness.Create();
        ScriptedSfu sfu = await harness.JoinAsync(FakeRoom.Join(0, 0, FakeRoom.Participant("PA_b", "bob")));
        LiveKitCall call = await harness.CallAsync("bob");
        await call.WaitForConnectedAsync().WaitAsync(CallsHarness.Timeout);
        var capture = new Media.Capture();
        await using AudioPipeline sfuHears = Media.Start(sfu.TransceiverOf(call.PublishedTrack!.Mid), capture);
        AudioFormat format = call.Audio.Outbound.PreferredFormat!.Value;
        TimeSpan before = call.Audio.Playback.Played;

        Task<AudioPlaybackResult> playing = call.Audio.PlayAsync(AudioSources.Tone(900, format, TimeSpan.FromSeconds(1)));
        // Waits for what has played, not for a time: how much goes out in a given time depends on the machine.
        await CallsHarness.EventuallyAsync(() => call.Audio.Playback.Played - before >= TimeSpan.FromMilliseconds(100), "Nothing played.");
        AudioPlaybackPause pause = await call.Audio.PauseAsync();

        // LiveKit tracks what was sent: the pause point is the sent position, and the unsent queue is held.
        Assert.Equal(AudioPlaybackAccuracy.Sent, call.Audio.Playback.Accuracy);
        Assert.True(pause.Paused);
        Assert.InRange(pause.PausedAt - before, TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(800));
        Assert.True(pause.Held <= TimeSpan.FromMilliseconds(220), $"{pause.Held} held; playback keeps at most 200 ms queued.");
        await Task.Delay(300);
        Assert.Equal(pause.PausedAt, call.Audio.Playback.Played);
        Assert.False(playing.IsCompleted);

        Assert.True(call.Audio.Resume());
        AudioPlaybackResult result = await playing.WaitAsync(CallsHarness.Timeout);

        Assert.Equal(new AudioPlaybackResult(TimeSpan.FromSeconds(1), AudioPlaybackOutcome.Completed), result);
        Assert.Equal(before + TimeSpan.FromSeconds(1), call.Audio.Playback.Played);
        await CallsHarness.EventuallyAsync(() => capture.Peak > 1000, $"The call's audio did not reach the SFU (peak {capture.Peak}).");
    }

    [Fact]
    public async Task HostAtMaxCalls_RefusesTheParticipant_WhoStaysRefusedUntilTheyLeaveAndRejoin()
    {
        await using CallsHarness harness = CallsHarness.Create(host: h => h with { MaxCalls = 1 });
        ScriptedSfu sfu = await harness.JoinAsync(FakeRoom.Join(0, 0, FakeRoom.Participant("PA_b", "bob")), new LiveKitJoinOptions { LeaveWhenEmpty = false });
        await (await harness.CallAsync("bob")).WaitForConnectedAsync().WaitAsync(CallsHarness.Timeout);
        await CallsHarness.EventuallyAsync(() => sfu.AddedTracks.Any(), "bob's track was never added.");

        await sfu.UpdateAsync(FakeRoom.Participant("PA_c", "carol"));
        await CallsHarness.EventuallyAsync(() => harness.Logs.WithEvent(5512).Any(), "carol was not refused.");
        CapturedLog refusal = harness.Logs.WithEvent(5512).Single();
        Assert.Equal("lk:room-a:carol", refusal.Scope["CallId"]);
        Assert.Contains("carol", refusal.Message, StringComparison.Ordinal);
        Assert.Single(sfu.AddedTracks);

        // Room for another call opens, but carol stays refused: an update does not admit her.
        await sfu.LeaveAsync("PA_b", "bob", DisconnectReason.ClientInitiated);
        await harness.EndedCallAsync("bob");
        await sfu.UpdateAsync(FakeRoom.Participant("PA_c", "carol", version: 2, tracks: FakeRoom.AudioTrack("TR_c")));
        await Task.Delay(Quiet);
        Assert.False(harness.Host.TryGetCall("lk:room-a:carol", out _));

        // Once she leaves and rejoins, she becomes a call.
        await sfu.LeaveAsync("PA_c", "carol", DisconnectReason.ClientInitiated, version: 3);
        await sfu.UpdateAsync(FakeRoom.Participant("PA_c2", "carol"));
        LiveKitCall carol = await harness.CallAsync("carol");
        await carol.WaitForConnectedAsync().WaitAsync(CallsHarness.Timeout);
    }

    [Fact]
    public async Task PrivateVisibility_LetsEachParticipantHearOnlyTheirCall_AndRecordersHearEveryCall()
    {
        await using CallsHarness harness = CallsHarness.Create();
        ScriptedSfu sfu = await harness.JoinAsync(FakeRoom.Join(0, 0,
            FakeRoom.Participant("PA_b", "bob"),
            FakeRoom.Participant("PA_c", "carol"),
            FakeRoom.Participant("PA_r", "recorder", kind: ParticipantInfo.Types.Kind.Egress)));
        LiveKitCall bob = await harness.CallAsync("bob");
        LiveKitCall carol = await harness.CallAsync("carol");
        await Task.WhenAll(bob.WaitForConnectedAsync(), carol.WaitForConnectedAsync()).WaitAsync(CallsHarness.Timeout);
        string bobTrack = sfu.PublishedSids[bob.Id];
        string carolTrack = sfu.PublishedSids[carol.Id];

        await CallsHarness.EventuallyAsync(() => sfu.LastPermission is { } last && last.TrackPermissions.Count == 3 &&
            last.TrackPermissions.Single(p => p.ParticipantIdentity == "bob").TrackSids.SequenceEqual([bobTrack]) &&
            last.TrackPermissions.Single(p => p.ParticipantIdentity == "carol").TrackSids.SequenceEqual([carolTrack]),
            "The permissions never gave each caller exactly their own track.");
        SubscriptionPermission permission = sfu.LastPermission!;
        Assert.False(permission.AllParticipants);
        TrackPermission recorder = permission.TrackPermissions.Single(p => p.ParticipantIdentity == "recorder");
        Assert.True(recorder.AllTracks);

        // A recorder that leaves loses its grant.
        await sfu.LeaveAsync("PA_r", "recorder", DisconnectReason.ClientInitiated);
        await CallsHarness.EventuallyAsync(() => sfu.LastPermission!.TrackPermissions.All(p => p.ParticipantIdentity != "recorder"), "The recorder kept its grant.");
    }

    [Fact]
    public async Task RoomVisibility_LetsEveryoneSubscribe()
    {
        await using CallsHarness harness = CallsHarness.Create(o => o with { TrackVisibility = LiveKitTrackVisibility.Room });
        ScriptedSfu sfu = await harness.JoinAsync(FakeRoom.Join(0, 0, FakeRoom.Participant("PA_b", "bob")));
        LiveKitCall bob = await harness.CallAsync("bob");
        await bob.WaitForConnectedAsync().WaitAsync(CallsHarness.Timeout);
        Assert.All(sfu.Permissions, p => Assert.True(p.AllParticipants));
        Assert.NotEmpty(sfu.Permissions);
    }

    [Fact]
    public async Task ParticipantChanges_ReachTheCall_AndSpeakersAndQualityAreTracked()
    {
        await using CallsHarness harness = CallsHarness.Create();
        ScriptedSfu sfu = await harness.JoinAsync(FakeRoom.Join(0, 0, FakeRoom.Participant("PA_b", "bob", name: "Bob")));
        LiveKitCall call = await harness.CallAsync("bob");
        var changed = new TaskCompletionSource<LiveKitParticipant>(TaskCreationOptions.RunContinuationsAsynchronously);
        call.ParticipantChanged += _ => throw new InvalidOperationException("A handler that throws does not stop the others.");
        call.ParticipantChanged += participant => changed.TrySetResult(participant);

        ParticipantInfo renamed = FakeRoom.Participant("PA_b", "bob", version: 2, name: "Robert");
        renamed.Attributes["mood"] = "happy";
        await sfu.UpdateAsync(renamed);
        LiveKitParticipant now = await changed.Task.WaitAsync(CallsHarness.Timeout);
        Assert.Equal("Robert", now.Name);
        Assert.Equal("happy", now.Attribute("mood"));
        Assert.Same(now, call.Participant);
        Assert.Single(harness.Logs.WithEvent(5524));
        Assert.Equal("Bob", call.From!.DisplayName);

        var speakers = new SpeakersChanged();
        speakers.Speakers.Add(new SpeakerInfo { Sid = "PA_b", Level = 0.8f, Active = true });
        await sfu.SendAsync(new SignalResponse { SpeakersChanged = speakers });
        var quality = new ConnectionQualityUpdate();
        quality.Updates.Add(new ConnectionQualityInfo { ParticipantSid = "PA_b", Quality = HPD.Media.LiveKit.Protocol.ConnectionQuality.Poor, Score = 1.5f });
        await sfu.SendAsync(new SignalResponse { ConnectionQuality = quality });
        await CallsHarness.EventuallyAsync(() => call.Speaking && call.Quality == LiveKitConnectionQuality.Poor, "Speaking and quality were not tracked.");
    }

    [Fact]
    public async Task EncryptedMicrophone_IsRefused_AndTheCallSaysWhy()
    {
        await using CallsHarness harness = CallsHarness.Create();
        ScriptedSfu sfu = await harness.JoinAsync(FakeRoom.Join(0, 0,
            FakeRoom.Participant("PA_b", "bob", tracks: FakeRoom.AudioTrack("TR_e2ee", encryption: Encryption.Types.Type.Gcm))));
        LiveKitCall call = await harness.CallAsync("bob");
        await CallsHarness.EventuallyAsync(() => call.TrackRefusal == LiveKitTrackRefusal.Encrypted, "The encrypted track was not refused on the call.");
        Assert.DoesNotContain(sfu.Subscriptions, s => s.Subscribe && s.TrackSids.Contains("TR_e2ee"));
    }

    [Fact]
    public async Task RoomEvents_ReportParticipantsAndState_ToEveryReader()
    {
        await using CallsHarness harness = CallsHarness.Create();
        ScriptedSfu sfu = await harness.JoinAsync(FakeRoom.Join());
        LiveKitRoom room = sfu.Room;
        Assert.Equal(LiveKitRoomState.Joined, room.State);
        Assert.Equal(FakeRoom.RoomSid, room.Sid);
        Assert.Equal(FakeRoom.LocalIdentity, room.LocalParticipant.Identity);
        var first = new List<LiveKitRoomEvent>();
        var second = new List<LiveKitRoomEvent>();
        Task one = Collect(room, first);
        Task two = Collect(room, second);
        await Task.Delay(100);

        await sfu.UpdateAsync(FakeRoom.Participant("PA_b", "bob"));
        await sfu.LeaveAsync("PA_b", "bob", DisconnectReason.ParticipantRemoved);
        await CallsHarness.EventuallyAsync(() => { lock (first) { return first.OfType<LiveKitRoomParticipantLeftEvent>().Any(); } }, "No leave was reported.");
        await room.LeaveAsync();
        await Task.WhenAll(one, two).WaitAsync(CallsHarness.Timeout);
        foreach (List<LiveKitRoomEvent> events in new[] { first, second })
        {
            Assert.Equal("bob", events.OfType<LiveKitRoomParticipantJoinedEvent>().Single().Participant.Identity);
            Assert.Equal(LiveKitDisconnectReason.ParticipantRemoved, events.OfType<LiveKitRoomParticipantLeftEvent>().Single().Reason);
            Assert.Equal(LiveKitRoomState.Left, ((LiveKitRoomStateChangedEvent)events[^1]).State);
        }

        static async Task Collect(LiveKitRoom room, List<LiveKitRoomEvent> into)
        {
            await foreach (LiveKitRoomEvent next in room.ReadEventsAsync())
            {
                lock (into)
                {
                    into.Add(next);
                }
            }
        }
    }

    [Fact]
    public async Task SetAttributes_ReachesTheServer_AndARefusalFails()
    {
        await using CallsHarness harness = CallsHarness.Create();
        ScriptedSfu sfu = await harness.JoinAsync(FakeRoom.Join());
        await sfu.Room.SetAttributesAsync(new Dictionary<string, string> { ["state"] = "listening" }).AsTask().WaitAsync(CallsHarness.Timeout);
        UpdateParticipantMetadata update = (await sfu.NextAsync(r => r.UpdateMetadata is not null)).UpdateMetadata!;
        Assert.Equal("listening", update.Attributes["state"]);
        Assert.NotEqual(0u, update.RequestId);

        sfu.RefuseMetadata = RequestResponse.Types.Reason.NotAllowed;
        LiveKitRequestException refused = await Assert.ThrowsAsync<LiveKitRequestException>(() =>
            sfu.Room.SetAttributesAsync(new Dictionary<string, string> { ["state"] = "thinking" }).AsTask().WaitAsync(CallsHarness.Timeout));
        Assert.Equal(LiveKitRequestError.NotAllowed, refused.Error);
    }

    [Fact]
    public async Task JoiningTheSameRoomTwice_ReturnsTheJoinedRoom()
    {
        await using CallsHarness harness = CallsHarness.Create();
        ScriptedSfu sfu = await harness.JoinAsync(FakeRoom.Join());
        LiveKitRoom again = await harness.Rooms.JoinAsync(FakeRoom.RoomName);
        Assert.Same(sfu.Room, again);
        Assert.Single(harness.Rooms.Rooms);
    }

    [Fact]
    public async Task MintedToken_JoinsAsAnAgent_WithTheGrantsCallsNeed()
    {
        await using CallsHarness harness = CallsHarness.Create(o => o with { Name = "Support Agent", IdentityPrefix = "support" });
        ScriptedSfu sfu = await harness.JoinAsync(FakeRoom.Join());
        string token = sfu.Session.Request.Header("authorization")!["Bearer ".Length..];
        using System.Text.Json.JsonDocument claims = System.Text.Json.JsonDocument.Parse(System.Buffers.Text.Base64Url.DecodeFromChars(token.Split('.')[1]));
        System.Text.Json.JsonElement root = claims.RootElement;
        Assert.Equal("APItest", root.GetProperty("iss").GetString());
        Assert.Matches("^support-[0-9a-f]{8}$", root.GetProperty("sub").GetString()!);
        Assert.Equal("agent", root.GetProperty("kind").GetString());
        Assert.Equal("Support Agent", root.GetProperty("name").GetString());
        System.Text.Json.JsonElement video = root.GetProperty("video");
        Assert.Equal(FakeRoom.RoomName, video.GetProperty("room").GetString());
        Assert.True(video.GetProperty("roomJoin").GetBoolean());
        Assert.True(video.GetProperty("canPublish").GetBoolean());
        Assert.True(video.GetProperty("canSubscribe").GetBoolean());
        Assert.True(video.GetProperty("canUpdateOwnMetadata").GetBoolean());
        Assert.DoesNotContain("test-secret", string.Join("\n", harness.Logs.Entries.Select(e => e.Message)), StringComparison.Ordinal);
        Assert.DoesNotContain(token, string.Join("\n", harness.Logs.Entries.Select(e => e.Message)), StringComparison.Ordinal);
    }
}

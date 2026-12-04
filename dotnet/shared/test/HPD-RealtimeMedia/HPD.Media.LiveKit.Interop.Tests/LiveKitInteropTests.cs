#nullable enable

using HPD.Audio.Rtp;
using HPD.Media.WebRTC;
using Xunit.Abstractions;

namespace HPD.Media.LiveKit.Interop.Tests;

/// <summary>
/// HPD clients through a real LiveKit SFU (<c>livekit-server</c> 1.13.11 in Docker, design T-S9 section 12): join,
/// publish Opus, subscribe through the server's media-section requests, audio both ways at the T-S7 bar (SNR ≥ 30 dB),
/// three participants and a leave, subscription permissions, room deletion through the server API, and relay-only ICE
/// through the server's built-in TURN.
/// </summary>
[Collection(LiveKitServerCollection.Name)]
public sealed class LiveKitInteropTests(LiveKitServerFixture server, ITestOutputHelper output)
{
    private const int MediaSectionsRequired = 5444;
    private const int ToneFrames = 150;

    [DockerFact]
    public async Task TwoClients_PublishOpus_SubscribeToEachOther_AndAudioFlowsBothWaysAtHighSnr()
    {
        string room = NewRoom();
        await using InteropParticipant alice = await InteropParticipant.JoinAsync(server, room, "alice", output);
        await using InteropParticipant bob = await InteropParticipant.JoinAsync(server, room, "bob", output);

        Assert.Equal("bob", (await alice.NextEventAsync<LiveKitParticipantJoinedEvent>(e => e.Participant.Identity == "bob")).Participant.Identity);
        Assert.True((await bob.NextEventAsync<LiveKitParticipantJoinedEvent>(e => e.Participant.Identity == "alice")).AlreadyPresent);
        Assert.Equal(room, alice.Room.Room.Name);
        Assert.StartsWith("RM_", alice.Room.Room.Sid, StringComparison.Ordinal);
        Assert.StartsWith("PA_", alice.Room.LocalParticipant.Sid, StringComparison.Ordinal);

        await Task.WhenAll(alice.Room.WaitForMediaConnectedAsync(), bob.Room.WaitForMediaConnectedAsync()).WaitAsync(InteropParticipant.Timeout);
        LiveKitLocalAudioTrack aliceTrack = await alice.Room.PublishAudioTrackAsync(new LiveKitAudioTrackOptions { Cid = "alice-mic", Name = "alice" });
        LiveKitLocalAudioTrack bobTrack = await bob.Room.PublishAudioTrackAsync(new LiveKitAudioTrackOptions { Cid = "bob-mic", Name = "bob" });
        Assert.StartsWith("TR_", aliceTrack.Sid, StringComparison.Ordinal);
        Assert.Equal(LiveKitTrackSource.Microphone, aliceTrack.Info!.Source);

        LiveKitRemoteAudioTrack bobAtAlice = (await alice.NextEventAsync<LiveKitRemoteAudioTrackSubscribedEvent>(e => e.Track.TrackSid == bobTrack.Sid)).Track;
        LiveKitRemoteAudioTrack aliceAtBob = (await bob.NextEventAsync<LiveKitRemoteAudioTrackSubscribedEvent>(e => e.Track.TrackSid == aliceTrack.Sid)).Track;
        Assert.Equal("bob", bobAtAlice.ParticipantIdentity);
        Assert.Equal("alice", aliceAtBob.ParticipantIdentity);

        // The server asked for receive m-lines (MediaSectionsRequirement) and the clients re-offered.
        output.WriteLine($"media sections requests: alice {alice.Log.Count(MediaSectionsRequired)}, bob {bob.Log.Count(MediaSectionsRequired)}");
        Assert.True(alice.Log.Count(MediaSectionsRequired) + bob.Log.Count(MediaSectionsRequired) >= 1, "The server never asked for media sections.");

        var heardByAlice = new PcmCapture();
        var heardByBob = new PcmCapture();
        await using RtpAudioSession aliceSends = await InteropAudio.StartSessionAsync(aliceTrack.Transceiver, null);
        await using RtpAudioSession bobSends = await InteropAudio.StartSessionAsync(bobTrack.Transceiver, null);
        await using RtpAudioSession aliceHears = await InteropAudio.StartSessionAsync(bobAtAlice.Transceiver, heardByAlice);
        await using RtpAudioSession bobHears = await InteropAudio.StartSessionAsync(aliceAtBob.Transceiver, heardByBob);

        await Task.WhenAll(
            InteropAudio.StreamToneAsync(aliceSends.OutboundAudio!, 600, ToneFrames),
            InteropAudio.StreamToneAsync(bobSends.OutboundAudio!, 900, ToneFrames)).WaitAsync(TimeSpan.FromSeconds(30));
        await Task.Delay(500);

        double atBob = InteropAudio.Snr(heardByBob.Samples(), 600);
        double atAlice = InteropAudio.Snr(heardByAlice.Samples(), 900);
        output.WriteLine($"alice -> bob 600 Hz at {atBob:F1} dB ({aliceHears.ReceivedRtpPackets} / {bobHears.ReceivedRtpPackets} packets received); bob -> alice 900 Hz at {atAlice:F1} dB");
        Assert.True(atBob >= 30, $"alice -> bob: {atBob:F1} dB.");
        Assert.True(atAlice >= 30, $"bob -> alice: {atAlice:F1} dB.");
        Assert.Equal(WebRtcPeerConnectionState.Connected, alice.Room.MediaState);
    }

    [DockerFact]
    public async Task AJoin_WithAStunServerThatNeverAnswers_ConnectsMediaWhileGatheringStillWaitsForIt()
    {
        // The server hands out a STUN server that drops every request (the fixture's rtc.stun_servers), as a network that
        // blocks public STUN does. Gathering waits for it until its timeout (30 s here, so a wait could not hide); the
        // offer goes out with the host candidates, checks start at once, and media connects over the server's TURN.
        // Here that takes about 0.8 s: Docker Desktop's port forwarding does not carry ICE to the SFU's host candidates,
        // so the controlling agent holds the succeeded TURN pair's nomination for its 500 ms grace while the more
        // preferred host pair is still being checked (the sub-second join over a host pair is RoomConnectionTests').
        await using InteropParticipant alone = await InteropParticipant.JoinAsync(server, NewRoom(), "alone", output,
            options => options with { PeerConnection = options.PeerConnection with { GatheringTimeout = TimeSpan.FromSeconds(30) } });
        var joined = System.Diagnostics.Stopwatch.StartNew();
        await alone.Room.WaitForMediaConnectedAsync().WaitAsync(InteropParticipant.Timeout);
        TimeSpan connected = joined.Elapsed;
        output.WriteLine($"media connected {connected.TotalMilliseconds:F0} ms after the join");
        Assert.False(alone.Room.Peer.WaitForGatheringCompleteAsync().IsCompleted, "Gathering completed although the STUN server never answered.");
        Assert.True(connected < TimeSpan.FromSeconds(2), $"Media connected {connected.TotalMilliseconds:F0} ms after the join.");
    }

    [DockerFact]
    public async Task ThreeClients_SeeEachOther_AndALeaveIsSeenByTheOthers()
    {
        string room = NewRoom();
        await using InteropParticipant alice = await InteropParticipant.JoinAsync(server, room, "alice", output);
        await using InteropParticipant bob = await InteropParticipant.JoinAsync(server, room, "bob", output);
        InteropParticipant carol = await InteropParticipant.JoinAsync(server, room, "carol", output);
        try
        {
            Assert.Equal(["alice", "bob"], carol.Room.Participants.Select(p => p.Identity).Order());
            await alice.NextEventAsync<LiveKitParticipantJoinedEvent>(e => e.Participant.Identity == "carol");
            await bob.NextEventAsync<LiveKitParticipantJoinedEvent>(e => e.Participant.Identity == "carol");
            await Task.WhenAll(alice.Room.WaitForMediaConnectedAsync(), bob.Room.WaitForMediaConnectedAsync(), carol.Room.WaitForMediaConnectedAsync())
                .WaitAsync(InteropParticipant.Timeout);

            // Every client publishes; each subscribes to the other two.
            LiveKitLocalAudioTrack[] tracks = await Task.WhenAll(
                alice.Room.PublishAudioTrackAsync(new LiveKitAudioTrackOptions { Name = "alice" }),
                bob.Room.PublishAudioTrackAsync(new LiveKitAudioTrackOptions { Name = "bob" }),
                carol.Room.PublishAudioTrackAsync(new LiveKitAudioTrackOptions { Name = "carol" }));
            foreach ((InteropParticipant who, int self) in new[] { (alice, 0), (bob, 1), (carol, 2) })
            {
                for (int other = 0; other < 3; other++)
                {
                    if (other != self)
                    {
                        string sid = tracks[other].Sid;
                        await who.NextEventAsync<LiveKitRemoteAudioTrackSubscribedEvent>(e => e.Track.TrackSid == sid);
                    }
                }
            }

            Assert.Equal(2, alice.Room.RemoteAudioTracks.Count);
            Assert.Equal(2, alice.Room.RemoteAudioTracks.Select(t => t.Mid).Distinct().Count());
        }
        finally
        {
            await carol.Room.LeaveAsync();
            await carol.DisposeAsync();
        }

        LiveKitParticipantLeftEvent atAlice = await alice.NextEventAsync<LiveKitParticipantLeftEvent>(e => e.Participant.Identity == "carol");
        LiveKitParticipantLeftEvent atBob = await bob.NextEventAsync<LiveKitParticipantLeftEvent>(e => e.Participant.Identity == "carol");
        Assert.Equal(LiveKitDisconnectReason.ClientInitiated, atAlice.Reason);
        Assert.Equal(LiveKitDisconnectReason.ClientInitiated, atBob.Reason);
        await alice.NextEventAsync<LiveKitRemoteAudioTrackUnsubscribedEvent>(e => e.Track.ParticipantIdentity == "carol");
        Assert.DoesNotContain(alice.Room.Participants, p => p.Identity == "carol");
        Assert.Equal(LiveKitRoomDisconnectKind.Left, carol.Room.Disconnect!.Kind);
    }

    [DockerFact]
    public async Task SubscriptionPermissions_KeepATrackPrivate_ToTheParticipantItIsFor()
    {
        string room = NewRoom();
        await using InteropParticipant agent = await InteropParticipant.JoinAsync(server, room, "agent", output);
        await using InteropParticipant bob = await InteropParticipant.JoinAsync(server, room, "bob", output);
        await using InteropParticipant eve = await InteropParticipant.JoinAsync(server, room, "eve", output);
        await Task.WhenAll(agent.Room.WaitForMediaConnectedAsync(), bob.Room.WaitForMediaConnectedAsync(), eve.Room.WaitForMediaConnectedAsync())
            .WaitAsync(InteropParticipant.Timeout);

        await agent.Room.SetSubscriptionPermissionsAsync(new LiveKitSubscriptionPermissions(false, [new LiveKitTrackPermission("bob", false, ["for-bob"])]));
        LiveKitLocalAudioTrack forBob = await agent.Room.PublishAudioTrackAsync(new LiveKitAudioTrackOptions { Cid = "for-bob", Name = "hpd:bob" });

        await bob.NextEventAsync<LiveKitRemoteAudioTrackSubscribedEvent>(e => e.Track.TrackSid == forBob.Sid);
        Assert.False(await eve.ArrivesAsync<LiveKitRemoteAudioTrackSubscribedEvent>(e => e.Track.TrackSid == forBob.Sid, TimeSpan.FromSeconds(4)),
            "eve subscribed to a track only bob may hear.");
        Assert.DoesNotContain(eve.Room.RemoteAudioTracks, t => t.TrackSid == forBob.Sid);

        // Opening the track to everyone lets eve in.
        await agent.Room.SetSubscriptionPermissionsAsync(null);
        await eve.NextEventAsync<LiveKitRemoteAudioTrackSubscribedEvent>(e => e.Track.TrackSid == forBob.Sid);
    }

    [DockerFact]
    public async Task DeletingTheRoom_EndsEveryMembership()
    {
        string room = NewRoom();
        await using InteropParticipant alice = await InteropParticipant.JoinAsync(server, room, "alice", output);
        await using InteropParticipant bob = await InteropParticipant.JoinAsync(server, room, "bob", output);
        await alice.NextEventAsync<LiveKitParticipantJoinedEvent>(e => e.Participant.Identity == "bob");

        await server.DeleteRoomAsync(room);

        foreach (InteropParticipant participant in new[] { alice, bob })
        {
            LiveKitRoomDisconnect ended = await participant.Room.Completion.WaitAsync(InteropParticipant.Timeout);
            output.WriteLine($"{participant.Identity}: {ended}");
            Assert.Equal(LiveKitRoomDisconnectKind.ServerLeave, ended.Kind);
            Assert.Equal(LiveKitDisconnectReason.RoomDeleted, ended.Reason);
            Assert.Equal(LiveKitLeaveAction.Disconnect, ended.Action);
            LiveKitServerLeaveEvent leave = await participant.NextEventAsync<LiveKitServerLeaveEvent>();
            Assert.Equal(LiveKitDisconnectReason.RoomDeleted, leave.Reason);
        }
    }

    [DockerFact]
    public async Task RelayOnly_ThroughTheServersTurn_CarriesAudio()
    {
        string room = NewRoom();
        await using InteropParticipant relayed = await InteropParticipant.JoinAsync(server, room, "relayed", output,
            options => options with { PeerConnection = options.PeerConnection with { IcePolicy = IceGatheringPolicy.RelayOnly } });
        await using InteropParticipant listener = await InteropParticipant.JoinAsync(server, room, "listener", output);
        await Task.WhenAll(relayed.Room.WaitForMediaConnectedAsync(), listener.Room.WaitForMediaConnectedAsync()).WaitAsync(InteropParticipant.Timeout);

        LiveKitLocalAudioTrack track = await relayed.Room.PublishAudioTrackAsync(new LiveKitAudioTrackOptions { Name = "relayed" });
        LiveKitRemoteAudioTrack heard = (await listener.NextEventAsync<LiveKitRemoteAudioTrackSubscribedEvent>(e => e.Track.TrackSid == track.Sid)).Track;

        var capture = new PcmCapture();
        await using RtpAudioSession sends = await InteropAudio.StartSessionAsync(track.Transceiver, null);
        await using RtpAudioSession hears = await InteropAudio.StartSessionAsync(heard.Transceiver, capture);
        await InteropAudio.StreamToneAsync(sends.OutboundAudio!, 750, ToneFrames).WaitAsync(TimeSpan.FromSeconds(30));
        await Task.Delay(500);
        double snr = InteropAudio.Snr(capture.Samples(), 750);
        output.WriteLine($"relayed -> listener 750 Hz at {snr:F1} dB");
        Assert.True(snr >= 30, $"relayed -> listener: {snr:F1} dB.");
    }

    private static string NewRoom() => "hpd-interop-" + Guid.NewGuid().ToString("N")[..8];
}

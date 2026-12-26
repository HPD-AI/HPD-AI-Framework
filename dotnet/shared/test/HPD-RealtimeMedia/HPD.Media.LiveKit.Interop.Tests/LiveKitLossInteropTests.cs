#nullable enable

using HPD.Audio.Rtp;
using HPD.Media.RtpTransport;
using HPD.Media.WebRTC;
using Xunit.Abstractions;

namespace HPD.Media.LiveKit.Interop.Tests;

/// <summary>
/// Repair through a real LiveKit SFU (<c>livekit-server</c> 1.14.1 in Docker, design V-S2 section 12.4): NACK and
/// retransmission of audio under 5% random loss, one leg at a time. The loss is a seeded drop of SRTP packets on the
/// client's selected path (<see cref="SeededLossDatagramPath"/>, installed through
/// <see cref="WebRtcPeerConnectionOptions.SelectedPathWrapperForTesting"/>): STUN, DTLS and SRTCP always pass, so the
/// NACKs and the resends cross. A room has one peer connection, so the publish leg is that path's outgoing direction and
/// the subscribe leg its incoming one.
/// </summary>
[Collection(LiveKitServerCollection.Name)]
public sealed class LiveKitLossInteropTests(LiveKitServerFixture server, ITestOutputHelper output)
{
    private const double Loss = 0.05;
    private const int Frames = 750; // 15 s of 20 ms frames: about 37 losses at 5%.

    [DockerFact]
    public async Task PublishLeg_With5PercentLoss_IsRepairedByTheSfusNacks_AndHasNoCongestionFeedback()
    {
        string room = NewRoom();
        var losing = new LossHolder();
        await using InteropParticipant alice = await InteropParticipant.JoinAsync(server, room, "alice", output, options => WithLoss(options, losing, outbound: Loss, inbound: 0, seed: 20261221));
        await using InteropParticipant bob = await InteropParticipant.JoinAsync(server, room, "bob", output);
        await Task.WhenAll(alice.Room.WaitForMediaConnectedAsync(), bob.Room.WaitForMediaConnectedAsync()).WaitAsync(InteropParticipant.Timeout);

        LiveKitLocalTrack aliceTrack = await alice.Room.PublishAudioTrackAsync(new LiveKitAudioTrackOptions { Cid = "alice-mic", Name = "alice" });
        LiveKitRemoteTrack aliceAtBob = (await bob.NextEventAsync<LiveKitRemoteTrackSubscribedEvent>(e => e.Track.TrackSid == aliceTrack.Sid)).Track;

        var heardByBob = new PcmCapture();
        await using AudioPipeline aliceSends = InteropAudio.StartPipeline(aliceTrack.Transceiver, null);
        await using AudioPipeline bobHears = InteropAudio.StartPipeline(aliceAtBob.Transceiver, heardByBob);
        await InteropAudio.StreamToneAsync(aliceSends.OutboundAudio!, 600, Frames).WaitAsync(TimeSpan.FromSeconds(40));
        await Task.Delay(2000);

        SeededLossDatagramPath path = losing.Path ?? throw new InvalidOperationException("The loss was never installed on a selected path.");
        RtpSenderStatistics sent = aliceTrack.Transceiver.Sender.GetStatistics(0);
        RtpBandwidthEstimate? bandwidth = alice.Room.Bandwidth;
        output.WriteLine($"publish leg, {Loss:P0} seeded loss: {path.OutboundDropped} of {path.OutboundSeen} outgoing SRTP packets dropped; " +
            $"NACKs received {sent.NacksReceived}, retransmitted {sent.RetransmittedPackets}; bob received {bobHears.ReceivedRtpPackets} packets; " +
            $"feedback mechanism {bandwidth?.FeedbackMechanism}, state {bandwidth?.State}");

        Assert.True(path.OutboundDropped > 0, "The loss dropped nothing.");
        Assert.Contains(RtpRtcpFeedback.Nack, aliceTrack.Transceiver.Negotiation!.Codec!.RtcpFeedback); // The server's answer kept the offered nack.
        Assert.True(sent.NacksReceived > 0, "The SFU sent no NACK.");
        Assert.True(sent.RetransmittedPackets > 0, "Nothing was retransmitted for the SFU's NACKs.");
        Assert.NotNull(bandwidth);
        Assert.Equal(RtpFeedbackMechanism.None, bandwidth.Value.FeedbackMechanism);
        Assert.True(bobHears.ReceivedRtpPackets >= Frames * 8 / 10, $"The audio did not keep flowing: bob received {bobHears.ReceivedRtpPackets} of {Frames} packets.");
    }

    [DockerFact]
    public async Task SubscribeLeg_With5PercentLoss_SendsNacks_AndTheLostPacketsComeBack()
    {
        string room = NewRoom();
        var losing = new LossHolder();
        await using InteropParticipant alice = await InteropParticipant.JoinAsync(server, room, "alice", output);
        await using InteropParticipant bob = await InteropParticipant.JoinAsync(server, room, "bob", output, options => WithLoss(options, losing, outbound: 0, inbound: Loss, seed: 20261222));
        await Task.WhenAll(alice.Room.WaitForMediaConnectedAsync(), bob.Room.WaitForMediaConnectedAsync()).WaitAsync(InteropParticipant.Timeout);

        LiveKitLocalTrack aliceTrack = await alice.Room.PublishAudioTrackAsync(new LiveKitAudioTrackOptions { Cid = "alice-mic", Name = "alice" });
        LiveKitRemoteTrack aliceAtBob = (await bob.NextEventAsync<LiveKitRemoteTrackSubscribedEvent>(e => e.Track.TrackSid == aliceTrack.Sid)).Track;

        var heardByBob = new PcmCapture();
        await using AudioPipeline aliceSends = InteropAudio.StartPipeline(aliceTrack.Transceiver, null);
        await using AudioPipeline bobHears = InteropAudio.StartPipeline(aliceAtBob.Transceiver, heardByBob);
        await InteropAudio.StreamToneAsync(aliceSends.OutboundAudio!, 600, Frames).WaitAsync(TimeSpan.FromSeconds(40));
        await Task.Delay(2000);

        SeededLossDatagramPath path = losing.Path ?? throw new InvalidOperationException("The loss was never installed on a selected path.");
        RtpReceiverStatistics received = aliceAtBob.Receiver.Statistics;
        RtpBandwidthEstimate? bandwidth = bob.Room.Bandwidth;
        output.WriteLine($"subscribe leg, {Loss:P0} seeded loss: {path.InboundDropped} of {path.InboundSeen} incoming SRTP packets dropped; " +
            $"NACKs sent {received.NacksSent} requesting {received.NackRequests} packets; recovered by RTX {received.RecoveredPackets}; " +
            $"received {received.PacketsReceived}, lost at the end {received.PacketsLost}; feedback mechanism {bandwidth?.FeedbackMechanism}");

        Assert.True(path.InboundDropped > 0, "The loss dropped nothing.");
        Assert.Contains(RtpRtcpFeedback.Nack, aliceAtBob.Transceiver.Negotiation!.Codec!.RtcpFeedback); // The server's answer kept the offered nack.
        Assert.True(received.NacksSent > 0, "The room sent no NACK.");

        // LiveKit audio has no RTX: the SFU resends a lost packet as itself. The packets that came back are the ones the
        // path dropped and the receiver no longer counts lost (RFC 3550 appendix A.3), or RTX-recovered ones where RTX is on.
        Assert.True(
            received.RecoveredPackets > 0 || received.PacketsLost < path.InboundDropped,
            $"No lost packet came back: {path.InboundDropped} dropped, {received.PacketsLost} still lost, {received.RecoveredPackets} recovered by RTX.");
        Assert.True(bobHears.ReceivedRtpPackets >= Frames * 8 / 10, $"The audio did not keep flowing: bob received {bobHears.ReceivedRtpPackets} of {Frames} packets.");
    }

    private static LiveKitRoomOptions WithLoss(LiveKitRoomOptions options, LossHolder holder, double outbound, double inbound, int seed) =>
        options with
        {
            PeerConnection = options.PeerConnection with
            {
                SelectedPathWrapperForTesting = selected => holder.Path = new SeededLossDatagramPath(selected, outbound, inbound, seed)
            }
        };

    private static string NewRoom() => "hpd-interop-" + Guid.NewGuid().ToString("N")[..8];

    /// <summary>Holds the loss path the peer connection installed (the last one, if ICE selected a path again).</summary>
    private sealed class LossHolder
    {
        private SeededLossDatagramPath? path;

        public SeededLossDatagramPath? Path
        {
            get => Volatile.Read(ref path);
            set => Volatile.Write(ref path, value);
        }
    }
}

#nullable enable

using HPD.Media.Congestion;
using HPD.Media.LiveKit.Protocol;
using HPD.Media.LiveKit.Tests.Fakes;
using HPD.Media.RtpTransport;
using HPD.Media.Transport;
using HPD.Media.WebRTC;

namespace HPD.Media.LiveKit.Tests;

public sealed partial class RoomReconnectionTests
{
    /// <summary>
    /// A LiveKit publish leg of audio (livekit-server v1.14.1, <c>pkg/rtc/config.go:150-258</c>) has <c>nack</c> and no congestion feedback: transport-cc is
    /// registered for video only. The room's offer asks for nothing else, the SFU's NACKs are answered with resends, and the transport stays without feedback,
    /// so it reports no estimate and sends no padding or probes (V-S2 design section 7).
    /// </summary>
    [Fact]
    public async Task PublisherAudio_AnswersNacksWithResends_AndHasNoCongestionFeedback()
    {
        ParticipantInfo[] present = [FakeRoom.Participant("PA_b", "bob", tracks: FakeRoom.AudioTrack("TR_b"))];
        await using RoomHarness harness = await RoomHarness.StartAsync(o => o with { Subscriptions = new() { Audio = new() { Participants = p => p.Identity == "bob" } } }, FakeRoom.Join(0, 0, present));

        // The SFU loses the 6th and 7th RTP packets it is sent.
        harness.Sfu.SelectedPathWrapperForTesting = path => new LosingPath(path, lose: [6, 7]);
        await harness.Session.NextAsync(SignalRequest.MessageOneofCase.Subscription);
        await harness.AnswerAsync(await harness.NextOfferAsync(), new Dictionary<string, string> { ["0"] = "TR_b" });
        Task<LiveKitLocalTrack> publishing = harness.Room.PublishTrackAsync(new LiveKitTrackOptions { Cid = "c1", Name = "hpd:bob" });
        await harness.Session.NextAsync(SignalRequest.MessageOneofCase.AddTrack);
        SessionDescription offer = await harness.NextOfferAsync();
        await harness.AnswerAsync(offer, new Dictionary<string, string> { ["0"] = "TR_b" });
        await harness.Session.SendAsync(new SignalResponse { TrackPublished = new TrackPublishedResponse { Cid = "c1", Track = new TrackInfo { Sid = "TR_c1", Type = TrackType.Audio } } });
        LiveKitLocalTrack track = await publishing.WaitAsync(RoomHarness.Timeout);
        await Task.WhenAll(harness.Room.WaitForMediaConnectedAsync(), harness.Sfu.WaitForConnectedAsync()).WaitAsync(RoomHarness.Timeout);

        // The offer and the negotiated send codec: nack, and no transport-wide feedback.
        string[] lines = offer.Sdp.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Contains("a=rtcp-fb:111 nack", lines);
        Assert.DoesNotContain(lines, line => line.Contains("transport-cc", StringComparison.Ordinal) || line.Contains("goog-remb", StringComparison.Ordinal) || line.Contains("ccfb", StringComparison.Ordinal));
        RtpSender sender = track.Transceiver.Sender;
        Assert.Equal([RtpRtcpFeedback.Nack], track.Transceiver.Negotiation!.Codec!.RtcpFeedback.ToArray());

        // 40 packets on the 20 ms clock; the two the SFU loses are asked for with NACKs and resent from the store.
        byte[] payload = new byte[80];
        for (int i = 0; i < 40; i++)
        {
            sender.Send(0, new RtpOutgoingPayload { Payload = payload, Timestamp = (uint)(i * 960) });
            await Task.Delay(20);
        }

        using var timeout = new CancellationTokenSource(RoomHarness.Timeout);
        while (sender.GetStatistics(0).RetransmittedPackets < 2 && !timeout.IsCancellationRequested)
        {
            await Task.Delay(20);
        }

        Assert.True(sender.GetStatistics(0).NacksReceived >= 1, "the SFU's NACK did not reach the room");
        Assert.Equal(2, sender.GetStatistics(0).RetransmittedPackets);

        // The audio-only publish leg has no congestion feedback: no estimate, no padding, no probes.
        HPD.Media.RtpTransport.RtpTransport transport = harness.Room.Peer.Transport;
        RtpBandwidthEstimate estimate = transport.Bandwidth;
        Assert.Equal(BandwidthState.NoFeedback, estimate.State);
        Assert.Equal(RtpFeedbackMechanism.None, estimate.FeedbackMechanism);
        Assert.Equal(0, transport.Statistics.FeedbackPacketsReceived);
        Assert.Equal(0, transport.Statistics.PaddingPacketsSent);
        Assert.Equal(0, transport.Statistics.ProbeClustersSent);
        Assert.Null(harness.Room.Peer.AvailableOutgoingBitrate);
    }

    /// <summary>
    /// A LiveKit subscriber leg of audio negotiates <c>nack</c> (livekit-server offers <c>goog-remb</c> and <c>abs-send-time</c> for video only): when the room
    /// loses packets of the track it is subscribed to, it sends NACKs toward the SFU, which resends, and the leg has no congestion feedback.
    /// </summary>
    [Fact]
    public async Task SubscriberAudio_SendsNacksTowardTheSfuOnLoss_AndHasNoCongestionFeedback()
    {
        JoinResponse join = FakeRoom.Join(0, 0, FakeRoom.Participant("PA_b", "bob", tracks: FakeRoom.AudioTrack("TR_b")));
        await using RoomHarness harness = await RoomHarness.StartAsync(o => o with { Subscriptions = new() { Audio = new() { Participants = p => p.Identity == "bob" } } }, join);

        // The room loses the 6th and 7th RTP packets the SFU sends it.
        harness.Room.Peer.SelectedPathWrapperForTesting = path => new LosingPath(path, lose: [6, 7]);
        await harness.Session.NextAsync(SignalRequest.MessageOneofCase.Subscription);
        await harness.AnswerAsync(await harness.NextOfferAsync(), new Dictionary<string, string> { ["0"] = "TR_b" });
        LiveKitRemoteTrackSubscribedEvent subscribed = await harness.NextEventAsync<LiveKitRemoteTrackSubscribedEvent>();
        await Task.WhenAll(harness.Room.WaitForMediaConnectedAsync(), harness.Sfu.WaitForConnectedAsync()).WaitAsync(RoomHarness.Timeout);
        RtpSender sfuSender = harness.Sfu.Transceivers.Single(t => t.Mid == "0").Sender;
        Assert.Contains(RtpRtcpFeedback.Nack, harness.Room.Peer.Transceivers.Single(t => t.Mid == "0").Negotiation!.Codec!.RtcpFeedback);

        byte[] payload = new byte[80];
        for (int i = 0; i < 40; i++)
        {
            sfuSender.Send(0, new RtpOutgoingPayload { Payload = payload, Timestamp = (uint)(i * 960) });
            await Task.Delay(20);
        }

        // Until every packet is here, the two lost ones by their resends (a duplicate fails SRTP's replay check and is not counted).
        using var timeout = new CancellationTokenSource(RoomHarness.Timeout);
        while (subscribed.Track.Receiver.Statistics.PacketsReceived < 40 && !timeout.IsCancellationRequested)
        {
            await Task.Delay(20);
        }

        Assert.Equal(40, subscribed.Track.Receiver.Statistics.PacketsReceived);

        // How often they were asked for is timing: a number is requested again every retry interval until its resend arrives, as
        // libwebrtc does (NackRequester: once per RTT), so a resend that is slow to arrive is requested, and sent, again. Every
        // resend answers a request, and both lost packets were resent.
        long resent = sfuSender.GetStatistics(0).RetransmittedPackets;
        Assert.True(subscribed.Track.Receiver.Statistics.NacksSent >= 1, "the room sent no NACK");
        Assert.InRange(resent, 2, subscribed.Track.Receiver.Statistics.NackRequests);
        HPD.Media.RtpTransport.RtpTransport transport = harness.Room.Peer.Transport;
        Assert.Equal(BandwidthState.NoFeedback, transport.Bandwidth.State);
        Assert.Equal(0, transport.Statistics.FeedbackPacketsReceived);
        Assert.Equal(0, transport.Statistics.PaddingPacketsSent);
    }

    /// <summary>
    /// The real-server interop run (livekit-server 1.14.1, loss tests) found no NACK in either direction because its client listed Opus
    /// without <see cref="RtpRtcpFeedback.Nack"/>: a connection offers generic NACK only for a codec that lists it, the SFU's answer
    /// (like livekit's, which echoes the offered <c>rtcp-fb</c>) cannot add one, and the receiver then has no NACK generator. This pins that
    /// behaviour: with the SFU willing to NACK (its codecs list it) a client codec without it still offers, negotiates and sends none.
    /// </summary>
    [Fact]
    public async Task SubscriberAudio_WithACodecThatDoesNotListNack_OffersNone_AndSendsNoNack()
    {
        RtpCodecCapability[] opusWithoutNack = [RoomHarness.Opus[0] with { RtcpFeedback = [] }];
        JoinResponse join = FakeRoom.Join(0, 0, FakeRoom.Participant("PA_b", "bob", tracks: FakeRoom.AudioTrack("TR_b")));
        await using RoomHarness harness = await RoomHarness.StartAsync(
            o => o with
            {
                Subscriptions = new() { Audio = new() { Participants = p => p.Identity == "bob" } },
                PeerConnection = o.PeerConnection with { Codecs = new RtpCodecCapabilities { Audio = opusWithoutNack } }
            },
            join);

        harness.Room.Peer.SelectedPathWrapperForTesting = path => new LosingPath(path, lose: [6, 7]);
        await harness.Session.NextAsync(SignalRequest.MessageOneofCase.Subscription);
        SessionDescription offer = await harness.NextOfferAsync();
        await harness.AnswerAsync(offer, new Dictionary<string, string> { ["0"] = "TR_b" });
        LiveKitRemoteTrackSubscribedEvent subscribed = await harness.NextEventAsync<LiveKitRemoteTrackSubscribedEvent>();
        await Task.WhenAll(harness.Room.WaitForMediaConnectedAsync(), harness.Sfu.WaitForConnectedAsync()).WaitAsync(RoomHarness.Timeout);

        Assert.DoesNotContain("a=rtcp-fb", offer.Sdp, StringComparison.Ordinal);
        Assert.Empty(harness.Room.Peer.Transceivers.Single(t => t.Mid == "0").Negotiation!.Codec!.RtcpFeedback);

        RtpSender sfuSender = harness.Sfu.Transceivers.Single(t => t.Mid == "0").Sender;
        byte[] payload = new byte[80];
        for (int i = 0; i < 40; i++)
        {
            sfuSender.Send(0, new RtpOutgoingPayload { Payload = payload, Timestamp = (uint)(i * 960) });
            await Task.Delay(20);
        }

        await Task.Delay(500);
        Assert.Equal(0, subscribed.Track.Receiver.Statistics.NacksSent);
        Assert.Equal(0, sfuSender.GetStatistics(0).NacksReceived);
    }

    /// <summary>Loses RTP packets of the path it wraps, by their position among the RTP packets received (counting from 1).</summary>
    private sealed class LosingPath(IDatagramPath inner, int[] lose) : IDatagramPath
    {
        private int rtp;

        public System.Net.IPEndPoint LocalEndPoint => inner.LocalEndPoint;

        public System.Net.IPEndPoint RemoteEndPoint => inner.RemoteEndPoint;

        public PathState State => inner.State;

        public ValueTask<PathStateChange?> ReadStateChangeAsync(CancellationToken cancellationToken = default) => inner.ReadStateChangeAsync(cancellationToken);

        public async ValueTask<DatagramReceiveResult> ReceiveAsync(Memory<byte> destination, CancellationToken cancellationToken = default)
        {
            while (true)
            {
                DatagramReceiveResult result = await inner.ReceiveAsync(destination, cancellationToken);
                if (result.HasDatagram && result.Hint == DatagramProtocolHint.SrtpOrSrtcp && result.BytesWritten > 12 && (destination.Span[1] & 0x7F) is not (>= 64 and <= 95))
                {
                    // An SRTP packet, not SRTCP (RFC 5761 section 4).
                    if (Array.IndexOf(lose, Interlocked.Increment(ref rtp)) >= 0)
                    {
                        continue;
                    }
                }

                return result;
            }
        }

        public ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default) => inner.SendAsync(payload, cancellationToken);

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}

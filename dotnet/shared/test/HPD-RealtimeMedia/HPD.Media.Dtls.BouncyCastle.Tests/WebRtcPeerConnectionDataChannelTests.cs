#nullable enable

using HPD.Media.TestSupport;
using HPD.Media.RtpTransport;
using HPD.Calls.Rtp;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using HPD.Audio.Codecs;
using HPD.Audio.Rtp;
using HPD.Media.Dtls.BouncyCastle.Tests.Logging;
using HPD.Media.Rtp.Audio.Sdp;
using HPD.Media.Sctp;
using HPD.Media.Sdp;
using HPD.Media.Transport;
using HPD.Media.WebRTC;
using HPD.RealtimeMedia;
using Microsoft.Extensions.Logging;

namespace HPD.Media.Dtls.BouncyCastle.Tests;

/// <summary>
/// Data channels on the bundled peer connection (design T-S9 section 5): SCTP over the DTLS association of two of our
/// connections, with LiveKit's negotiated channels 100 (reliable, ordered) and 101 (unordered, no retransmissions), next to
/// audio, over UDP and over an ICE-TCP pair, across an ICE restart, and at bulk rate.
/// </summary>
public sealed partial class WebRtcPeerConnectionTests
{
    private static readonly DataChannelOptions Reliable = new() { Id = 100, Label = "_reliable" };
    private static readonly DataChannelOptions Lossy = new() { Id = 101, Label = "_lossy", Ordered = false, MaxRetransmits = 0 };

    private static readonly RtpCodecCapability OpusRtx = new()
    {
        Kind = RtpMediaKind.Audio,
        MimeType = "audio/rtx",
        ClockRate = 48000,
        Channels = 2,
        SdpFmtpLine = "apt=111"
    };

    private static WebRtcPeerConnectionOptions DataOptions(IReadOnlyList<RtpCodecCapability>? audio = null) =>
        Options(audio) with { EnableDataChannelSection = true };

    [OpusFact]
    public async Task DataChannels_CarryReliableAndLossyMessages_WhileAudioFlowsAtHighSnr()
    {
        var logs = new CapturingLoggerFactory(LogLevel.Debug);
        // Audio with RTX, as a call with a browser negotiates it. A busy machine can lose a packet in a full socket buffer, and the
        // receiver asks again when the answer is slow, so one packet may be resent twice. As RTX (RFC 4588) each resend is a
        // packet of its own; without RTX the second is a copy that SRTP replay protection rejects, and the count of rejected
        // packets at the end could no longer mean that nothing failed to unprotect.
        WebRtcPeerConnectionOptions options = DataOptions([.. OpusAndPcmu, OpusRtx]) with { FormatRules = AudioSdpFormatRules.WithRtx };
        await using WebRtcPeerConnection offerer = WebRtcPeerConnection.Create(options with { LoggerFactory = logs });
        await using WebRtcPeerConnection answerer = WebRtcPeerConnection.Create(options);
        WebRtcTransceiver offeredAudio = Add(offerer);
        Task<DataChannel>[] opening =
        [
            offerer.OpenDataChannelAsync(Reliable).AsTask(),
            offerer.OpenDataChannelAsync(Lossy).AsTask(),
            answerer.OpenDataChannelAsync(Reliable).AsTask(),
            answerer.OpenDataChannelAsync(Lossy).AsTask()
        ];
        (WebRtcLocalOffer offer, _, WebRtcSessionDescription answer) = await NegotiateAsync(offerer, answerer);
        Assert.Contains("m=application 9 UDP/DTLS/SCTP webrtc-datachannel", offer.Description.Sdp, StringComparison.Ordinal);
        Assert.Contains("a=group:BUNDLE 0 1", offer.Description.Sdp, StringComparison.Ordinal);
        Assert.Contains("m=application 9 UDP/DTLS/SCTP webrtc-datachannel", answer.Sdp, StringComparison.Ordinal);
        Assert.Contains("a=sctp-port:5000", answer.Sdp, StringComparison.Ordinal);
        Assert.Contains("rtx/48000/2", answer.Sdp, StringComparison.Ordinal);
        DataChannel[] channels = await Task.WhenAll(opening).WaitAsync(Timeout);
        Assert.True(answerer.DataChannel!.Accepted);
        Assert.Equal(262144, offerer.DataChannel!.RemoteMaxMessageSize);
        Assert.Equal(SctpAssociationState.Established, offerer.Sctp!.State);
        Assert.Single(logs.WithId(5750));
        Assert.Single(logs.WithId(5600));

        WebRtcTransceiver answeredAudio = Assert.Single(answerer.Transceivers);
        IAudioCodecFactory codecs = RtpAudioCodec.Combine(RealtimeMediaDefaults.Codecs);
        var heardByAnswerer = new PcmCapture();
        var heardByOfferer = new PcmCapture();
        await using AudioPipeline offererSession = StartPipeline(offeredAudio, codecs, heardByOfferer);
        await using AudioPipeline answererSession = StartPipeline(answeredAudio, codecs, heardByAnswerer);

        Task tones = Task.WhenAll(
            StreamToneAsync(offererSession.OutboundAudio!, 440, 100),
            StreamToneAsync(answererSession.OutboundAudio!, 660, 100));
        const int Count = 400;
        Task<List<int>>[] readers =
        [
            ReadIndexesAsync(channels[2], Count), ReadIndexesAsync(channels[0], Count),
            ReadLossyAsync(channels[3], channels[1], Count), ReadLossyAsync(channels[1], channels[3], Count)
        ];
        for (int i = 0; i < Count; i++)
        {
            await channels[0].SendAsync(Indexed(i, 200 + (i % 1500)));
            await channels[2].SendAsync(Indexed(i, 300 + (i % 1200)));
            await channels[1].SendAsync(Indexed(i, 100));
            await channels[3].SendAsync(Indexed(i, 100));
            if (i % 20 == 0)
            {
                await Task.Delay(10);
            }
        }

        List<int>[] received = await Task.WhenAll(readers).WaitAsync(Timeout);
        await tones.WaitAsync(Timeout);
        await Task.Delay(300);
        Assert.Equal(Enumerable.Range(0, Count), received[0]);
        Assert.Equal(Enumerable.Range(0, Count), received[1]);
        // What a channel without retransmissions promises (RFC 3758): every message arrives or is given up as lost, which the sender
        // or a receiver that fell behind counts, and none arrives twice. How many are lost is the machine's doing: a datagram that
        // finds the socket buffer full is gone, and on a starved machine up to a sixth of these were (measured; on an idle one none).
        // The floor of half, as over TCP below, is there so that a sender that gave up on messages nobody lost still fails.
        output.WriteLine($"lossy: {received[2].Count} and {received[3].Count} of {Count} arrived; sender dropped {channels[1].DroppedSentMessages} and {channels[3].DroppedSentMessages}");
        Assert.True(received[2].Count > Count / 2 && received[3].Count > Count / 2, $"lossy: {received[2].Count} and {received[3].Count} of {Count}");
        Assert.Equal(received[2].Count, received[2].Distinct().Count());
        Assert.Equal(received[3].Count, received[3].Distinct().Count());

        double atAnswerer = Snr(heardByAnswerer.Samples(), 440);
        double atOfferer = Snr(heardByOfferer.Samples(), 660);
        output.WriteLine($"audio with data: {atAnswerer:F1} dB / {atOfferer:F1} dB; SCTP retransmissions {offerer.Sctp.RetransmittedChunks}/{answerer.Sctp!.RetransmittedChunks}");
        Assert.True(atAnswerer >= 30 && atOfferer >= 30, $"{atAnswerer:F1} dB / {atOfferer:F1} dB");
        Assert.Equal(0, offerer.Transport.Statistics.RejectedSrtpPackets + answerer.Transport.Statistics.RejectedSrtpPackets);
    }

    [Fact]
    public async Task DataChannels_RunOverATcpSelectedPair()
    {
        await using WebRtcPeerConnection offerer = WebRtcPeerConnection.Create(DataOptions(PcmuOnly) with { IceTcp = IceTcpPolicy.Enabled });
        await using WebRtcPeerConnection answerer = WebRtcPeerConnection.Create(DataOptions(PcmuOnly));
        _ = Add(offerer);
        await Task.WhenAll(offerer.WaitForGatheringCompleteAsync(), answerer.WaitForGatheringCompleteAsync()).WaitAsync(Timeout);
        IPEndPoint answererUdp = answerer.LocalCandidates.Single(c => c.CandidateType == IceCandidateType.Host && !c.IsTcp).EndPoint!;
        await using var bridge = new TcpToUdpBridge(answererUdp);
        WebRtcLocalOffer offer = await offerer.CreateOfferAsync();
        WebRtcRemoteOfferResult remote = await answerer.SetRemoteOfferAsync(WithoutCandidates(offer.Description.Sdp, keep: " tcp "));
        Assert.Single(remote.Added).Direction = SdpMediaDirection.SendRecv;
        string answer = (await answerer.CreateAnswerAsync()).Sdp;
        string tcpOnly = WithCandidate(WithoutCandidates(answer, keep: null), $"a=candidate:7 1 tcp 1671430143 127.0.0.1 {bridge.EndPoint.Port} typ host tcptype passive");
        Assert.Equal(WebRtcSessionStatus.Success, await offerer.SetRemoteAnswerAsync(tcpOnly, offer.OfferId));
        DataChannel[] channels = await Task.WhenAll(
            offerer.OpenDataChannelAsync(Reliable).AsTask(),
            answerer.OpenDataChannelAsync(Reliable).AsTask(),
            offerer.OpenDataChannelAsync(Lossy).AsTask(),
            answerer.OpenDataChannelAsync(Lossy).AsTask()).WaitAsync(Timeout);
        Assert.Equal(IceCandidatePairTransport.Tcp, offerer.SelectedPairTransport);

        const int Count = 200;
        Task<List<int>> atAnswerer = ReadIndexesAsync(channels[1], Count);
        Task<List<int>> atOfferer = ReadIndexesAsync(channels[0], Count);
        Task<List<int>> lossyAtAnswerer = ReadIndexesAsync(channels[3], Count, lossy: true);
        for (int i = 0; i < Count; i++)
        {
            await channels[0].SendAsync(Indexed(i, 2000));
            await channels[1].SendAsync(Indexed(i, 500));
            await channels[2].SendAsync(Indexed(i, 50));
        }

        Assert.Equal(Enumerable.Range(0, Count), await atAnswerer.WaitAsync(Timeout));
        Assert.Equal(Enumerable.Range(0, Count), await atOfferer.WaitAsync(Timeout));
        Assert.True((await lossyAtAnswerer.WaitAsync(Timeout)).Count > Count / 2);
        Assert.True(bridge.FramesToUdp > Count);
    }

    [Fact]
    public async Task DataChannels_KeepDeliveringAcrossAnIceRestart()
    {
        await using WebRtcPeerConnection offerer = WebRtcPeerConnection.Create(DataOptions(PcmuOnly));
        await using WebRtcPeerConnection answerer = WebRtcPeerConnection.Create(DataOptions(PcmuOnly));
        _ = Add(offerer);
        Task<DataChannel> offererChannel = offerer.OpenDataChannelAsync(Reliable).AsTask();
        Task<DataChannel> answererChannel = answerer.OpenDataChannelAsync(Reliable).AsTask();
        await NegotiateAsync(offerer, answerer);
        DataChannel sender = await offererChannel.WaitAsync(Timeout);
        DataChannel receiver = await answererChannel.WaitAsync(Timeout);
        SctpAssociation association = offerer.Sctp!;

        const int Count = 600;
        Task<List<int>> reading = ReadIndexesAsync(receiver, Count);
        Task restart = Task.Run(async () =>
        {
            await Task.Delay(150);
            WebRtcLocalOffer again = await offerer.CreateOfferAsync(iceRestart: true);
            Task<WebRtcPeerConnectionEvent> moved = WaitForEventAsync(offerer, WebRtcPeerConnectionEventKind.IceRestartCompleted);
            Assert.True((await answerer.SetRemoteOfferAsync(again.Description.Sdp)).IceRestart);
            Assert.Equal(WebRtcSessionStatus.Success, await offerer.SetRemoteAnswerAsync((await answerer.CreateAnswerAsync()).Sdp, again.OfferId));
            await moved.WaitAsync(Timeout);
        });
        for (int i = 0; i < Count; i++)
        {
            await sender.SendAsync(Indexed(i, 1000));
            await Task.Delay(1);
        }

        await restart.WaitAsync(Timeout);
        Assert.Equal(Enumerable.Range(0, Count), await reading.WaitAsync(Timeout));
        Assert.Same(association, offerer.Sctp);
        Assert.Equal(SctpAssociationState.Established, association.State);
        Assert.Contains("m=application", (await offerer.CreateOfferAsync()).Description.Sdp, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReliableBulk_OverLoopbackDtls_ExceedsFiveMegabytesPerSecond()
    {
        await using WebRtcPeerConnection offerer = WebRtcPeerConnection.Create(DataOptions(PcmuOnly) with { MaxMessageSize = 65536 });
        await using WebRtcPeerConnection answerer = WebRtcPeerConnection.Create(DataOptions(PcmuOnly) with { MaxMessageSize = 65536 });
        _ = Add(offerer);
        Task<DataChannel> offererChannel = offerer.OpenDataChannelAsync(Reliable).AsTask();
        Task<DataChannel> answererChannel = answerer.OpenDataChannelAsync(Reliable).AsTask();
        await NegotiateAsync(offerer, answerer);
        DataChannel sender = await offererChannel.WaitAsync(Timeout);
        DataChannel receiver = await answererChannel.WaitAsync(Timeout);

        const long Total = 48L * 1024 * 1024;
        byte[] message = new byte[16 * 1024];
        var clock = Stopwatch.StartNew();
        Task<long> reading = Task.Run(async () =>
        {
            long bytes = 0;
            await foreach (DataChannelMessage received in receiver.ReadAsync())
            {
                bytes += received.Data.Length;
                if (bytes >= Total)
                {
                    break;
                }
            }

            return bytes;
        });
        for (long sent = 0; sent < Total; sent += message.Length)
        {
            await sender.SendAsync(message);
        }

        Assert.Equal(Total, await reading.WaitAsync(TimeSpan.FromSeconds(60)));
        double rate = Total / clock.Elapsed.TotalSeconds;
        output.WriteLine($"reliable bulk over DTLS: {rate / 1e6:F1} MB/s, {offerer.Sctp!.RetransmittedChunks} retransmitted chunks");
        Assert.True(rate >= 5_000_000, $"{rate / 1e6:F1} MB/s");
    }

    [Fact]
    public async Task ThePeersMaxMessageSize_LimitsSends_AndClosingAbortsThePeersAssociation()
    {
        await using WebRtcPeerConnection offerer = WebRtcPeerConnection.Create(DataOptions(PcmuOnly) with { MaxMessageSize = 1000 });
        WebRtcPeerConnection answerer = WebRtcPeerConnection.Create(DataOptions(PcmuOnly));
        _ = Add(offerer);
        Task<DataChannel> offererChannel = offerer.OpenDataChannelAsync(Reliable).AsTask();
        Task<DataChannel> answererChannel = answerer.OpenDataChannelAsync(Reliable).AsTask();
        await NegotiateAsync(offerer, answerer);
        _ = await offererChannel.WaitAsync(Timeout);
        DataChannel atAnswerer = await answererChannel.WaitAsync(Timeout);
        Assert.Equal(1000, answerer.Sctp!.RemoteMaxMessageSize);
        await atAnswerer.SendAsync(new byte[1000]);
        await Assert.ThrowsAsync<ArgumentException>(() => atAnswerer.SendAsync(new byte[1001]).AsTask());

        await answerer.DisposeAsync();
        await offerer.Sctp!.WaitForClosedAsync().WaitAsync(Timeout);
        Assert.Contains("user-initiated abort", offerer.Sctp.CloseReason, StringComparison.Ordinal);
        Assert.Equal(SctpAssociationState.Closed, answerer.Sctp.State);
    }

    [Fact]
    public async Task WithDataChannelsOff_ThereIsNoAssociation_AndARemoteDataSectionIsRejected()
    {
        await using WebRtcPeerConnection offerer = WebRtcPeerConnection.Create(DataOptions(PcmuOnly));
        await using WebRtcPeerConnection answerer = WebRtcPeerConnection.Create(Options(PcmuOnly));
        _ = Add(offerer);
        Assert.Null(answerer.Sctp);
        Assert.Throws<InvalidOperationException>(() => answerer.OpenDataChannelAsync(Reliable));
        (_, _, WebRtcSessionDescription answer) = await NegotiateAsync(offerer, answerer);
        Assert.Contains("m=application 0 ", answer.Sdp, StringComparison.Ordinal);
        Assert.False(offerer.DataChannel!.Accepted);
        await Task.WhenAll(offerer.WaitForConnectedAsync(), answerer.WaitForConnectedAsync()).WaitAsync(Timeout);
        Assert.Equal(SctpAssociationState.New, offerer.Sctp!.State);
    }

    [Fact]
    public async Task AnIceRestartThatCompletesWhileDisconnected_MakesTheConnectionConnectedAgain()
    {
        await using WebRtcPeerConnection offerer = WebRtcPeerConnection.Create(Options(PcmuOnly));
        await using WebRtcPeerConnection answerer = WebRtcPeerConnection.Create(Options(PcmuOnly));
        _ = Add(offerer);
        await Task.WhenAll(offerer.WaitForGatheringCompleteAsync(), answerer.WaitForGatheringCompleteAsync()).WaitAsync(Timeout);
        IPEndPoint answererUdp = answerer.LocalCandidates.Single(c => c.CandidateType == IceCandidateType.Host && !c.IsTcp).EndPoint!;
        await using var gate = new UdpGate(answererUdp);

        // The offerer reaches the answerer only through the gate; closing it starves consent.
        WebRtcLocalOffer offer = await offerer.CreateOfferAsync();
        WebRtcRemoteOfferResult remote = await answerer.SetRemoteOfferAsync(WithoutCandidates(offer.Description.Sdp, keep: null));
        Assert.Single(remote.Added).Direction = SdpMediaDirection.SendRecv;
        string answer = WithCandidate(WithoutCandidates((await answerer.CreateAnswerAsync()).Sdp, keep: null), $"a=candidate:9 1 udp 2130706431 127.0.0.1 {gate.EndPoint.Port} typ host");
        Assert.Equal(WebRtcSessionStatus.Success, await offerer.SetRemoteAnswerAsync(answer, offer.OfferId));
        await Task.WhenAll(offerer.WaitForConnectedAsync(), answerer.WaitForConnectedAsync()).WaitAsync(Timeout);
        Assert.Equal(gate.EndPoint, offerer.RemoteEndPoint);

        gate.Closed = true;
        await WaitForEventAsync(offerer, WebRtcPeerConnectionEventKind.Disconnected);
        Assert.Equal(WebRtcPeerConnectionState.Disconnected, offerer.State);

        // The restart offers direct candidates: the new pair bypasses the closed gate.
        WebRtcLocalOffer again = await offerer.CreateOfferAsync(iceRestart: true);
        Assert.True((await answerer.SetRemoteOfferAsync(again.Description.Sdp)).IceRestart);
        Assert.Equal(WebRtcSessionStatus.Success, await offerer.SetRemoteAnswerAsync((await answerer.CreateAnswerAsync()).Sdp, again.OfferId));
        List<WebRtcPeerConnectionEvent> events = [];
        using var wait = new CancellationTokenSource(Timeout);
        while (await offerer.ReadEventAsync(wait.Token) is { } next)
        {
            events.Add(next);
            if (next.Kind == WebRtcPeerConnectionEventKind.IceRestartCompleted)
            {
                break;
            }
        }

        events.AddRange(await DrainEventsAsync(offerer));
        Assert.Equal(WebRtcPeerConnectionState.Connected, offerer.State);
        Assert.Equal(1, events.Count(e => e.Kind == WebRtcPeerConnectionEventKind.Reconnected));
        Assert.NotEqual(gate.EndPoint, offerer.RemoteEndPoint);
    }

    private static byte[] Indexed(int index, int size)
    {
        byte[] message = new byte[Math.Max(size, 4)];
        BinaryPrimitives.WriteInt32BigEndian(message, index);
        message.AsSpan(4).Fill((byte)index);
        return message;
    }

    /// <summary>
    /// Reads indexed messages of a lossy channel until each of the <paramref name="count"/> sent has arrived or been counted as dropped,
    /// by the sender (abandoned, or left out of a full buffer) or by the receiver (a full queue). A message that just vanishes times this out.
    /// </summary>
    private static async Task<List<int>> ReadLossyAsync(DataChannel channel, DataChannel sender, int count)
    {
        var indexes = new List<int>();
        var clock = Stopwatch.StartNew();
        while (true)
        {
            while (channel.TryRead(out DataChannelMessage message))
            {
                int index = BinaryPrimitives.ReadInt32BigEndian(message.Data.Span);
                Assert.All(message.Data.Span[4..].ToArray(), b => Assert.Equal((byte)index, b));
                indexes.Add(index);
            }

            // A message can be both: given up because its acknowledgment was late, and delivered all the same.
            long dropped = sender.DroppedSentMessages + channel.DroppedReceivedMessages;
            if (indexes.Count + dropped >= count)
            {
                return indexes;
            }

            Assert.True(clock.Elapsed < Timeout, $"{indexes.Count} arrived and {dropped} were counted as dropped, of {count}.");
            await Task.Delay(10);
        }
    }

    /// <summary>Reads indexed messages until <paramref name="count"/> arrived, or for a lossy channel until a quiet second.</summary>
    private static async Task<List<int>> ReadIndexesAsync(DataChannel channel, int count, bool lossy = false)
    {
        var indexes = new List<int>();
        using var quiet = new CancellationTokenSource(Timeout);
        try
        {
            await foreach (DataChannelMessage message in channel.ReadAsync(quiet.Token))
            {
                int index = BinaryPrimitives.ReadInt32BigEndian(message.Data.Span);
                Assert.All(message.Data.Span[4..].ToArray(), b => Assert.Equal((byte)index, b));
                indexes.Add(index);
                if (indexes.Count == count)
                {
                    break;
                }

                if (lossy)
                {
                    quiet.CancelAfter(TimeSpan.FromSeconds(2));
                }
            }
        }
        catch (OperationCanceledException) when (lossy)
        {
        }

        return indexes;
    }

    /// <summary>A UDP relay between the offerer and the answerer that can stop forwarding.</summary>
    private sealed class UdpGate : IAsyncDisposable
    {
        private readonly Socket front = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        private readonly Socket back = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        private readonly IPEndPoint target;
        private readonly CancellationTokenSource stop = new();
        private readonly Task forward;
        private readonly Task backward;
        private EndPoint? client;

        public UdpGate(IPEndPoint target)
        {
            this.target = target;
            front.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            back.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            forward = Task.Run(ForwardAsync);
            backward = Task.Run(BackwardAsync);
        }

        public IPEndPoint EndPoint => (IPEndPoint)front.LocalEndPoint!;

        public volatile bool Closed;

        public async ValueTask DisposeAsync()
        {
            await stop.CancelAsync();
            front.Dispose();
            back.Dispose();
            try
            {
                await Task.WhenAll(forward, backward).WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (Exception)
            {
            }
        }

        private async Task ForwardAsync()
        {
            byte[] buffer = new byte[2048];
            try
            {
                while (true)
                {
                    SocketReceiveFromResult received = await front.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), stop.Token);
                    client = received.RemoteEndPoint;
                    if (!Closed)
                    {
                        await back.SendToAsync(buffer.AsMemory(0, received.ReceivedBytes), SocketFlags.None, target, stop.Token);
                    }
                }
            }
            catch (Exception)
            {
            }
        }

        private async Task BackwardAsync()
        {
            byte[] buffer = new byte[2048];
            try
            {
                while (true)
                {
                    SocketReceiveFromResult received = await back.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), stop.Token);
                    if (!Closed && client is { } to)
                    {
                        await front.SendToAsync(buffer.AsMemory(0, received.ReceivedBytes), SocketFlags.None, to, stop.Token);
                    }
                }
            }
            catch (Exception)
            {
            }
        }
    }
}

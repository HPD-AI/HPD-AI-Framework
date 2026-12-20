#nullable enable

using System.Buffers.Binary;
using HPD.Media.Tests.Shared;

namespace HPD.Media.RtpTransport.Tests;

/// <summary>
/// The padding and probe packets the transport builds outside the pacer's lock (design sections 3.5 and 5.3): payload padding and padding-only packets on the RTX SSRC,
/// padding on the media SSRC of a video sender without RTX, and never from an audio sender.
/// </summary>
public sealed class PaddingTests
{
    private const byte VideoPayloadType = 96;
    private const byte RtxPayloadType = 97;
    private const uint VideoSsrc = 0x31313131;

    private sealed class Rig(ManualTimeProvider time, FakePath path, RtpTransport transport, RtpSender video, RtpSender audio) : IAsyncDisposable
    {
        public ManualTimeProvider Time { get; } = time;

        public FakePath Path { get; } = path;

        public RtpTransport Transport { get; } = transport;

        public RtpSender Video { get; } = video;

        public RtpSender Audio { get; } = audio;

        public uint RtxSsrc => Video.GetParameters().Encodings[0].RtxSsrc ?? 0;

        public ValueTask DisposeAsync() => Transport.DisposeAsync();
    }

    private static async Task<Rig> CreateAsync(bool rtx, int videoPackets = 3, int videoPayload = 1000)
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));
        var path = new FakePath();
        RtpTransport transport = RtpTransport.Create(TransportKit.Options(path, time, configure: o => o with { Congestion = new RtpCongestionOptions { CircuitBreaker = new RtpCircuitBreakerOptions { DisabledForTesting = true } } }));
        RtpSender video = transport.AddSenderForTesting(new RtpSenderInit { Kind = RtpMediaKind.Video, Ssrc = VideoSsrc });
        RtpSender audio = transport.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Audio, Ssrc = Wire.LocalSsrc });
        var videoCodec = new RtpCodecParameters { PayloadType = VideoPayloadType, MimeType = "video/VP8", ClockRate = 90_000, RtcpFeedback = [RtpRtcpFeedback.Nack] };
        transport.Apply(new RtpTransportParameters
        {
            HeaderExtensions = Codecs.Standard(),
            Senders =
            [
                new RtpSenderParameters { Sender = video, Codec = videoCodec, Mid = "1", Rtx = rtx ? new RtpRtxParameters(RtxPayloadType) : null },
                new RtpSenderParameters { Sender = audio, Codec = Codecs.Opus(), Mid = "0" }
            ]
        });
        for (int i = 0; i < videoPackets; i++)
        {
            await video.SendAsync(new RtpOutgoingPayload { Payload = new byte[videoPayload], Timestamp = 3000, Priority = RtpPacketPriority.Video, Marker = i == videoPackets - 1 });
        }

        if (videoPackets > 0)
        {
            await path.WaitForSentAsync(videoPackets);
        }

        return new Rig(time, path, transport, video, audio);
    }

    private static bool TryPad(Rig rig, int wanted, out PacerItem item, int cluster = 0) =>
        rig.Video.TryCreatePadding(wanted, cluster, rig.Transport.RtxSlab, rig.Time.GetTimestamp(), out item);

    [Fact]
    public async Task APaddingRequestOfTheSizeOfAStoredPacket_IsAnRtxPacketThatCarriesIt_NotCountedAsAResend()
    {
        await using Rig rig = await CreateAsync(rtx: true);

        Assert.True(TryPad(rig, 1100, out PacerItem item, cluster: 5));

        // RFC 4588 section 4: the RTX SSRC and payload type, the OSN first, then the stored payload; no P bit. 12 + 2 + 1000 bytes, at least 50 and at most 3 x 1100.
        Assert.Equal(rig.RtxSsrc, item.Ssrc);
        Assert.Equal(RtpPacketPriority.Padding, item.Priority);
        Assert.True(item.Generated);
        Assert.False(item.Retransmission);
        Assert.Equal(5, item.ProbeClusterId);
        Assert.Equal(1014, item.Length);
        Assert.Equal(RtxPayloadType, item.Buffer[1] & 0x7F);
        Assert.Equal(0, item.Buffer[0] & 0x20);
        ushort osn = BinaryPrimitives.ReadUInt16BigEndian(item.Buffer.AsSpan(12, 2));
        Assert.Equal(rig.Video.LastSequenceNumberForTesting, (ushort)(osn + 0)); // the newest of the three: padding takes the latest stored packet first
        rig.Transport.RtxSlab.Return(item.Buffer);
        Assert.Equal(0, rig.Video.Statistics.RetransmittedPackets);
    }

    [Fact]
    public async Task APaddingRequestTheStoredPacketsAreTooBigFor_IsAPaddingOnlyRtxPacket_WithThePaddingBitAndItsCount()
    {
        await using Rig rig = await CreateAsync(rtx: true);

        // 300 bytes: 3 x 300 is below the 1,000-byte stored packets, so padding only: 12 header bytes and 255 bytes of padding, the last one holding the count.
        Assert.True(TryPad(rig, 300, out PacerItem item));

        Assert.Equal(rig.RtxSsrc, item.Ssrc);
        Assert.Equal(12 + 255, item.Length);
        Assert.Equal(0xA0, item.Buffer[0] & 0xF0);          // V=2 and the P bit
        Assert.Equal(RtxPayloadType, item.Buffer[1] & 0x7F);
        Assert.Equal(255, item.Buffer[item.Length - 1]);
        Assert.True(item.Buffer.AsSpan(12, 254).ToArray().All(static b => b == 0));
        rig.Transport.RtxSlab.Return(item.Buffer);
    }

    [Fact]
    public async Task TheFirstPacketOfAProbeCluster_IsOneByteOfPadding()
    {
        await using Rig rig = await CreateAsync(rtx: true);

        Assert.True(TryPad(rig, 1, out PacerItem item, cluster: 1));

        Assert.Equal(13, item.Length);
        Assert.Equal(1, item.Buffer[12]);
        Assert.Equal(0x20, item.Buffer[0] & 0x20);
        rig.Transport.RtxSlab.Return(item.Buffer);
    }

    [Fact]
    public async Task RtxPaddingPackets_TakeTheRtxSequenceNumbersInOrder_AndTheTimestampOfTheMedia()
    {
        await using Rig rig = await CreateAsync(rtx: true);

        Assert.True(TryPad(rig, 1, out PacerItem first));
        Assert.True(TryPad(rig, 1, out PacerItem second));

        ushort a = BinaryPrimitives.ReadUInt16BigEndian(first.Buffer.AsSpan(2, 2));
        ushort b = BinaryPrimitives.ReadUInt16BigEndian(second.Buffer.AsSpan(2, 2));
        Assert.Equal((ushort)(a + 1), b);
        Assert.Equal(3000u, BinaryPrimitives.ReadUInt32BigEndian(first.Buffer.AsSpan(4, 4)));
        rig.Transport.RtxSlab.Return(first.Buffer);
        rig.Transport.RtxSlab.Return(second.Buffer);
    }

    [Fact]
    public async Task WithoutRtx_ThePaddingGoesOnTheMediaSsrc_WithTheNextMediaSequenceNumber()
    {
        await using Rig rig = await CreateAsync(rtx: false);
        ushort last = rig.Video.LastSequenceNumberForTesting;

        Assert.True(TryPad(rig, 100, out PacerItem item));

        Assert.Equal(VideoSsrc, item.Ssrc);
        Assert.Equal(VideoPayloadType, item.Buffer[1] & 0x7F);
        Assert.Equal((ushort)(last + 1), BinaryPrimitives.ReadUInt16BigEndian(item.Buffer.AsSpan(2, 2)));
        Assert.Equal(0x20, item.Buffer[0] & 0x20);
        Assert.Equal(12 + 88, item.Length);
        Assert.Equal(88, item.Buffer[item.Length - 1]);
        rig.Transport.RtxSlab.Return(item.Buffer);
    }

    [Fact]
    public async Task AnAudioSender_NeverPads()
    {
        await using Rig rig = await CreateAsync(rtx: true);

        Assert.False(rig.Audio.TryCreatePadding(1100, 0, rig.Transport.RtxSlab, rig.Time.GetTimestamp(), out PacerItem item));
        Assert.Null(item.Buffer);
        Assert.Equal(0, rig.Transport.RtxSlab.Outstanding);
    }

    [Fact]
    public async Task ASenderThatCannotSendNow_DoesNotPad_AndLeavesNoBufferOut()
    {
        await using Rig rig = await CreateAsync(rtx: true);
        rig.Transport.Apply(new RtpTransportParameters
        {
            HeaderExtensions = Codecs.Standard(),
            Senders = [new RtpSenderParameters { Sender = rig.Video, CanSend = false, Codec = new RtpCodecParameters { PayloadType = VideoPayloadType, MimeType = "video/VP8", ClockRate = 90_000 }, Mid = "1" }]
        });

        Assert.False(TryPad(rig, 100, out _));
        Assert.Equal(0, rig.Transport.RtxSlab.Outstanding);
    }

    [Fact]
    public async Task ThePacersPaddingRequest_IsBuiltByTheEgressLoop_AndSentOnTheRtxSsrc_WithTheSequencerNumber()
    {
        await using Rig rig = await CreateAsync(rtx: true);
        int before = rig.Path.SentCount;

        rig.Transport.Pacer.SetPaddingRate(2_400_000);
        for (int step = 0; step < 6; step++)
        {
            rig.Time.Advance(TimeSpan.FromMilliseconds(5));
            await Task.Delay(30);
        }

        List<byte[]> padding = [.. rig.Path.Sent.Skip(before).Where(static d => !Wire.IsRtcp(d))];
        Assert.NotEmpty(padding);
        Assert.All(padding, datagram => Assert.Equal(rig.RtxSsrc, Wire.Ssrc(datagram)));
        Assert.True(rig.Transport.Statistics.PaddingPacketsSent >= padding.Count);
        Assert.Equal(0, rig.Transport.Statistics.RetransmittedPackets);
        Assert.Equal(3, rig.Transport.Statistics.SentRtpPackets);       // the three media packets: padding is no media
    }

    [Fact]
    public async Task ATransportWithAudioSendersOnly_AnswersAPaddingRequestWithNothing()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));
        var path = new FakePath();
        await using RtpTransport transport = RtpTransport.Create(TransportKit.Options(path, time));
        RtpSender audio = transport.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Audio, Ssrc = Wire.LocalSsrc });
        transport.Apply(new RtpTransportParameters { HeaderExtensions = Codecs.Standard(), Senders = [new RtpSenderParameters { Sender = audio, Codec = Codecs.Opus(), Mid = "0" }] });

        transport.Pacer.SetPaddingRate(2_400_000);
        transport.Pacer.AddProbeCluster(new HPD.Media.Congestion.ProbeClusterConfig { Id = 1, TargetBitrate = 1_000_000, TargetDuration = TimeSpan.FromMilliseconds(15), MinPacketDelta = TimeSpan.FromMilliseconds(2), MinPacketCount = 5, MinBytes = 2000 });
        for (int step = 0; step < 40; step++)
        {
            time.Advance(TimeSpan.FromMilliseconds(25));
            await Task.Delay(5);
        }

        Assert.Equal(0, path.SentCount - path.Sent.Count(static d => Wire.IsRtcp(d)));
        Assert.Equal(0, transport.Statistics.PaddingPacketsSent);
        Assert.Equal(0, transport.Pacer.PendingClusters);
        Assert.Equal(1, transport.Pacer.ClustersDiscarded);
    }
}

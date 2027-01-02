#nullable enable

using HPD.Video.Codecs;
using static HPD.Media.Rtp.Video.Tests.Vectors.VideoTestData;

namespace HPD.Media.Rtp.Video.Tests.Vectors;

public sealed class Vp8PacketizerTests
{
    private readonly Vp8RtpDepacketizer depacketizer = new();

    [Fact]
    public void WritesOnePacketWithA15BitPictureId()
    {
        var packetizer = new Vp8RtpPacketizer(17);
        byte[] data = Vp8Frame(20);

        Assert.Equal(VideoCodecStatus.Success, packetizer.Begin(Frame(Vp8Format, data), Limits(100)));
        (byte[] payload, bool marker) = Assert.Single(Drain(packetizer));

        Assert.True(marker);
        Assert.Equal([0x90, 0x80, 0x80, 0x11, .. data], payload);
    }

    [Fact]
    public void WritesNonReferenceAndTemporalLayers()
    {
        var packetizer = new Vp8RtpPacketizer(0x1234);
        var info = new Vp8Info { NonReference = true, KeyIndex = 3 };

        Assert.Equal(VideoCodecStatus.Success, packetizer.Begin(Frame(Vp8Format, Vp8Frame(5), info, new VideoLayerIds(0, 1, true), 2), Limits(100)));
        byte[] payload = Assert.Single(Drain(packetizer)).Payload;

        // X, N and S; I, L and T with K never set; PictureID; TL0PICIDX, which starts anywhere; TID 1 and Y.
        Assert.Equal("b0e09234", Convert.ToHexStringLower(payload.AsSpan(0, 4)));
        Assert.Equal(0x60, payload[5]);
        byte tl0 = payload[4];

        // Each frame of the base layer takes it up by one, and the frames above say the one they are of.
        foreach ((byte layer, int count) in new (byte, int)[] { (0, 1), (2, 1), (1, 1), (2, 1), (0, 2), (2, 2) })
        {
            packetizer.Begin(Frame(Vp8Format, Vp8Frame(5), null, new VideoLayerIds(0, layer, false), 3), Limits(100));
            payload = Assert.Single(Drain(packetizer)).Payload;
            Assert.Equal(((byte)(tl0 + count), (byte)(layer << 6)), (payload[4], payload[5]));
        }
    }

    [Theory]
    [InlineData(3000, 1204, 0, 0, 0, new[] { 1000, 1000, 1000 })]
    [InlineData(3001, 1204, 0, 0, 0, new[] { 1000, 1000, 1001 })]
    [InlineData(2000, 1204, 300, 0, 0, new[] { 850, 1150 })]
    [InlineData(2000, 1204, 0, 300, 0, new[] { 1150, 850 })]
    [InlineData(2000, 1204, 300, 500, 0, new[] { 633, 933, 434 })]
    [InlineData(1200, 1204, 0, 0, 0, new[] { 1200 })]
    [InlineData(1200, 1204, 0, 0, 1, new[] { 600, 600 })] // the single reduction splits what would fit
    [InlineData(1200, 1204, 300, 300, 0, new[] { 1200 })] // one packet: the first and last reductions do not apply
    public void SplitsAboutEquallyUnderTheReductions(int length, int max, int first, int last, int single, int[] chunks)
    {
        var packetizer = new Vp8RtpPacketizer(1);
        byte[] data = Vp8Frame(length);

        Assert.Equal(VideoCodecStatus.Success, packetizer.Begin(Frame(Vp8Format, data), Limits(max, first, last, single)));
        List<(byte[] Payload, bool Marker)> packets = Drain(packetizer);

        Assert.Equal(chunks, packets.Select(packet => packet.Payload.Length - 4));
        for (int i = 0; i < packets.Count; i++)
        {
            Assert.Equal(i == packets.Count - 1, packets[i].Marker);
            Assert.True(depacketizer.TryParse(packets[i].Payload, packets[i].Marker, out RtpVideoPacketInfo info));
            Assert.Equal(i == 0, info.FrameStartCandidate);
            Assert.Equal(i == 0, info.Vp8!.Value.StartOfPartition);
            Assert.Equal(0, info.Vp8!.Value.PartitionId);
            Assert.Equal((ushort)1, info.Vp8!.Value.PictureId);
        }

        Assert.Equal(data, Reassemble(depacketizer, packets));
    }

    [Fact]
    public void FirstPacketKeepsTheWholePayloadHeader()
    {
        var packetizer = new Vp8RtpPacketizer(1);
        byte[] data = Vp8Frame(602, keyFrame: true);

        Assert.Equal(VideoCodecStatus.Success, packetizer.Begin(Frame(Vp8Format, data), Limits(604, first: 590)));
        List<(byte[] Payload, bool Marker)> packets = Drain(packetizer);

        Assert.Equal(14, packets[0].Payload.Length);
        Assert.Equal(data, Reassemble(depacketizer, packets));
    }

    [Fact]
    public void KeepsEveryLimitAcrossSizesAndReductions()
    {
        var random = new Random(7741);
        var packetizer = new Vp8RtpPacketizer();
        int split = 0;
        for (int i = 0; i < 5_000; i++)
        {
            byte[] data = Vp8Frame(random.Next(10, 3_000), keyFrame: random.Next(2) == 0);
            RtpVideoPayloadLimits limits = Limits(random.Next(1, 500), random.Next(0, 80), random.Next(0, 80), random.Next(0, 80));
            if (packetizer.Begin(Frame(Vp8Format, data), limits) != VideoCodecStatus.Success)
            {
                Assert.True(limits.MaxPayloadLength < 200);
                Assert.Empty(Drain(packetizer));
                continue;
            }

            List<(byte[] Payload, bool Marker)> packets = Drain(packetizer);
            for (int p = 0; p < packets.Count; p++)
            {
                int reduction = packets.Count == 1 ? limits.SinglePacketReduction
                    : p == 0 ? limits.FirstPacketReduction
                    : p == packets.Count - 1 ? limits.LastPacketReduction
                    : 0;
                Assert.InRange(packets[p].Payload.Length, 5, limits.MaxPayloadLength - reduction);
            }

            Assert.Equal(data, Reassemble(depacketizer, packets));
            split++;
        }

        Assert.InRange(split, 4_000, 5_000);
    }

    [Fact]
    public void PictureIdGoesUpByOnePerFrameAndWraps()
    {
        var packetizer = new Vp8RtpPacketizer(0x7FFE);
        ushort[] ids = new ushort[4];
        for (int i = 0; i < ids.Length; i++)
        {
            Assert.Equal(VideoCodecStatus.Success, packetizer.Begin(Frame(Vp8Format, Vp8Frame(100, keyFrame: i == 1)), Limits(40)));
            List<(byte[] Payload, bool Marker)> packets = Drain(packetizer);
            ids[i] = PictureId(packets[0].Payload);
            Assert.All(packets, packet => Assert.Equal(ids[i], PictureId(packet.Payload)));
        }

        Assert.Equal(new ushort[] { 0x7FFE, 0x7FFF, 0, 1 }, ids);
    }

    // A frame the encoder dropped is never begun, and a failed Begin takes no PictureID either.
    [Fact]
    public void DroppedAndRefusedFramesLeaveNoPictureIdGap()
    {
        var packetizer = new Vp8RtpPacketizer(40);
        EncodedVideoFrame frame = Frame(Vp8Format, Vp8Frame(100));
        Assert.Equal(VideoCodecStatus.Success, packetizer.Begin(frame, Limits(200)));
        Assert.Equal((ushort)40, PictureId(Drain(packetizer)[0].Payload));

        Assert.Equal(VideoCodecStatus.InvalidInput, packetizer.Begin(Frame(Vp8Format, []), Limits(200)));
        Assert.Equal(VideoCodecStatus.UnsupportedConfiguration, packetizer.Begin(frame, Limits(4)));
        Assert.Equal(
            VideoCodecStatus.UnsupportedFormat,
            packetizer.Begin(Frame(H264Format(H264PacketizationMode.NonInterleaved), [1]), Limits(200)));
        Assert.Empty(Drain(packetizer));

        Assert.Equal(VideoCodecStatus.Success, packetizer.Begin(frame, Limits(200)));
        Assert.Equal((ushort)41, PictureId(Drain(packetizer)[0].Payload));
    }

    [Fact]
    public void StartsAtARandomPictureId()
    {
        var ids = new HashSet<ushort>();
        for (int i = 0; i < 16; i++)
        {
            var packetizer = new Vp8RtpPacketizer();
            Assert.Equal(VideoCodecStatus.Success, packetizer.Begin(Frame(Vp8Format, Vp8Frame(10)), Limits(100)));
            ids.Add(PictureId(Drain(packetizer)[0].Payload));
        }

        Assert.True(ids.Count > 8);
    }

    [Fact]
    public void RefusesAFirstPictureIdBeyond15Bits()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new Vp8RtpPacketizer(0x8000));
    }

    [Theory]
    [InlineData(0, 0, 0, 0)]
    [InlineData(100, -1, 0, 0)]
    [InlineData(100, 0, -1, 0)]
    [InlineData(100, 0, 0, -1)]
    [InlineData(4, 0, 0, 0)] // no room after the descriptor
    [InlineData(100, 96, 0, 0)] // no room in the first packet
    [InlineData(100, 0, 96, 0)] // no room in the last packet
    [InlineData(100, 94, 0, 0)] // the first packet cannot hold the payload header
    [InlineData(5, 0, 0, 0)] // one byte a packet cannot hold the payload header
    public void RefusesLimitsNoSplitFits(int max, int first, int last, int single)
    {
        var packetizer = new Vp8RtpPacketizer(1);

        VideoCodecStatus status = packetizer.Begin(Frame(Vp8Format, Vp8Frame(500)), Limits(max, first, last, single));

        Assert.Equal(VideoCodecStatus.UnsupportedConfiguration, status);
        Assert.Empty(Drain(packetizer));
    }

    [Fact]
    public void RefusesALayerTheDescriptorCannotCarry()
    {
        EncodedVideoFrame frame = Frame(Vp8Format, Vp8Frame(10), null, new VideoLayerIds(0, 4, false), 3);

        Assert.Equal(VideoCodecStatus.InvalidInput, new Vp8RtpPacketizer(1).Begin(frame, Limits(100)));
    }

    [Fact]
    public void ASmallDestinationConsumesNothing()
    {
        var packetizer = new Vp8RtpPacketizer(1);
        byte[] data = Vp8Frame(100);
        Assert.Equal(VideoCodecStatus.Success, packetizer.Begin(Frame(Vp8Format, data), Limits(60)));

        Assert.Throws<ArgumentException>(() => packetizer.TryNext(new byte[10], out _, out _));

        Assert.Equal(data, Reassemble(depacketizer, Drain(packetizer)));
    }

    private static ushort PictureId(byte[] payload)
    {
        Assert.True(Vp8RtpDescriptor.TryParse(payload, out Vp8RtpDescriptor descriptor, out _));
        Assert.True(descriptor.HasLongPictureId);
        return descriptor.PictureId!.Value;
    }
}

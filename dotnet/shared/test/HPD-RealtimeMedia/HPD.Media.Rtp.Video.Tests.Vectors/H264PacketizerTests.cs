#nullable enable

using HPD.Video.Codecs;
using static HPD.Media.Rtp.Video.Tests.Vectors.VideoTestData;

namespace HPD.Media.Rtp.Video.Tests.Vectors;

public sealed class H264PacketizerTests
{
    private const H264PacketizationMode Mode0 = H264PacketizationMode.SingleNal;
    private const H264PacketizationMode Mode1 = H264PacketizationMode.NonInterleaved;

    // RFC 6184 section 5.6.
    [Theory]
    [InlineData(Mode0)]
    [InlineData(Mode1)]
    public void ASingleNalUnitIsThePayload(H264PacketizationMode mode)
    {
        byte[] unit = Nal(0x41, 30);

        (byte[] payload, bool marker) = Assert.Single(Packetize(mode, Limits(100), unit));

        Assert.True(marker);
        Assert.Equal(unit, payload);
    }

    // RFC 6184 section 5.7.1: the F bit is the OR and NRI the maximum of the parts (section 5.7).
    [Theory]
    [InlineData(0x06, 0x41, 0x58)]
    [InlineData(0x67, 0x68, 0x78)]
    [InlineData(0x01, 0x86, 0x98)]
    [InlineData(0xC1, 0x21, 0xD8)]
    public void AggregatesIntoStapA(byte first, byte second, byte header)
    {
        byte[] a = Nal(first, 9);
        byte[] b = Nal(second, 5);

        (byte[] payload, bool marker) = Assert.Single(Packetize(Mode1, Limits(100), a, b));

        Assert.True(marker);
        Assert.Equal(StapA(header, a, b), payload);
    }

    // RFC 6184 section 5.8.
    [Fact]
    public void FragmentsIntoFuA()
    {
        byte[] unit = Nal(0x65, 2_501);

        List<(byte[] Payload, bool Marker)> packets = Packetize(Mode1, Limits(1_002), unit);

        Assert.Equal(3, packets.Count);
        Assert.Equal([0x85, 0x05, 0x45], packets.Select(packet => packet.Payload[1]));
        Assert.All(packets, packet => Assert.Equal(0x7C, packet.Payload[0]));
        Assert.Equal([835, 835, 836], packets.Select(packet => packet.Payload.Length));
        Assert.Equal([false, false, true], packets.Select(packet => packet.Marker));
        Assert.Equal(unit[1..], packets.SelectMany(packet => packet.Payload[2..]));
    }

    [Fact]
    public void FuAKeepsTheForbiddenBit()
    {
        List<(byte[] Payload, bool Marker)> packets = Packetize(Mode1, Limits(20), Nal(0xE5, 30));

        Assert.All(packets, packet => Assert.Equal(0xFC, packet.Payload[0]));
    }

    [Fact]
    public void WritesAnAccessUnitInOrderWithTheMarkerOnItsLastPacket()
    {
        byte[] sei = Nal(0x06, 10);
        byte[] idr = Nal(0x65, 400);
        byte[] slice = Nal(0x41, 10);
        byte[] filler = Nal(0x0C, 10);

        List<(byte[] Payload, bool Marker)> packets = Packetize(Mode1, Limits(100), Sps720, Pps, sei, idr, slice, filler);

        Assert.Equal(StapA(0x78, Sps720, Pps, sei), packets[0].Payload);
        Assert.Equal(StapA(0x58, slice, filler), packets[^1].Payload);
        Assert.Equal(5, packets.Count(packet => (packet.Payload[0] & 0x1F) == 28));
        Assert.Single(packets, packet => packet.Marker);
        Assert.True(packets[^1].Marker);
        Assert.Equal(
            AnnexB(Sps720, Pps, sei, idr, slice, filler),
            Reassemble(new H264RtpDepacketizer(Mode1), packets));
    }

    [Fact]
    public void AcceptsThreeByteStartCodesAndTrailingZeros()
    {
        var packetizer = new H264RtpPacketizer(Mode0);
        byte[] data = Convert.FromHexString("000001419a0000000001419b00");

        Assert.Equal(VideoCodecStatus.Success, packetizer.Begin(Frame(H264Format(Mode0), data), Limits(100)));

        Assert.Equal(["419a", "419b"], Drain(packetizer).Select(packet => Convert.ToHexStringLower(packet.Payload)));
    }

    // The first and last reductions belong to the first and last packets of the access unit, not of each NAL unit.
    [Fact]
    public void AppliesTheReductionsToTheEndsOfTheAccessUnit()
    {
        byte[] a = Nal(0x41, 90);
        byte[] b = Nal(0x41, 100);
        byte[] c = Nal(0x41, 90);

        List<(byte[] Payload, bool Marker)> packets = Packetize(Mode1, Limits(100, first: 10, last: 10, single: 50), a, b, c);

        Assert.Equal([a, b, c], packets.Select(packet => packet.Payload));
    }

    [Fact]
    public void FragmentsTheFirstAndLastNalUnitsUnderTheirReductions()
    {
        List<(byte[] Payload, bool Marker)> packets =
            Packetize(Mode1, Limits(100, first: 11, last: 11), Nal(0x41, 90), Nal(0x41, 90));

        Assert.Equal(4, packets.Count);
        Assert.All(packets, packet => Assert.Equal(28, packet.Payload[0] & 0x1F));
        Assert.True(packets[0].Payload.Length <= 89);
        Assert.True(packets[^1].Payload.Length <= 89);
    }

    [Theory]
    [InlineData(0, 0, 0, 1)] // 1 + 2 + 20 + 2 + 20 bytes fit 45
    [InlineData(1, 0, 0, 2)]
    [InlineData(0, 1, 0, 2)]
    [InlineData(0, 0, 1, 2)]
    public void AStapAThatIsTheOnlyPacketObeysTheSingleReduction(int first, int last, int single, int expected)
    {
        // Only the single reduction counts when the aggregate is the whole access unit.
        int count = Packetize(Mode1, Limits(45, first, last, single), Nal(0x41, 20), Nal(0x41, 20)).Count;

        Assert.Equal(single == 0 ? 1 : expected, count);
    }

    [Fact]
    public void AStapAAtAnEndObeysThatEndsReduction()
    {
        byte[] a = Nal(0x41, 20);
        byte[] b = Nal(0x41, 20);
        byte[] c = Nal(0x41, 40);

        Assert.Equal(2, Packetize(Mode1, Limits(45), a, b, c).Count);
        Assert.Equal(3, Packetize(Mode1, Limits(45, first: 1), a, b, c).Count);
        Assert.Equal(2, Packetize(Mode1, Limits(45, first: 1), c, a, b).Count);
        Assert.Equal(3, Packetize(Mode1, Limits(45, last: 1), c, a, b).Count);
    }

    // Mode 0 with a first-packet reduction: the sequence parameter set no longer fits.
    [Fact]
    public void Mode0RefusesANalUnitBeyondItsPacket()
    {
        byte[] data = AnnexB(Sps720, Pps);
        var packetizer = new H264RtpPacketizer(Mode0);
        EncodedVideoFrame frame = Frame(H264Format(Mode0), data);

        Assert.Equal(VideoCodecStatus.Success, packetizer.Begin(frame, Limits(Sps720.Length)));
        Assert.Equal(2, Drain(packetizer).Count);

        Assert.Equal(VideoCodecStatus.InvalidInput, packetizer.Begin(frame, Limits(Sps720.Length, first: 1)));
        Assert.Empty(Drain(packetizer));
    }

    [Fact]
    public void Mode0RefusesAnOversizeNalUnitBeforeWritingAny()
    {
        var packetizer = new H264RtpPacketizer(Mode0);

        VideoCodecStatus status = packetizer.Begin(Frame(H264Format(Mode0), AnnexB(Pps, Nal(0x65, 101))), Limits(100));

        Assert.Equal(VideoCodecStatus.InvalidInput, status);
        Assert.Empty(Drain(packetizer));
    }

    [Theory]
    [InlineData("")]
    [InlineData("419a9b")] // no start code
    [InlineData("000001")]
    [InlineData("00000100aa")] // type 0
    [InlineData("00000118aa")] // type 24
    [InlineData("0000017caa")] // type 28
    [InlineData("000001419a0000011faa")] // type 31 after a good unit
    public void RefusesDataItCannotSend(string hex)
    {
        var packetizer = new H264RtpPacketizer(Mode1);

        VideoCodecStatus status = packetizer.Begin(Frame(H264Format(Mode1), Convert.FromHexString(hex)), Limits(100));

        Assert.Equal(VideoCodecStatus.InvalidInput, status);
        Assert.Empty(Drain(packetizer));
    }

    [Fact]
    public void RefusesAnotherEncoding()
    {
        Assert.Equal(
            VideoCodecStatus.UnsupportedFormat,
            new H264RtpPacketizer(Mode1).Begin(Frame(Vp8Format, AnnexB(Pps)), Limits(100)));
    }

    [Theory]
    [InlineData(0, 0, 0, 30)]
    [InlineData(-1, 0, 0, 30)]
    [InlineData(100, -1, 0, 30)]
    [InlineData(2, 0, 0, 30)] // no room for a fragment
    [InlineData(20, 18, 0, 30)] // no room in the first packet
    [InlineData(20, 0, 18, 30)] // no room in the last packet
    [InlineData(2, 0, 0, 2)] // fits nowhere, and one byte of body cannot be two fragments
    [InlineData(3, 2, 0, 2)]
    public void Mode1RefusesLimitsNoSplitFits(int max, int first, int last, int length)
    {
        var packetizer = new H264RtpPacketizer(Mode1);

        VideoCodecStatus status =
            packetizer.Begin(Frame(H264Format(Mode1), AnnexB(Nal(0x41, length))), Limits(max, first, last, single: max > 2 ? 2 : 1));

        Assert.Equal(VideoCodecStatus.UnsupportedConfiguration, status);
        Assert.Empty(Drain(packetizer));
    }

    [Theory]
    [InlineData(Mode0)]
    [InlineData(Mode1)]
    public void KeepsEveryLimitAcrossSizesAndReductions(H264PacketizationMode mode)
    {
        var random = new Random(6184);
        var packetizer = new H264RtpPacketizer(mode);
        var depacketizer = new H264RtpDepacketizer(mode);
        int split = 0;
        for (int i = 0; i < 3_000; i++)
        {
            var units = new byte[random.Next(1, 20)][];
            for (int u = 0; u < units.Length; u++)
            {
                units[u] = Nal((byte)((random.Next(0, 4) << 5) | random.Next(1, 24)), random.Next(2, random.Next(2) == 0 ? 40 : 600));
            }

            RtpVideoPayloadLimits limits = Limits(random.Next(1, 700), random.Next(0, 40), random.Next(0, 40), random.Next(0, 80));
            if (packetizer.Begin(Frame(H264Format(mode), AnnexB(units)), limits) != VideoCodecStatus.Success)
            {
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
                Assert.InRange(packets[p].Payload.Length, 1, limits.MaxPayloadLength - reduction);
                Assert.Equal(p == packets.Count - 1, packets[p].Marker);
            }

            Assert.Equal(AnnexB(units), Reassemble(depacketizer, packets));
            split++;
        }

        Assert.InRange(split, mode == Mode0 ? 500 : 2_500, 3_000);
    }

    [Fact]
    public void ASmallDestinationConsumesNothing()
    {
        var packetizer = new H264RtpPacketizer(Mode1);
        byte[] data = AnnexB(Sps720, Pps, Nal(0x65, 300), Nal(0x41, 40));
        Assert.Equal(VideoCodecStatus.Success, packetizer.Begin(Frame(H264Format(Mode1), data), Limits(100)));
        var packets = new List<(byte[], bool)>();
        byte[] buffer = new byte[100];
        while (true)
        {
            // Every kind of payload, STAP-A, FU-A and single, refuses a short destination and keeps its place.
            byte[] small = new byte[1];
            try
            {
                Assert.False(packetizer.TryNext(small, out _, out _));
                break;
            }
            catch (ArgumentException)
            {
                Assert.True(packetizer.TryNext(buffer, out int length, out bool marker));
                packets.Add((buffer[..length], marker));
            }
        }

        Assert.Equal(data, Reassemble(new H264RtpDepacketizer(Mode1), packets));
    }

    [Fact]
    public void RefusesTheInterleavedMode()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new H264RtpPacketizer((H264PacketizationMode)2));
        Assert.Throws<ArgumentOutOfRangeException>(() => new H264RtpDepacketizer((H264PacketizationMode)2));
    }

    private static List<(byte[] Payload, bool Marker)> Packetize(
        H264PacketizationMode mode,
        RtpVideoPayloadLimits limits,
        params byte[][] units)
    {
        var packetizer = new H264RtpPacketizer(mode);
        Assert.Equal(VideoCodecStatus.Success, packetizer.Begin(Frame(H264Format(mode), AnnexB(units)), limits));
        return Drain(packetizer);
    }
}

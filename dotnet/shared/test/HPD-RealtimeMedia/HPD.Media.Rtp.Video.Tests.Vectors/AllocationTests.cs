#nullable enable

using HPD.Video.Codecs;
using static HPD.Media.Rtp.Video.Tests.Vectors.VideoTestData;

namespace HPD.Media.Rtp.Video.Tests.Vectors;

public sealed class AllocationTests
{
    [Fact]
    public void Vp8_AllocatesNothingPerPacket() =>
        Gate(
            RtpVideoPayloadFormats.Create(Vp8Format),
            Frame(Vp8Format, Vp8Frame(5_000, keyFrame: true), new Vp8Info { NonReference = true }),
            Frame(Vp8Format, Vp8Frame(50)));

    [Theory]
    [InlineData(H264PacketizationMode.SingleNal)]
    [InlineData(H264PacketizationMode.NonInterleaved)]
    public void H264_AllocatesNothingPerPacket(H264PacketizationMode mode)
    {
        // More NAL units than the packetiser holds at first, so that it has to grow once.
        var units = new List<byte[]> { Sps720, Pps, Nal(0x65, mode == H264PacketizationMode.SingleNal ? 90 : 5_000) };
        for (int i = 0; i < 20; i++)
        {
            units.Add(Nal(0x41, i % 2 == 0 ? 20 : 90));
        }

        Gate(
            RtpVideoPayloadFormats.Create(H264Format(mode)),
            Frame(H264Format(mode), AnnexB([.. units])),
            Frame(H264Format(mode), AnnexB(Nal(0x41, 30))));
    }

    private static void Gate(RtpVideoPayloadFormat format, EncodedVideoFrame large, EncodedVideoFrame small)
    {
        byte[] payload = new byte[100];
        byte[] frame = new byte[20_000];
        int warm = Run(format, large, payload, frame) + Run(format, small, payload, frame);

        long before = GC.GetAllocatedBytesForCurrentThread();
        int packets = 0;
        for (int i = 0; i < 200; i++)
        {
            packets += Run(format, large, payload, frame) + Run(format, small, payload, frame);
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.Equal(200 * warm, packets);
    }

    private static int Run(RtpVideoPayloadFormat format, in EncodedVideoFrame source, byte[] payload, byte[] frame)
    {
        if (format.Packetizer.Begin(source, Limits(100)) != VideoCodecStatus.Success)
        {
            throw new InvalidOperationException("The frame was refused.");
        }

        int packets = 0;
        var assembly = new RtpVideoFrameAssembly(frame);
        while (format.Packetizer.TryNext(payload, out int length, out bool marker))
        {
            if (!format.Depacketizer.TryParse(payload.AsSpan(0, length), marker, out RtpVideoPacketInfo info) ||
                !assembly.TryAdd(info))
            {
                throw new InvalidOperationException("The packet was refused.");
            }

            foreach (H264RtpNalUnit unit in info.EnumerateNalUnits())
            {
                _ = unit.Type;
            }

            packets++;
        }

        return packets;
    }
}

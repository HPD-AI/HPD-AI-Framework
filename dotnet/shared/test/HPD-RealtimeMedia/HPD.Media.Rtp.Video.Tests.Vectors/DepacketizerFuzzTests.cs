#nullable enable

using HPD.Video.Codecs;
using static HPD.Media.Rtp.Video.Tests.Vectors.VideoTestData;

namespace HPD.Media.Rtp.Video.Tests.Vectors;

public sealed class DepacketizerFuzzTests
{
    private const int Payloads = 100_000;

    [Fact]
    public void Vp8_SurvivesRandomPayloads() => Fuzz(new Vp8RtpDepacketizer(), 7741, []);

    [Theory]
    [InlineData(H264PacketizationMode.SingleNal)]
    [InlineData(H264PacketizationMode.NonInterleaved)]
    public void H264_SurvivesRandomPayloads(H264PacketizationMode mode) =>
        Fuzz(new H264RtpDepacketizer(mode), 6184, [StapA(0x78, Sps720, Pps, [0x65, 0x88]), Sps720, [0x7C, 0x85, 1, 2]]);

    // Half of the payloads are random bytes; the rest are random bytes behind a likely first byte, or a good payload damaged.
    private static void Fuzz(IRtpVideoDepacketizer depacketizer, int seed, byte[][] seeds)
    {
        var random = new Random(seed);
        byte[] destination = new byte[2_000];
        int accepted = 0;
        for (int i = 0; i < Payloads; i++)
        {
            byte[] payload;
            if (seeds.Length > 0 && i % 4 == 0)
            {
                byte[] source = seeds[random.Next(seeds.Length)];
                payload = source[..random.Next(source.Length + 1)];
                for (int damage = random.Next(3); damage > 0 && payload.Length > 0; damage--)
                {
                    payload[random.Next(payload.Length)] = (byte)random.Next(256);
                }
            }
            else
            {
                payload = new byte[random.Next(random.Next(4) == 0 ? 200 : 16)];
                random.NextBytes(payload);
                if (payload.Length > 0 && i % 4 == 1)
                {
                    payload[0] = (byte)(random.Next(2) == 0 ? 24 + (random.Next(2) * 4) : 0x90);
                }
            }

            if (!depacketizer.TryParse(payload, marker: random.Next(2) == 0, out RtpVideoPacketInfo info))
            {
                continue;
            }

            accepted++;
            destination.AsSpan().Fill(0xEE);
            Assert.InRange(info.MaxFrameDataLength, 0, destination.Length - 1);
            var assembly = new RtpVideoFrameAssembly(destination.AsSpan(0, info.MaxFrameDataLength));
            Assert.True(assembly.TryAdd(info) || (info.IsFragment && !info.FuStart));
            Assert.InRange(assembly.Length, 0, info.MaxFrameDataLength);
            Assert.Equal(0xEE, destination[assembly.Length]);
            int units = 0;
            foreach (H264RtpNalUnit unit in info.EnumerateNalUnits())
            {
                Assert.True(unit.Data.Length <= payload.Length);
                units++;
            }

            Assert.Equal(info.NalUnitCount, units);
        }

        Assert.InRange(accepted, Payloads / 20, Payloads);
    }
}

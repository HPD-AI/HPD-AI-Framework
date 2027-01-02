#nullable enable

using HPD.Video.Codecs;

namespace HPD.Media.Rtp.Video.Tests.Vectors;

public sealed class Vp8DescriptorTests
{
    private readonly Vp8RtpDepacketizer depacketizer = new();

    // RFC 7741 section 4.6.1: a keyframe in one packet, 7-bit PictureID 17. The picture is 640x360.
    [Fact]
    public void Rfc7741_4_6_1_KeyFrameInOnePacket()
    {
        byte[] payload = Convert.FromHexString("90801110" + "00009d012a80026801");

        Assert.True(depacketizer.TryParse(payload, marker: true, out RtpVideoPacketInfo info));

        Vp8RtpDescriptor descriptor = info.Vp8!.Value;
        Assert.Equal(VideoEncoding.Vp8, info.Encoding);
        Assert.True(info.Marker);
        Assert.True(info.FrameStartCandidate);
        Assert.True(info.IsKeyFrameStart);
        Assert.Equal((640, 360), (info.Width, info.Height));
        Assert.Equal((ushort)17, descriptor.PictureId);
        Assert.False(descriptor.HasLongPictureId);
        Assert.False(descriptor.NonReference);
        Assert.Equal(10, info.MaxFrameDataLength);
    }

    // RFC 7741 section 4.6.2: an interframe with X = 0.
    [Fact]
    public void Rfc7741_4_6_2_InterFrameWithoutPictureId()
    {
        Assert.True(depacketizer.TryParse([0x10, 0x11, 0x00, 0x00, 0xAA], marker: true, out RtpVideoPacketInfo info));

        Assert.Null(info.Vp8!.Value.PictureId);
        Assert.True(info.FrameStartCandidate);
        Assert.False(info.IsKeyFrameStart);
        Assert.Equal((0, 0), (info.Width, info.Height));
        Assert.Equal(4, info.MaxFrameDataLength);
    }

    // RFC 7741 sections 4.6.3 and 4.6.4: the second packet starts partition 1, which is not a frame start.
    [Theory]
    [InlineData("90801111000" + "0bb", true, 0)]
    [InlineData("918011bbcc", false, 1)]
    [InlineData("818011bbcc", false, 1)]
    public void Rfc7741_4_6_3_PartitionsInSeparatePackets(string hex, bool frameStart, int partition)
    {
        Assert.True(depacketizer.TryParse(Convert.FromHexString(hex), marker: false, out RtpVideoPacketInfo info));

        Assert.Equal(frameStart, info.FrameStartCandidate);
        Assert.False(info.IsKeyFrameStart);
        Assert.Equal(partition, info.Vp8!.Value.PartitionId);
        Assert.Equal((ushort)17, info.Vp8!.Value.PictureId);
    }

    [Fact]
    public void RoundTripsEveryExtensionCombination()
    {
        byte[] buffer = new byte[8];
        int count = 0;
        for (int flags = 0; flags < 128; flags++)
        {
            bool pictureId = (flags & 1) != 0;
            bool longId = (flags & 2) != 0;
            bool tl0 = (flags & 4) != 0;
            bool tid = (flags & 8) != 0;
            bool keyIndex = (flags & 16) != 0;
            var descriptor = new Vp8RtpDescriptor
            {
                NonReference = (flags & 32) != 0,
                StartOfPartition = (flags & 64) != 0,
                PartitionId = (byte)(flags % 8),
                PictureId = pictureId ? (ushort)(longId ? 0x7ABC : 0x5A) : null,
                HasLongPictureId = pictureId && longId,
                Tl0PicIdx = tl0 ? (byte)0xC3 : null,
                TemporalId = tid ? (byte)2 : null,
                LayerSync = tid || keyIndex,
                KeyIndex = keyIndex ? (byte)29 : null,
            };

            bool written = descriptor.TryWrite(buffer, out int length);

            // TL0PICIDX needs a temporal layer (RFC 7741 section 4.2).
            Assert.Equal(!tl0 || tid, written);
            if (!written)
            {
                continue;
            }

            Assert.Equal(descriptor.Length, length);
            Assert.True(Vp8RtpDescriptor.TryParse(buffer.AsSpan(0, length), out Vp8RtpDescriptor parsed, out int parsedLength));
            Assert.Equal(length, parsedLength);
            Assert.Equal(descriptor, parsed);

            // Every shorter prefix is truncated.
            for (int shorter = 0; shorter < length; shorter++)
            {
                Assert.False(Vp8RtpDescriptor.TryParse(buffer.AsSpan(0, shorter), out _, out _));
            }

            count++;
        }

        Assert.Equal(96, count);
    }

    [Fact]
    public void Write_RefusesValuesItCannotCarry()
    {
        byte[] buffer = new byte[8];

        Assert.False(new Vp8RtpDescriptor { PartitionId = 8 }.TryWrite(buffer, out _));
        Assert.False(new Vp8RtpDescriptor { PictureId = 0x80 }.TryWrite(buffer, out _));
        Assert.False(new Vp8RtpDescriptor { PictureId = 0x8000, HasLongPictureId = true }.TryWrite(buffer, out _));
        Assert.False(new Vp8RtpDescriptor { TemporalId = 4 }.TryWrite(buffer, out _));
        Assert.False(new Vp8RtpDescriptor { KeyIndex = 32 }.TryWrite(buffer, out _));
        Assert.False(new Vp8RtpDescriptor { Tl0PicIdx = 1 }.TryWrite(buffer, out _));
        Assert.False(new Vp8RtpDescriptor { LayerSync = true }.TryWrite(buffer, out _));
        Assert.False(new Vp8RtpDescriptor { PictureId = 1 }.TryWrite(new byte[2], out int written));
        Assert.Equal(0, written);
    }

    [Fact]
    public void Parse_IgnoresReservedBits()
    {
        // Both R bits of the first byte and the RSV nibble of the extension byte are set.
        Assert.True(depacketizer.TryParse(Convert.FromHexString("d88f11" + "110000"), marker: false, out RtpVideoPacketInfo info));

        Vp8RtpDescriptor descriptor = info.Vp8!.Value;
        Assert.Equal((ushort)17, descriptor.PictureId);
        Assert.True(descriptor.StartOfPartition);
        Assert.Equal(0, descriptor.PartitionId);
        Assert.Equal(3, info.MaxFrameDataLength);
    }

    [Fact]
    public void Parse_AcceptsTl0PicIdxWithoutTemporalLayer()
    {
        Assert.True(depacketizer.TryParse(Convert.FromHexString("904005" + "110000"), marker: false, out RtpVideoPacketInfo info));

        Assert.Equal((byte)5, info.Vp8!.Value.Tl0PicIdx);
        Assert.Null(info.Vp8!.Value.TemporalId);
    }

    [Fact]
    public void Parse_IgnoresTheTemporalIdOfAKeyIndexByte()
    {
        Assert.True(depacketizer.TryParse(Convert.FromHexString("9010e7" + "110000"), marker: false, out RtpVideoPacketInfo info));

        Assert.Null(info.Vp8!.Value.TemporalId);
        Assert.Equal((byte)7, info.Vp8!.Value.KeyIndex);
        Assert.True(info.Vp8!.Value.LayerSync);
    }

    [Fact]
    public void Parse_IgnoresTheScaleBitsOfTheSize()
    {
        Assert.True(depacketizer.TryParse(Convert.FromHexString("10" + "1000009d012a80c268c1"), marker: true, out RtpVideoPacketInfo info));

        Assert.Equal((640, 360), (info.Width, info.Height));
    }

    [Theory]
    [InlineData("")] // nothing
    [InlineData("80")] // X without the extension byte
    [InlineData("9080")] // I without a PictureID
    [InlineData("908080")] // a 15-bit PictureID cut short
    [InlineData("9040")] // L without TL0PICIDX
    [InlineData("9020")] // T without its byte
    [InlineData("9010")] // K without its byte
    [InlineData("10")] // an empty VP8 payload
    [InlineData("908011")] // an empty VP8 payload after a descriptor
    [InlineData("101000009d012a800268")] // a keyframe start of 9 bytes
    [InlineData("101000009d012b80026801")] // a wrong start code
    [InlineData("101100")] // a delta start of 2 bytes
    public void Parse_RejectsTruncation(string hex)
    {
        Assert.False(depacketizer.TryParse(Convert.FromHexString(hex), marker: true, out _));
    }

    [Theory]
    [InlineData("00aa")] // not the start of a partition
    [InlineData("1100")] // the start of partition 1
    public void Parse_DoesNotCheckThePayloadHeaderOfOtherPackets(string hex)
    {
        Assert.True(depacketizer.TryParse(Convert.FromHexString(hex), marker: false, out RtpVideoPacketInfo info));

        Assert.False(info.FrameStartCandidate);
        Assert.False(info.IsKeyFrameStart);
    }

    [Fact]
    public void AnAssembly_RefusesASmallDestination()
    {
        Assert.True(depacketizer.TryParse([0x00, 1, 2, 3], marker: false, out RtpVideoPacketInfo info));

        var assembly = new RtpVideoFrameAssembly(new byte[2]);
        Assert.False(assembly.TryAdd(info));
        Assert.Equal(0, assembly.Length);
        Assert.Equal(0, info.NalUnitCount);
        Assert.False(info.EnumerateNalUnits().MoveNext());
    }
}

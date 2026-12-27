#nullable enable

using HPD.Video.Codecs;

namespace HPD.Video.Codecs.Tests;

public sealed class H264SliceHeaderTests
{
    private const byte Slice = 0x41;
    private const byte Idr = 0x65;

    [Theory]
    [InlineData(Idr, 0u, 7u, 0u, H264SliceType.I)]
    [InlineData(Idr, 3599u, 2u, 255u, H264SliceType.I)]
    [InlineData(Idr, 0u, 9u, 1u, H264SliceType.Si)]
    [InlineData(Slice, 0u, 0u, 0u, H264SliceType.P)]
    [InlineData(Slice, 36_863u, 6u, 31u, H264SliceType.B)]
    [InlineData(Slice, 120u, 3u, 7u, H264SliceType.Sp)]
    [InlineData(Slice, 32_767u, 0u, 255u, H264SliceType.P)] // The longest runs of zero bits the fields can hold.
    public void TheFirstThreeFieldsAreRead(byte nalHeader, uint firstMacroblock, uint sliceType, uint ppsId, H264SliceType type)
    {
        byte[] unit = Build(nalHeader, firstMacroblock, sliceType, ppsId);

        Assert.True(H264SliceHeader.TryParse(unit[0], unit.AsSpan(1), out H264SliceHeader header));

        Assert.Equal((int)firstMacroblock, header.FirstMacroblock);
        Assert.Equal(type, header.SliceType);
        Assert.Equal((int)ppsId, header.PpsId);
    }

    [Fact]
    public void ALeadingPartIsEnoughAndAShorterOneIsRefused()
    {
        byte[] unit = Build(Idr, 32_767, 7, 255, tail: 40);
        ReadOnlySpan<byte> data = unit.AsSpan(1);
        int needed = 0;
        while (!H264SliceHeader.TryParse(Idr, data[..needed], out _))
        {
            needed++;
        }

        Assert.InRange(needed, 6, 9);
        for (int length = needed; length <= data.Length; length++)
        {
            Assert.True(H264SliceHeader.TryParse(Idr, data[..length], out H264SliceHeader header));
            Assert.Equal((32_767, 255), (header.FirstMacroblock, header.PpsId));
        }
    }

    [Theory]
    [InlineData(Slice, 36_864u, 0u, 0u)] // Past the largest picture.
    [InlineData(Slice, 0u, 10u, 0u)]     // No such slice type.
    [InlineData(Slice, 0u, 0u, 256u)]    // No such PPS id.
    [InlineData(Idr, 0u, 0u, 0u)]        // An IDR slice is I or SI (section 7.4.3).
    [InlineData(Idr, 0u, 6u, 0u)]
    public void ValuesOutOfRangeAreRefused(byte nalHeader, uint firstMacroblock, uint sliceType, uint ppsId)
    {
        byte[] unit = Build(nalHeader, firstMacroblock, sliceType, ppsId);

        Assert.False(H264SliceHeader.TryParse(unit[0], unit.AsSpan(1), out _));
    }

    [Theory]
    [InlineData((byte)0x67)] // SPS
    [InlineData((byte)0x42)] // Data partition A
    [InlineData((byte)0x7C)] // FU-A indicator
    [InlineData((byte)0xC1)] // forbidden_zero_bit
    public void OtherUnitsAreRefused(byte nalHeader)
    {
        byte[] unit = Build(nalHeader, 0, 7, 0);

        Assert.False(H264SliceHeader.TryParse(unit[0], unit.AsSpan(1), out _));
    }

    [Fact]
    public void HostileInputNeverThrows()
    {
        Assert.False(H264SliceHeader.TryParse(Slice, [], out _));
        Assert.False(H264SliceHeader.TryParse(Slice, new byte[64], out _)); // An endless Exp-Golomb code.
        var random = new Random(1);
        var data = new byte[24];
        for (int round = 0; round < 200_000; round++)
        {
            random.NextBytes(data);
            data[random.Next(4)] = 0;
            if (H264SliceHeader.TryParse(round % 2 == 0 ? Slice : Idr, data.AsSpan(0, random.Next(data.Length + 1)), out H264SliceHeader header))
            {
                Assert.InRange(header.FirstMacroblock, 0, 36_863);
                Assert.InRange(header.PpsId, 0, 255);
            }
        }
    }

    [Fact]
    public void Parsing_AllocatesNothing()
    {
        byte[] unit = Build(Idr, 3_600, 7, 3);
        H264SliceHeader.TryParse(unit[0], unit.AsSpan(1), out _);

        long before = GC.GetAllocatedBytesForCurrentThread();
        int parsed = 0;
        for (int i = 0; i < 10_000; i++)
        {
            parsed += H264SliceHeader.TryParse(unit[0], unit.AsSpan(1), out _) ? 1 : 0;
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.Equal(10_000, parsed);
    }

    private static byte[] Build(byte nalHeader, uint firstMacroblock, uint sliceType, uint ppsId, int tail = 0)
    {
        NalBitWriter writer = new NalBitWriter().Ue(firstMacroblock).Ue(sliceType).Ue(ppsId);
        for (int i = 0; i < tail; i++)
        {
            writer.Bits(0x5A, 8);
        }

        return writer.ToNalUnit(nalHeader);
    }
}

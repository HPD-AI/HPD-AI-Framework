#nullable enable

namespace HPD.Video.Codecs.Tests;

public sealed class H264NalTests
{
    [Fact]
    public void Header_RoundTripsEveryByte()
    {
        for (int value = 0; value < 256; value++)
        {
            Assert.Equal((byte)value, H264NalHeader.Parse((byte)value).ToByte());
        }

        Assert.Equal(new H264NalHeader(false, 3, H264NalUnitType.Sps), H264NalHeader.Parse(0x67));
        Assert.Equal(new H264NalHeader(true, 0, H264NalUnitType.FuA), H264NalHeader.Parse(0x9C));
    }

    [Theory]
    [InlineData("000001aa", "aa")]
    [InlineData("00000001aa", "aa")]
    [InlineData("00000001aabb000001cc", "aabb,cc")]
    [InlineData("00000001aa00000001bb", "aa,bb")]
    [InlineData("000001aa0000000000000001bb0000", "aa,bb")] // trailing zero bytes
    [InlineData("ffff000001aa", "aa")] // bytes before the first start code
    [InlineData("000001000001aa", "aa")] // an empty unit
    [InlineData("000001aa000001", "aa")]
    [InlineData("000001650000030000015a", "65000003,5a")] // emulation prevention is not a start code
    [InlineData("aabbcc", "")]
    [InlineData("000001", "")]
    [InlineData("", "")]
    public void AnnexB_YieldsEachUnit(string hex, string expected)
    {
        byte[] data = Convert.FromHexString(hex);
        var units = new List<string>();
        foreach (ReadOnlySpan<byte> unit in H264Nal.EnumerateAnnexB(data))
        {
            units.Add(Convert.ToHexStringLower(unit));
        }

        Assert.Equal(expected, string.Join(',', units));
    }

    [Fact]
    public void AnnexB_ReportsWhereEachUnitBegins()
    {
        byte[] data = Convert.FromHexString("0000000167aa0000000168bb");
        var offsets = new List<int>();
        H264AnnexBEnumerator units = H264Nal.EnumerateAnnexB(data);
        while (units.MoveNext())
        {
            offsets.Add(units.CurrentOffset);
        }

        Assert.Equal([4, 10], offsets);
    }

    [Theory]
    [InlineData("00000300", "000000")]
    [InlineData("00000301", "000001")]
    [InlineData("0000030000030000", "000000000000")]
    [InlineData("000003", "0000")]
    [InlineData("00030000", "00030000")]
    [InlineData("0000000300", "00000000")]
    [InlineData("0102", "0102")]
    public void EmulationPrevention_IsRemoved(string hex, string expected)
    {
        byte[] source = Convert.FromHexString(hex);
        byte[] destination = new byte[source.Length];

        Assert.True(H264Nal.TryRemoveEmulationPrevention(source, destination, out int written));

        Assert.Equal(expected, Convert.ToHexStringLower(destination.AsSpan(0, written)));
    }

    [Fact]
    public void EmulationPrevention_RefusesASmallDestination()
    {
        Assert.False(H264Nal.TryRemoveEmulationPrevention([1, 2, 3], new byte[2], out int written));
        Assert.Equal(2, written);
    }

    [Fact]
    public void Scanning_AllocatesNothing()
    {
        byte[] stream = Convert.FromHexString("000000016742c01f0000000168ce3c800000016588840000030100");
        byte[] destination = new byte[stream.Length];
        int count = Scan(stream, destination);

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1_000; i++)
        {
            count += Scan(stream, destination);
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.Equal(3 * 1_001, count);

        static int Scan(byte[] stream, byte[] destination)
        {
            int count = 0;
            foreach (ReadOnlySpan<byte> unit in H264Nal.EnumerateAnnexB(stream))
            {
                H264Nal.TryRemoveEmulationPrevention(unit, destination, out _);
                count++;
            }

            return count;
        }
    }

    [Theory]
    [InlineData("68ce3c80", 0, 0)]
    [InlineData("68ee3c80", 0, 0)]
    public void Pps_ReadsTheIdentifiersOpenH264Writes(string hex, int id, int spsId)
    {
        Assert.True(H264Pps.TryParse(Convert.FromHexString(hex), out H264Pps pps));
        Assert.Equal((id, spsId), (pps.Id, pps.SpsId));
    }

    [Theory]
    [InlineData(255u, 31u, true)]
    [InlineData(2u, 1u, true)]
    [InlineData(256u, 0u, false)]
    [InlineData(0u, 32u, false)]
    public void Pps_HoldsTheIdentifiersToTheirRanges(uint id, uint spsId, bool valid)
    {
        byte[] nal = new NalBitWriter().Ue(id).Ue(spsId).ToNalUnit(0x68);

        Assert.Equal(valid, H264Pps.TryParse(nal, out H264Pps pps));
        if (valid)
        {
            Assert.Equal(((int)id, (int)spsId), (pps.Id, pps.SpsId));
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("68")]
    [InlineData("67ce3c80")]
    [InlineData("e8ce3c80")]
    [InlineData("6800")]
    public void Pps_RefusesAMalformedUnit(string hex) => Assert.False(H264Pps.TryParse(Convert.FromHexString(hex), out _));
}

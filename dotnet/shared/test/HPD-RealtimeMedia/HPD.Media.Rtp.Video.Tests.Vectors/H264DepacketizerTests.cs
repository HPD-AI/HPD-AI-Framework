#nullable enable

using HPD.Video.Codecs;
using static HPD.Media.Rtp.Video.Tests.Vectors.VideoTestData;

namespace HPD.Media.Rtp.Video.Tests.Vectors;

public sealed class H264DepacketizerTests
{
    private readonly H264RtpDepacketizer mode0 = new(H264PacketizationMode.SingleNal);
    private readonly H264RtpDepacketizer mode1 = new(H264PacketizationMode.NonInterleaved);

    [Fact]
    public void ReportsTheFactsOfASequenceParameterSet()
    {
        Assert.True(mode0.TryParse(Sps720, marker: false, out RtpVideoPacketInfo info));

        Assert.Equal(VideoEncoding.H264, info.Encoding);
        Assert.True(info.HasSps);
        Assert.False(info.HasPps);
        Assert.False(info.HasIdr);
        Assert.False(info.IsKeyFrameStart);
        Assert.False(info.IsFragment);
        Assert.False(info.Marker);
        Assert.Null(info.Vp8);
        Assert.True(info.FrameStartCandidate);
        Assert.Equal((1280, 720), (info.Width, info.Height));
        Assert.Equal(1, info.NalUnitCount);
        Assert.Equal(Sps720.Length + 4, info.MaxFrameDataLength);
    }

    [Fact]
    public void ParsesAStapAWithAUnitTypeItDoesNotKnow()
    {
        byte[] prefix = Nal(0x0E, 4);
        byte[] idr = [0x65, 0x88, 0x84];
        byte[] payload = StapA(0x78, Sps720, Pps, prefix, idr);

        Assert.True(mode1.TryParse(payload, marker: true, out RtpVideoPacketInfo info));

        Assert.True(info.HasSps && info.HasPps && info.HasIdr);
        Assert.Equal(4, info.NalUnitCount);
        Assert.Equal((1280, 720), (info.Width, info.Height));
        var types = new List<H264NalUnitType>();
        foreach (H264RtpNalUnit unit in info.EnumerateNalUnits())
        {
            Assert.True(unit.IsStart && unit.IsEnd);
            types.Add(unit.Type);
        }

        Assert.Equal([H264NalUnitType.Sps, H264NalUnitType.Pps, (H264NalUnitType)14, H264NalUnitType.Idr], types);
        byte[] frame = new byte[info.MaxFrameDataLength];
        Assert.True(new RtpVideoFrameAssembly(frame).TryAdd(info));
        Assert.Equal(AnnexB(Sps720, Pps, prefix, idr), frame);
    }

    [Theory]
    [InlineData("7c85aabb", true, false, "0000000165aabb")]
    [InlineData("7c05ccdd", false, false, "ccdd")]
    [InlineData("7c45ee", false, true, "ee")]
    [InlineData("7c25ee", false, false, "ee")] // the R bit is ignored
    [InlineData("7c85", true, false, "0000000165")] // an empty fragment
    public void ReadsAFragment(string hex, bool start, bool end, string frameData)
    {
        Assert.True(mode1.TryParse(Convert.FromHexString(hex), marker: end, out RtpVideoPacketInfo info));

        Assert.True(info.IsFragment);
        Assert.Equal((start, end), (info.FuStart, info.FuEnd));
        Assert.True(info.HasIdr);
        Assert.Equal(1, info.NalUnitCount);
        byte[] frame = new byte[100];
        var assembly = new RtpVideoFrameAssembly(frame);
        if (!start)
        {
            // Of its own it continues nothing.
            Assert.False(assembly.TryAdd(info));
            Assert.True(mode1.TryParse([0x7C, 0x85], marker: false, out RtpVideoPacketInfo before));
            Assert.True(assembly.TryAdd(before));
        }

        int length = assembly.Length;
        Assert.True(assembly.TryAdd(info));
        Assert.Equal(end, assembly.IsWhole);
        Assert.Equal((info.MaxFrameDataLength, frameData), (assembly.Length - length, Convert.ToHexStringLower(frame.AsSpan(length, assembly.Length - length))));
        foreach (H264RtpNalUnit unit in info.EnumerateNalUnits())
        {
            Assert.Equal(0x65, unit.Header);
            Assert.Equal((start, end), (unit.IsStart, unit.IsEnd));
        }
    }

    [Fact]
    public void PassesTypes1To23()
    {
        for (int type = 1; type <= 23; type++)
        {
            Assert.True(mode0.TryParse([(byte)type, 0x80], marker: false, out _));
            Assert.True(mode1.TryParse(StapA(0x18, [(byte)type, 0x80]), marker: false, out _));
            Assert.True(mode1.TryParse([0x1C, (byte)(0x80 | type), 0x80], marker: false, out _));
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(25)]
    [InlineData(26)]
    [InlineData(27)]
    [InlineData(29)]
    [InlineData(30)]
    [InlineData(31)]
    public void RejectsTheOtherTypes(int type)
    {
        Assert.False(mode0.TryParse([(byte)type, 1, 2], marker: false, out _));
        Assert.False(mode1.TryParse([(byte)type, 1, 2], marker: false, out _));
        Assert.False(mode1.TryParse(StapA(0x18, [(byte)type, 1]), marker: false, out _));
        Assert.False(mode1.TryParse([0x1C, (byte)(0x80 | type), 1], marker: false, out _));
    }

    [Theory]
    [InlineData("")]
    [InlineData("18")] // a STAP-A with nothing in it
    [InlineData("1800")] // half a length
    [InlineData("180000")] // a zero length
    [InlineData("18000241")] // an overrunning length
    [InlineData("180001410001")] // a later overrunning length
    [InlineData("18000141ff")] // a byte left over
    [InlineData("180001410000")] // a later zero length
    [InlineData("180001" + "18")] // a nested STAP-A
    [InlineData("180001" + "1c")] // an FU-A in a STAP-A
    [InlineData("1c")] // an FU-A of one byte
    [InlineData("1cc5aa")] // S and E both set
    [InlineData("1c98aa")] // a STAP-A in an FU-A
    [InlineData("1c9caa")] // an FU-A in an FU-A
    public void RejectsAMalformedPayload(string hex)
    {
        Assert.False(mode1.TryParse(Convert.FromHexString(hex), marker: true, out _));
    }

    [Fact]
    public void Mode0RejectsAggregationAndFragmentation()
    {
        byte[] stap = StapA(0x78, Sps720, Pps);
        byte[] fragment = [0x7C, 0x85, 1];

        Assert.True(mode1.TryParse(stap, marker: false, out _));
        Assert.True(mode1.TryParse(fragment, marker: false, out _));
        Assert.False(mode0.TryParse(stap, marker: false, out _));
        Assert.False(mode0.TryParse(fragment, marker: false, out _));
    }

    // ITU-T H.264 section 7.4.1.2.3; a slice's first_mb_in_slice is 0 when its first bit is 1.
    [Theory]
    [InlineData("4180", true)]
    [InlineData("4140", false)]
    [InlineData("6588", true)]
    [InlineData("6540", false)]
    [InlineData("0605", true)]
    [InlineData("0910", true)]
    [InlineData("0e00", true)]
    [InlineData("0a", false)]
    [InlineData("0cff", false)]
    [InlineData("1380", false)]
    [InlineData("7c8588", true)]
    [InlineData("7c8540", false)]
    [InlineData("7c4588", false)] // not the start of the unit
    public void SaysWhetherAFrameMayBeginWithThePacket(string hex, bool expected)
    {
        Assert.True(mode1.TryParse(Convert.FromHexString(hex), marker: false, out RtpVideoPacketInfo info));

        Assert.Equal(expected, info.FrameStartCandidate);
    }

    [Fact]
    public void AnUnreadableSequenceParameterSetGivesNoSize()
    {
        Assert.True(mode0.TryParse([0x67, 0x42], marker: false, out RtpVideoPacketInfo info));

        Assert.True(info.HasSps);
        Assert.Equal((0, 0), (info.Width, info.Height));
    }
}

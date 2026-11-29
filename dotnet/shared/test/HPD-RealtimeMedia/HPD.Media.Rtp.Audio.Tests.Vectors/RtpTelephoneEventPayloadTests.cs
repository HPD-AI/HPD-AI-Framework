#nullable enable

namespace HPD.Media.Rtp.Audio.Tests.Vectors;

public sealed class RtpTelephoneEventPayloadTests
{
    [Theory]
    [InlineData((byte)0, false, (byte)0, (ushort)0, new byte[] { 0x00, 0x00, 0x00, 0x00 })]
    [InlineData((byte)9, false, (byte)10, (ushort)400, new byte[] { 0x09, 0x0A, 0x01, 0x90 })]
    [InlineData((byte)11, true, (byte)10, (ushort)1600, new byte[] { 0x0B, 0x8A, 0x06, 0x40 })]
    [InlineData((byte)15, true, (byte)0, (ushort)0xFFFF, new byte[] { 0x0F, 0x80, 0xFF, 0xFF })]
    [InlineData((byte)255, false, (byte)63, (ushort)1, new byte[] { 0xFF, 0x3F, 0x00, 0x01 })]
    public void Payload_RoundTripsByteForByte(byte code, bool end, byte volume, ushort duration, byte[] expected)
    {
        var ev = new RtpTelephoneEvent(code, end, volume, duration);
        byte[] written = new byte[RtpTelephoneEvent.Size];

        Assert.True(ev.TryWrite(written));
        Assert.Equal(expected, written);
        Assert.True(RtpTelephoneEvent.TryRead(expected, out RtpTelephoneEvent read));
        Assert.Equal(ev, read);
    }

    [Fact]
    public void Volume63WithEnd_IsByte0xBF_AndReadsBackAs63()
    {
        // Under a 0xCF mask (SIPSorcery) E would leak into the volume on read and bits 4-5 would be
        // lost on write; 0x3F keeps the six-bit field intact.
        var ev = new RtpTelephoneEvent(5, End: true, Volume: 63, Duration: 800);
        byte[] written = new byte[4];

        Assert.True(ev.TryWrite(written));
        Assert.Equal(0xBF, written[1]);
        Assert.True(RtpTelephoneEvent.TryRead(written, out RtpTelephoneEvent read));
        Assert.True(read.End);
        Assert.Equal(63, read.Volume);
    }

    [Fact]
    public void Volume0WithEnd_IsByte0x80()
    {
        byte[] written = new byte[4];

        Assert.True(new RtpTelephoneEvent(1, true, 0, 160).TryWrite(written));
        Assert.Equal(0x80, written[1]);
        Assert.True(RtpTelephoneEvent.TryRead(written, out RtpTelephoneEvent read));
        Assert.Equal(0, read.Volume);
        Assert.True(read.End);
    }

    [Fact]
    public void ReservedBit_IsIgnoredOnRead()
    {
        // E=1, R=1, volume 10.
        Assert.True(RtpTelephoneEvent.TryRead([0x01, 0xCA, 0x00, 0xA0], out RtpTelephoneEvent read));

        Assert.True(read.End);
        Assert.Equal(10, read.Volume);
        Assert.Equal(160, read.Duration);
    }

    [Fact]
    public void Read_IgnoresBytesAfterTheFirstFour_AndRejectsShortPayloads()
    {
        Assert.True(RtpTelephoneEvent.TryRead([0x03, 0x0A, 0x00, 0xA0, 0xDE, 0xAD], out RtpTelephoneEvent read));
        Assert.Equal(new RtpTelephoneEvent(3, false, 10, 160), read);

        Assert.False(RtpTelephoneEvent.TryRead([0x03, 0x0A, 0x00], out _));
        Assert.False(RtpTelephoneEvent.TryRead([], out _));
    }

    [Fact]
    public void Write_RejectsShortDestinationsAndVolumesAbove63()
    {
        Assert.False(new RtpTelephoneEvent(1, false, 10, 160).TryWrite(new byte[3]));
        Assert.False(new RtpTelephoneEvent(1, false, 64, 160).TryWrite(new byte[4]));
    }

    [Theory]
    [InlineData("0-15", "0-15", 16)]
    [InlineData("0-16", "0-16", 17)]
    [InlineData("0-15,66,70", "0-15,66,70", 18)]
    [InlineData("0-15,66,70-72", "0-15,66,70-72", 20)]
    [InlineData("", "0-15", 16)]
    [InlineData("   ", "0-15", 16)]
    [InlineData(" 0 - 11 , 12-15 ", "0-15", 16)]
    [InlineData("70,71", "70-71", 2)]
    [InlineData("255", "255", 1)]
    [InlineData("0-255", "0-255", 256)]
    [InlineData("5,3,4,4-5", "3-5", 3)]
    public void EventSet_ParsesAndFormatsCanonically(string fmtp, string formatted, int count)
    {
        Assert.True(RtpEventSet.TryParse(fmtp, out RtpEventSet set));

        Assert.Equal(formatted, set.Format());
        Assert.Equal(count, set.Count);
        Assert.True(RtpEventSet.TryParse(set.Format(), out RtpEventSet again));
        Assert.Equal(set, again);
    }

    [Theory]
    [InlineData("0-")]
    [InlineData("-5")]
    [InlineData("15-0")]
    [InlineData("256")]
    [InlineData("0-256")]
    [InlineData("a-b")]
    [InlineData("0,,15")]
    [InlineData("0-15,")]
    [InlineData("1000")]
    [InlineData("0;15")]
    public void EventSet_RejectsMalformedLists(string fmtp)
    {
        Assert.False(RtpEventSet.TryParse(fmtp, out RtpEventSet set));
        Assert.True(set.IsEmpty);
    }

    [Fact]
    public void EventSet_ContainsAndIntersect()
    {
        Assert.True(RtpEventSet.TryParse("0-15,66,70-72", out RtpEventSet offered));
        Assert.True(RtpEventSet.TryParse("0-16,70", out RtpEventSet local));

        RtpEventSet answer = offered.Intersect(local);

        Assert.Equal("0-15,70", answer.Format());
        Assert.True(answer.Contains(15));
        Assert.False(answer.Contains(16));
        Assert.False(answer.Contains(66));
        Assert.False(answer.Contains(-1));
        Assert.False(answer.Contains(256));
        Assert.Equal("0-16,66,70-72", offered.Union(local).Format());
        Assert.True(RtpEventSet.Dtmf.Intersect(RtpEventSet.Range(66, 72)).IsEmpty);
        Assert.Equal(string.Empty, RtpEventSet.Empty.Format());
        Assert.Equal(RtpEventSet.Dtmf, RtpEventSet.Range(0, 15));
        Assert.Equal("63-64,127-128,191-192", RtpEventSet.Range(63, 64).Union(RtpEventSet.Range(127, 128)).Union(RtpEventSet.Range(191, 192)).Format());
    }

    [Fact]
    public void EventSet_FormatsTheLongestListWithoutTruncation()
    {
        RtpEventSet set = RtpEventSet.Empty;
        for (int ev = 0; ev <= 255; ev += 2)
        {
            set = set.Union(RtpEventSet.Range(ev, ev));
        }

        string text = set.Format();

        Assert.Equal(128, set.Count);
        Assert.StartsWith("0,2,4,", text, StringComparison.Ordinal);
        Assert.EndsWith(",252,254", text, StringComparison.Ordinal);
        Assert.True(RtpEventSet.TryParse(text, out RtpEventSet again));
        Assert.Equal(set, again);
        Assert.False(set.TryFormat(new char[10], out _));
    }
}

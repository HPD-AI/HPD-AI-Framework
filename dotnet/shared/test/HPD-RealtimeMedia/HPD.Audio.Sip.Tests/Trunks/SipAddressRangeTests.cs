#nullable enable

using System.Net;
using System.Net.Sockets;

namespace HPD.Audio.Sip.Tests.Trunks;

public sealed class SipAddressRangeTests
{
    [Theory]
    [InlineData("203.0.113.7", "203.0.113.7", 32)]
    [InlineData("54.172.60.0/30", "54.172.60.0/30", 30)]
    [InlineData(" 192.0.2.0/24 ", "192.0.2.0/24", 24)]
    [InlineData("192.0.2.77/24", "192.0.2.0/24", 24)]
    [InlineData("0.0.0.0/0", "0.0.0.0/0", 0)]
    [InlineData("2001:db8::/32", "2001:db8::/32", 32)]
    [InlineData("2001:db8::7", "2001:db8::7", 128)]
    [InlineData("2001:db8:ffff::1/48", "2001:db8:ffff::/48", 48)]
    [InlineData("::/0", "::/0", 0)]
    [InlineData("fe80::1%4", "fe80::1", 128)]
    public void Parse_AcceptsAddressesAndCidrs(string text, string expected, int prefix)
    {
        SipAddressRange range = SipAddressRange.Parse(text);

        Assert.Equal(expected, range.ToString());
        Assert.Equal(prefix, range.PrefixLength);
    }

    [Theory]
    [InlineData("::ffff:192.0.2.1", "192.0.2.1", 32)]
    [InlineData("::ffff:192.0.2.0/120", "192.0.2.0/24", 24)]
    [InlineData("::ffff:0.0.0.0/96", "0.0.0.0/0", 0)]
    public void Parse_MappedRangesBecomeIPv4(string text, string expected, int prefix)
    {
        SipAddressRange range = SipAddressRange.Parse(text);

        Assert.Equal(AddressFamily.InterNetwork, range.AddressFamily);
        Assert.Equal(expected, range.ToString());
        Assert.Equal(prefix, range.PrefixLength);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("example.com")]
    [InlineData("192.0.2.0/33")]
    [InlineData("2001:db8::/129")]
    [InlineData("192.0.2.0/")]
    [InlineData("192.0.2.0/-1")]
    [InlineData("192.0.2.0/08")]
    [InlineData("192.0.2.0/24/1")]
    [InlineData("192.0.2")]
    [InlineData("1")]
    [InlineData("0x7f.0.0.1")]
    [InlineData("010.0.0.1")]
    [InlineData("256.0.0.1")]
    [InlineData("[2001:db8::1]")]
    [InlineData("192.0.2.1 /24")]
    public void Parse_RefusesMalformedText(string text)
    {
        Assert.False(SipAddressRange.TryParse(text, out _));
        Assert.Throws<FormatException>(() => SipAddressRange.Parse(text));
    }

    [Theory]
    [InlineData("54.172.60.0/30", "54.172.60.0", true)]
    [InlineData("54.172.60.0/30", "54.172.60.3", true)]
    [InlineData("54.172.60.0/30", "54.172.60.4", false)]
    [InlineData("54.172.60.0/30", "54.172.59.255", false)]
    [InlineData("192.0.2.0/25", "192.0.2.127", true)]
    [InlineData("192.0.2.0/25", "192.0.2.128", false)]
    [InlineData("192.0.2.1", "192.0.2.1", true)]
    [InlineData("192.0.2.1", "192.0.2.2", false)]
    [InlineData("0.0.0.0/0", "203.0.113.200", true)]
    [InlineData("2001:db8::/32", "2001:db8:1234::1", true)]
    [InlineData("2001:db8::/32", "2001:db9::1", false)]
    [InlineData("2001:db8::/33", "2001:db8:7fff::1", true)]
    [InlineData("2001:db8::/33", "2001:db8:8000::1", false)]
    [InlineData("192.0.2.0/24", "2001:db8::1", false)]
    [InlineData("2001:db8::/32", "192.0.2.1", false)]
    [InlineData("::/0", "192.0.2.1", false)]
    public void Contains_TestsTheNetworkBits(string range, string address, bool expected)
    {
        Assert.Equal(expected, SipAddressRange.Parse(range).Contains(IPAddress.Parse(address)));
    }

    [Theory]
    [InlineData("192.0.2.0/24", "::ffff:192.0.2.9", true)]
    [InlineData("192.0.2.0/24", "::ffff:192.0.3.9", false)]
    [InlineData("::ffff:192.0.2.0/120", "192.0.2.200", true)]
    [InlineData("::ffff:192.0.2.0/120", "::ffff:192.0.2.200", true)]
    public void Contains_TreatsMappedAddressesAsIPv4(string range, string address, bool expected)
    {
        Assert.Equal(expected, SipAddressRange.Parse(range).Contains(IPAddress.Parse(address)));
    }

    [Fact]
    public void Contains_DualStackSocketPeer()
    {
        IPAddress peer = IPAddress.Parse("54.172.60.2").MapToIPv6();

        Assert.True(SipAddressRange.Parse("54.172.60.0/30").Contains(peer));
    }

    [Theory]
    [InlineData("10.0.0.0/8", "10.1.0.0/16", true)]
    [InlineData("10.1.0.0/16", "10.0.0.0/8", true)]
    [InlineData("10.0.0.0/16", "10.1.0.0/16", false)]
    [InlineData("192.0.2.1", "192.0.2.0/24", true)]
    [InlineData("192.0.2.1", "192.0.2.2", false)]
    [InlineData("0.0.0.0/0", "203.0.113.0/24", true)]
    [InlineData("2001:db8::/32", "2001:db8:1::/48", true)]
    [InlineData("2001:db8::/32", "192.0.2.0/24", false)]
    public void Overlaps_IsSymmetric(string a, string b, bool expected)
    {
        SipAddressRange x = SipAddressRange.Parse(a);
        SipAddressRange y = SipAddressRange.Parse(b);

        Assert.Equal(expected, x.Overlaps(y));
        Assert.Equal(expected, y.Overlaps(x));
    }

    [Fact]
    public void ContainsRange_RequiresTheWholeRange()
    {
        SipAddressRange wide = SipAddressRange.Parse("10.0.0.0/8");
        SipAddressRange narrow = SipAddressRange.Parse("10.1.0.0/16");

        Assert.True(wide.Contains(narrow));
        Assert.False(narrow.Contains(wide));
        Assert.True(wide.Contains(wide));
    }

    [Fact]
    public void Equality_ComparesNetworkAndPrefix()
    {
        Assert.Equal(SipAddressRange.Parse("192.0.2.77/24"), SipAddressRange.Parse("192.0.2.0/24"));
        Assert.Equal(SipAddressRange.Parse("::ffff:192.0.2.1"), SipAddressRange.Parse("192.0.2.1"));
        Assert.Equal(SipAddressRange.Parse("192.0.2.0/24").GetHashCode(), SipAddressRange.Parse("192.0.2.9/24").GetHashCode());
        Assert.NotEqual(SipAddressRange.Parse("192.0.2.0/24"), SipAddressRange.Parse("192.0.2.0/25"));
    }

    [Fact]
    public void Create_ChecksThePrefix()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => SipAddressRange.Create(IPAddress.Parse("192.0.2.0"), 33));
        Assert.Throws<ArgumentOutOfRangeException>(() => SipAddressRange.Create(IPAddress.Parse("192.0.2.0"), -1));
        Assert.Equal("192.0.2.0/24", SipAddressRange.Create(IPAddress.Parse("192.0.2.200"), 24).ToString());
        Assert.True(SipAddressRange.FromAddress(IPAddress.Parse("::ffff:203.0.113.5")).IsSingleAddress);
        Assert.Equal("203.0.113.5", SipAddressRange.FromAddress(IPAddress.Parse("::ffff:203.0.113.5")).ToString());
    }
}

#nullable enable

namespace HPD.Media.RtpTransport.Tests;

/// <summary>The CNAME of a transport (RFC 3550 section 6.5.1): the one it is given, or its own random one, and what it accepts.</summary>
public sealed class CanonicalNameTests
{
    [Fact]
    public async Task TheOptionsCanonicalName_IsTheTransportsCname()
    {
        await using TransportKit kit = TransportKit.Create();

        Assert.Equal("hpd-test", kit.Transport.CanonicalName);
    }

    [Fact]
    public async Task WithoutACanonicalName_EachTransportHasItsOwnRandomOne()
    {
        var time = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        await using RtpTransport first = RtpTransport.Create(TransportKit.Options(new FakePath(), time, configure: options => options with { CanonicalName = null }));
        await using RtpTransport second = RtpTransport.Create(TransportKit.Options(new FakePath(), time, configure: options => options with { CanonicalName = null }));

        Assert.False(string.IsNullOrWhiteSpace(first.CanonicalName));
        Assert.NotEqual(first.CanonicalName, second.CanonicalName);
    }

    [Theory]
    [InlineData("")]
    [InlineData("has space")]
    [InlineData("tab\there")]
    [InlineData(null)]
    public void ACanonicalNameThatCannotBeWritten_IsRefusedUpFront(string? invalid)
    {
        string value = invalid ?? new string('x', 256);
        var time = new ManualTimeProvider(DateTimeOffset.UnixEpoch);

        ArgumentException refused = Assert.Throws<ArgumentException>(() =>
            RtpTransport.Create(TransportKit.Options(new FakePath(), time, configure: options => options with { CanonicalName = value })));

        Assert.Equal("options.CanonicalName", refused.ParamName);
    }
}

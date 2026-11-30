#nullable enable

using HPD.Audio.Calls;
using HPD.Audio.Codecs;

namespace HPD.Audio.Carriers.Tests;

/// <summary>The common identity of a carrier call (AudioCall.From, To, Route) built from the carrier's start message.</summary>
public sealed class CarrierCallIdentityTests
{
    [Theory]
    [InlineData("+15551234567", "+15551234567")]
    [InlineData("15551234567", "+15551234567")]
    [InlineData("+1 (555) 123-4567", "+15551234567")]
    [InlineData("tel:+1-555-123-4567", "+15551234567")]
    public void Numbers_AreNormalizedToE164WithThePlus(string text, string expected)
    {
        AudioCallIdentity identity = CarrierAudioCall.IdentityOf(Info(from: text, to: "+15557654321"));

        Assert.Equal(expected, identity.From!.Number);
        Assert.Null(identity.From.Uri);
        Assert.Equal("+15557654321", identity.To!.Number);
    }

    [Theory]
    [InlineData("client:alice")]
    [InlineData("sip:alice@example.com")]
    [InlineData("anonymous")]
    [InlineData("*67")]
    public void TextThatIsNotAnE164Number_GoesInUri(string text)
    {
        AudioCallIdentity identity = CarrierAudioCall.IdentityOf(Info(from: text, to: null));

        Assert.Null(identity.From!.Number);
        Assert.Equal(text, identity.From.Uri);
        Assert.Null(identity.To);
    }

    [Fact]
    public void TheRoute_IsTheCarrierName()
    {
        AudioCallIdentity identity = CarrierAudioCall.IdentityOf(Info(from: null, to: " "));

        Assert.Equal("fake", identity.Route);
        Assert.Null(identity.From);
        Assert.Null(identity.To);
    }

    private static CarrierCallInfo Info(string? from, string? to) => new()
    {
        Carrier = "fake",
        CallId = "CA1",
        StreamId = "MZ1",
        From = from,
        To = to,
        MediaFormat = new EncodedAudioFormat { Encoding = AudioEncoding.Pcmu, SampleRate = 8000, ChannelCount = 1 }
    };
}

#nullable enable

using HPD.Audio.Calls;

namespace HPD.Audio.Calls.Tests;

public sealed class CallIdentityTests
{
    [Fact]
    public async Task Identity_IsWhatTheCallKindPassed_AndFixedForTheCall()
    {
        var from = new AudioCallParty { Number = "+15551234567", DisplayName = "Alice" };
        var to = new AudioCallParty { Uri = "sip:support@example.com" };

        await using var call = new TestCall("c1", new AudioCallIdentity("sip:acme", from, to));

        Assert.Equal("sip:acme", call.Route);
        Assert.Same(from, call.From);
        Assert.Same(to, call.To);
    }

    [Fact]
    public async Task Identity_PartiesAreOptional()
    {
        await using var call = new TestCall("c1", new AudioCallIdentity("webrtc"));

        Assert.Equal("webrtc", call.Route);
        Assert.Null(call.From);
        Assert.Null(call.To);
    }

    [Fact]
    public void Identity_NeedsARoute()
    {
        Assert.Throws<ArgumentNullException>(() => new TestCall("c1", new AudioCallIdentity(null!)));
        Assert.Throws<ArgumentException>(() => new TestCall("c1", new AudioCallIdentity(string.Empty)));
    }

    [Theory]
    [InlineData("+15551234567", "sip:a@b", "user", "Alice", "+15551234567")]
    [InlineData(null, "sip:a@b", "user", "Alice", "sip:a@b")]
    [InlineData(null, null, "user", "Alice", "user")]
    [InlineData(null, null, null, "Alice", "Alice")]
    [InlineData(null, null, null, null, "unknown")]
    public void Party_ToString_IsItsMostSpecificIdentity(string? number, string? uri, string? userId, string? displayName, string expected)
    {
        var party = new AudioCallParty { Number = number, Uri = uri, UserId = userId, DisplayName = displayName };

        Assert.Equal(expected, party.ToString());
    }

    [Fact]
    public void Party_HasValueEquality()
    {
        Assert.Equal(new AudioCallParty { Number = "+1555" }, new AudioCallParty { Number = "+1555" });
        Assert.NotEqual(new AudioCallParty { Number = "+1555" }, new AudioCallParty { Uri = "+1555" });
    }

    [Fact]
    public void DialRequest_DefaultsToNoParameters()
    {
        var request = new AudioCallDialRequest { To = "+15551234567" };

        Assert.Empty(request.Parameters);
        Assert.Null(request.Route);
        Assert.Null(request.From);
        Assert.Null(request.RingingTimeout);
        Assert.Null(request.DigitsAfterAnswer);
        Assert.Null(request.Id);
    }
}

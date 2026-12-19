#nullable enable

using HPD.Calls.Rtp;
using HPD.Calls;
using HPD.Audio.Rtp;
using HPD.Media.LiveKit;
using HPD.RealtimeMedia;

namespace HPD.Calls.LiveKit.Tests;

/// <summary>Options are checked up front, with messages that name the option; secrets never print.</summary>
public sealed class LiveKitOptionsTests
{
    private static LiveKitOptions Valid() => new()
    {
        Url = new Uri("wss://livekit.example.com"),
        ApiKey = "APIkey",
        ApiSecret = "secret-secret-secret-secret-secret",
        Calls = RealtimeMediaDefaults.LiveKit
    };

    [Fact]
    public void Defaults_AreTheDesignsDefaults()
    {
        LiveKitOptions options = Valid();
        options.Validate();
        Assert.Equal("livekit", options.RouteName);
        Assert.Equal("hpd-agent", options.IdentityPrefix);
        Assert.Equal(LiveKitParticipantKind.Agent, options.Kind);
        Assert.Equal([LiveKitParticipantKind.Standard, LiveKitParticipantKind.Sip], options.Participants.Kinds);
        Assert.Equal(LiveKitTrackVisibility.Private, options.TrackVisibility);
        Assert.False(options.LeaveWhenEmpty);
        Assert.Equal(TimeSpan.FromMinutes(1), options.ReconnectTimeout);
        Assert.Equal(TimeSpan.FromHours(6), options.TokenTimeToLive);
        Assert.True(options.Calls.Dtx);
        Assert.False(options.Calls.TelephoneEvents);
        Assert.NotNull(options.Calls.Scheduling);
        RtpAudioCodec opus = Assert.Single(options.Calls.Codecs);
        Assert.Equal("opus", opus.RtpMap.EncodingName);
    }

    [Theory]
    [InlineData("ftp://livekit.example.com", "options.Url")]
    [InlineData("livekit.example.com", "options.Url")]
    public void Url_MustBeAWebSocketOrHttpUrl(string url, string name)
    {
        ArgumentException error = Assert.ThrowsAny<ArgumentException>(() => (Valid() with { Url = new Uri(url, UriKind.RelativeOrAbsolute) }).Validate());
        Assert.Equal(name, error.ParamName);
    }

    [Fact]
    public void ApiKeyAndSecret_GoTogether_AndConfiguredRoomsNeedThem()
    {
        Assert.Equal("options.ApiSecret", Assert.Throws<ArgumentException>(() => (Valid() with { ApiSecret = null }).Validate()).ParamName);
        Assert.Equal("options.ApiKey", Assert.Throws<ArgumentException>(() => (Valid() with { ApiKey = null }).Validate()).ParamName);
        (Valid() with { ApiKey = null, ApiSecret = null }).Validate();
        Assert.Equal("options.ApiKey", Assert.Throws<ArgumentException>(() => (Valid() with { ApiKey = null, ApiSecret = null, Rooms = ["support"] }).Validate()).ParamName);
    }

    [Fact]
    public void Rooms_MustBeNamedOnce()
    {
        Assert.Contains("listed twice", Assert.Throws<ArgumentException>(() => (Valid() with { Rooms = ["a", "a"] }).Validate()).Message, StringComparison.Ordinal);
        Assert.Contains("no name", Assert.Throws<ArgumentException>(() => (Valid() with { Rooms = [" "] }).Validate()).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Kind_IsAgentOrStandard()
    {
        Assert.Equal("options.Kind", Assert.Throws<ArgumentOutOfRangeException>(() => (Valid() with { Kind = LiveKitParticipantKind.Sip }).Validate()).ParamName);
        (Valid() with { Kind = LiveKitParticipantKind.Standard }).Validate();
    }

    [Fact]
    public void Calls_MustCarryOpus()
    {
        LiveKitOptions options = Valid() with { Calls = RealtimeMediaDefaults.LiveKit with { Codecs = [RtpAudioCodec.Pcmu()] } };
        ArgumentException error = Assert.Throws<ArgumentException>(options.Validate);
        Assert.Equal("options.Calls.Codecs", error.ParamName);
        Assert.Contains("Opus", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Durations_MustBePositive()
    {
        Assert.Equal("options.ReconnectTimeout", Assert.Throws<ArgumentOutOfRangeException>(() => (Valid() with { ReconnectTimeout = TimeSpan.Zero }).Validate()).ParamName);
        Assert.Equal("options.TokenTimeToLive", Assert.Throws<ArgumentOutOfRangeException>(() => (Valid() with { TokenTimeToLive = TimeSpan.Zero }).Validate()).ParamName);
        Assert.Equal("options.Calls.GatheringTimeout", Assert.Throws<ArgumentOutOfRangeException>(() =>
            (Valid() with { Calls = RealtimeMediaDefaults.LiveKit with { GatheringTimeout = TimeSpan.Zero } }).Validate()).ParamName);
    }

    [Fact]
    public void ToString_NeverPrintsTheSecretOrAToken()
    {
        string printed = Valid().ToString();
        Assert.DoesNotContain("secret-secret", printed, StringComparison.Ordinal);
        Assert.Contains("(hidden)", printed, StringComparison.Ordinal);
        Assert.DoesNotContain("eyJ", new LiveKitJoinOptions { Token = "eyJhbGciOiJIUzI1NiJ9.e30.x" }.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Selection_TakesKindsAndThePredicate()
    {
        var selection = new LiveKitParticipantSelection { Predicate = p => p.Name == "Bob" };
        LiveKitParticipant bob = new("bob", "PA_b", "Bob", LiveKitParticipantKind.Standard, new Dictionary<string, string>(), null);
        Assert.True(selection.Selects(bob));
        Assert.False(selection.Selects(bob with { Name = "Robert" }));
        Assert.False(selection.Selects(bob with { Kind = LiveKitParticipantKind.Agent }));
        Assert.False(selection.Selects(bob with { Kind = LiveKitParticipantKind.Egress }));
        Assert.False(selection.Selects(bob with { Kind = LiveKitParticipantKind.Ingress }));
        Assert.True(new LiveKitParticipantSelection().Selects(bob with { Kind = LiveKitParticipantKind.Sip }));
    }

    [Theory]
    [InlineData("lk:support:bob", "lk:support:bob")]
    [InlineData("lk:support:Bob Smith", null)]
    [InlineData("lk:support:josé", null)]
    public void TrackCid_IsTheCallId_WhenItIsAnMsidToken_ElseAStableHash(string callId, string? expected)
    {
        string cid = LiveKitMedia.TrackCid(callId);
        if (expected is not null)
        {
            Assert.Equal(expected, cid);
        }
        else
        {
            Assert.Matches("^lk-[0-9a-f]{32}$", cid);
            Assert.Equal(cid, LiveKitMedia.TrackCid(callId));
        }
    }

    [Fact]
    public async Task JoiningWithoutATokenOrKey_SaysWhatIsMissing()
    {
        await using var host = new CallHost((_, _) => Task.CompletedTask);
        await using var rooms = new LiveKitRooms(host, Valid() with { ApiKey = null, ApiSecret = null });
        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(async () => await rooms.JoinAsync("room"));
        Assert.Contains("token", error.Message, StringComparison.Ordinal);
    }
}

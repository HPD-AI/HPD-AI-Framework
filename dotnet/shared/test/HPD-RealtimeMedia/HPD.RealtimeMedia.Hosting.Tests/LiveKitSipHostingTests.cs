#nullable enable

using System.Collections.Concurrent;
using System.Net;
using HPD.Audio.Calls;
using HPD.Audio.LiveKit;
using HPD.Media.LiveKit;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace HPD.RealtimeMedia.Hosting.Tests;

/// <summary>
/// The LiveKit server API and SIP dialing in hosting (design T-S9 sections 8 and 9): the <c>Sip:*</c> keys with errors that
/// name them, the <see cref="LiveKitServerClient"/> registered per route over <c>IHttpClientFactory</c>, and the dialer on
/// the route's name when <c>Sip:TrunkId</c> is set.
/// </summary>
public sealed class LiveKitSipHostingTests
{
    private static Dictionary<string, string?> Base() => new()
    {
        ["LiveKit:Url"] = "wss://livekit.example.com",
        ["LiveKit:ApiKey"] = "APIkey",
        ["LiveKit:ApiSecret"] = "secret-of-at-least-thirty-two-characters"
    };

    private static LiveKitOptions Map(Dictionary<string, string?> values)
    {
        IConfigurationRoot configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var settings = new LiveKitSettings();
        configuration.GetSection("LiveKit").Bind(settings);
        return LiveKitSettingsMapper.Map(settings, "LiveKit", RealtimeMediaDefaults.LiveKit);
    }

    [Fact]
    public void SipKeys_MapToTheSipOptions()
    {
        Dictionary<string, string?> values = Base();
        values["LiveKit:Sip:TrunkId"] = "ST_abc";
        values["LiveKit:Sip:From"] = "+15550000000";
        values["LiveKit:Sip:RingingTimeout"] = "00:00:45";
        values["LiveKit:Sip:DialRoomPrefix"] = "outbound";
        values["LiveKit:Sip:RemoveOnHangUp"] = "false";
        LiveKitOptions options = Map(values);
        Assert.Equal("ST_abc", options.Sip!.TrunkId);
        Assert.Equal("+15550000000", options.Sip.From);
        Assert.Equal(TimeSpan.FromSeconds(45), options.Sip.RingingTimeout);
        Assert.Equal("outbound", options.Sip.DialRoomPrefix);
        Assert.False(options.RemoveSipOnHangUp);
        options.Validate();
    }

    [Fact]
    public void SipDefaults_DialOff_RemoveOn()
    {
        LiveKitOptions options = Map(Base());
        Assert.Null(options.Sip);
        Assert.True(options.RemoveSipOnHangUp);

        Dictionary<string, string?> values = Base();
        values["LiveKit:Sip:TrunkId"] = "ST_abc";
        LiveKitSipOptions sip = Map(values).Sip!;
        Assert.Null(sip.From);
        Assert.Equal(TimeSpan.FromSeconds(60), sip.RingingTimeout);
        Assert.Equal("hpd-call", sip.DialRoomPrefix);
        Assert.Equal(TimeSpan.FromMinutes(1), sip.DialRoomEmptyTimeout);
    }

    [Theory]
    [InlineData("LiveKit:Sip:From", "+15550000000", "LiveKit:Sip:From: set without Sip:TrunkId")]
    [InlineData("LiveKit:Sip:RingingTimeout", "00:00:30", "LiveKit:Sip:RingingTimeout: set without Sip:TrunkId")]
    [InlineData("LiveKit:Sip:DialRoomPrefix", "calls", "LiveKit:Sip:DialRoomPrefix: set without Sip:TrunkId")]
    [InlineData("LiveKit:Sip:RemoveOnHangUp", "sometimes", "LiveKit:Sip:RemoveOnHangUp: 'sometimes' is not true or false.")]
    public void SipKeysWithoutATrunk_AreReported(string key, string value, string message)
    {
        Dictionary<string, string?> values = Base();
        values[key] = value;
        ArgumentException error = Assert.Throws<ArgumentException>(() => Map(values));
        Assert.StartsWith(message, error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("LiveKit:Sip:RingingTimeout", "never", "LiveKit:Sip:RingingTimeout: 'never' is not a duration")]
    [InlineData("LiveKit:Sip:RingingTimeout", "00:00:00", "LiveKit:Sip:RingingTimeout: '00:00:00' must be a positive duration.")]
    [InlineData("LiveKit:Sip:RingingTimeout", "00:11:00", "LiveKit:Sip:RingingTimeout: '00:11:00' is longer than 00:10:00.")]
    public void BadSipValues_AreReported_WithTheirKey(string key, string value, string message)
    {
        Dictionary<string, string?> values = Base();
        values["LiveKit:Sip:TrunkId"] = "ST_abc";
        values[key] = value;
        ArgumentException error = Assert.Throws<ArgumentException>(() => Map(values));
        Assert.StartsWith(message, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ATrunkWithoutCredentials_IsReportedOnTheTrunkKey()
    {
        ArgumentException error = Assert.Throws<ArgumentException>(() => Map(new()
        {
            ["LiveKit:Url"] = "wss://livekit.example.com",
            ["LiveKit:Sip:TrunkId"] = "ST_abc"
        }));
        Assert.StartsWith("LiveKit:Sip:TrunkId: dialing through LiveKit SIP needs the API key and secret", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARouteWithATrunk_Dials_OnItsName_AndItsServerClientUsesTheHttpClientFactory()
    {
        var handler = new RecordingHandler();
        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        Dictionary<string, string?> values = Base();
        values["LiveKit:Sip:TrunkId"] = "ST_abc";
        builder.Configuration.AddInMemoryCollection(values);
        builder.Services.AddAudioCalls((_, _) => Task.CompletedTask).AddLiveKit(builder.Configuration.GetSection("LiveKit"));
        builder.Services.AddHttpClient("HPD.RealtimeMedia.LiveKit").ConfigurePrimaryHttpMessageHandler(() => handler);
        using IHost host = builder.Build();

        IAudioCallDialer dialer = host.Services.GetRequiredService<IAudioCallDialer>();
        Assert.Equal(["livekit"], dialer.Routes);
        LiveKitServerClient server = host.Services.GetRequiredService<LiveKitServerClient>();
        Assert.Same(server, host.Services.GetRequiredKeyedService<LiveKitServerClient>("livekit"));
        Assert.Same(server, host.Services.GetRequiredService<LiveKitRooms>().Server);

        Assert.Empty(await server.ListRoomsAsync());
        HttpRequestMessage sent = Assert.Single(handler.Requests);
        Assert.Equal("https://livekit.example.com/twirp/livekit.RoomService/ListRooms", sent.RequestUri!.AbsoluteUri);
        Assert.Equal("Bearer", sent.Headers.Authorization!.Scheme);
        Assert.Equal("application/protobuf", handler.ContentTypes.Single());

        // The request is validated by the dialer of the route.
        await Assert.ThrowsAsync<ArgumentException>(() => dialer.DialAsync(new AudioCallDialRequest { To = "sip:bob@example.com", Route = "livekit" }).AsTask());
    }

    [Fact]
    public void ARouteWithoutATrunk_DoesNotDial_AndOneWithoutCredentials_HasNoServerClient()
    {
        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["A:Url"] = "wss://a.example.com",
            ["A:ApiKey"] = "APIkey",
            ["A:ApiSecret"] = "secret",
            ["A:RouteName"] = "a",
            ["B:Url"] = "wss://b.example.com",
            ["B:RouteName"] = "b"
        });
        builder.Services.AddAudioCalls((_, _) => Task.CompletedTask)
            .AddLiveKit(builder.Configuration.GetSection("A"))
            .AddLiveKit(builder.Configuration.GetSection("B"));
        using IHost host = builder.Build();

        Assert.Empty(host.Services.GetRequiredService<IAudioCallDialer>().Routes);
        Assert.NotNull(host.Services.GetRequiredKeyedService<LiveKitServerClient>("a"));
        InvalidOperationException missing = Assert.Throws<InvalidOperationException>(() => host.Services.GetRequiredKeyedService<LiveKitServerClient>("b"));
        Assert.Contains("ApiKey and ApiSecret", missing.Message, StringComparison.Ordinal);
        Assert.Throws<InvalidOperationException>(() => host.Services.GetRequiredKeyedService<LiveKitServerClient>("c"));
    }

    [Fact]
    public void TwoDialingRoutes_DialOnTheirOwnNames()
    {
        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["A:Url"] = "wss://a.example.com",
            ["A:ApiKey"] = "APIkey",
            ["A:ApiSecret"] = "secret",
            ["A:RouteName"] = "livekit-cloud",
            ["A:Sip:TrunkId"] = "ST_a",
            ["B:Url"] = "wss://b.example.com",
            ["B:ApiKey"] = "APIkey",
            ["B:ApiSecret"] = "secret",
            ["B:RouteName"] = "livekit-onprem",
            ["B:Sip:TrunkId"] = "ST_b"
        });
        builder.Services.AddAudioCalls((_, _) => Task.CompletedTask)
            .AddLiveKit(builder.Configuration.GetSection("A"))
            .AddLiveKit(builder.Configuration.GetSection("B"));
        using IHost host = builder.Build();
        Assert.Equal(["livekit-cloud", "livekit-onprem"], host.Services.GetRequiredService<IAudioCallDialer>().Routes);
        Assert.NotSame(host.Services.GetRequiredKeyedService<LiveKitServerClient>("livekit-cloud"), host.Services.GetRequiredKeyedService<LiveKitServerClient>("livekit-onprem"));
    }

    [Fact]
    public async Task ATrunkWithoutCredentials_FailsTheStart_NamingTheKey()
    {
        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["LiveKit:Url"] = "wss://livekit.example.com",
            ["LiveKit:Sip:TrunkId"] = "ST_abc"
        });
        builder.Services.AddAudioCalls((_, _) => Task.CompletedTask).AddLiveKit(builder.Configuration.GetSection("LiveKit"));
        using IHost host = builder.Build();
        Exception error = await Assert.ThrowsAnyAsync<Exception>(() => host.StartAsync());
        Assert.Contains("LiveKit:Sip:TrunkId", error.Message, StringComparison.Ordinal);
    }

    /// <summary>Answers every request with an empty protobuf body (an empty message), recording what was sent.</summary>
    private sealed class RecordingHandler : HttpMessageHandler
    {
        public ConcurrentQueue<HttpRequestMessage> Requests { get; } = new();

        public ConcurrentQueue<string?> ContentTypes { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Enqueue(request);
            ContentTypes.Enqueue(request.Content?.Headers.ContentType?.MediaType);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) });
        }
    }
}

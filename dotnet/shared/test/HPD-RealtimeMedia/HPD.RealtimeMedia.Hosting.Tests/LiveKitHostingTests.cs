#nullable enable

using System.Collections.Concurrent;
using System.Net;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using HPD.Calls;
using HPD.Calls.LiveKit;
using HPD.Media.LiveKit;
using HPD.Media.RtpTransport;
using HPD.Media.WebRTC;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace HPD.RealtimeMedia.Hosting.Tests;

/// <summary>
/// <c>AddLiveKit</c> (design T-S9 sections 8 and 9): settings mapped to options with errors that name the key, validation,
/// startup warnings, the front end joining configured rooms with retries and leaving them on stop, the <c>livekit</c> health
/// check, and two routes side by side. Memberships are scripted, so no LiveKit server is needed.
/// </summary>
public sealed class LiveKitHostingTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    [Fact]
    public void EveryKey_MapsToItsOption()
    {
        LiveKitOptions options = Map(new()
        {
            ["LiveKit:Url"] = "wss://livekit.example.com",
            ["LiveKit:ApiKey"] = "APIkey",
            ["LiveKit:ApiSecret"] = "secret",
            ["LiveKit:RouteName"] = "rooms",
            ["LiveKit:Identity"] = "agent-1",
            ["LiveKit:IdentityPrefix"] = "support",
            ["LiveKit:Name"] = "Support Agent",
            ["LiveKit:Kind"] = "standard",
            ["LiveKit:Rooms:0"] = "support",
            ["LiveKit:Rooms:1"] = "sales",
            ["LiveKit:Participants:Kinds:0"] = "Sip",
            ["LiveKit:Participants:Kinds:1"] = "Agent",
            ["LiveKit:TrackVisibility"] = "Room",
            ["LiveKit:LeaveWhenEmpty"] = "true",
            ["LiveKit:ReconnectTimeout"] = "00:02:00",
            ["LiveKit:TokenTimeToLive"] = "01:00:00",
            ["LiveKit:Audio:Dtx"] = "false",
            ["LiveKit:Audio:Bitrate"] = "24000",
            ["LiveKit:Network:ForceRelay"] = "true",
            ["LiveKit:Network:IceServers:0:Url"] = "turns:turn.example.com:443?transport=tcp",
            ["LiveKit:Network:IceServers:0:UserName"] = "user",
            ["LiveKit:Network:IceServers:0:Credential"] = "pass",
            ["LiveKit:Network:Ports"] = "50000-50100",
            ["LiveKit:Network:BindAddress"] = "10.0.0.5",
            ["LiveKit:Network:AdvertisedAddress"] = "198.51.100.7",
            ["LiveKit:Network:GatheringTimeout"] = "00:00:03"
        });

        Assert.Equal(new Uri("wss://livekit.example.com"), options.Url);
        Assert.Equal("APIkey", options.ApiKey);
        Assert.Equal("secret", options.ApiSecret);
        Assert.Equal("rooms", options.RouteName);
        Assert.Equal("agent-1", options.Identity);
        Assert.Equal("support", options.IdentityPrefix);
        Assert.Equal("Support Agent", options.Name);
        Assert.Equal(LiveKitParticipantKind.Standard, options.Kind);
        Assert.Equal(["support", "sales"], options.Rooms);
        Assert.Equal([LiveKitParticipantKind.Sip, LiveKitParticipantKind.Agent], options.Participants.Kinds);
        Assert.Equal(LiveKitTrackVisibility.Room, options.TrackVisibility);
        Assert.True(options.LeaveWhenEmpty);
        Assert.Equal(TimeSpan.FromMinutes(2), options.ReconnectTimeout);
        Assert.Equal(TimeSpan.FromHours(1), options.TokenTimeToLive);
        Assert.False(options.Calls.Dtx);
        Assert.Equal("opus", Assert.Single(options.Calls.Codecs).RtpMap.EncodingName);
        Assert.Equal(IceGatheringPolicy.RelayOnly, options.Calls.IcePolicy);
        IceServerOptions server = Assert.Single(options.Calls.IceServers.ToArray());
        Assert.Equal("turns:turn.example.com:443?transport=tcp", server.Uri.OriginalString);
        Assert.Equal("user", server.Username);
        Assert.Equal("pass", server.Credential);
        Assert.Equal(50000, options.Calls.Ports!.First);
        Assert.Equal(50100, options.Calls.Ports.Last);
        Assert.Equal(IPAddress.Parse("10.0.0.5"), options.Calls.BindAddress);
        Assert.Equal(IPAddress.Parse("198.51.100.7"), options.Calls.AdvertisedAddress);
        Assert.Equal(TimeSpan.FromSeconds(3), options.Calls.GatheringTimeout);
        options.Validate();
    }

    [Fact]
    public void Defaults_FollowTheDesign()
    {
        LiveKitOptions options = Map(new() { ["LiveKit:Url"] = "wss://livekit.example.com" });
        Assert.Equal("livekit", options.RouteName);
        Assert.Null(options.ApiKey);
        Assert.Null(options.Identity);
        Assert.Equal("hpd-agent", options.IdentityPrefix);
        Assert.Equal(LiveKitParticipantKind.Agent, options.Kind);
        Assert.Empty(options.Rooms);
        Assert.Equal([LiveKitParticipantKind.Standard, LiveKitParticipantKind.Sip], options.Participants.Kinds);
        Assert.Equal(LiveKitTrackVisibility.Private, options.TrackVisibility);
        Assert.False(options.LeaveWhenEmpty);
        Assert.Equal(TimeSpan.FromMinutes(1), options.ReconnectTimeout);
        Assert.Equal(TimeSpan.FromHours(6), options.TokenTimeToLive);
        Assert.True(options.Calls.Dtx);
        Assert.Equal(IceGatheringPolicy.All, options.Calls.IcePolicy);
    }

    [Theory]
    [InlineData("LiveKit:Url", "", "LiveKit:Url: the LiveKit server URL is required")]
    [InlineData("LiveKit:Url", "ftp://livekit.example.com", "LiveKit:Url: 'ftp://livekit.example.com' is not a wss, ws, https or http URL.")]
    [InlineData("LiveKit:Kind", "Sip", "LiveKit:Kind: 'Sip' is not Agent or Standard.")]
    [InlineData("LiveKit:Kind", "Robot", "LiveKit:Kind: 'Robot' is not one of")]
    [InlineData("LiveKit:Participants:Kinds:0", "Caller", "LiveKit:Participants:Kinds:0: 'Caller' is not one of")]
    [InlineData("LiveKit:TrackVisibility", "Public", "LiveKit:TrackVisibility: 'Public' is not one of Private, Room.")]
    [InlineData("LiveKit:LeaveWhenEmpty", "sometimes", "LiveKit:LeaveWhenEmpty: 'sometimes' is not true or false.")]
    [InlineData("LiveKit:ReconnectTimeout", "soon", "LiveKit:ReconnectTimeout: 'soon' is not a duration")]
    [InlineData("LiveKit:TokenTimeToLive", "-00:01:00", "LiveKit:TokenTimeToLive: '-00:01:00' must be a positive duration.")]
    [InlineData("LiveKit:Audio:Bitrate", "1000", "LiveKit:Audio:Bitrate: 1000 is not from 6000 to 510000.")]
    [InlineData("LiveKit:Audio:Dtx", "maybe", "LiveKit:Audio:Dtx: 'maybe' is not true or false.")]
    [InlineData("LiveKit:Network:Ports", "9-1", "LiveKit:Network:Ports: '9-1' is not a port range")]
    [InlineData("LiveKit:Network:BindAddress", "localhost", "LiveKit:Network:BindAddress: 'localhost' is not an IP address.")]
    [InlineData("LiveKit:Network:IceServers:0:Url", "http://turn.example.com", "LiveKit:Network:IceServers:0:Url: 'http://turn.example.com'")]
    [InlineData("LiveKit:Network:ForceRelay", "yes", "LiveKit:Network:ForceRelay: 'yes' is not true or false.")]
    public void BadValues_AreReported_WithTheirKey(string key, string value, string message)
    {
        var values = new Dictionary<string, string?> { ["LiveKit:Url"] = "wss://livekit.example.com", [key] = value };
        ArgumentException error = Assert.Throws<ArgumentException>(() => Map(values));
        Assert.StartsWith(message, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Credentials_GoTogether_AndConfiguredRoomsNeedThem_WithoutRepeatingTheSecret()
    {
        ArgumentException noKey = Assert.Throws<ArgumentException>(() => Map(new() { ["LiveKit:Url"] = "wss://x.example.com", ["LiveKit:ApiSecret"] = "very-secret-value" }));
        Assert.StartsWith("LiveKit:ApiKey: ", noKey.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("very-secret-value", noKey.Message, StringComparison.Ordinal);
        ArgumentException noSecret = Assert.Throws<ArgumentException>(() => Map(new() { ["LiveKit:Url"] = "wss://x.example.com", ["LiveKit:ApiKey"] = "APIkey" }));
        Assert.StartsWith("LiveKit:ApiSecret: ", noSecret.Message, StringComparison.Ordinal);
        ArgumentException rooms = Assert.Throws<ArgumentException>(() => Map(new() { ["LiveKit:Url"] = "wss://x.example.com", ["LiveKit:Rooms:0"] = "support" }));
        Assert.StartsWith("LiveKit:ApiKey: rooms joined at start need", rooms.Message, StringComparison.Ordinal);
        ArgumentException twice = Assert.Throws<ArgumentException>(() => Map(new()
        {
            ["LiveKit:Url"] = "wss://x.example.com", ["LiveKit:ApiKey"] = "k", ["LiveKit:ApiSecret"] = "s", ["LiveKit:Rooms:0"] = "a", ["LiveKit:Rooms:1"] = "a"
        }));
        Assert.StartsWith("LiveKit:Rooms:1: the room 'a' is listed twice.", twice.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InvalidConfiguration_FailsTheHostStart_NamingTheKey()
    {
        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["LiveKit:Url"] = "wss://livekit.example.com", ["LiveKit:TrackVisibility"] = "Everyone" });
        builder.Services.AddCalls((_, _) => Task.CompletedTask).AddLiveKit(builder.Configuration.GetSection("LiveKit"));
        using IHost host = builder.Build();

        OptionsValidationException failure = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());
        Assert.Contains("LiveKit:TrackVisibility: 'Everyone' is not one of Private, Room.", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OptionsTheRoomsRefuse_FailTheHostStart_NamingTheSection()
    {
        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Rooms:Url"] = "wss://livekit.example.com" });
        builder.Services.AddCalls((_, _) => Task.CompletedTask).AddLiveKit(builder.Configuration.GetSection("Rooms"), options => options with { IdentityPrefix = " " });
        using IHost host = builder.Build();

        ArgumentException failure = await Assert.ThrowsAsync<ArgumentException>(() => host.StartAsync());
        Assert.StartsWith("Rooms: ", failure.Message, StringComparison.Ordinal);
        Assert.Contains("identity prefix", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Configure_ReceivesTheMappedOptions_AndILiveKitRoomsIsRegistered()
    {
        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["LiveKit:Url"] = "ws://127.0.0.1:7880", ["LiveKit:Name"] = "configured" });
        LiveKitOptions? received = null;
        builder.Services.AddCalls((_, _) => Task.CompletedTask).AddLiveKit(builder.Configuration.GetSection("LiveKit"), options =>
        {
            received = options;
            return options with { Name = "changed" };
        });
        using IHost host = builder.Build();

        LiveKitRooms rooms = host.Services.GetRequiredService<LiveKitRooms>();
        Assert.Equal("configured", received!.Name);
        Assert.Equal("changed", rooms.Options.Name);
        Assert.Same(rooms, host.Services.GetRequiredService<ILiveKitRooms>());
        Assert.Same(rooms, host.Services.GetRequiredKeyedService<ILiveKitRooms>("livekit"));
        Assert.NotNull(rooms.Options.LoggerFactory);
        Assert.NotNull(rooms.Options.MeterFactory);
        await host.StartAsync();
        Assert.True(rooms.IsRunning);
        await host.StopAsync();
        Assert.False(rooms.IsRunning);
    }

    [Fact]
    public async Task StartupWarnings_AreLoggedOnce()
    {
        var logs = new CapturingLogs();
        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(logs);
        builder.Logging.SetMinimumLevel(LogLevel.Debug);
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["LiveKit:Url"] = "ws://livekit.example.com",
            ["LiveKit:TrackVisibility"] = "Room"
        });
        builder.Services.AddCalls((_, _) => Task.CompletedTask).AddLiveKit(builder.Configuration.GetSection("LiveKit"));
        using IHost host = builder.Build();
        await host.StartAsync();
        await host.StopAsync();

        Assert.Single(logs.Entries, e => e.Event.Id == 5540);
        Assert.Contains("ws://livekit.example.com", logs.Entries.Single(e => e.Event.Id == 5540).Message, StringComparison.Ordinal);
        Assert.Single(logs.Entries, e => e.Event.Id == 5541);

        // Loopback servers (development) and private visibility warn about nothing.
        var quiet = new CapturingLogs();
        HostApplicationBuilder local = Host.CreateApplicationBuilder();
        local.Logging.ClearProviders();
        local.Logging.AddProvider(quiet);
        local.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["LiveKit:Url"] = "ws://127.0.0.1:7880" });
        local.Services.AddCalls((_, _) => Task.CompletedTask).AddLiveKit(local.Configuration.GetSection("LiveKit"));
        using IHost localHost = local.Build();
        await localHost.StartAsync();
        await localHost.StopAsync();
        Assert.DoesNotContain(quiet.Entries, e => e.Event.Id is 5540 or 5541);
    }

    [Fact]
    public async Task FrontEnd_JoinsTheConfiguredRoomsAtStart_AndLeavesThemAtStop()
    {
        using IHost host = Build(new Dictionary<string, string?> { ["LiveKit:Rooms:0"] = "support", ["LiveKit:Rooms:1"] = "sales" });
        LiveKitRooms rooms = host.Services.GetRequiredService<LiveKitRooms>();
        var memberships = new ConcurrentBag<ScriptedMembership>();
        rooms.Connect = (options, _) =>
        {
            var membership = new ScriptedMembership(RoomOf(options.Token));
            memberships.Add(membership);
            return Task.FromResult<ILiveKitMembership>(membership);
        };
        HealthCheckService health = host.Services.GetRequiredService<HealthCheckService>();
        Assert.Equal(HealthStatus.Unhealthy, (await health.CheckHealthAsync()).Entries["livekit"].Status);

        await host.StartAsync();
        Assert.Equal(["sales", "support"], rooms.Rooms.Select(room => room.Name).Order());
        Assert.All(rooms.ConfiguredRooms, room => Assert.Equal(LiveKitConfiguredRoomStatus.Joined, room.Status));
        HealthReportEntry joined = (await health.CheckHealthAsync()).Entries["livekit"];
        Assert.Equal(HealthStatus.Healthy, joined.Status);
        Assert.Equal(2, joined.Data["joinedRooms"]);

        await host.StopAsync();
        Assert.All(memberships, membership => Assert.True(membership.Left));
        Assert.Empty(rooms.Rooms);
        Assert.All(rooms.ConfiguredRooms, room => Assert.Equal(LiveKitConfiguredRoomStatus.Stopped, room.Status));
        Assert.Equal(HealthStatus.Unhealthy, (await health.CheckHealthAsync()).Entries["livekit"].Status);
    }

    [Fact]
    public async Task FailedJoin_IsRetriedWithBackOff_WithoutStoppingTheApplication_AndHealthFollows()
    {
        using IHost host = Build(new Dictionary<string, string?> { ["LiveKit:Rooms:0"] = "support" });
        LiveKitRooms rooms = host.Services.GetRequiredService<LiveKitRooms>();
        rooms.RetryDelays = [TimeSpan.FromMilliseconds(200)];
        int attempts = 0;
        var allow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rooms.Connect = async (options, _) =>
        {
            Interlocked.Increment(ref attempts);
            if (!allow.Task.IsCompleted)
            {
                throw new LiveKitJoinException(LiveKitJoinFailure.Unreachable, "The server could not be reached.");
            }

            await Task.Yield();
            return new ScriptedMembership(RoomOf(options.Token));
        };
        HealthCheckService health = host.Services.GetRequiredService<HealthCheckService>();

        // The application starts although the room cannot be joined.
        await host.StartAsync().WaitAsync(Timeout);
        LiveKitConfiguredRoom failing = Assert.Single(rooms.ConfiguredRooms);
        Assert.Equal(LiveKitConfiguredRoomStatus.Retrying, failing.Status);
        Assert.Contains("Unreachable", failing.LastError, StringComparison.Ordinal);
        Assert.NotNull(failing.FailingSince);
        Assert.Equal(HealthStatus.Degraded, (await health.CheckHealthAsync()).Entries["livekit"].Status);
        await Eventually(() => Volatile.Read(ref attempts) >= 3, "The join was not retried.");

        allow.TrySetResult();
        await Eventually(() => rooms.ConfiguredRooms[0].Status == LiveKitConfiguredRoomStatus.Joined, "The room was never joined.");
        Assert.Equal(0, rooms.ConfiguredRooms[0].FailedAttempts);
        Assert.Equal(HealthStatus.Healthy, (await health.CheckHealthAsync()).Entries["livekit"].Status);
        await host.StopAsync();
    }

    [Fact]
    public async Task RoomFailingLongerThanTheReconnectTimeout_IsUnhealthy()
    {
        using IHost host = Build(new Dictionary<string, string?> { ["LiveKit:Rooms:0"] = "support", ["LiveKit:ReconnectTimeout"] = "00:00:00.300" });
        LiveKitRooms rooms = host.Services.GetRequiredService<LiveKitRooms>();
        rooms.RetryDelays = [TimeSpan.FromMilliseconds(50)];
        rooms.Connect = (_, _) => throw new LiveKitJoinException(LiveKitJoinFailure.Unauthorized, "401");
        HealthCheckService health = host.Services.GetRequiredService<HealthCheckService>();
        await host.StartAsync();

        Assert.Equal(HealthStatus.Degraded, (await health.CheckHealthAsync()).Entries["livekit"].Status);
        await Task.Delay(400);
        HealthReportEntry entry = (await health.CheckHealthAsync()).Entries["livekit"];
        Assert.Equal(HealthStatus.Unhealthy, entry.Status);
        Assert.Equal(1, entry.Data["failingRooms"]);
        await host.StopAsync();
    }

    [Fact]
    public async Task ConfiguredRoom_WhoseMembershipEnds_IsJoinedAgain_UnlessItsIdentityWasTakenOver()
    {
        using IHost host = Build(new Dictionary<string, string?> { ["LiveKit:Rooms:0"] = "support" });
        LiveKitRooms rooms = host.Services.GetRequiredService<LiveKitRooms>();
        rooms.RetryDelays = [TimeSpan.FromMilliseconds(20)];
        var memberships = new ConcurrentQueue<ScriptedMembership>();
        rooms.Connect = (options, _) =>
        {
            var membership = new ScriptedMembership(RoomOf(options.Token));
            memberships.Enqueue(membership);
            return Task.FromResult<ILiveKitMembership>(membership);
        };
        HealthCheckService health = host.Services.GetRequiredService<HealthCheckService>();
        await host.StartAsync();

        memberships.Single().End(new LiveKitRoomDisconnect(LiveKitRoomDisconnectKind.ReconnectFailed, LiveKitDisconnectReason.Unknown, null, "lost"));
        await Eventually(() => memberships.Count == 2 && rooms.ConfiguredRooms[0].Status == LiveKitConfiguredRoomStatus.Joined, "The room was not joined again.");

        memberships.Last().End(new LiveKitRoomDisconnect(LiveKitRoomDisconnectKind.ServerLeave, LiveKitDisconnectReason.DuplicateIdentity, LiveKitLeaveAction.Disconnect, "taken"));
        await Eventually(() => rooms.ConfiguredRooms[0].Status == LiveKitConfiguredRoomStatus.TakenOver, "The take-over was not reported.");
        await Task.Delay(200);
        Assert.Equal(2, memberships.Count);
        Assert.Equal(HealthStatus.Unhealthy, (await health.CheckHealthAsync()).Entries["livekit"].Status);
        await host.StopAsync();
    }

    [Fact]
    public async Task RoomsJoinedOnDemand_DoNotAffectHealth()
    {
        using IHost host = Build(new Dictionary<string, string?>());
        LiveKitRooms rooms = host.Services.GetRequiredService<LiveKitRooms>();
        rooms.Connect = (options, _) => Task.FromResult<ILiveKitMembership>(new ScriptedMembership(RoomOf(options.Token)));
        HealthCheckService health = host.Services.GetRequiredService<HealthCheckService>();
        await host.StartAsync();

        LiveKitRoom room = await host.Services.GetRequiredService<ILiveKitRooms>().JoinAsync("on-demand");
        Assert.Equal("on-demand", room.Name);
        HealthReportEntry entry = (await health.CheckHealthAsync()).Entries["livekit"];
        Assert.Equal(HealthStatus.Healthy, entry.Status);
        Assert.Equal(0, entry.Data["configuredRooms"]);
        Assert.Equal(1, entry.Data["rooms"]);
        await host.StopAsync();
        Assert.Equal(LiveKitRoomState.Left, room.State);
    }

    [Fact]
    public async Task TwoRoutes_RunSideBySide_EachWithItsHealthCheck_AndDuplicateRouteNamesFailTheStart()
    {
        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Cloud:Url"] = "wss://cloud.example.com",
            ["Cloud:ApiKey"] = "k1",
            ["Cloud:ApiSecret"] = "s1",
            ["Cloud:Rooms:0"] = "support",
            ["OnPrem:Url"] = "ws://127.0.0.1:7880",
            ["OnPrem:RouteName"] = "livekit-onprem",
            ["OnPrem:ApiKey"] = "k2",
            ["OnPrem:ApiSecret"] = "s2",
            ["OnPrem:Rooms:0"] = "support"
        });
        builder.Services.AddCalls((_, _) => Task.CompletedTask)
            .AddLiveKit(builder.Configuration.GetSection("Cloud"))
            .AddLiveKit(builder.Configuration.GetSection("OnPrem"));
        builder.Services.AddHealthChecks().AddCalls();
        using IHost host = builder.Build();

        LiveKitRooms cloud = host.Services.GetRequiredKeyedService<LiveKitRooms>("livekit");
        LiveKitRooms onPrem = host.Services.GetRequiredKeyedService<LiveKitRooms>("livekit-onprem");
        Assert.NotSame(cloud, onPrem);
        Assert.Equal(2, host.Services.GetServices<ILiveKitRooms>().Count());
        foreach (LiveKitRooms rooms in new[] { cloud, onPrem })
        {
            LiveKitRooms route = rooms;
            route.Connect = (options, _) => Task.FromResult<ILiveKitMembership>(new ScriptedMembership(RoomOf(options.Token), route.RouteName));
        }

        await host.StartAsync();
        Assert.Equal("support", cloud.Rooms.Single().Name);
        Assert.Equal("support", onPrem.Rooms.Single().Name);
        HealthReport report = await host.Services.GetRequiredService<HealthCheckService>().CheckHealthAsync();
        Assert.Equal(HealthStatus.Healthy, report.Entries[CallsHealthChecksBuilderExtensions.LiveKitCheck].Status);
        Assert.Equal(HealthStatus.Healthy, report.Entries["livekit-livekit-onprem"].Status);
        await host.StopAsync();

        HostApplicationBuilder duplicate = Host.CreateApplicationBuilder();
        duplicate.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["A:Url"] = "wss://a.example.com", ["B:Url"] = "wss://b.example.com" });
        duplicate.Services.AddCalls((_, _) => Task.CompletedTask)
            .AddLiveKit(duplicate.Configuration.GetSection("A"))
            .AddLiveKit(duplicate.Configuration.GetSection("B"));
        using IHost failing = duplicate.Build();
        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() => failing.StartAsync());
        Assert.Contains("'livekit'", error.Message, StringComparison.Ordinal);
        Assert.Contains("RouteName", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AddLiveKit_FromAFactory_UsesItsOptions()
    {
        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Services.AddCalls((_, _) => Task.CompletedTask).AddLiveKit(_ => new LiveKitOptions
        {
            Url = new Uri("ws://127.0.0.1:7880"),
            RouteName = "coded",
            Calls = RealtimeMediaDefaults.LiveKit
        });
        using IHost host = builder.Build();
        LiveKitRooms rooms = host.Services.GetRequiredService<LiveKitRooms>();
        Assert.Equal("coded", rooms.RouteName);
        await host.StartAsync();
        await host.StopAsync();
    }

    [Fact]
    public void HealthCheckNames_AreLiveKitForTheDefaultRoute()
    {
        Assert.Equal("livekit", CallsHealthChecksBuilderExtensions.LiveKitCheckName("livekit"));
        Assert.Equal("livekit", CallsHealthChecksBuilderExtensions.LiveKitCheckName("LiveKit"));
        Assert.Equal("livekit-cloud", CallsHealthChecksBuilderExtensions.LiveKitCheckName("cloud"));
    }

    private static IHost Build(Dictionary<string, string?> values)
    {
        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        values["LiveKit:Url"] = "ws://127.0.0.1:7880";
        values["LiveKit:ApiKey"] = "APIkey";
        values["LiveKit:ApiSecret"] = "secret";
        builder.Configuration.AddInMemoryCollection(values);
        builder.Services.AddCalls((_, _) => Task.CompletedTask).AddLiveKit(builder.Configuration.GetSection("LiveKit"));
        builder.Services.AddHealthChecks().AddCalls();
        return builder.Build();
    }

    private static LiveKitOptions Map(Dictionary<string, string?> values)
    {
        IConfigurationRoot configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var settings = new LiveKitSettings();
        configuration.GetSection("LiveKit").Bind(settings);
        return LiveKitSettingsMapper.Map(settings, "LiveKit", RealtimeMediaDefaults.LiveKit);
    }

    /// <summary>The room a minted token names (its <c>video.room</c> claim).</summary>
    private static string RoomOf(string token)
    {
        using System.Text.Json.JsonDocument claims = System.Text.Json.JsonDocument.Parse(System.Buffers.Text.Base64Url.DecodeFromChars(token.Split('.')[1]));
        return claims.RootElement.GetProperty("video").GetProperty("room").GetString()!;
    }

    private static async Task Eventually(Func<bool> condition, string because)
    {
        using var timeout = new CancellationTokenSource(Timeout);
        while (!condition())
        {
            try
            {
                await Task.Delay(20, timeout.Token);
            }
            catch (OperationCanceledException)
            {
                Assert.Fail(because);
            }
        }
    }

    /// <summary>A membership of an empty room that ends when it is left or when the test ends it.</summary>
    private sealed class ScriptedMembership(string room, string identity = "hpd-agent-test") : ILiveKitMembership
    {
        private readonly Channel<LiveKitRoomEvent> events = Channel.CreateUnbounded<LiveKitRoomEvent>();
        private readonly TaskCompletionSource<LiveKitRoomDisconnect> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool Left { get; private set; }

        public LiveKitRoomInfo Room { get; } = new("RM_" + room, room, "", 1, 0, false, DateTimeOffset.UnixEpoch, 0, 0, 0);

        public LiveKitParticipantInfo LocalParticipant { get; } = new("PA_local", identity, "", "", LiveKitParticipantKind.Agent, LiveKitParticipantState.Active,
            new Dictionary<string, string>(), [], 1, false, DateTimeOffset.UnixEpoch, LiveKitDisconnectReason.Unknown, null);

        public IReadOnlyList<LiveKitRemoteTrack> RemoteTracks => [];

        public IReadOnlyList<LiveKitLocalTrack> PublishedTracks => [];

        public LiveKitRoomDisconnect? Disconnect => completion.Task.IsCompleted ? completion.Task.Result : null;

        public RtpBandwidthEstimate? Bandwidth => null;

        public bool IsReceiveBandwidthLimited => false;

        public Task<LiveKitRoomDisconnect> Completion => completion.Task;

        public void End(LiveKitRoomDisconnect disconnect)
        {
            if (completion.TrySetResult(disconnect))
            {
                events.Writer.TryWrite(new LiveKitConnectionStateChangedEvent(LiveKitRoomConnectionState.Disconnected, disconnect));
                events.Writer.TryComplete();
            }
        }

        public async IAsyncEnumerable<LiveKitRoomEvent> ReadEventsAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await foreach (LiveKitRoomEvent next in events.Reader.ReadAllAsync(cancellationToken))
            {
                yield return next;
            }
        }

        public Task WaitForMediaConnectedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<LiveKitLocalTrack> PublishTrackAsync(LiveKitTrackOptions options, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The scripted room has no participants to publish for.");

        public Task SetTrackSettingsAsync(string trackSid, LiveKitTrackSettings settings, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task SetTrackMutedAsync(LiveKitLocalTrack track, bool muted, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task UnpublishTrackAsync(LiveKitLocalTrack track, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task SetSubscriptionPermissionsAsync(LiveKitSubscriptionPermissions? permissions, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task RefreshSubscriptionsAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task UpdateAttributesAsync(IReadOnlyDictionary<string, string> attributes, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task SendDataAsync(ReadOnlyMemory<byte> payload, string? topic, IReadOnlyList<string>? destinationIdentities, bool reliable, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The scripted room has no data channels.");

        public Task SendSipDtmfAsync(int code, string digit, IReadOnlyList<string>? destinationIdentities, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The scripted room has no data channels.");

        public Task LeaveAsync(CancellationToken cancellationToken)
        {
            Left = true;
            End(new LiveKitRoomDisconnect(LiveKitRoomDisconnectKind.Left, LiveKitDisconnectReason.ClientInitiated, null, "left"));
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class CapturingLogs : ILoggerProvider
    {
        public ConcurrentQueue<(string Category, EventId Event, string Message)> Entries { get; } = new();

        public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

        public void Dispose()
        {
        }

        private sealed class Logger(CapturingLogs owner, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                owner.Entries.Enqueue((category, eventId, formatter(state, exception)));
        }
    }
}

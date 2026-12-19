#nullable enable

using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using HPD.Calls;
using HPD.Calls.Sip;
using HPD.Media.Tests.Shared.Sip;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace HPD.RealtimeMedia.Hosting.Tests;

/// <summary><c>AddCalls</c> on the generic host: the handler and its scope per call, the lifetime, the dialer, health checks, and metrics.</summary>
public sealed class CallsHostingTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    [Fact]
    public void AddCalls_Twice_Throws()
    {
        var services = new ServiceCollection();
        services.AddCalls((_, _) => Task.CompletedTask);
        InvalidOperationException failure = Assert.Throws<InvalidOperationException>(() => services.AddCalls((_, _) => Task.CompletedTask));
        Assert.Contains("call AddCalls once", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Configure_ReceivesTheApplicationsFactories_AndAWithExpressionKeepsThemWhileChangingTheRest()
    {
        var time = new ApplicationClock();
        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Services.AddSingleton<TimeProvider>(time);
        CallHostOptions? received = null;
        builder.Services.AddCalls((_, _) => Task.CompletedTask, options =>
        {
            received = options;
            return options with { MaxCalls = 3, HandlerStart = CallHandlerStart.Admitted, LoggerFactory = null };
        });
        using IHost host = builder.Build();

        CallHost calls = host.Services.GetRequiredService<CallHost>();
        Assert.Equal(3, calls.MaxCalls);
        Assert.NotNull(received);
        Assert.Same(host.Services.GetRequiredService<ILoggerFactory>(), received.LoggerFactory);
        Assert.Same(host.Services.GetRequiredService<IMeterFactory>(), received.MeterFactory);
        Assert.Same(time, received.TimeProvider);
        Assert.Null(received.MaxCalls);

        var nullServices = new ServiceCollection();
        nullServices.AddCalls((_, _) => Task.CompletedTask, _ => null!);
        await using ServiceProvider provider = nullServices.BuildServiceProvider();
        InvalidOperationException failure = Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<CallHost>());
        Assert.Contains("configure callback returned null", failure.Message, StringComparison.Ordinal);
    }

    /// <summary>A clock of the application's own, told apart from <see cref="TimeProvider.System"/> by reference.</summary>
    private sealed class ApplicationClock : TimeProvider;

    [Fact]
    public async Task TypedHandler_GetsAScopePerCall_DisposedAfterTheCallCloses()
    {
        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(LoopbackSip());
        builder.Services.AddScoped<CallScope>();
        builder.Services.AddSingleton<ScopeLog>();
        builder.Services.AddCalls<ScopedAgent>().AddSip(builder.Configuration.GetSection("Sip"));
        using IHost host = builder.Build();
        await host.StartAsync();
        ScopeLog log = host.Services.GetRequiredService<ScopeLog>();
        IPEndPoint target = SipTarget(host.Services.GetRequiredService<SipEndpoint>());

        await using ScriptedSipPeer peer = ScriptedSipPeer.Start(new ScriptedSipPeerOptions { BindAddress = IPAddress.Loopback });
        for (int i = 0; i < 2; i++)
        {
            ScriptedSipCall call = await peer.InviteAsync(Invite(target));
            await Eventually(() => log.Scopes.Count == i + 1, "the handler runs with a scope");
            await call.ByeAsync();
            await Eventually(() => log.Scopes.All(scope => scope.Disposed), "the call's scope is disposed once the call closed");
        }

        CallScope[] scopes = [.. log.Scopes];
        Assert.Equal(2, scopes.Length);
        Assert.NotSame(scopes[0], scopes[1]);
        Assert.All(scopes, scope => Assert.Equal(CallState.Closed, scope.Call!.State));
        await host.StopAsync();
    }

    [Fact]
    public async Task FactoryHandler_GetsTheCallsScopedServices()
    {
        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(LoopbackSip());
        builder.Services.AddScoped<CallScope>();
        var seen = new ConcurrentQueue<CallScope>();
        builder.Services.AddCalls(services =>
        {
            CallScope scope = services.GetRequiredService<CallScope>();
            seen.Enqueue(scope);
            return (call, _) =>
            {
                scope.Call = call;
                return Task.CompletedTask;
            };
        }).AddSip(builder.Configuration.GetSection("Sip"));
        using IHost host = builder.Build();
        await host.StartAsync();

        await using ScriptedSipPeer peer = ScriptedSipPeer.Start(new ScriptedSipPeerOptions { BindAddress = IPAddress.Loopback });
        ScriptedSipCall call = await peer.InviteAsync(Invite(SipTarget(host.Services.GetRequiredService<SipEndpoint>())));
        await call.RemoteBye.WaitAsync(Timeout);
        await Eventually(() => seen.Count == 1 && seen.Single().Disposed, "the factory's scope is disposed after the call");
        await host.StopAsync();
    }

    [Fact]
    public async Task Stop_StopsRoutesInReverseOrder_EndsCallsWithHostStopped_ThenStopsTheHost()
    {
        var order = new ConcurrentQueue<string>();
        var running = new ConcurrentQueue<Call>();
        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(LoopbackSip());
        builder.Services.AddCalls(async (call, token) =>
            {
                running.Enqueue(call);
                await Task.Delay(System.Threading.Timeout.Infinite, token);
            })
            .AddFrontEnd(_ => new FakeFrontEnd("first", order))
            .AddSip(builder.Configuration.GetSection("Sip"))
            .AddFrontEnd(_ => new FakeFrontEnd("last", order));
        using IHost host = builder.Build();
        await host.StartAsync();
        Assert.Equal(["start first", "start last"], order);
        CallHost calls = host.Services.GetRequiredService<CallHost>();

        await using ScriptedSipPeer peer = ScriptedSipPeer.Start(new ScriptedSipPeerOptions { BindAddress = IPAddress.Loopback });
        ScriptedSipCall remote = await peer.InviteAsync(Invite(SipTarget(host.Services.GetRequiredService<SipEndpoint>())));
        await Eventually(() => running.Count == 1, "the handler runs");

        await host.StopAsync();

        Assert.Equal(["start first", "start last", "stop last", "stop first"], order);
        Call call = running.Single();
        Assert.Equal(CallEnd.HostStopped, call.End);
        Assert.Equal(CallState.Closed, call.State);
        await remote.RemoteBye.WaitAsync(Timeout);
        Assert.True(calls.IsDisposed);
    }

    [Fact]
    public async Task ARouteThatFailsToStart_StopsTheRoutesStartedBefore_AndFailsTheStart()
    {
        var order = new ConcurrentQueue<string>();
        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Services.AddCalls((_, _) => Task.CompletedTask)
            .AddFrontEnd(_ => new FakeFrontEnd("first", order))
            .AddFrontEnd(_ => new FakeFrontEnd("broken", order) { FailStart = true })
            .AddFrontEnd(_ => new FakeFrontEnd("never", order));
        using IHost host = builder.Build();

        await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync());
        Assert.Equal(["start first", "start broken", "stop first"], order);
        Assert.True(host.Services.GetRequiredService<CallHost>().IsDisposed);
    }

    [Fact]
    public async Task TwoRoutesWithOneName_FailTheStart()
    {
        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Services.AddCalls((_, _) => Task.CompletedTask)
            .AddSip(_ => LoopbackOptions("same"))
            .AddSip(_ => LoopbackOptions("same"));
        using IHost host = builder.Build();

        InvalidOperationException failure = await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync());
        Assert.Contains("'sip:same'", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void SipEndpoints_ResolveAll_AndOneByName()
    {
        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Public:Name"] = "public",
            ["Public:Listen"] = "127.0.0.1:0",
            ["Pbx:Name"] = "pbx",
            ["Pbx:Listen"] = "127.0.0.1:0"
        });
        builder.Services.AddCalls((_, _) => Task.CompletedTask)
            .AddSip(builder.Configuration.GetSection("Public"))
            .AddSip(builder.Configuration.GetSection("Pbx"));
        using IHost host = builder.Build();

        SipEndpoint[] all = [.. host.Services.GetServices<SipEndpoint>()];
        Assert.Equal(["public", "pbx"], all.Select(endpoint => endpoint.Name));
        Assert.Same(all[0], host.Services.GetRequiredKeyedService<SipEndpoint>("public"));
        Assert.Same(all[1], host.Services.GetRequiredKeyedService<SipEndpoint>("PBX"));
        Assert.Null(host.Services.GetKeyedService<SipEndpoint>("other"));
    }

    [Fact]
    public async Task Dialer_PicksTheOneRouteThatServesTheRequest()
    {
        var sip = new FakeDialer("sip:telnyx", "sip:pbx");
        var twilio = new FakeDialer("twilio");
        var other = new FakeDialer("sip");
        var duplicate = new FakeDialer("sip");
        ICallDialer dialer = Dialer(new FakeFrontEnd("a", null, sip, other), new FakeFrontEnd("b", null, twilio, duplicate));

        Assert.Equal(["sip:telnyx", "sip:pbx", "sip", "twilio"], dialer.Routes);
        await dialer.DialAsync(new CallDialRequest { To = "+15550001111", Route = "SIP:PBX" });
        await dialer.DialAsync(new CallDialRequest { To = "+15550001111", Route = "twilio" });
        Assert.Equal(["SIP:PBX"], sip.Dialed.Select(request => request.Route));
        Assert.Single(twilio.Dialed);

        ArgumentException unknown = await Assert.ThrowsAsync<ArgumentException>(async () => await dialer.DialAsync(new CallDialRequest { To = "x", Route = "plivo" }));
        Assert.Contains("No route 'plivo'", unknown.Message, StringComparison.Ordinal);
        ArgumentException ambiguous = await Assert.ThrowsAsync<ArgumentException>(async () => await dialer.DialAsync(new CallDialRequest { To = "x", Route = "sip" }));
        Assert.Contains("ambiguous", ambiguous.Message, StringComparison.Ordinal);
        ArgumentException unnamed = await Assert.ThrowsAsync<ArgumentException>(async () => await dialer.DialAsync(new CallDialRequest { To = "x" }));
        Assert.Contains("Name the route", unnamed.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Dialer_WithOneRoute_NeedsNoRouteName_AndWithNoneRefuses()
    {
        var only = new FakeDialer("twilio");
        ICallDialer single = Dialer(new FakeFrontEnd("a", null, only));
        await single.DialAsync(new CallDialRequest { To = "+15550001111" });
        Assert.Single(only.Dialed);

        ICallDialer none = Dialer(new FakeFrontEnd("a", null));
        Assert.Empty(none.Routes);
        ArgumentException failure = await Assert.ThrowsAsync<ArgumentException>(async () => await none.DialAsync(new CallDialRequest { To = "x" }));
        Assert.StartsWith(
            "No route can place calls: add a SIP endpoint with an outbound trunk, a carrier that dials, or AddLiveKit with SIP dialing (Sip:TrunkId).",
            failure.Message,
            StringComparison.Ordinal);
    }

    // Design 7.1 (route capability): the host refuses to dial a route for a kind of media it does not carry.
    [Fact]
    public async Task Dialer_RefusesAKindOfMediaTheRouteDoesNotCarry_WithMediaNotSupported_AndDialsNothing()
    {
        var audioOnly = new FakeDialer("twilio");
        ICallDialer dialer = Dialer(new FakeFrontEnd("a", null, audioOnly));

        Assert.Equal(CallMediaKinds.Audio, dialer.Media);
        CallException video = await Assert.ThrowsAsync<CallException>(async () =>
            await dialer.DialAsync(new CallDialRequest { To = "+15550001111", Media = CallMediaKinds.Video }));
        Assert.Equal(CallFailure.MediaNotSupported, video.Reason);
        CallException both = await Assert.ThrowsAsync<CallException>(async () =>
            await dialer.DialAsync(new CallDialRequest { To = "+15550001111", Media = CallMediaKinds.Audio | CallMediaKinds.Video }));
        Assert.Equal(CallFailure.MediaNotSupported, both.Reason);
        Assert.Empty(audioOnly.Dialed);

        // A route that carries video accepts it, and the default request is audio.
        var videoRoute = new FakeDialer("rtc") { Media = CallMediaKinds.Audio | CallMediaKinds.Video };
        ICallDialer both2 = Dialer(new FakeFrontEnd("b", null, videoRoute));
        Assert.Equal(CallMediaKinds.Audio | CallMediaKinds.Video, both2.Media);
        await both2.DialAsync(new CallDialRequest { To = "x", Media = CallMediaKinds.Audio | CallMediaKinds.Video });
        await both2.DialAsync(new CallDialRequest { To = "x" });
        Assert.Equal(2, videoRoute.Dialed.Count);
    }

    [Fact]
    public async Task Dialer_ARequestNamingNoMedia_IsAnArgumentError()
    {
        ICallDialer dialer = Dialer(new FakeFrontEnd("a", null, new FakeDialer("twilio")));
        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await dialer.DialAsync(new CallDialRequest { To = "+15550001111", Media = CallMediaKinds.None }));
    }

    [Fact]
    public async Task Dialer_PlacesASipCallThroughTheConfiguredTrunk()
    {
        await using ScriptedSipPeer peer = ScriptedSipPeer.Start(new ScriptedSipPeerOptions { BindAddress = IPAddress.Loopback });
        Task<ScriptedSipCall> answered = peer.AcceptNextCallAsync(new ScriptedAnswer { Media = new ScriptedMediaOptions { Bind = IPAddress.Loopback } });
        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        Dictionary<string, string?> configuration = LoopbackSip();
        configuration["Sip:Trunks:0:Name"] = "peer";
        configuration["Sip:Trunks:0:Address"] = "127.0.0.1:" + peer.LocalEndPoint.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        configuration["Sip:Trunks:0:Numbers:0"] = "+15550002000";
        builder.Configuration.AddInMemoryCollection(configuration);
        var connected = new TaskCompletionSource<Call>(TaskCreationOptions.RunContinuationsAsynchronously);
        builder.Services.AddCalls(async (call, token) =>
        {
            connected.TrySetResult(call);
            await Task.Delay(System.Threading.Timeout.Infinite, token);
        }).AddSip(builder.Configuration.GetSection("Sip"));
        using IHost host = builder.Build();
        await host.StartAsync();

        ICallDialer dialer = host.Services.GetRequiredService<ICallDialer>();
        Assert.Equal(["sip:peer"], dialer.Routes);
        Call placed = await dialer.DialAsync(new CallDialRequest { To = "+15550001000", Route = "sip:peer" });
        await answered.WaitAsync(Timeout);
        Assert.Same(placed, await connected.Task.WaitAsync(Timeout));
        Assert.Equal("sip:peer", placed.Route);
        Assert.Equal(CallDirection.Outbound, placed.Direction);
        await host.StopAsync();
        Assert.Equal(CallEnd.HostStopped, placed.End);
    }

    [Fact]
    public async Task HostHealth_IsHealthy_DegradedAtNinetyPercent_UnhealthyWhenStopped()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(LoopbackSip());
        builder.Services.AddCalls(async (_, token) => await release.Task.WaitAsync(token), options => new CallHostOptions { MaxCalls = 1 })
            .AddSip(builder.Configuration.GetSection("Sip"));
        builder.Services.AddHealthChecks().AddCalls();
        using IHost host = builder.Build();
        HealthCheckService health = host.Services.GetRequiredService<HealthCheckService>();
        await host.StartAsync();

        HealthReportEntry idle = (await health.CheckHealthAsync()).Entries["calls-host"];
        Assert.Equal(HealthStatus.Healthy, idle.Status);
        Assert.Equal(0, idle.Data["activeCalls"]);
        Assert.Equal(1, idle.Data["maxCalls"]);

        await using ScriptedSipPeer peer = ScriptedSipPeer.Start(new ScriptedSipPeerOptions { BindAddress = IPAddress.Loopback });
        ScriptedSipCall call = await peer.InviteAsync(Invite(SipTarget(host.Services.GetRequiredService<SipEndpoint>())));
        HealthReportEntry full = (await health.CheckHealthAsync()).Entries["calls-host"];
        Assert.Equal(HealthStatus.Degraded, full.Status);
        Assert.Equal(1, full.Data["activeCalls"]);

        await host.StopAsync();
        HealthReport stopped = await health.CheckHealthAsync();
        Assert.Equal(HealthStatus.Unhealthy, stopped.Entries["calls-host"].Status);
        Assert.Equal(HealthStatus.Unhealthy, stopped.Entries["sip-sip"].Status);
        await call.RemoteBye.WaitAsync(Timeout);
    }

    [Fact]
    public async Task SipHealth_UnhealthyBeforeStart_HealthyRunning_DegradedWhileARegistrationOrPingFails()
    {
        using var dead = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Dgram, System.Net.Sockets.ProtocolType.Udp);
        dead.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        string deadAddress = "127.0.0.1:" + ((IPEndPoint)dead.LocalEndPoint!).Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Healthy:Name"] = "healthy",
            ["Healthy:Listen"] = "127.0.0.1:0",
            ["Healthy:Transports:0"] = "Udp",
            ["Registering:Name"] = "registering",
            ["Registering:Listen"] = "127.0.0.1:0",
            ["Registering:Transports:0"] = "Udp",
            ["Registering:Trunks:0:Name"] = "pbx",
            ["Registering:Trunks:0:Registrar"] = "sip:" + deadAddress,
            ["Registering:Trunks:0:UserName"] = "1001",
            ["Registering:Trunks:0:Password"] = "pw",
            ["Pinging:Name"] = "pinging",
            ["Pinging:Listen"] = "127.0.0.1:0",
            ["Pinging:Transports:0"] = "Udp",
            ["Pinging:Trunks:0:Name"] = "carrier",
            ["Pinging:Trunks:0:Address"] = deadAddress,
            ["Pinging:Trunks:0:OptionsPing:Interval"] = "00:00:00.200",
            ["Pinging:Trunks:0:OptionsPing:Timeout"] = "00:00:00.100",
            ["Pinging:Trunks:0:OptionsPing:FailureThreshold"] = "1"
        });
        builder.Services.AddHealthChecks().AddCalls("ready");
        builder.Services.AddCalls((_, _) => Task.CompletedTask)
            .AddSip(builder.Configuration.GetSection("Healthy"))
            .AddSip(builder.Configuration.GetSection("Registering"))
            .AddSip(builder.Configuration.GetSection("Pinging"));
        using IHost host = builder.Build();
        HealthCheckService health = host.Services.GetRequiredService<HealthCheckService>();

        HealthReport before = await health.CheckHealthAsync();
        Assert.All(new[] { "sip-healthy", "sip-registering", "sip-pinging" }, name => Assert.Equal(HealthStatus.Unhealthy, before.Entries[name].Status));
        Assert.All(before.Entries.Values, entry => Assert.Contains("ready", entry.Tags));

        await host.StartAsync();
        HealthReport running = await health.CheckHealthAsync();
        Assert.Equal(HealthStatus.Healthy, running.Entries["sip-healthy"].Status);
        HealthReportEntry registering = running.Entries["sip-registering"];
        Assert.Equal(HealthStatus.Degraded, registering.Status);
        Assert.Equal(1, registering.Data["registrationTrunks"]);
        Assert.Equal(0, registering.Data["registeredTrunks"]);
        await Eventually(async () => (await health.CheckHealthAsync()).Entries["sip-pinging"].Status == HealthStatus.Degraded, "the unanswered pings degrade the endpoint");
        HealthReportEntry pinging = (await health.CheckHealthAsync()).Entries["sip-pinging"];
        Assert.Equal(1, pinging.Data["pingedTrunks"]);
        Assert.Equal(1, pinging.Data["unreachableTrunks"]);

        // Counts only: no address, number, or user in any check's data.
        Assert.All(running.Entries.Values.SelectMany(entry => entry.Data.Values), value => Assert.IsType<int>(value));
        Assert.DoesNotContain(deadAddress, string.Join(" ", running.Entries.Values.Select(entry => entry.Description)), StringComparison.Ordinal);

        await host.StopAsync();
        HealthReport stopped = await health.CheckHealthAsync();
        Assert.All(new[] { "sip-healthy", "sip-registering", "sip-pinging" }, name => Assert.Equal(HealthStatus.Unhealthy, stopped.Entries[name].Status));
    }

    [Fact]
    public async Task Metrics_AreRecordedThroughTheApplicationsMeterFactory()
    {
        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(LoopbackSip());
        builder.Services.AddCalls((_, _) => Task.CompletedTask).AddSip(builder.Configuration.GetSection("Sip"));
        using IHost host = builder.Build();
        IMeterFactory factory = host.Services.GetRequiredService<IMeterFactory>();
        var admitted = new ConcurrentQueue<(string Route, string Direction)>();
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, meterListener) =>
            {
                if (instrument.Meter.Scope == factory && instrument.Meter.Name == CallDiagnostics.MeterName && instrument.Name == "hpd.calls.admitted")
                {
                    meterListener.EnableMeasurementEvents(instrument);
                }
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            string? route = null;
            string? direction = null;
            foreach (KeyValuePair<string, object?> tag in tags)
            {
                route = tag.Key == "route" ? (string?)tag.Value : route;
                direction = tag.Key == "direction" ? (string?)tag.Value : direction;
            }

            admitted.Enqueue((route!, direction!));
        });
        listener.Start();
        await host.StartAsync();

        await using ScriptedSipPeer peer = ScriptedSipPeer.Start(new ScriptedSipPeerOptions { BindAddress = IPAddress.Loopback });
        ScriptedSipCall call = await peer.InviteAsync(Invite(SipTarget(host.Services.GetRequiredService<SipEndpoint>())));
        await call.RemoteBye.WaitAsync(Timeout);

        Assert.Equal([("sip", "inbound")], admitted);
        await host.StopAsync();
    }

    [Fact]
    public async Task ConfiguredSecrets_NeverReachTheLogs()
    {
        const string Password = "hunter2-trunk-password";
        const string InboundPassword = "inbound-digest-password";
        string digestKey = Convert.ToBase64String(Enumerable.Range(100, 32).Select(i => (byte)i).ToArray());
        using var dead = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Dgram, System.Net.Sockets.ProtocolType.Udp);
        dead.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        string deadAddress = "127.0.0.1:" + ((IPEndPoint)dead.LocalEndPoint!).Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var logs = new CapturingLoggerProvider();
        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Logging.SetMinimumLevel(LogLevel.Trace).AddProvider(logs);
        Dictionary<string, string?> configuration = LoopbackSip();
        configuration["Sip:DigestKey"] = digestKey;
        configuration["Sip:Trunks:0:Name"] = "pbx";
        configuration["Sip:Trunks:0:Address"] = deadAddress;
        configuration["Sip:Trunks:0:Registrar"] = "sip:" + deadAddress;
        configuration["Sip:Trunks:0:UserName"] = "1001";
        configuration["Sip:Trunks:0:Password"] = Password;
        configuration["Sip:AcceptCallsWithoutTrunk"] = "false";
        configuration["Sip:Trunks:1:Name"] = "provider";
        configuration["Sip:Trunks:1:AllowedSources:0"] = "127.0.0.0/8";
        configuration["Sip:Trunks:1:Authentication:UserName"] = "provider";
        configuration["Sip:Trunks:1:Authentication:Password"] = InboundPassword;
        builder.Configuration.AddInMemoryCollection(configuration);
        builder.Services.AddCalls((_, _) => Task.CompletedTask).AddSip(builder.Configuration.GetSection("Sip"));
        using IHost host = builder.Build();
        await host.StartAsync();

        // A call the trunk challenges, so digest authentication runs.
        await using ScriptedSipPeer peer = ScriptedSipPeer.Start(new ScriptedSipPeerOptions { BindAddress = IPAddress.Loopback });
        await Assert.ThrowsAnyAsync<Exception>(() => peer.InviteAsync(Invite(SipTarget(host.Services.GetRequiredService<SipEndpoint>()))));
        await host.StopAsync();

        Assert.NotEmpty(logs.Entries);
        foreach (CapturedLog entry in logs.Entries)
        {
            foreach (string secret in new[] { Password, InboundPassword, digestKey })
            {
                Assert.DoesNotContain(secret, entry.Message, StringComparison.Ordinal);
                Assert.DoesNotContain(secret, entry.Exception?.ToString() ?? string.Empty, StringComparison.Ordinal);
            }
        }
    }

    internal static Dictionary<string, string?> LoopbackSip() => new()
    {
        ["Sip:Listen"] = "127.0.0.1:0",
        ["Sip:Transports:0"] = "Udp",
        ["Sip:AcceptCallsWithoutTrunk"] = "true",
        ["Sip:Media:BindAddress"] = "127.0.0.1"
    };

    internal static SipEndpointOptions LoopbackOptions(string name) => new()
    {
        Name = name,
        Listeners = [new HPD.Media.Sip.SipListenerOptions { Protocol = HPD.Media.Sip.SipTransportProtocol.Udp, EndPoint = new IPEndPoint(IPAddress.Loopback, 0) }],
        AcceptCallsWithoutTrunk = true,
        Calls = new SipCallOptions { BindAddress = IPAddress.Loopback, Inactivity = null }
    };

    internal static IPEndPoint SipTarget(SipEndpoint endpoint) => new(IPAddress.Loopback, endpoint.Stack.Listeners[0].BoundEndPoint.Port);

    internal static ScriptedInvite Invite(IPEndPoint target) => new()
    {
        Proxy = target,
        RequestUri = $"sip:agent@127.0.0.1:{target.Port}",
        Media = new ScriptedMediaOptions { Bind = IPAddress.Loopback }
    };

    internal static async Task Eventually(Func<bool> condition, string what) => await Eventually(() => Task.FromResult(condition()), what);

    internal static async Task Eventually(Func<Task<bool>> condition, string what)
    {
        DateTime deadline = DateTime.UtcNow + Timeout;
        while (!await condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("Timed out waiting for: " + what);
            }

            await Task.Delay(20);
        }
    }

    private static ICallDialer Dialer(params ICallFrontEnd[] frontEnds)
    {
        var services = new ServiceCollection();
        ICallsBuilder builder = services.AddCalls((_, _) => Task.CompletedTask);
        foreach (ICallFrontEnd frontEnd in frontEnds)
        {
            builder.AddFrontEnd(_ => frontEnd);
        }

        return services.BuildServiceProvider().GetRequiredService<ICallDialer>();
    }

    /// <summary>A service that lives for one call.</summary>
    internal sealed class CallScope : IAsyncDisposable
    {
        public Call? Call { get; set; }

        public bool Disposed { get; private set; }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>Every scope the handler saw.</summary>
    internal sealed class ScopeLog
    {
        public ConcurrentQueue<CallScope> Scopes { get; } = new();
    }

    /// <summary>A handler that takes a scoped service, records it, and ends the call.</summary>
    internal sealed class ScopedAgent(CallScope scope, ScopeLog log) : ICallHandler
    {
        public async Task HandleAsync(Call call, CancellationToken cancellationToken)
        {
            scope.Call = call;
            log.Scopes.Enqueue(scope);
            await call.WaitForEndAsync(cancellationToken);
        }
    }

    /// <summary>A front end that records its start and stop and exposes the dialers it is given.</summary>
    internal sealed class FakeFrontEnd(string name, ConcurrentQueue<string>? order, params ICallDialer[] dialers) : ICallFrontEnd
    {
        public bool FailStart { get; init; }

        public string Name => name;

        public CallMediaKinds Media => CallMediaKinds.Audio;

        public IReadOnlyList<ICallDialer> Dialers => dialers;

        public ValueTask StartAsync(CancellationToken cancellationToken)
        {
            order?.Enqueue("start " + name);
            return FailStart ? throw new InvalidOperationException("broken route") : ValueTask.CompletedTask;
        }

        public ValueTask StopAsync(CancellationToken cancellationToken)
        {
            order?.Enqueue("stop " + name);
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>A dialer that records requests and returns no call.</summary>
    internal sealed class FakeDialer(params string[] routes) : ICallDialer
    {
        public ConcurrentQueue<CallDialRequest> Dialed { get; } = new();

        public IReadOnlyList<string> Routes => routes;

        public CallMediaKinds Media { get; init; } = CallMediaKinds.Audio;

        public ValueTask<Call> DialAsync(CallDialRequest request, CancellationToken cancellationToken = default)
        {
            Dialed.Enqueue(request);
            return ValueTask.FromResult<Call>(null!);
        }
    }
}

#nullable enable

using System.Net;
using HPD.Audio.Calls;
using HPD.Audio.Sip.Tests.Calls;
using HPD.Audio.Sip.Tests.Endpoint;
using HPD.Media.Sip;
using static HPD.Audio.Sip.Tests.Endpoint.EndpointKit;
using SipNameAddress = HPD.Media.Sip.SipNameAddress;

namespace HPD.Audio.Sip.Tests.Diagnostics;

/// <summary>
/// T-S8 design 8.2: <c>hpd.sip.trunk.registered</c>, <c>hpd.sip.authentication.refused</c>, and <c>hpd.calls.refused</c> for
/// the calls the endpoint refuses, recorded on the paths that should record them, with bounded tags.
/// </summary>
public sealed class SipEndpointMetricsTests
{
    private const string Refused = "hpd.calls.refused";
    private const string AuthenticationRefused = "hpd.sip.authentication.refused";
    private const string Registered = "hpd.sip.trunk.registered";

    [Fact]
    public async Task WrongCredentials_CountAnAuthenticationRefusal_NotLimited()
    {
        using var meters = new TestMeterFactory();
        using var metrics = new MetricCollector(meters);
        SipCredentials credentials = Credentials("trunk-user", "right-password");
        await using EndpointNode callee = await EndpointNode.StartAsync("callee", configure: o => o with
        {
            Name = "edge",
            MeterFactory = meters,
            Trunks = [LoopbackInbound("authenticated", inbound => inbound with { Authentication = credentials })]
        });
        await using EndpointNode caller = await EndpointNode.StartAsync("caller", configure: o => o with
        {
            Trunks = [callee.TrunkTo(configure: outbound => outbound with { Credentials = Credentials("trunk-user", "wrong-password") })]
        });

        SipAudioCall call = await caller.Endpoint.PlaceCallAsync(Dial("+15552220000"));
        Assert.Equal(AudioCallFailure.Declined, await OutcomeAsync(call));

        MetricCollector.Measurement refusal = Assert.Single(metrics.For(AuthenticationRefused));
        Assert.Equal(1, refusal.Value);
        Assert.Equal("edge", refusal.Tags["endpoint"]);
        Assert.Equal(false, refusal.Tags["limited"]);
        MetricCollector.Measurement refused = Assert.Single(metrics.For(Refused));
        Assert.Equal("sip:authenticated", refused.Tags["route"]);
        Assert.Equal(AudioCallRefusalReasons.Authentication, refused.Tags["reason"]);
    }

    [Fact]
    public async Task ALimitedSource_CountsLimitedRefusals()
    {
        using var meters = new TestMeterFactory();
        using var metrics = new MetricCollector(meters);
        await using EndpointNode callee = await EndpointNode.StartAsync("callee", configure: o => o with
        {
            MeterFactory = meters,
            Trunks = [LoopbackInbound("authenticated", inbound => inbound with { Authentication = Credentials("u", "p4ssword") })],
            AuthenticationLimits = new SipAuthenticationLimits { MaxFailures = 1, Window = TimeSpan.FromSeconds(30) }
        });
        await using ScriptedSipPeer attacker = ScriptedSipPeer.Start(new ScriptedSipPeerOptions { BindAddress = IPAddress.Loopback, Manual = true });
        var target = new IPEndPoint(IPAddress.Loopback, callee.Port);

        for (int i = 0; i < 3; i++)
        {
            SipWireMessage invite = attacker.CreateInvite($"sip:+15552220000@127.0.0.1:{callee.Port}", sdp: null);
            await attacker.SendRawAsync(invite.ToBytes(), target);
            ScriptedSipDatagram response = await attacker.TakeAsync(m => !m.IsRequest && m.StatusCode >= 300 && m.TopVia?.Branch == invite.TopVia!.Branch);
            await attacker.SendRawAsync(attacker.CreateAck(invite, response.Wire).ToBytes(), target);
        }

        // The first INVITE is challenged (not a refusal); the next two come from a source over its limit.
        IReadOnlyList<MetricCollector.Measurement> refusals = metrics.For(AuthenticationRefused);
        Assert.Equal(2, refusals.Count);
        Assert.All(refusals, refusal => Assert.Equal(true, refusal.Tags["limited"]));
        Assert.Equal("sip", refusals[0].Tags["endpoint"]);
        Assert.Equal(2, metrics.For(Refused).Count(m => (string?)m.Tags["reason"] == AudioCallRefusalReasons.Authentication));
    }

    [Fact]
    public async Task UnknownSourcesAndUnacceptedNumbers_AreRefusedForNoTrunk()
    {
        using var meters = new TestMeterFactory();
        using var metrics = new MetricCollector(meters);
        await using EndpointNode callee = await EndpointNode.StartAsync("callee", configure: o => o with
        {
            MeterFactory = meters,
            Trunks = [new SipTrunk { Name = "provider", Inbound = new SipInboundTrunk { AllowedSources = [SipAddressRange.Parse("203.0.113.0/24")] } }]
        });
        await using EndpointNode caller = await EndpointNode.StartAsync("caller", configure: o => o with { Trunks = [callee.TrunkTo()] });

        SipAudioCall call = await caller.Endpoint.PlaceCallAsync(Dial("+15552220000"));
        Assert.Equal(AudioCallFailure.Declined, await OutcomeAsync(call));

        MetricCollector.Measurement refused = Assert.Single(metrics.For(Refused));
        Assert.Equal("sip", refused.Tags["route"]);
        Assert.Equal(AudioCallRefusalReasons.NoTrunk, refused.Tags["reason"]);
        Assert.Empty(metrics.For(AuthenticationRefused));
    }

    [Fact]
    public async Task ACallerTheTrunkDoesNotAllow_IsRefusedAsSuch()
    {
        using var meters = new TestMeterFactory();
        using var metrics = new MetricCollector(meters);
        await using EndpointNode callee = await EndpointNode.StartAsync("callee", configure: o => o with
        {
            MeterFactory = meters,
            Trunks = [LoopbackInbound(configure: inbound => inbound with { AllowedCallers = ["+15559990000"] })]
        });
        await using EndpointNode caller = await EndpointNode.StartAsync("caller", configure: o => o with { Trunks = [callee.TrunkTo()] });

        SipAudioCall call = await caller.Endpoint.PlaceCallAsync(Dial("+15552220000"));
        Assert.Equal(AudioCallFailure.Declined, await OutcomeAsync(call));

        MetricCollector.Measurement refused = Assert.Single(metrics.For(Refused));
        Assert.Equal("sip:loopback", refused.Tags["route"]);
        Assert.Equal(AudioCallRefusalReasons.CallerNotAllowed, refused.Tags["reason"]);
    }

    [Fact]
    public async Task TrunkAndHostLimits_AreRefusedWithTheirReasons_InBothDirections()
    {
        using var meters = new TestMeterFactory();
        using var metrics = new MetricCollector(meters);
        await using EndpointNode full = await EndpointNode.StartAsync("full", configure: o => o with { MeterFactory = meters, Trunks = [LoopbackInbound()] }, maxCalls: 1);
        await using EndpointNode limited = await EndpointNode.StartAsync("limited", configure: o => o with
        {
            MeterFactory = meters,
            Trunks = [new SipTrunk
            {
                Name = "pair",
                Inbound = new SipInboundTrunk { AllowedSources = [SipAddressRange.Parse("127.0.0.0/8")] },
                Outbound = new SipOutboundTrunk { Address = "127.0.0.1:9", Numbers = ["+15551110000"], MaxConcurrentCalls = 1 }
            }]
        });
        await using EndpointNode caller = await EndpointNode.StartAsync("caller", configure: o => o with { Trunks = [full.TrunkTo("full"), limited.TrunkTo("limited")] });

        // Host full: the second incoming call while one runs.
        SipAudioCall first = await caller.Endpoint.PlaceCallAsync(Dial("+15552220000", "full"));
        await first.WaitForConnectedAsync().WithTimeout();
        SipAudioCall second = await caller.Endpoint.PlaceCallAsync(Dial("+15552220001", "full"));
        Assert.Equal(AudioCallFailure.Unreachable, await OutcomeAsync(second));
        Assert.Contains(metrics.For(Refused), m => (string?)m.Tags["route"] == "sip:loopback" && (string?)m.Tags["reason"] == AudioCallRefusalReasons.HostFull);

        // Trunk limit, incoming: the trunk's one slot is taken by a call in.
        SipAudioCall inbound = await caller.Endpoint.PlaceCallAsync(Dial("+15552220002", "limited"));
        await inbound.WaitForConnectedAsync().WithTimeout();
        SipAudioCall overLimit = await caller.Endpoint.PlaceCallAsync(Dial("+15552220003", "limited"));
        Assert.Equal(AudioCallFailure.Unreachable, await OutcomeAsync(overLimit));
        Assert.Contains(metrics.For(Refused), m => (string?)m.Tags["route"] == "sip:pair" && (string?)m.Tags["reason"] == AudioCallRefusalReasons.TrunkLimit);

        // Trunk limit, outbound: the same slot refuses a call out before anything is sent.
        int before = metrics.For(Refused).Count;
        await Assert.ThrowsAsync<AudioCallException>(() => limited.Endpoint.DialAsync(new AudioCallDialRequest { To = "+15552220004" }).AsTask());
        MetricCollector.Measurement outbound = metrics.For(Refused).Skip(before).Single();
        Assert.Equal("sip:pair", outbound.Tags["route"]);
        Assert.Equal(AudioCallRefusalReasons.TrunkLimit, outbound.Tags["reason"]);

        await first.HangUpAsync();
        await inbound.HangUpAsync();
        AssertBoundedTags(metrics);
    }

    [Fact]
    public async Task TrunkRegistered_IsObservedPerRegistrationTrunk_WhileTheEndpointRuns()
    {
        using var meters = new TestMeterFactory();
        using var metrics = new MetricCollector(meters);
        await using EndpointNode registrar = await EndpointNode.StartAsync("registrar", configure: o => o with { Trunks = [LoopbackInbound()] });
        var allow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        registrar.Endpoint.Stack.MapRequest(SipMethod.Register, async (request, token) =>
        {
            await allow.Task.WaitAsync(token);
            SipResponse ok = request.CreateResponse(200);
            foreach (SipContact contact in request.Request.Contact)
            {
                if (contact.Expires != 0 && request.Request.Headers.Get("Expires") != "0")
                {
                    ok.Headers.Add(SipHeaderNames.Contact, contact.Address + ";expires=300");
                }
            }

            await request.SendResponseAsync(ok, token);
        });
        var registration = new SipTrunk
        {
            Name = "pbx",
            Registration = new SipTrunkRegistration
            {
                Registrar = SipUri.Parse($"sip:127.0.0.1:{registrar.Port}"),
                AddressOfRecord = SipNameAddress.Parse("<sip:1001@pbx.test>"),
                Credentials = Credentials("1001", "x")
            }
        };
        var outboundOnly = new SipTrunk { Name = "carrier", Outbound = new SipOutboundTrunk { Address = "127.0.0.1:9", Numbers = ["+15551110000"] } };

        EndpointNode phone = await EndpointNode.StartAsync("phone", configure: o => o with { Name = "edge", MeterFactory = meters, Trunks = [registration, outboundOnly] });
        try
        {
            MetricCollector.Measurement registering = Assert.Single(metrics.Observe(Registered));
            Assert.Equal(0, registering.Value);
            Assert.Equal("edge", registering.Tags["endpoint"]);
            Assert.Equal("pbx", registering.Tags["trunk"]);

            allow.TrySetResult();
            await CallKit.EventuallyAsync(() => phone.Endpoint.Trunks[0].RegistrationState == SipRegistrationState.Registered, "the trunk registers");
            Assert.Equal(1, Assert.Single(metrics.Observe(Registered)).Value);
        }
        finally
        {
            await phone.DisposeAsync();
        }

        Assert.Empty(metrics.Observe(Registered));
    }

    /// <summary>Tags hold only the bounded keys, and never a number or a call id.</summary>
    private static void AssertBoundedTags(MetricCollector metrics)
    {
        string[] allowedKeys = ["route", "reason", "direction", "end", "failure", "outcome", "endpoint", "limited", "trunk"];
        foreach (MetricCollector.Measurement measurement in metrics.Measurements)
        {
            foreach ((string key, object? value) in measurement.Tags)
            {
                Assert.Contains(key, allowedKeys);
                Assert.DoesNotContain("555", Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty, StringComparison.Ordinal);
            }
        }
    }
}

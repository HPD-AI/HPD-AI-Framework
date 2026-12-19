#nullable enable

using HPD.Calls;
using HPD.Calls.Sip.Tests.Calls;
using HPD.Media.Sip;
using static HPD.Calls.Sip.Tests.Endpoint.EndpointKit;

namespace HPD.Calls.Sip.Tests.Endpoint;

/// <summary>
/// T-S8 design 4.4: the endpoint as an <see cref="ICallDialer"/>. Routes per trunk and for direct SIP, route selection
/// (unknown, ambiguous, single), the request mapping, and parameters as X- headers.
/// </summary>
public sealed class SipEndpointDialerTests
{
    private static SipTrunk Outbound(string name, string address = "203.0.113.10") =>
        new() { Name = name, Outbound = new SipOutboundTrunk { Address = address, Numbers = ["+15551110000"] } };

    // ---- routes ----

    [Fact]
    public async Task Routes_WithoutTrunks_AreTheDirectRoute()
    {
        await using var host = new CallHost((_, _) => Task.CompletedTask);
        await using var endpoint = new SipEndpoint(host, Options(SipTransportProtocol.Udp));
        Assert.Equal(["sip"], endpoint.Routes);
    }

    [Fact]
    public async Task Routes_WithOneTrunk_AreThatTrunkOnly()
    {
        await using var host = new CallHost((_, _) => Task.CompletedTask);
        await using var endpoint = new SipEndpoint(host, Options(SipTransportProtocol.Udp) with { Trunks = [Outbound("acme"), LoopbackInbound()] });
        Assert.Equal(["sip:acme"], endpoint.Routes);
    }

    [Fact]
    public async Task Routes_WithSeveralTrunks_AreEachTrunkThenTheDirectRoute_RegistrationTrunksIncluded()
    {
        await using var host = new CallHost((_, _) => Task.CompletedTask);
        var registration = new SipTrunk
        {
            Name = "pbx",
            Registration = new SipTrunkRegistration
            {
                Registrar = SipUri.Parse("sip:pbx.example.com"),
                AddressOfRecord = HPD.Media.Sip.SipNameAddress.Parse("<sip:1001@pbx.example.com>"),
                Credentials = Credentials("1001", "secret")
            }
        };
        await using var endpoint = new SipEndpoint(host, Options(SipTransportProtocol.Udp) with
        {
            Trunks = [Outbound("acme"), LoopbackInbound(), registration, Outbound("telnyx", "203.0.113.11")]
        });

        Assert.Equal(["sip:acme", "sip:pbx", "sip:telnyx", "sip"], endpoint.Routes);
        Assert.Same(endpoint.Routes, ((ICallDialer)endpoint).Routes);
    }

    // ---- media ----

    [Fact]
    public async Task ARequestForVideo_IsRefusedWithMediaNotSupported_AndNothingIsSent()
    {
        await using EndpointNode node = await EndpointNode.StartAsync("caller", configure: o => o with { Trunks = [Outbound("acme")] });

        Assert.Equal(CallMediaKinds.Audio, ((ICallDialer)node.Endpoint).Media);
        CallException refused = await Assert.ThrowsAsync<CallException>(() =>
            node.Endpoint.DialAsync(new CallDialRequest { To = "+15552220000", Route = "sip:acme", Media = CallMediaKinds.Video }).AsTask());
        Assert.Equal(CallFailure.MediaNotSupported, refused.Reason);
    }

    // ---- route selection ----

    [Fact]
    public async Task UnknownRoute_Throws()
    {
        await using EndpointNode node = await EndpointNode.StartAsync("caller", configure: o => o with { Trunks = [Outbound("acme")] });

        ArgumentException unknown = await Assert.ThrowsAsync<ArgumentException>(() => node.Endpoint.DialAsync(new CallDialRequest { To = "+15552220000", Route = "sip:nope" }).AsTask());
        Assert.Equal("request.Route", unknown.ParamName);
        Assert.Contains("sip:acme", unknown.Message, StringComparison.Ordinal);

        ArgumentException twilio = await Assert.ThrowsAsync<ArgumentException>(() => node.Endpoint.DialAsync(new CallDialRequest { To = "+15552220000", Route = "twilio" }).AsTask());
        Assert.Equal("request.Route", twilio.ParamName);

        // With one trunk every call goes through it, so the direct route is not offered.
        ArgumentException direct = await Assert.ThrowsAsync<ArgumentException>(() => node.Endpoint.DialAsync(new CallDialRequest { To = "sip:bob@203.0.113.20", Route = "sip" }).AsTask());
        Assert.Contains("one trunk", direct.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NoRouteWhileSeveralCanDial_Throws()
    {
        await using EndpointNode node = await EndpointNode.StartAsync("caller", configure: o => o with { Trunks = [Outbound("acme"), Outbound("telnyx", "203.0.113.11")] });

        ArgumentException error = await Assert.ThrowsAsync<ArgumentException>(() => node.Endpoint.DialAsync(new CallDialRequest { To = "+15552220000" }).AsTask());
        Assert.Equal("request.Route", error.ParamName);
        Assert.Contains("sip:acme, sip:telnyx, sip", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NoRoute_WithASingleRoute_UsesIt_AndMapsTheRequest()
    {
        await using EndpointNode callee = await EndpointNode.StartAsync("callee", configure: o => o with { Trunks = [LoopbackInbound()] });
        await using EndpointNode caller = await EndpointNode.StartAsync("caller", configure: o => o with
        {
            Trunks = [callee.TrunkTo("acme", outbound => outbound with { Numbers = ["+15551110000", "+15551110001"] })]
        });

        Call call = await caller.Endpoint.DialAsync(new CallDialRequest
        {
            To = "+15552220000",
            From = "+15551110001",
            Id = "dialed-1",
            RingingTimeout = TimeSpan.FromSeconds(20),
            Parameters = new Dictionary<string, string> { ["customerId"] = "c-42", ["X-Campaign"] = "spring" }
        });

        SipCall placed = Assert.IsType<SipCall>(call);
        Assert.Equal("dialed-1", placed.Id);
        Assert.Equal("sip:acme", placed.Route);
        Assert.Equal(CallDirection.Outbound, placed.Direction);
        Assert.Equal("+15551110001", placed.From!.Number);
        Assert.Equal("+15552220000", placed.To!.Number);
        Assert.True(caller.Host.TryGetCall("dialed-1", out _));

        SipCall atCallee = await callee.NextSipCallAsync();
        await placed.WaitForConnectedAsync().WithTimeout();
        Assert.Equal("c-42", atCallee.Info.Request.Headers.Get("X-customerId"));
        Assert.Equal("spring", atCallee.Info.Request.Headers.Get("X-Campaign"));
        Assert.Equal("+15551110001", atCallee.From!.Number);
        await placed.HangUpAsync();
        await ClosedAsync(atCallee);
    }

    [Fact]
    public async Task ATrunkRoute_SelectsTheTrunk_WithoutRegardToCase()
    {
        await using EndpointNode first = await EndpointNode.StartAsync("first", configure: o => o with { Trunks = [LoopbackInbound()] });
        await using EndpointNode second = await EndpointNode.StartAsync("second", configure: o => o with { Trunks = [LoopbackInbound()] });
        await using EndpointNode caller = await EndpointNode.StartAsync("caller", configure: o => o with
        {
            Trunks = [first.TrunkTo("one"), second.TrunkTo("two")]
        });

        Call call = await caller.Endpoint.DialAsync(new CallDialRequest { To = "+15552220000", Route = "SIP:Two" });

        Assert.Equal("sip:two", call.Route);
        await second.NextSipCallAsync();
        Assert.False(await first.AnyCallAsync(TimeSpan.FromMilliseconds(300)));
        await call.WaitForConnectedAsync().WithTimeout();
        await call.HangUpAsync();
    }

    [Fact]
    public async Task TheDirectRoute_DialsASipUriWithoutATrunk_AndRefusesANumber()
    {
        await using EndpointNode callee = await EndpointNode.StartAsync("callee", configure: o => o with { AcceptCallsWithoutTrunk = true });
        await using EndpointNode caller = await EndpointNode.StartAsync("caller");

        Call call = await caller.Endpoint.DialAsync(new CallDialRequest { To = callee.Uri("bob"), Route = "sip", DigitsAfterAnswer = "12" });
        Assert.Equal("sip", call.Route);
        SipCall atCallee = await callee.NextSipCallAsync();
        await call.WaitForConnectedAsync().WithTimeout();
        Assert.Equal("bob", atCallee.Info.CalledUri.User);
        await call.HangUpAsync();
        await ClosedAsync(atCallee);

        ArgumentException number = await Assert.ThrowsAsync<ArgumentException>(() => caller.Endpoint.DialAsync(new CallDialRequest { To = "+15552220000" }).AsTask());
        Assert.Equal("request.To", number.ParamName);
    }

    // ---- parameters ----

    [Fact]
    public void Parameters_BecomeXHeaders()
    {
        IReadOnlyDictionary<string, string> headers = SipEndpoint.HeadersOf(new Dictionary<string, string>
        {
            ["customerId"] = "c-42",
            ["X-Campaign"] = "spring",
            ["x-lower"] = "kept"
        });

        Assert.Equal("c-42", headers["X-customerId"]);
        Assert.Equal("spring", headers["X-Campaign"]);
        Assert.Equal("kept", headers["x-lower"]);
        Assert.Equal(3, headers.Count);
    }

    [Fact]
    public void Parameters_NeverReachAReservedHeader()
    {
        // A key the stack owns is sent as an X- header, never as the header itself.
        IReadOnlyDictionary<string, string> headers = SipEndpoint.HeadersOf(new Dictionary<string, string> { ["Via"] = "x", ["Contact"] = "y" });
        Assert.Equal(["X-Via", "X-Contact"], headers.Keys);
        Assert.All(headers.Keys, key => Assert.False(SipOutboundTrunk.IsReservedHeader(key)));
    }

    [Theory]
    [InlineData("has space")]
    [InlineData("colon:name")]
    [InlineData("")]
    public void Parameters_WithAnInvalidName_Throw(string key)
    {
        ArgumentException error = Assert.Throws<ArgumentException>(() => SipEndpoint.HeadersOf(new Dictionary<string, string> { [key] = "v" }));
        Assert.Equal("request.Parameters", error.ParamName);
    }

    [Fact]
    public void Parameters_ThatNameOneHeader_OrCarryALineBreak_Throw()
    {
        ArgumentException twice = Assert.Throws<ArgumentException>(() => SipEndpoint.HeadersOf(new Dictionary<string, string> { ["Foo"] = "1", ["X-Foo"] = "2" }));
        Assert.Equal("request.Parameters", twice.ParamName);
        Assert.Contains("X-Foo", twice.Message, StringComparison.Ordinal);

        ArgumentException lineBreak = Assert.Throws<ArgumentException>(() => SipEndpoint.HeadersOf(new Dictionary<string, string> { ["Foo"] = "a\r\nVia: evil" }));
        Assert.Equal("request.Parameters", lineBreak.ParamName);
    }

    [Fact]
    public async Task DialAsync_RefusedByTheTrunkLimit_ThrowsBusy()
    {
        await using EndpointNode callee = await EndpointNode.StartAsync("callee", configure: o => o with { Trunks = [LoopbackInbound()] });
        await using EndpointNode caller = await EndpointNode.StartAsync("caller", configure: o => o with
        {
            Trunks = [callee.TrunkTo("acme", outbound => outbound with { MaxConcurrentCalls = 1 })]
        });

        Call first = await caller.Endpoint.DialAsync(new CallDialRequest { To = "+15552220000" });
        CallException busy = await Assert.ThrowsAsync<CallException>(() => caller.Endpoint.DialAsync(new CallDialRequest { To = "+15552220001" }).AsTask());
        Assert.Equal(CallFailure.Busy, busy.Reason);
        await first.HangUpAsync();
    }
}

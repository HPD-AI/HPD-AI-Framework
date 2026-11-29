#nullable enable

namespace HPD.Media.Sip.Tests.Dialogs;

/// <summary>
/// Route sets (RFC 3261 sections 12.1.1, 12.1.2, 12.2.1.1, 16.12.1.2, 19.1.1; RFC 3608). Examples are the RFC's, checked
/// against https://www.rfc-editor.org/rfc/rfc3261.txt.
/// </summary>
public sealed class SipRouteSetTests
{
    private static SipRequest NewRequest() => SipRequest.Create(
        SipMethod.Bye,
        SipUri.Parse("sip:placeholder@example.com"),
        SipNameAddress.Parse("<sip:alice@atlanta.com>;tag=a"),
        SipNameAddress.Parse("<sip:bob@biloxi.com>;tag=b"),
        DialogMessages.CallId,
        new SipCSeq(2, SipMethod.Bye));

    private static SipRouteSet Routes(params string[] values) => SipRouteSet.Create(values.Select(SipNameAddress.Parse));

    private static string[] RouteValues(SipRequest request) => request.Route.Select(route => route.Uri.ToString()).ToArray();

    [Fact]
    public void Rfc3261_12_2_1_1_strict_router_example()
    {
        // RFC 3261 section 12.2.1.1: remote target sip:user@remoteua, route set <sip:proxy1>,<sip:proxy2>,<sip:proxy3;lr>,<sip:proxy4>
        // gives "METHOD sip:proxy1" and "Route: <sip:proxy2>,<sip:proxy3;lr>,<sip:proxy4>,<sip:user@remoteua>".
        SipRouteSet routes = Routes("<sip:proxy1>", "<sip:proxy2>", "<sip:proxy3;lr>", "<sip:proxy4>");
        SipRequest request = NewRequest();

        SipUri nextHop = routes.Apply(request, SipUri.Parse("sip:user@remoteua"));

        Assert.True(routes.IsStrict);
        Assert.Equal("sip:proxy1", request.RequestUri.ToString());
        Assert.Equal(["sip:proxy2", "sip:proxy3;lr", "sip:proxy4", "sip:user@remoteua"], RouteValues(request));
        Assert.Equal("sip:proxy1", nextHop.ToString());
        Assert.Equal(4, request.Headers.CountOf(SipHeaderNames.Route));
    }

    [Fact]
    public void Loose_router_keeps_target_in_request_uri_and_whole_set_in_route()
    {
        SipRouteSet routes = Routes("<sip:p1.example.com;lr>", "<sip:p2.example.com;lr;ftag=x>");
        SipRequest request = NewRequest();

        SipUri nextHop = routes.Apply(request, SipUri.Parse("sip:callee@u2.domain.com"));

        Assert.False(routes.IsStrict);
        Assert.Equal("sip:callee@u2.domain.com", request.RequestUri.ToString());
        Assert.Equal(["sip:p1.example.com;lr", "sip:p2.example.com;lr;ftag=x"], RouteValues(request));
        Assert.Equal("sip:p1.example.com;lr", nextHop.ToString());
    }

    [Fact]
    public void Empty_route_set_puts_target_in_request_uri_and_adds_no_route()
    {
        SipRequest request = NewRequest();
        request.Headers.Add(SipHeaderNames.Route, "<sip:stale.example.com;lr>");

        SipUri nextHop = SipRouteSet.Empty.Apply(request, SipUri.Parse("sip:bob@192.0.2.4:5070"));

        Assert.Equal("sip:bob@192.0.2.4:5070", request.RequestUri.ToString());
        Assert.False(request.Headers.Contains(SipHeaderNames.Route));
        Assert.Equal("sip:bob@192.0.2.4:5070", nextHop.ToString());
    }

    [Fact]
    public void Strict_router_request_uri_drops_parameters_a_request_uri_cannot_carry()
    {
        // RFC 3261 section 19.1.1 table 1: "method" and URI headers are not allowed in a Request-URI; lr, maddr, transport,
        // ttl, and other parameters are.
        SipRouteSet routes = Routes("<sip:proxy1.example.com;transport=tcp;maddr=192.0.2.9;method=INVITE;x=1?Subject=hi>");
        SipRequest request = NewRequest();

        SipUri nextHop = routes.Apply(request, SipUri.Parse("sip:bob@192.0.2.4"));

        SipUri requestUri = request.RequestUri;
        Assert.False(requestUri.Parameters.Contains("method"));
        Assert.Empty(requestUri.Headers);
        Assert.Equal("tcp", requestUri.Transport);
        Assert.Equal("192.0.2.9", requestUri.MaddrParameter);
        Assert.Equal("1", requestUri.Parameters["x"]);
        Assert.Equal(requestUri, nextHop);
        Assert.Equal(["sip:bob@192.0.2.4"], RouteValues(request));
    }

    [Fact]
    public void Strict_router_followed_by_loose_router_sends_to_the_strict_router()
    {
        // RFC 3261 section 8.1.2: "If the first element in the route set indicated a strict router ... the procedures MUST be
        // applied to the Request-URI of the request" - not to the first Route, which here is a loose router.
        SipRouteSet routes = Routes("<sip:strict.example.com>", "<sip:loose.example.com;lr>");
        SipRequest request = NewRequest();

        SipUri nextHop = routes.Apply(request, SipUri.Parse("sip:bob@192.0.2.4"));

        Assert.Equal("sip:strict.example.com", nextHop.ToString());
        Assert.Equal("sip:strict.example.com", request.RequestUri.ToString());
        Assert.Equal("sip:loose.example.com;lr", request.Route[0].Uri.ToString());
        Assert.Equal(nextHop, routes.GetNextHop(SipUri.Parse("sip:bob@192.0.2.4")));
    }

    [Fact]
    public void Rfc3261_16_12_1_2_uas_route_set_is_record_route_in_order()
    {
        // RFC 3261 section 16.12.1.2: U2 receives the INVITE with Record-Route p4;lr, p3 (strict), p2;lr, p1;lr and later sends
        // "BYE sip:caller@u1.example.com" with Route p4;lr, p3, p2;lr, p1;lr.
        SipRequest invite = DialogMessages.ParseRequest(
            "INVITE sip:callee@u2.domain.com SIP/2.0\n" +
            "Via: SIP/2.0/UDP p4.domain.com;branch=z9hG4bK4\n" +
            "Max-Forwards: 66\n" +
            "To: <sip:callee@u2.domain.com>\n" +
            "From: <sip:caller@u1.example.com>;tag=u1\n" +
            "Call-ID: strict@u1.example.com\n" +
            "CSeq: 1 INVITE\n" +
            "Contact: sip:caller@u1.example.com\n" +
            "Record-Route: <sip:p4.domain.com;lr>\n" +
            "Record-Route: <sip:p3.middle.com>\n" +
            "Record-Route: <sip:p2.example.com;lr>\n" +
            "Record-Route: <sip:p1.example.com;lr>\n" +
            "Content-Length: 0\n\n");

        Assert.True(SipRouteSet.TryFromRequest(invite, out SipRouteSet? routes));
        SipRequest bye = NewRequest();
        SipUri nextHop = routes.Apply(bye, SipUri.Parse("sip:caller@u1.example.com"));

        Assert.Equal("sip:caller@u1.example.com", bye.RequestUri.ToString());
        Assert.Equal(["sip:p4.domain.com;lr", "sip:p3.middle.com", "sip:p2.example.com;lr", "sip:p1.example.com;lr"], RouteValues(bye));
        Assert.Equal("sip:p4.domain.com;lr", nextHop.ToString());
    }

    [Fact]
    public void Rfc3261_16_12_1_2_uac_route_set_is_record_route_reversed()
    {
        // The 200 OK U1 receives carries the same Record-Route values (RFC 3261 section 12.1.1: copied in order); U1 reverses
        // them (section 12.1.2): p1;lr, p2;lr, p3, p4;lr - a loose first hop.
        SipRequest invite = DialogMessages.OutgoingInvite("sip:callee@u2.domain.com");
        SipResponse ok = DialogMessages.IncomingResponse(
            invite,
            200,
            "u2",
            "<sip:callee@u2.domain.com>",
            "Record-Route: <sip:p4.domain.com;lr>\nRecord-Route: <sip:p3.middle.com>\nRecord-Route: <sip:p2.example.com;lr>\nRecord-Route: <sip:p1.example.com;lr>");

        Assert.True(SipRouteSet.TryFromResponse(ok, out SipRouteSet? routes));
        SipRequest bye = NewRequest();
        routes.Apply(bye, SipUri.Parse("sip:callee@u2.domain.com"));

        Assert.False(routes.IsStrict);
        Assert.Equal("sip:callee@u2.domain.com", bye.RequestUri.ToString());
        Assert.Equal(["sip:p1.example.com;lr", "sip:p2.example.com;lr", "sip:p3.middle.com", "sip:p4.domain.com;lr"], RouteValues(bye));
    }

    [Fact]
    public void Record_route_values_on_one_line_and_parameters_are_preserved()
    {
        SipRequest invite = DialogMessages.IncomingInvite(recordRoute: "Record-Route: <sip:p1.example.com;lr;ftag=abc>;x=y, <sip:p2.example.com;lr>");

        Assert.True(SipRouteSet.TryFromRequest(invite, out SipRouteSet? routes));

        Assert.Equal(2, routes.Count);
        Assert.Equal("abc", routes[0].Uri.Parameters["ftag"]);
        Assert.Equal("y", routes[0].Parameters["x"]);
        SipRequest bye = NewRequest();
        routes.Apply(bye, SipUri.Parse("sip:alice@pc33.atlanta.com"));
        Assert.Equal("<sip:p1.example.com;lr;ftag=abc>;x=y", bye.Headers.GetAll(SipHeaderNames.Route)[0]);
    }

    [Theory]
    [InlineData("Record-Route: <tel:+15551234567>")]
    [InlineData("Record-Route: <http://proxy.example.com>")]
    [InlineData("Record-Route: <sip:p1.example.com;lr>, <sip:")]
    public void Uas_route_set_refuses_malformed_or_non_sip_record_route(string recordRoute)
    {
        // RFC 3261 section 16.6: Record-Route holds sip/sips URIs; pjsip answers such an INVITE 400 (pj/sip_dialog.c:575-581).
        SipRequest invite = DialogMessages.IncomingInvite(recordRoute: recordRoute);

        Assert.False(SipRouteSet.TryFromRequest(invite, out _));
    }

    [Fact]
    public void Uac_route_set_skips_non_sip_record_route_values()
    {
        // A response cannot be rejected: pjsip drops the values (pj/sip_dialog.c:2302-2310).
        SipRequest invite = DialogMessages.OutgoingInvite();
        SipResponse ok = DialogMessages.IncomingResponse(invite, 200, "b", "<sip:bob@192.0.2.4>", "Record-Route: <sip:p2.example.com;lr>, <tel:+1555>, <sip:p1.example.com;lr>");

        Assert.True(SipRouteSet.TryFromResponse(ok, out SipRouteSet? routes));

        Assert.Equal(["sip:p1.example.com;lr", "sip:p2.example.com;lr"], routes.Select(route => route.Uri.ToString()));
    }

    [Fact]
    public void No_record_route_gives_the_empty_set()
    {
        Assert.True(SipRouteSet.TryFromRequest(DialogMessages.IncomingInvite(), out SipRouteSet? uas));
        Assert.Same(SipRouteSet.Empty, uas);
        SipRequest invite = DialogMessages.OutgoingInvite();
        Assert.True(SipRouteSet.TryFromResponse(DialogMessages.IncomingResponse(invite, 180, "b"), out SipRouteSet? uac));
        Assert.Same(SipRouteSet.Empty, uac);
    }

    [Fact]
    public void Preloaded_route_puts_local_routes_first_then_service_route()
    {
        // RFC 3608 section 6.1: "the service route set is appended to any locally configured route".
        IReadOnlyList<SipNameAddress> serviceRoute = [SipNameAddress.Parse("<sip:P2.HOME.EXAMPLE.COM;lr>"), SipNameAddress.Parse("<sip:HSP.HOME.EXAMPLE.COM;lr>")];

        SipRouteSet routes = SipRouteSet.CreatePreloaded([SipUri.Parse("sip:p1.visited.example.org;lr")], serviceRoute);
        SipRequest request = NewRequest();
        SipUri nextHop = routes.Apply(request, SipUri.Parse("sip:UA2@HOME.EXAMPLE.COM"));

        Assert.Equal("sip:UA2@HOME.EXAMPLE.COM", request.RequestUri.ToString());
        Assert.Equal(["sip:p1.visited.example.org;lr", "sip:P2.HOME.EXAMPLE.COM;lr", "sip:HSP.HOME.EXAMPLE.COM;lr"], RouteValues(request));
        Assert.Equal("sip:p1.visited.example.org;lr", nextHop.ToString());
    }

    [Fact]
    public void Preloaded_outbound_proxy_without_lr_is_strict_routed()
    {
        // Design section 10.4: a non-lr outbound proxy gets strict-route treatment.
        SipRouteSet routes = SipRouteSet.CreatePreloaded([SipUri.Parse("sip:proxy.example.com:5070")], null);
        SipRequest request = NewRequest();

        SipUri nextHop = routes.Apply(request, SipUri.Parse("sip:+15551234567@carrier.example.net"));

        Assert.Equal("sip:proxy.example.com:5070", request.RequestUri.ToString());
        Assert.Equal(["sip:+15551234567@carrier.example.net"], RouteValues(request));
        Assert.Equal("sip:proxy.example.com:5070", nextHop.ToString());
    }

    [Fact]
    public void Create_rejects_non_sip_routes_and_apply_rejects_received_requests()
    {
        Assert.Throws<ArgumentException>(() => SipRouteSet.Create([new SipNameAddress(SipUri.CreateTel("+15551234567"))]));
        SipRequest received = DialogMessages.IncomingInvite();
        Assert.Throws<InvalidOperationException>(() => SipRouteSet.Empty.Apply(received, SipUri.Parse("sip:x@example.com")));
    }
}

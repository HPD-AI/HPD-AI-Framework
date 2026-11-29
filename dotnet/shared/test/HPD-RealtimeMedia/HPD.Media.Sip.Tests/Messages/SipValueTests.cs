namespace HPD.Media.Sip.Tests.Messages;

public sealed class SipValueTests
{
    [Fact]
    public void Methods()
    {
        Assert.True(SipMethod.TryParse("INVITE", out SipMethod invite));
        Assert.Equal(SipMethod.Invite, invite);
        Assert.True(invite.IsKnown);
        Assert.True(SipMethod.TryParse("invite", out SipMethod lower));
        Assert.False(lower.IsKnown);
        Assert.NotEqual(SipMethod.Invite, lower);
        Assert.False(SipMethod.TryParse("IN VITE", out _));
        Assert.False(SipMethod.TryParse("", out _));
        Assert.Equal("NEWMETHOD", SipMethod.Parse("NEWMETHOD").Name);
        Assert.True(default(SipMethod).IsDefault);
        foreach (SipMethod method in new[] { SipMethod.Invite, SipMethod.Ack, SipMethod.Bye, SipMethod.Cancel, SipMethod.Options, SipMethod.Register, SipMethod.Prack, SipMethod.Update, SipMethod.Info, SipMethod.Refer, SipMethod.Notify, SipMethod.Subscribe, SipMethod.Message, SipMethod.Publish })
        {
            Assert.True(SipMethod.TryParse(method.Name, out SipMethod parsed));
            Assert.True(parsed.IsKnown);
            Assert.Same(method.Name, parsed.Name);
        }
    }

    [Theory]
    [InlineData("1 INVITE", 1u, "INVITE", true)]
    [InlineData("  4294967295   BYE ", 4294967295u, "BYE", true)]
    [InlineData("0009 INVITE", 9u, "INVITE", true)]
    [InlineData("4294967296 INVITE", 0u, "", false)]
    [InlineData("-1 INVITE", 0u, "", false)]
    [InlineData("1INVITE", 0u, "", false)]
    [InlineData("1", 0u, "", false)]
    [InlineData("1 INVITE x", 0u, "", false)]
    public void CSeqValues(string text, uint number, string method, bool valid)
    {
        Assert.Equal(valid, SipCSeq.TryParse(text, out SipCSeq cseq));
        if (valid)
        {
            Assert.Equal(number, cseq.Number);
            Assert.Equal(method, cseq.Method.Name);
        }
    }

    [Fact]
    public void MediaTypes()
    {
        Assert.True(SipMediaType.TryParse("multipart/mixed ; boundary=\"abc def\"", out SipMediaType? multipart));
        Assert.Equal("multipart/mixed", multipart.MediaType);
        Assert.Equal("abc def", multipart.Parameters.GetUnquoted("boundary"));
        Assert.True(SipMediaType.TryParse("application/SDP", out SipMediaType? sdp));
        Assert.True(sdp.Is("application", "sdp"));
        Assert.True(SipMediaType.TryParse("*/*", out SipMediaType? any));
        Assert.True(any.Accepts(sdp));
        Assert.True(SipMediaType.TryParse("application/*", out SipMediaType? application));
        Assert.True(application.Accepts(sdp));
        Assert.False(SipMediaType.TryParse("text/plain", out SipMediaType? text) && text.Accepts(sdp));
        Assert.False(SipMediaType.TryParse("application", out _));
        Assert.False(SipMediaType.TryParse("application/", out _));
        Assert.Equal("application/sdp", SipMediaType.ApplicationSdp.ToString());
    }

    [Fact]
    public void Reasons()
    {
        Assert.True(SipReason.TryParse("Q.850 ;cause=16 ;text=\"Terminated\"", out SipReason? q850));
        Assert.Equal(new SipReason("Q.850", 16, "Terminated"), q850);
        Assert.True(SipReason.TryParse("SIP;cause=487", out SipReason? sip));
        Assert.Equal(new SipReason("SIP", 487, null), sip);
        Assert.False(SipReason.TryParse("SIP;text=\"x\"", out _));
        Assert.Equal("Q.850;cause=16;text=\"Normal \\\"call\\\"\"", new SipReason("Q.850", 16, "Normal \"call\"").ToString());
        var headers = new SipHeaders();
        headers.Add("Reason", "SIP;cause=200;text=\"Call completed elsewhere\", Q.850;cause=26");
        Assert.True(headers.TryGet(SipHeaderFields.Reason, out IReadOnlyList<SipReason>? reasons));
        Assert.Equal(2, reasons.Count);
    }

    [Fact]
    public void Warnings()
    {
        Assert.True(SipWarning.TryParse("399 pbx.example.com \"Incompatible \\\"codec\\\"\"", out SipWarning? warning));
        Assert.Equal(new SipWarning(399, "pbx.example.com", "Incompatible \"codec\""), warning);
        Assert.False(SipWarning.TryParse("1812 overture \"In Progress\"", out _));
        Assert.False(SipWarning.TryParse("399 agent text", out _));
        Assert.Equal("301 host \"x\"", new SipWarning(301, "host", "x").ToString());
    }

    [Fact]
    public void RetryAfter()
    {
        Assert.True(SipRetryAfter.TryParse("18000;duration=3600", out SipRetryAfter? a));
        Assert.Equal(new SipRetryAfter(18000, null, 3600), a);
        Assert.True(SipRetryAfter.TryParse("120 (I'm in a (nested) meeting)", out SipRetryAfter? b));
        Assert.Equal("I'm in a (nested) meeting", b.Comment);
        Assert.False(SipRetryAfter.TryParse("949302838503028349304023988", out _));
        Assert.False(SipRetryAfter.TryParse("5 (unbalanced", out _));
        Assert.Equal("5 (x);duration=1", new SipRetryAfter(5, "x", 1).ToString());
    }

    [Fact]
    public void SessionTimerValues()
    {
        Assert.True(SipSessionExpires.TryParse("1800;refresher=uac", out SipSessionExpires? se));
        Assert.Equal(new SipSessionExpires(1800, SipSessionRefresher.Uac), se);
        Assert.True(SipSessionExpires.TryParse("90", out SipSessionExpires? bare));
        Assert.Null(bare.Refresher);
        Assert.False(SipSessionExpires.TryParse("1800;refresher=both", out _));
        Assert.Equal("1800;refresher=uas", new SipSessionExpires(1800, SipSessionRefresher.Uas).ToString());
        Assert.True(SipMinSE.TryParse("90;lr", out SipMinSE? minSe));
        Assert.Equal(90u, minSe.Seconds);
    }

    [Fact]
    public void ReliableProvisionalValues()
    {
        Assert.True(SipRSeq.TryParse(" 988789 ", out SipRSeq rseq));
        Assert.Equal(988789u, rseq.Value);
        Assert.False(SipRSeq.TryParse("0", out _));
        Assert.True(SipRAck.TryParse("776656 1 INVITE", out SipRAck rack));
        Assert.Equal(new SipRAck(776656, 1, SipMethod.Invite), rack);
        Assert.False(SipRAck.TryParse("776656 INVITE", out _));
        Assert.Equal("776656 1 INVITE", rack.ToString());
    }

    [Fact]
    public void EventValues()
    {
        Assert.True(SipEvent.TryParse("refer;id=93809824", out SipEvent? ev));
        Assert.Equal(("refer", "93809824"), (ev.Package, ev.Id));
        Assert.True(SipSubscriptionState.TryParse("terminated;reason=noresource", out SipSubscriptionState? terminated));
        Assert.True(terminated.IsTerminated);
        Assert.Equal("noresource", terminated.Reason);
        Assert.True(SipSubscriptionState.TryParse("active;expires=60", out SipSubscriptionState? active));
        Assert.Equal(60u, active.Expires);
        Assert.False(SipSubscriptionState.TryParse("active;expires=x", out _));
        Assert.True(SipSubscriptionState.TryParse("pending;retry-after=5", out SipSubscriptionState? pending));
        Assert.Equal(5u, pending.RetryAfter);
    }

    [Fact]
    public void ReplacesAndReferTo()
    {
        Assert.True(SipReplaces.TryParse("98732@sip.example.com;from-tag=r33th4x0r;to-tag=ff87ff;early-only", out SipReplaces? replaces));
        Assert.Equal(new SipReplaces("98732@sip.example.com", "ff87ff", "r33th4x0r", true), replaces);
        Assert.False(SipReplaces.TryParse("98732@sip.example.com;to-tag=1", out _));
        Assert.Equal("a@b;to-tag=1;from-tag=2", new SipReplaces("a@b", "1", "2").ToString());

        Assert.True(SipReferTo.TryParse("<sips:dave@chicago.example.com?Replaces=12345%40192.168.118.3%3Bto-tag%3D12345%3Bfrom-tag%3D5FFE-3994>", out SipReferTo? referTo));
        Assert.Equal("dave", referTo.Address.Uri.User);
        Assert.Equal(new SipReplaces("12345@192.168.118.3", "12345", "5FFE-3994"), referTo.Replaces);
        Assert.True(SipReferTo.TryParse("sip:carol@example.com", out SipReferTo? plain));
        Assert.Null(plain.Replaces);
    }

    [Fact]
    public void ContentDispositionAndTimestamp()
    {
        Assert.True(SipContentDisposition.TryParse("session;handling=optional", out SipContentDisposition? disposition));
        Assert.Equal("session", disposition.Type);
        Assert.True(disposition.IsOptional);
        Assert.True(SipTimestamp.TryParse("54.21 0.3", out SipTimestamp? timestamp));
        Assert.Equal(new SipTimestamp("54.21", "0.3"), timestamp);
        Assert.False(SipTimestamp.TryParse("abc", out _));
        Assert.Equal("54.21 0.3", timestamp.ToString());
    }

    [Theory]
    [InlineData("Sat, 13 Nov 2010 23:29:00 GMT", true)]
    [InlineData("Fri, 01 Jan 2010 16:00:00 EST", false)]
    [InlineData("Fri, 01 Jan 2010 16:00:00 UT", false)]
    [InlineData("Fri, 01 Jan 2010 16:00:00 UTC", false)]
    public void Dates(string text, bool valid)
    {
        var headers = new SipHeaders();
        headers.Add("Date", text);
        Assert.Equal(valid, headers.TryGet(SipHeaderFields.Date, out _));
    }

    [Fact]
    public void ViaValues()
    {
        Assert.True(SipVia.TryParse("SIP/2.0/UDP 192.0.2.1:5060;branch=z9hG4bK776asdhds;rport;received=10.0.0.1;alias;maddr=224.2.0.1;ttl=16", out SipVia? via));
        Assert.Equal(("UDP", "192.0.2.1", 5060), (via.Transport, via.Host, via.Port));
        Assert.Equal(SipTransportProtocol.Udp, via.Protocol);
        Assert.True(via.HasRfc3261Branch);
        Assert.True(via.HasRport);
        Assert.Null(via.Rport);
        Assert.Equal("10.0.0.1", via.Received);
        Assert.True(via.Alias);
        Assert.Equal("224.2.0.1", via.Maddr);
        Assert.Equal(16, via.Ttl);

        Assert.True(SipVia.TryParse("SIP / 2.0 / TLS  [2001:db8::1] : 5061 ; rport = 5062 ; branch = Z9HG4BKabc", out SipVia? spaced));
        Assert.Equal(("TLS", "2001:db8::1", 5061, 5062), (spaced.Transport, spaced.Host, spaced.Port, spaced.Rport));
        Assert.True(spaced.HasRfc3261Branch);
        Assert.Equal("SIP/2.0/TLS [2001:db8::1]:5061;rport=5062;branch=Z9HG4BKabc", spaced.ToString());

        Assert.False(new SipVia("UDP", "h", null, new SipParameters([new SipParameter("branch", "z9hG4bK")])).HasRfc3261Branch);
        Assert.Equal("SIP/2.0/TCP [::1]:5060;branch=z9hG4bK1;rport", new SipVia("TCP", "::1", 5060, new SipParameters([new SipParameter("branch", "z9hG4bK1"), new SipParameter("rport", null)])).ToString());
        Assert.Equal("SIP/2.0/UDP h;received=1.2.3.4", new SipVia("UDP", "h").WithParameter("received", "1.2.3.4").ToString());
    }

    [Theory]
    [InlineData("SIP/2.0/UDP")]
    [InlineData("SIP/2.0/UDP ")]
    [InlineData("SIP/2.0 UDP host")]
    [InlineData("SIP/2.0/UDPhost")]
    [InlineData("SIP/2.0/UDP host;;branch=1")]
    [InlineData("SIP/2.0/UDP host;branch")]
    [InlineData("SIP/2.0/UDP host;ttl=256")]
    [InlineData("SIP/2.0/UDP host;rport=abc")]
    [InlineData("SIP/2.0/UDP host;received=example.com")]
    [InlineData("SIP/2.0/UDP host:70000")]
    [InlineData("SIP/2.0/UDP 2001:db8::1")]
    [InlineData("SIP/2.0/UDP host extra")]
    public void MalformedViaValues(string text)
    {
        Assert.False(SipVia.TryParse(text, out _));
    }

    [Fact]
    public void NameAddresses()
    {
        SipNameAddress addrSpec = SipNameAddress.Parse("sip:alice@atlanta.com;tag=1928301774;transport=tcp");
        Assert.Equal("1928301774", addrSpec.Tag);
        Assert.Equal("tcp", addrSpec.Parameters["transport"]);
        Assert.Empty(addrSpec.Uri.Parameters);

        SipNameAddress nameAddr = SipNameAddress.Parse("Alice Smith <sip:alice@atlanta.com;transport=tcp>;tag=88");
        Assert.Equal("Alice Smith", nameAddr.DisplayName);
        Assert.Equal("tcp", nameAddr.Uri.Transport);
        Assert.Equal("88", nameAddr.Tag);
        Assert.Equal("\"Alice Smith\" <sip:alice@atlanta.com;transport=tcp>;tag=99", nameAddr.WithTag("99").ToString());

        Assert.Equal("José", SipNameAddress.Parse("José <sip:j@x>").DisplayName);
        Assert.True(SipNameAddress.TryParse("< sip:t.watson@example.org >", out SipNameAddress? spaced));
        Assert.Equal("t.watson", spaced.Uri.User);
        Assert.False(SipNameAddress.TryParse("sip:user@example.com?Route=%3Csip:sip.example.com%3E", out _));
        Assert.False(SipNameAddress.TryParse("Bell, Alexander <sip:a@b>", out _));
        Assert.False(SipNameAddress.TryParse("<sip:a@b", out _));
        Assert.False(SipNameAddress.TryParse("", out _));
        Assert.False(SipNameAddress.TryParse("<>", out _));
    }

    [Fact]
    public void Contacts()
    {
        Assert.True(SipContact.TryParse(" * ", out SipContact? wildcard));
        Assert.True(wildcard.IsWildcard);
        Assert.Equal("*", wildcard.ToString());
        Assert.True(SipContact.TryParse("<sip:a@b>;expires=3600;q=0.7", out SipContact? contact));
        Assert.Equal((3600u, 0.7), (contact.Expires, contact.Q));
        Assert.False(SipContact.TryParse("<sip:a@b>;expires=280297596632815", out _));
        Assert.False(SipContact.TryParse("<sip:a@b>;q=1.5", out _));
        Assert.False(SipContact.TryParse("<sip:a@b>;q=0.1234", out _));
        Assert.True(SipContact.TryParse("<sip:a@b>;q=1.000", out SipContact? one));
        Assert.Equal(1.0, one.Q);
        Assert.Throws<ArgumentException>(() => new SipContact(SipNameAddress.Parse("<sip:a@b>;expires=x")));
    }

    [Fact]
    public void ParameterLists()
    {
        var parameters = new SipParameters([new SipParameter("tag", "1"), new SipParameter("lr", null)]);
        Assert.Equal("1", parameters["TAG"]);
        Assert.Null(parameters["lr"]);
        Assert.True(parameters.Contains("LR"));
        Assert.False(parameters.Contains("x"));
        Assert.Equal(";tag=2;lr", parameters.With("tag", "2").ToString());
        Assert.Equal(";tag=1;lr;x=y", parameters.With("x", "y").ToString());
        Assert.Equal(";tag=1", parameters.Without("lr").ToString());
        Assert.Same(parameters, parameters.Without("missing"));
        Assert.Throws<ArgumentException>(() => new SipParameters([new SipParameter("", "x")]));
    }

    [Fact]
    public void StatusCodes()
    {
        Assert.Equal("OK", SipStatusCodes.GetReasonPhrase(200));
        Assert.Equal("Request Terminated", SipStatusCodes.GetReasonPhrase(487));
        Assert.Equal("Bad Request", SipStatusCodes.GetReasonPhrase(499));
        Assert.Equal("Session Progress", SipStatusCodes.GetReasonPhrase(SipStatusCodes.SessionProgress));
        Assert.Equal("Message Too Large", new SipResponse(513).ReasonPhrase);
    }
}

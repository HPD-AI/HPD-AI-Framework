using static HPD.Media.Sip.Tests.Messages.SipMessageTestSupport;

namespace HPD.Media.Sip.Tests.Messages;

public sealed class SipHeaderTests
{
    [Theory]
    [InlineData('a', "Accept-Contact")]
    [InlineData('b', "Referred-By")]
    [InlineData('c', "Content-Type")]
    [InlineData('d', "Request-Disposition")]
    [InlineData('e', "Content-Encoding")]
    [InlineData('f', "From")]
    [InlineData('i', "Call-ID")]
    [InlineData('j', "Reject-Contact")]
    [InlineData('k', "Supported")]
    [InlineData('l', "Content-Length")]
    [InlineData('m', "Contact")]
    [InlineData('n', "Identity-Info")]
    [InlineData('o', "Event")]
    [InlineData('r', "Refer-To")]
    [InlineData('s', "Subject")]
    [InlineData('t', "To")]
    [InlineData('u', "Allow-Events")]
    [InlineData('v', "Via")]
    [InlineData('x', "Session-Expires")]
    [InlineData('y', "Identity")]
    public void AllTwentyCompactForms(char compact, string full)
    {
        Assert.Equal(full, SipHeaderNames.GetFullName(compact.ToString()));
        Assert.Equal(full, SipHeaderNames.GetFullName(char.ToUpperInvariant(compact).ToString()));
        Assert.Equal(compact, SipHeaderNames.GetCompactForm(full));
        Assert.True(SipHeaderNames.AreEquivalent(compact.ToString(), full.ToUpperInvariant()));

        var headers = new SipHeaders();
        headers.Add(char.ToUpperInvariant(compact).ToString(), "value");
        Assert.Equal("value", headers.Get(full) ?? headers.GetAll(full).FirstOrDefault());
        Assert.True(headers.Contains(full.ToLowerInvariant()));
    }

    [Fact]
    public void UnknownNamesMatchCaseInsensitively()
    {
        Assert.Equal("X-Custom", SipHeaderNames.GetFullName("X-Custom"));
        Assert.Null(SipHeaderNames.GetCompactForm("X-Custom"));
        SipRequest request = ParseRequest(Crlf("OPTIONS sip:a@b SIP/2.0\nVia: SIP/2.0/UDP h;branch=z9hG4bK1\nFrom: <sip:a@b>;tag=1\nTo: <sip:a@b>\nCall-ID: c\nCSeq: 1 OPTIONS\nX-CUSTOM: one\nx-custom: two\n\n"));
        Assert.Equal(["one", "two"], request.Headers.GetAll("X-Custom"));
        Assert.Equal(2, request.Headers.CountOf("x-CUSTOM"));
        Assert.Equal("X-CUSTOM", request.Headers[5].Name);
    }

    [Fact]
    public void FoldingWithTabsAndCarriageReturnsJoinsWithOneSpace()
    {
        SipRequest request = ParseRequest(Crlf("OPTIONS sip:a@b SIP/2.0\nVia: SIP/2.0/UDP h\n\t;branch=z9hG4bK1\nFrom:\n <sip:a@b>\n  ;tag=1\nTo: <sip:a@b>\nCall-ID: c\nCSeq: 1\n\t\tOPTIONS\nSubject: first\n\t second\n     third\n\n"));
        Assert.Equal("first second third", request.Headers.Get("Subject"));
        Assert.Equal("z9hG4bK1", request.TopVia!.Branch);
        Assert.Equal("1", request.From.Tag);
        Assert.Equal(new SipCSeq(1, SipMethod.Options), request.CSeq);
    }

    [Fact]
    public void QuotedPairEdgeCases()
    {
        Assert.Equal("a\"b", SipNameAddress.Parse("\"a\\\"b\" <sip:x@y>").DisplayName);
        Assert.Equal("\\", SipNameAddress.Parse("\"\\\\\" <sip:x@y>").DisplayName);
        Assert.Equal("", SipNameAddress.Parse("\"\" <sip:x@y>").DisplayName);
        Assert.Equal("tab\there", SipNameAddress.Parse("\"tab\\\there\" <sip:x@y>").DisplayName);
        Assert.False(SipNameAddress.TryParse("\"abc\\\" <sip:x@y>", out _));
        Assert.False(SipNameAddress.TryParse("\"abc <sip:x@y>", out _));
        Assert.Equal("\"a\\\"b\" <sip:x@y>", new SipNameAddress(SipUri.Parse("sip:x@y"), "a\"b").ToString());
    }

    [Fact]
    public void ListHeadersSplitOutsideQuotesAndAngleBrackets()
    {
        SipRequest request = ParseRequest(Crlf("REGISTER sip:b SIP/2.0\nVia: SIP/2.0/UDP h;branch=z9hG4bK1\nFrom: <sip:a@b>;tag=1\nTo: <sip:a@b>\nCall-ID: c\nCSeq: 1 REGISTER\nContact: \"Doe, John\" <sip:a@b;p=x>;note=\"x,y\", <sip:c,d@e>;expires=60 , sip:f@g\nDate: Sat, 13 Nov 2010 23:29:00 GMT\nSubject: hello, world\n\n"));
        IReadOnlyList<string> contacts = request.Headers.GetAll("Contact");
        Assert.Equal(["\"Doe, John\" <sip:a@b;p=x>;note=\"x,y\"", "<sip:c,d@e>;expires=60", "sip:f@g"], contacts);
        Assert.Equal("Doe, John", request.Contact[0].Address!.DisplayName);
        Assert.Equal(60u, request.Contact[1].Expires);
        Assert.Equal("c,d", request.Contact[1].Address!.Uri.User);
        Assert.Equal(["Sat, 13 Nov 2010 23:29:00 GMT"], request.Headers.GetAll("Date"));
        Assert.Equal(["hello, world"], request.Headers.GetAll("Subject"));
        Assert.Equal("\"Doe, John\" <sip:a@b;p=x>;note=\"x,y\"", request.Headers.Get("Contact"));
    }

    [Fact]
    public void EmptyListElementsAreDropped()
    {
        var headers = new SipHeaders();
        headers.Add("Allow", "INVITE, , ACK,");
        Assert.Equal(["INVITE", "ACK"], headers.GetAll("Allow"));
        Assert.True(headers.TryGet(SipHeaderFields.Allow, out IReadOnlyList<SipMethod>? allow));
        Assert.Equal([SipMethod.Invite, SipMethod.Ack], allow);
    }

    [Fact]
    public void EmptyAcceptMeansNoBodyIsAcceptable()
    {
        var headers = new SipHeaders();
        headers.Add("Accept", "");
        Assert.True(headers.TryGet(SipHeaderFields.Accept, out IReadOnlyList<SipMediaType>? accept));
        Assert.Empty(accept);
    }

    [Fact]
    public void ReceivedHeadersAreReadOnlyAndCloneIsWritable()
    {
        SipRequest request = ParseRequest(TypicalInvite);
        Assert.True(request.Headers.IsReadOnly);
        Assert.Throws<InvalidOperationException>(() => request.Headers.Add("X", "y"));
        Assert.Throws<InvalidOperationException>(() => request.Headers.Set("Subject", "y"));
        Assert.Throws<InvalidOperationException>(() => request.Headers.Remove("Allow"));
        Assert.Throws<InvalidOperationException>(() => request.Body = default);
        Assert.Throws<InvalidOperationException>(() => request.RequestUri = SipUri.Parse("sip:x@y"));

        SipRequest copy = request.Clone();
        Assert.False(copy.IsReceived);
        copy.Headers.Set("Max-Forwards", "69");
        Assert.Equal(69, copy.MaxForwards);
        Assert.Equal(70, request.MaxForwards);
        Assert.Equal(request.Body.ToArray(), copy.Body.ToArray());
        Assert.Equal(request.RequestUri, copy.RequestUri);
    }

    [Fact]
    public void MutatorsValidateNamesAndRejectHeaderInjection()
    {
        var headers = new SipHeaders();
        Assert.Throws<ArgumentException>(() => headers.Add("Bad Name", "x"));
        Assert.Throws<ArgumentException>(() => headers.Add("X", "a\r\nVia: evil"));
        Assert.Throws<ArgumentException>(() => headers.Add("X", "a\nb"));
        Assert.Throws<ArgumentException>(() => new SipResponse(200, "OK\r\nX: y"));
    }

    [Fact]
    public void SetReplacesEveryLineAtTheFirstPosition()
    {
        var headers = new SipHeaders();
        headers.Add("Via", "SIP/2.0/UDP a");
        headers.Add("Supported", "timer");
        headers.Add("X", "1");
        headers.Add("k", "100rel");
        headers.Set("Supported", "path");
        Assert.Equal(["Via", "Supported", "X"], headers.Select(h => h.Name));
        Assert.Equal("path", headers.Get("k"));
        headers.Insert(0, "Via", "SIP/2.0/UDP b");
        Assert.Equal("SIP/2.0/UDP b", headers.Get("Via"));
        Assert.True(headers.Remove("v"));
        Assert.False(headers.Contains("Via"));
        Assert.False(headers.Remove("Via"));
    }

    [Fact]
    public void TypedValuesAreCachedAndInvalidatedOnChange()
    {
        SipRequest request = ParseRequest(TypicalInvite);
        Assert.True(request.Headers.TryGet(SipHeaderFields.SessionExpires, out SipSessionExpires? first));
        Assert.True(request.Headers.TryGet(SipHeaderFields.SessionExpires, out SipSessionExpires? second));
        Assert.Same(first, second);
        Assert.Same(request.From, request.From);

        var headers = new SipHeaders();
        headers.Add("Expires", "60");
        Assert.True(headers.TryGet(SipHeaderFields.Expires, out uint expires));
        Assert.Equal(60u, expires);
        headers.Set(SipHeaderFields.Expires, 120u);
        Assert.True(headers.TryGet(SipHeaderFields.Expires, out expires));
        Assert.Equal(120u, expires);
        headers.Add("Expires", "30");
        Assert.False(headers.TryGet(SipHeaderFields.Expires, out _));
    }

    [Fact]
    public void AbsentAndMalformedAreToldApartWithContains()
    {
        var headers = new SipHeaders();
        Assert.False(headers.TryGet(SipHeaderFields.RSeq, out _));
        Assert.False(headers.Contains("RSeq"));
        headers.Add("RSeq", "abc");
        Assert.False(headers.TryGet(SipHeaderFields.RSeq, out _));
        Assert.True(headers.Contains("RSeq"));
    }

    [Fact]
    public void CustomFieldsWork()
    {
        var field = new SipHeaderField<int>("X-Count", static (IReadOnlyList<string> values, out int value) => int.TryParse(values[0], out value));
        Assert.Equal("X-Count", field.Name);
        Assert.Null(field.CompactForm);
        var headers = new SipHeaders();
        headers.Add(field, 42);
        Assert.True(headers.TryGet(field, out int count));
        Assert.Equal(42, count);
        Assert.Equal('x', SipHeaderFields.SessionExpires.CompactForm);
        Assert.Equal("Session-Expires", new SipHeaderField<string>("x", static (IReadOnlyList<string> values, [System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out string value) => { value = values[0]; return true; }).Name);
    }

    [Fact]
    public void IdentityHeadersAreTyped()
    {
        var headers = new SipHeaders();
        headers.Add("P-Asserted-Identity", "\"Alice\" <sip:+15551234567@carrier.example>, <tel:+15551234567>");
        headers.Add("P-Preferred-Identity", "<sip:alice@example.com>");
        headers.Add("Privacy", "id;header ; user");
        headers.Add("Remote-Party-ID", "\"Alice\" <sip:+15551234567@gw>;party=calling;screen=yes;privacy=off");
        headers.Add("Diversion", "<sip:+15550001111@gw>;reason=unconditional;counter=1;privacy=off, <tel:+15550002222>;reason=\"user-busy\"");

        Assert.True(headers.TryGet(SipHeaderFields.PAssertedIdentity, out IReadOnlyList<SipNameAddress>? pai));
        Assert.Equal(2, pai.Count);
        Assert.Equal(SipUriScheme.Tel, pai[1].Uri.Scheme);
        Assert.True(headers.TryGet(SipHeaderFields.PPreferredIdentity, out IReadOnlyList<SipNameAddress>? ppi));
        Assert.Equal("alice", ppi[0].Uri.User);
        Assert.True(headers.TryGet(SipHeaderFields.Privacy, out SipPrivacy? privacy));
        Assert.True(privacy.Id && privacy.Header && privacy.User && !privacy.Session && !privacy.None);
        Assert.True(headers.TryGet(SipHeaderFields.RemotePartyId, out IReadOnlyList<SipRemotePartyId>? rpid));
        Assert.Equal(("calling", "yes", "off"), (rpid[0].Party, rpid[0].Screen, rpid[0].Privacy));
        Assert.True(headers.TryGet(SipHeaderFields.Diversion, out IReadOnlyList<SipDiversion>? diversion));
        Assert.Equal(2, diversion.Count);
        Assert.Equal(("unconditional", 1), (diversion[0].Reason, diversion[0].Counter));
        Assert.Equal("user-busy", diversion[1].Reason);
    }
}

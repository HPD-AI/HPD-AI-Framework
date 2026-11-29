using System.Text;
using static HPD.Media.Sip.Tests.Messages.SipMessageTestSupport;

namespace HPD.Media.Sip.Tests.Messages;

/// <summary>
/// Every RFC 4475 message with the message-layer outcome design 3.6 assigns it, checked against the RFC text. The UA
/// status column (416, 420, 415, 406, 405, 501, 200) is what the core responder sends once it sees a parsed message; wave 3
/// asserts those responses.
/// </summary>
public sealed class Rfc4475TortureTests
{
    /// <summary>(file, expected status: 0 = parses, -1 = dropped, otherwise the stateless response; error kind; UA outcome).</summary>
    public static TheoryData<string, int, SipParseErrorKind?, string> Outcomes => new()
    {
        { "wsinv", 0, null, "3.1.1.1 INVITE processed" },
        { "intmeth", 0, null, "3.1.1.2 501 (unknown method)" },
        { "esc01", 0, null, "3.1.1.3 INVITE processed" },
        { "escnull", 0, null, "3.1.1.4 REGISTER 405" },
        { "esc02", 0, null, "3.1.1.5 501 (RE%47IST%45R is not REGISTER)" },
        { "lwsdisp", 0, null, "3.1.1.6 OPTIONS 200" },
        { "longreq", 0, null, "3.1.1.7 INVITE processed" },
        { "dblreq", 0, null, "3.1.1.8 REGISTER 405; trailing INVITE ignored" },
        { "semiuri", 0, null, "3.1.1.9 OPTIONS 200" },
        { "transports", 0, null, "3.1.1.10 OPTIONS 200" },
        { "mpart01", 0, null, "3.1.1.11 MESSAGE handled per application" },
        { "unreason", 0, null, "3.1.1.12 response processed" },
        { "noreason", 0, null, "3.1.1.13 response processed" },
        { "badinv01", 400, SipParseErrorKind.InvalidHeaderValue, "3.1.2.1 400" },
        { "clerr", 400, SipParseErrorKind.BodyTruncated, "3.1.2.2 400 (UDP)" },
        { "ncl", 400, SipParseErrorKind.InvalidContentLength, "3.1.2.3 400 (UDP); stream: 400 and close" },
        { "scalar02", 400, SipParseErrorKind.NumberOutOfRange, "3.1.2.4 400 (CSeq)" },
        { "scalarlg", -1, SipParseErrorKind.NumberOutOfRange, "3.1.2.5 response dropped" },
        { "quotbal", 400, SipParseErrorKind.InvalidHeaderValue, "3.1.2.6 400" },
        { "ltgtruri", 400, SipParseErrorKind.InvalidRequestUri, "3.1.2.7 400" },
        { "lwsruri", 400, SipParseErrorKind.MalformedStartLine, "3.1.2.8 400" },
        { "lwsstart", 400, SipParseErrorKind.MalformedStartLine, "3.1.2.9 400" },
        { "trws", 400, SipParseErrorKind.MalformedStartLine, "3.1.2.10 400" },
        { "escruri", 400, SipParseErrorKind.InvalidRequestUri, "3.1.2.11 400" },
        { "baddate", 0, null, "3.1.2.12 INVITE processed; Date unparsable on access" },
        { "regbadct", 0, null, "3.1.2.13 REGISTER 405; typed Contact fails" },
        { "badaspec", 400, SipParseErrorKind.InvalidHeaderValue, "3.1.2.14 400" },
        { "baddn", 400, SipParseErrorKind.InvalidHeaderValue, "3.1.2.15 400" },
        { "badvers", 505, SipParseErrorKind.UnsupportedVersion, "3.1.2.16 505" },
        { "mismatch01", 400, SipParseErrorKind.CSeqMethodMismatch, "3.1.2.17 400" },
        { "mismatch02", 501, SipParseErrorKind.CSeqMethodMismatch, "3.1.2.18 501 (RFC prefers 501 to 400)" },
        { "bigcode", -1, SipParseErrorKind.InvalidStatusCode, "3.1.2.19 response dropped" },
        { "badbranch", 400, SipParseErrorKind.InvalidBranch, "3.2.1 400 stateless" },
        { "insuf", 400, SipParseErrorKind.MissingHeader, "3.3.1 400" },
        { "unkscm", 0, null, "3.3.2 416" },
        { "novelsc", 0, null, "3.3.3 416" },
        { "unksm2", 0, null, "3.3.4 REGISTER 405" },
        { "bext01", 0, null, "3.3.5 420 with Unsupported" },
        { "invut", 0, null, "3.3.6 415 with Accept" },
        { "regaut01", 0, null, "3.3.7 REGISTER 405" },
        { "multi01", 400, SipParseErrorKind.DuplicateHeader, "3.3.8 400" },
        { "mcl01", 400, SipParseErrorKind.DuplicateHeader, "3.3.9 400" },
        { "bcast", 0, null, "3.3.10 response with two Vias discarded by the UA (RFC 3261 18.1.2)" },
        { "zeromf", 0, null, "3.3.11 OPTIONS 200" },
        { "cparam01", 0, null, "3.3.12 REGISTER 405" },
        { "cparam02", 0, null, "3.3.13 REGISTER 405" },
        { "regescrt", 0, null, "3.3.14 REGISTER 405" },
        { "sdp01", 0, null, "3.3.15 406 with Warning 399" },
        { "inv2543", 0, null, "3.4.1 INVITE processed (RFC 2543 matching)" },
        { "test", -1, SipParseErrorKind.MalformedStartLine, "archive extra: no version, no Via: dropped" },
    };

    [Fact]
    public void TheTableCoversEveryArchiveMessage()
    {
        var expected = Outcomes.Select(row => (string)row[0]).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(50, expected.Length);
        Assert.Equal(expected, Rfc4475Names);
    }

    [Theory]
    [MemberData(nameof(Outcomes))]
    public void DatagramOutcomeMatchesTheRfc(string file, int status, SipParseErrorKind? kind, string uaOutcome)
    {
        _ = uaOutcome;
        SipParseResult result = Datagram(Rfc4475(file));
        if (status == 0)
        {
            Assert.True(result.Status == SipParseStatus.Success, $"{file}: {result.Error}");
            Assert.NotNull(result.Message);
            return;
        }

        Assert.Equal(SipParseStatus.Error, result.Status);
        Assert.Equal(kind, result.Error!.Kind);
        if (status < 0)
        {
            Assert.Equal(0, result.Error.StatusCode);
            Assert.False(result.Error.CanRespond);
        }
        else
        {
            Assert.Equal(status, result.Error.StatusCode);
            Assert.True(result.Error.CanRespond);
            SipResponse response = result.Error.CreateResponse("ua.example.com");
            Assert.Equal(status, response.StatusCode);
            Assert.NotEmpty(response.Headers.GetAll("Via"));
            Assert.Contains("ua.example.com", response.Headers.Get("Warning"), StringComparison.Ordinal);

            // The stateless response is itself a valid message, unless what it copies is the malformed part.
            byte[] wire = SipMessageWriter.ToArray(response);
            if (file is not ("badinv01" or "quotbal" or "badaspec" or "baddn" or "badvers" or "scalar02" or "insuf"))
            {
                SipParseResult reparsed = Datagram(wire);
                Assert.True(reparsed.Status == SipParseStatus.Success, $"{file}: {reparsed.Error}\n{Encoding.UTF8.GetString(wire)}");
                Assert.NotNull(((SipResponse)reparsed.Message!).To.Tag);
            }
        }
    }

    [Theory]
    [MemberData(nameof(Outcomes))]
    public void ParsedMessagesRoundTripThroughTheWriter(string file, int status, SipParseErrorKind? kind, string uaOutcome)
    {
        _ = kind;
        _ = uaOutcome;
        if (status != 0)
        {
            return;
        }

        SipMessage original = ParseOk(Rfc4475(file));
        byte[] written = SipMessageWriter.ToArray(original);
        foreach (SipParseMode mode in new[] { SipParseMode.Datagram, SipParseMode.Stream })
        {
            SipParseResult reparsed = SipMessageParser.Parse(written, mode);
            Assert.True(reparsed.Status == SipParseStatus.Success, $"{file} ({mode}): {reparsed.Error}\n{Encoding.UTF8.GetString(written)}");
            Assert.Equal(written.Length, reparsed.BytesConsumed);
            AssertSameTypedValues(original, reparsed.Message!);
        }
    }

    [Fact]
    public void Wsinv()
    {
        SipRequest request = ParseRequest(Rfc4475("wsinv"));
        Assert.Equal(SipMethod.Invite, request.Method);
        Assert.Equal("sip:vivekg@chair-dnrc.example.com;unknownparam", request.RequestUri.ToString());
        Assert.True(request.RequestUri.Parameters.Contains("unknownparam"));
        Assert.Equal("1918181833n", request.To.Tag);
        Assert.Equal("J Rosenberg \\\"", request.From.DisplayName);
        Assert.Equal("98asjd8", request.From.Tag);
        Assert.Equal(68, request.MaxForwards);
        Assert.Equal(new SipCSeq(9, SipMethod.Invite), request.CSeq);
        Assert.Equal("wsinv.ndaksdj@192.0.2.1", request.CallId);

        IReadOnlyList<SipVia> via = request.Via;
        Assert.Equal(3, via.Count);
        Assert.Equal(("UDP", "192.0.2.2", "390skdjuw"), (via[0].Transport, via[0].Host, via[0].Branch));
        Assert.False(via[0].HasRfc3261Branch);
        Assert.Equal(("TCP", "spindle.example.com", "z9hG4bK9ikj8"), (via[1].Transport, via[1].Host, via[1].Branch));
        Assert.Equal(("UDP", "192.168.255.111", "z9hG4bK30239"), (via[2].Transport, via[2].Host, via[2].Branch));
        Assert.True(via[1].HasRfc3261Branch);

        Assert.Equal(string.Empty, request.Headers.Get("Subject"));
        Assert.Equal("newfangled value continued newfangled value", request.Headers.Get("NewFangledHeader"));
        Assert.Equal(";;,,;;,;", request.Headers.Get("UnknownHeaderWithUnusualValue"));
        Assert.True(request.ContentType!.Is("application", "sdp"));
        SipNameAddress route = Assert.Single(request.Route);
        Assert.True(route.Uri.LooseRouting);
        Assert.Equal("value", route.Uri.Parameters["unknownwith"]);
        Assert.True(route.Uri.Parameters.Contains("unknown-no-value"));

        SipContact contact = Assert.Single(request.Contact);
        Assert.Equal("Quoted string \"\"", contact.Address!.DisplayName);
        Assert.Equal("newvalue", contact.Address.Parameters["newparam"]);
        Assert.True(contact.Address.Parameters.Contains("secondparam"));
        Assert.Equal(0.33, contact.Q);
        Assert.Equal(150, request.Body.Length);
    }

    [Fact]
    public void Intmeth()
    {
        byte[] bytes = Rfc4475("intmeth");
        SipRequest request = ParseRequest(bytes);
        Assert.Equal("!interesting-Method0123456789_*+`.%indeed'~", request.Method.Name);
        Assert.False(request.Method.IsKnown);
        Assert.Equal(request.Method, request.CSeq.Method);
        Assert.Equal(139122385u, request.CSeq.Number);
        Assert.Equal(255, request.MaxForwards);

        SipUri uri = request.RequestUri;
        Assert.Equal("1_unusual.URI~(to-be!sure)&isn't+it$/crazy?,/;;*", uri.User);
        Assert.Equal("&it+has=1,weird!*pas$wo~d_too.(doesn't-it)", uri.Password);
        Assert.Equal("example.com", uri.Host);

        Assert.Equal("z9hG4bK-.!%66*_+`'~", request.TopVia!.Branch);
        Assert.Equal("BEL:\a NUL:\0 DEL:\u007F", request.To.DisplayName);
        Assert.Equal("1_unusual.URI~(to-be!sure)&isn't+it$/crazy?,/;;*", request.To.Uri.User);
        Assert.Equal("token1~` token2'+_ token3*%!.-", request.From.DisplayName);
        Assert.Equal("_token~1'+`*%!-.", request.From.Tag);
        string fromParam = request.From.Parameters["fromParam''~+*_!.-%"]!;
        Assert.StartsWith("\"", fromParam, StringComparison.Ordinal);
        Assert.Equal(Utf8After(bytes, "fromParam''~+*_!.-%=", ';'), fromParam);
        Assert.Equal("intmeth.word%ZK-!.*_+'@word`~)(><:\\/\"][?}{", request.CallId);
        Assert.Equal(Utf8After(bytes, "extensionHeader-!.%*+_`'~:", '\r'), request.Headers.Get("extensionHeader-!.%*+_`'~"));
    }

    private static string Utf8After(byte[] bytes, string marker, char end)
    {
        byte[] markerBytes = Encoding.UTF8.GetBytes(marker);
        int start = bytes.AsSpan().IndexOf(markerBytes) + markerBytes.Length;
        int length = bytes.AsSpan(start).IndexOf((byte)end);
        return Encoding.UTF8.GetString(bytes, start, length);
    }

    [Fact]
    public void Esc01()
    {
        SipRequest request = ParseRequest(Rfc4475("esc01"));
        Assert.Equal("sips:user@example.com", request.RequestUri.User);
        Assert.Equal("example.net", request.RequestUri.Host);
        Assert.Equal("user", request.To.Uri.User);
        Assert.Equal(SipUri.Parse("sip:user@example.com"), request.To.Uri);
        Assert.Equal("I have spaces", request.From.Uri.User);
        SipUri contact = request.Contact[0].Address!.Uri;
        Assert.Equal("caller", contact.User);
        Assert.True(contact.LooseRouting);
        Assert.Equal("value%41", contact.Parameters["name"]);
        Assert.Equal(SipUri.Parse("sip:caller@host5.example.net;lr;name=value%2541"), contact);
    }

    [Fact]
    public void Escnull()
    {
        SipRequest request = ParseRequest(Rfc4475("escnull"));
        Assert.Equal("null-\0-null", request.To.Uri.User);
        Assert.Equal("null-\0-null", request.From.Uri.User);
        IReadOnlyList<SipContact> contacts = request.Contact;
        Assert.Equal(2, contacts.Count);
        Assert.Equal("\0", contacts[0].Address!.Uri.User);
        Assert.Equal("\0\0", contacts[1].Address!.Uri.User);
        Assert.NotEqual(contacts[0].Address!.Uri, contacts[1].Address!.Uri);
    }

    [Fact]
    public void Esc02()
    {
        SipRequest request = ParseRequest(Rfc4475("esc02"));
        Assert.Equal("RE%47IST%45R", request.Method.Name);
        Assert.NotEqual(SipMethod.Register, request.Method);
        Assert.Equal("%Z%45", request.To.DisplayName);
        Assert.Equal("%Z%45", request.From.DisplayName);
        Assert.Equal(2, request.Contact.Count);
        Assert.Equal("<sip:alias2@host2.example.com>", request.Headers.Get("C%6Fntact"));
        Assert.Equal("z9hG4bK209%fzsnel234", request.TopVia!.Branch);
    }

    [Fact]
    public void Lwsdisp()
    {
        SipRequest request = ParseRequest(Rfc4475("lwsdisp"));
        Assert.Equal("caller", request.From.DisplayName);
        Assert.Equal("caller", request.From.Uri.User);
    }

    [Fact]
    public void Longreq()
    {
        SipRequest request = ParseRequest(Rfc4475("longreq"));
        Assert.StartsWith("I have a user name of extremeextreme", request.To.DisplayName, StringComparison.Ordinal);
        Assert.Equal(6000, request.To.Uri.Port);
        Assert.StartsWith("amazinglylongcallername", request.From.Uri.User, StringComparison.Ordinal);
        Assert.StartsWith("12982982982982982982", request.From.Tag, StringComparison.Ordinal);
        IReadOnlyList<SipVia> via = request.Via;
        Assert.Equal("sip33.example.com", via[0].Host);
        Assert.Equal("host.example.com", via[^1].Host);
        Assert.Equal("192.0.2.5", via[^1].Received);
        Assert.StartsWith("verylonglong", via[^1].Branch, StringComparison.Ordinal);
        Assert.Equal(34, via.Count);
        Assert.Equal(150, request.Body.Length);
    }

    [Fact]
    public void DblreqInBothModes()
    {
        byte[] bytes = Rfc4475("dblreq");

        SipParseResult datagram = Datagram(bytes);
        SipRequest request = Assert.IsType<SipRequest>(datagram.Message);
        Assert.Equal(SipMethod.Register, request.Method);
        Assert.True(request.Body.IsEmpty);
        Assert.Equal(bytes.Length, datagram.BytesConsumed);

        // On a stream the trailing INVITE is the next message.
        SipParseResult first = Stream(bytes);
        Assert.Equal(SipParseStatus.Success, first.Status);
        Assert.Equal(SipMethod.Register, ((SipRequest)first.Message!).Method);
        int registerLength = Encoding.ASCII.GetString(bytes).IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4;
        Assert.Equal(registerLength, first.BytesConsumed);

        SipParseResult second = Stream(bytes[first.BytesConsumed..]);
        Assert.Equal(SipParseStatus.Success, second.Status);
        SipRequest invite = Assert.IsType<SipRequest>(second.Message);
        Assert.Equal(SipMethod.Invite, invite.Method);
        Assert.Equal(150, invite.Body.Length);
    }

    [Fact]
    public void ClerrInBothModes()
    {
        byte[] bytes = Rfc4475("clerr");
        Assert.Equal(SipParseErrorKind.BodyTruncated, ParseError(bytes).Kind);

        // On a stream the receiver waits for the rest of the body.
        SipParseResult stream = Stream(bytes);
        Assert.Equal(SipParseStatus.Incomplete, stream.Status);
        Assert.Equal(0, stream.BytesConsumed);
    }

    [Fact]
    public void NclInBothModes()
    {
        byte[] bytes = Rfc4475("ncl");
        SipParseError datagram = ParseError(bytes);
        Assert.Equal(400, datagram.StatusCode);
        Assert.False(datagram.ClosesConnection);

        SipParseResult stream = Stream(bytes);
        Assert.Equal(SipParseStatus.Error, stream.Status);
        Assert.Equal(400, stream.Error!.StatusCode);
        Assert.True(stream.Error.ClosesConnection);
        Assert.Equal(0, stream.BytesConsumed);
    }

    [Fact]
    public void NclVariantWithoutANumber()
    {
        // RFC 4475 3.1.2.3: the same handling applies to a Content-Length that is not a number.
        string text = Encoding.ASCII.GetString(Rfc4475("ncl")).Replace("Content-Length: -999", "Content-Length: five", StringComparison.Ordinal);
        SipParseError error = ParseError(Encoding.ASCII.GetBytes(text));
        Assert.Equal(SipParseErrorKind.InvalidContentLength, error.Kind);
        Assert.Equal(400, error.StatusCode);
    }

    [Fact]
    public void Semiuri()
    {
        SipRequest request = ParseRequest(Rfc4475("semiuri"));
        Assert.Equal("user;par=u@example.net", request.RequestUri.User);
        Assert.Equal("example.com", request.RequestUri.Host);
        Assert.Empty(request.RequestUri.Parameters);
        Assert.True(request.Headers.TryGet(SipHeaderFields.Accept, out IReadOnlyList<SipMediaType>? accept));
        Assert.Equal(["application/sdp", "application/pkcs7-mime", "multipart/mixed", "multipart/signed", "message/sip", "message/sipfrag"], accept.Select(a => a.MediaType));
    }

    [Fact]
    public void Transports()
    {
        SipRequest request = ParseRequest(Rfc4475("transports"));
        Assert.Equal(["UDP", "SCTP", "TLS", "UNKNOWN", "TCP"], request.Via.Select(v => v.Transport));
        Assert.Equal(SipTransportProtocol.Udp, request.Via[0].Protocol);
        Assert.Null(request.Via[1].Protocol);
        Assert.Null(request.Via[3].Protocol);
        Assert.Equal("transports.kijh4akdnaqjkwendsasfdj", request.CallId);
    }

    [Fact]
    public void Mpart01()
    {
        SipRequest request = ParseRequest(Rfc4475("mpart01"));
        Assert.Equal(SipMethod.Message, request.Method);
        Assert.Equal(553, request.Body.Length);
        SipBody body = request.GetBody()!;
        Assert.True(SipMultipart.TryParse(body, out SipMultipart? multipart));
        Assert.Equal("7a9cbec02ceef655", multipart.ContentType.Parameters["boundary"]);
        Assert.Equal(2, multipart.Parts.Count);
        Assert.Equal("text/plain", multipart.Parts[0].ContentType);
        Assert.Equal("Hello", multipart.Parts[0].GetText());
        Assert.Equal("application/octet-stream", multipart.Parts[1].ContentType);
        Assert.Contains((byte)0, multipart.Parts[1].Content.ToArray());
        Assert.False(SipMultipart.TryGetSessionDescription(body, out _));
        Assert.Equal("1 MESSAGE", request.CSeq.ToString());
        Assert.True(request.Headers.TryGet(SipHeaderFields.Date, out DateTimeOffset date));
        Assert.Equal(new DateTimeOffset(2005, 10, 15, 4, 44, 56, TimeSpan.Zero), date);
        Assert.True(request.TopVia!.HasRport);
        Assert.Null(request.TopVia.Rport);
    }

    [Fact]
    public void Unreason()
    {
        byte[] bytes = Rfc4475("unreason");
        SipResponse response = ParseResponse(bytes);
        Assert.Equal(200, response.StatusCode);
        string firstLine = Encoding.UTF8.GetString(bytes)[..Encoding.UTF8.GetString(bytes).IndexOf('\r')];
        Assert.Equal(firstLine["SIP/2.0 200 ".Length..], response.ReasonPhrase);
        Assert.StartsWith("= 2**3 * 5**2 но", response.ReasonPhrase, StringComparison.Ordinal);
    }

    [Fact]
    public void Noreason()
    {
        SipResponse response = ParseResponse(Rfc4475("noreason"));
        Assert.Equal(100, response.StatusCode);
        Assert.Equal(string.Empty, response.ReasonPhrase);
    }

    [Fact]
    public void Baddate()
    {
        SipRequest request = ParseRequest(Rfc4475("baddate"));
        Assert.True(request.Headers.Contains("Date"));
        Assert.False(request.Headers.TryGet(SipHeaderFields.Date, out _));
    }

    [Fact]
    public void Regbadct()
    {
        SipRequest request = ParseRequest(Rfc4475("regbadct"));
        Assert.False(request.Headers.TryGet(SipHeaderFields.Contact, out _));
        Assert.Throws<FormatException>(() => request.Contact);
    }

    [Fact]
    public void Badvers()
    {
        SipParseError error = ParseError(Rfc4475("badvers"));
        Assert.Equal(505, error.StatusCode);
        SipResponse response = error.CreateResponse();
        Assert.Equal("SIP/7.0/UDP c.example.com;branch=z9hG4bKkdjuw", response.Headers.Get("Via"));
        Assert.Equal("1 OPTIONS", response.Headers.Get("CSeq"));
        Assert.NotNull(SipNameAddress.Parse(response.Headers.Get("To")!).Tag);
    }

    [Fact]
    public void Insuf()
    {
        SipParseError error = ParseError(Rfc4475("insuf"));
        Assert.True(error.CanRespond);
        SipResponse response = error.CreateResponse();
        Assert.Equal("SIP/2.0/UDP 192.0.2.95;branch=z9hG4bKkdj.insuf", response.Headers.Get("Via"));
        Assert.Equal("193942 INVITE", response.Headers.Get("CSeq"));
        Assert.False(response.Headers.Contains("From"));
    }

    [Fact]
    public void Unkscm()
    {
        SipRequest request = ParseRequest(Rfc4475("unkscm"));
        Assert.Equal(SipUriScheme.Other, request.RequestUri.Scheme);
        Assert.Equal("nobodyknowsthisscheme", request.RequestUri.SchemeName);
        Assert.Equal("totallyopaquecontent", request.RequestUri.Opaque);
    }

    [Fact]
    public void Novelsc()
    {
        SipRequest request = ParseRequest(Rfc4475("novelsc"));
        Assert.Equal(SipUriScheme.Other, request.RequestUri.Scheme);
        Assert.Equal("soap.beep", request.RequestUri.SchemeName);
        Assert.Equal("//192.0.2.103:3002", request.RequestUri.Opaque);
    }

    [Fact]
    public void Unksm2()
    {
        SipRequest request = ParseRequest(Rfc4475("unksm2"));
        Assert.Equal("isbn", request.To.Uri.SchemeName);
        Assert.Equal("2983792873", request.To.Uri.Opaque);
        Assert.Equal("http", request.From.Uri.SchemeName);
        Assert.Equal("3234233", request.From.Tag);
        Assert.Equal("name", request.Contact[0].Address!.Uri.SchemeName);
    }

    [Fact]
    public void Bext01()
    {
        SipRequest request = ParseRequest(Rfc4475("bext01"));
        Assert.True(request.Headers.TryGet(SipHeaderFields.Require, out IReadOnlyList<string>? require));
        Assert.Equal(["nothingSupportsThis", "nothingSupportsThisEither"], require);
        Assert.True(request.Headers.TryGet(SipHeaderFields.ProxyRequire, out IReadOnlyList<string>? proxyRequire));
        Assert.Equal(["noProxiesSupportThis", "norDoAnyProxiesSupportThis"], proxyRequire);
    }

    [Fact]
    public void Invut()
    {
        SipRequest request = ParseRequest(Rfc4475("invut"));
        Assert.True(request.ContentType!.Is("application", "unknownformat"));
        Assert.Equal(40, request.Body.Length);
    }

    [Fact]
    public void Regaut01()
    {
        SipRequest request = ParseRequest(Rfc4475("regaut01"));
        Assert.Equal("NoOneKnowsThisScheme opaque-data=here", request.Headers.Get("Authorization"));
    }

    [Fact]
    public void Bcast()
    {
        SipResponse response = ParseResponse(Rfc4475("bcast"));
        Assert.Equal(2, response.Via.Count);
        Assert.Equal("255.255.255.255", response.Via[1].Host);
    }

    [Fact]
    public void Zeromf()
    {
        SipRequest request = ParseRequest(Rfc4475("zeromf"));
        Assert.Equal(0, request.MaxForwards);
    }

    [Fact]
    public void Cparam01()
    {
        SipContact contact = ParseRequest(Rfc4475("cparam01")).Contact[0];
        Assert.Empty(contact.Address!.Uri.Parameters);
        Assert.True(contact.Address.Parameters.Contains("unknownparam"));
        Assert.Equal("+19725552222", contact.Address.Uri.User);
    }

    [Fact]
    public void Cparam02()
    {
        SipContact contact = ParseRequest(Rfc4475("cparam02")).Contact[0];
        Assert.True(contact.Address!.Uri.Parameters.Contains("unknownparam"));
        Assert.Empty(contact.Address.Parameters);
    }

    [Fact]
    public void Regescrt()
    {
        SipContact contact = ParseRequest(Rfc4475("regescrt")).Contact[0];
        Assert.Equal("<sip:sip.example.com>", contact.Address!.Uri.Headers["Route"]);
    }

    [Fact]
    public void Sdp01()
    {
        SipRequest request = ParseRequest(Rfc4475("sdp01"));
        Assert.True(request.Headers.TryGet(SipHeaderFields.Accept, out IReadOnlyList<SipMediaType>? accept));
        Assert.DoesNotContain(accept, range => range.Accepts(SipMediaType.ApplicationSdp));
    }

    [Fact]
    public void Inv2543()
    {
        byte[] bytes = Rfc4475("inv2543");
        SipRequest request = ParseRequest(bytes);
        Assert.Null(request.MaxForwards);
        Assert.Null(request.TopVia!.Branch);
        Assert.False(request.TopVia.HasRfc3261Branch);
        Assert.Null(request.From.Tag);
        Assert.Equal("phone", request.From.Uri.Parameters["user"]);
        Assert.Equal("ss1.example.com", request.RecordRoute[0].Uri.MaddrParameter);
        int bodyStart = Encoding.ASCII.GetString(bytes).IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4;
        Assert.Equal(bytes.Length - bodyStart, request.Body.Length);
    }

    [Fact]
    public void Mismatch02IsNotImplementedBecauseTheMethodIsUnknown()
    {
        SipParseError error = ParseError(Rfc4475("mismatch02"));
        Assert.Equal(501, error.StatusCode);
        Assert.Equal("NEWMETHOD", error.Method.Name);
    }

    internal static void AssertSameTypedValues(SipMessage expected, SipMessage actual)
    {
        Assert.Equal(expected.IsRequest, actual.IsRequest);
        if (expected is SipRequest request)
        {
            var other = (SipRequest)actual;
            Assert.Equal(request.Method, other.Method);
            Assert.Equal(request.RequestUri, other.RequestUri);
            Assert.Equal(request.RequestUri.ToString(), other.RequestUri.ToString());
            Assert.Equal(request.MaxForwards, other.MaxForwards);
        }
        else
        {
            var response = (SipResponse)expected;
            var other = (SipResponse)actual;
            Assert.Equal(response.StatusCode, other.StatusCode);
            Assert.Equal(response.ReasonPhrase, other.ReasonPhrase);
        }

        Assert.Equal(expected.Via.Select(v => v.ToString()), actual.Via.Select(v => v.ToString()));
        Assert.Equal(expected.From.Uri, actual.From.Uri);
        Assert.Equal(expected.From.Tag, actual.From.Tag);
        Assert.Equal(expected.From.DisplayName, actual.From.DisplayName);
        Assert.Equal(expected.To.Uri, actual.To.Uri);
        Assert.Equal(expected.To.Tag, actual.To.Tag);
        Assert.Equal(expected.CallId, actual.CallId);
        Assert.Equal(expected.CSeq, actual.CSeq);
        Assert.Equal(expected.ContentType?.ToString(), actual.ContentType?.ToString());
        Assert.Equal(expected.Body.ToArray(), actual.Body.ToArray());
        if (expected.Headers.TryGet(SipHeaderFields.Contact, out IReadOnlyList<SipContact>? contacts))
        {
            Assert.True(actual.Headers.TryGet(SipHeaderFields.Contact, out IReadOnlyList<SipContact>? reparsed));
            Assert.Equal(contacts.Select(c => c.Address?.Uri), reparsed.Select(c => c.Address?.Uri));
        }

        Assert.Equal(expected.Headers.GetAll("Route"), actual.Headers.GetAll("Route"));
        Assert.Equal(expected.Headers.GetAll("Record-Route"), actual.Headers.GetAll("Record-Route"));
    }
}

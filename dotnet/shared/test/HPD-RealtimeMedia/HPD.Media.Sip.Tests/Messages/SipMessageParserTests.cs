using System.Net;
using System.Text;
using static HPD.Media.Sip.Tests.Messages.SipMessageTestSupport;

namespace HPD.Media.Sip.Tests.Messages;

public sealed class SipMessageParserTests
{
    private const string Options =
        "OPTIONS sip:bob@example.com SIP/2.0\nVia: SIP/2.0/UDP 192.0.2.1;branch=z9hG4bKopt1\nMax-Forwards: 70\nFrom: <sip:alice@example.com>;tag=a1\nTo: <sip:bob@example.com>\nCall-ID: opt-1@192.0.2.1\nCSeq: 1 OPTIONS\nContent-Length: 0\n\n";

    private const string Ok =
        "SIP/2.0 200 OK\nVia: SIP/2.0/UDP 192.0.2.1;branch=z9hG4bKopt1\nFrom: <sip:alice@example.com>;tag=a1\nTo: <sip:bob@example.com>;tag=b1\nCall-ID: opt-1@192.0.2.1\nCSeq: 1 OPTIONS\nContent-Length: 0\n\n";

    [Fact]
    public void SkipsLeadingLineBreaksAndAcceptsBareLineFeeds()
    {
        SipRequest crlf = ParseRequest(Crlf("\n\n" + Options));
        Assert.Equal(SipMethod.Options, crlf.Method);
        SipRequest lf = ParseRequest(Encoding.ASCII.GetBytes(Options));
        Assert.Equal("opt-1@192.0.2.1", lf.CallId);
    }

    [Fact]
    public void KeepsTheReceivedBytesWithoutCopying()
    {
        byte[] bytes = Crlf("\r\n" + Options.Replace("Content-Length: 0", "Content-Length: 4", StringComparison.Ordinal) + "body");
        var transport = new SipTransportInfo(SipTransportProtocol.Udp, new IPEndPoint(IPAddress.Loopback, 5060), new IPEndPoint(IPAddress.Loopback, 5070));
        SipParseResult result = SipMessageParser.Parse(bytes, SipParseMode.Datagram, transport: transport);
        SipMessage message = result.Message!;
        Assert.Same(transport, message.Transport);
        Assert.True(message.IsReceived);
        Assert.Equal(bytes.Length - 2, message.Raw.Length);
        Assert.True(System.Runtime.InteropServices.MemoryMarshal.TryGetArray(message.Body, out ArraySegment<byte> body));
        Assert.Same(bytes, body.Array);
        Assert.Equal("body", Encoding.ASCII.GetString(message.Body.Span));
        Assert.Equal("application/octet-stream", new SipBody("application/octet-stream", message.Body).ContentType);
    }

    [Fact]
    public void RecordsTransactionKeyOffsetsForTheTransactionLayer()
    {
        SipRequest request = ParseRequest(TypicalInvite);
        SipMessage.ReceivedInfo info = request.Received!;
        ReadOnlySpan<byte> raw = request.Raw.Span;
        Assert.Equal("z9hG4bK-524287-1---3b1d1f8a0c2e4f6a", Encoding.ASCII.GetString(info.TopViaBranch.Slice(raw)));
        Assert.Equal("203.0.113.10", Encoding.ASCII.GetString(info.TopViaHost.Slice(raw)));
        Assert.Equal(5060, info.TopViaPort);
        Assert.Equal("UDP", Encoding.ASCII.GetString(info.TopViaTransport.Slice(raw)));
        Assert.Equal(request.CallId, Encoding.ASCII.GetString(info.CallId.Slice(raw)));
        Assert.Equal("a73kszlfl", Encoding.ASCII.GetString(info.FromTag.Slice(raw)));
        Assert.False(info.ToTag.IsPresent);

        Assert.True(SipMessageParser.TryPeek(TypicalInvite, out SipMessagePeek peek));
        byte[] invite = TypicalInvite;
        Assert.True(peek.IsRequest);
        Assert.Equal("INVITE", Encoding.ASCII.GetString(peek.Method.Slice(invite)));
        Assert.Equal("z9hG4bK-524287-1---3b1d1f8a0c2e4f6a", Encoding.ASCII.GetString(peek.TopViaBranch.Slice(invite)));
        Assert.Equal(1u, peek.CSeqNumber);
        Assert.Equal("INVITE", Encoding.ASCII.GetString(peek.CSeqMethod.Slice(invite)));
        Assert.Equal("a73kszlfl", Encoding.ASCII.GetString(peek.FromTag.Slice(invite)));
        Assert.Equal(request.CallId, Encoding.ASCII.GetString(peek.CallId.Slice(invite)));

        Assert.True(SipMessageParser.TryPeek(Crlf(Ok), out SipMessagePeek response));
        Assert.Equal(200, response.StatusCode);
        Assert.Equal("b1", Encoding.ASCII.GetString(response.ToTag.Slice(Crlf(Ok))));
        Assert.False(SipMessageParser.TryPeek("garbage"u8, out _));
    }

    [Fact]
    public void ResponsesParseWithLiberalReasonPhrases()
    {
        SipResponse ok = ParseResponse(Crlf(Ok));
        Assert.Same(SipStatusCodes.GetReasonPhrase(200), ok.ReasonPhrase);
        Assert.True(ok.IsSuccess && ok.IsFinal && !ok.IsProvisional);
        Assert.Null(ok.Headers.Get("Max-Forwards"));
        Assert.Equal("Okay then", ParseResponse(Crlf(Ok.Replace("200 OK", "200 Okay then", StringComparison.Ordinal))).ReasonPhrase);
        Assert.Equal(string.Empty, ParseResponse(Crlf(Ok.Replace("200 OK", "200", StringComparison.Ordinal))).ReasonPhrase);
        Assert.Equal(180, ParseResponse(Crlf(Ok.Replace("SIP/2.0 200 OK", "sip/2.0 180 Ringing", StringComparison.Ordinal))).StatusCode);
    }

    [Theory]
    [InlineData("SIP/2.0 099 Low")]
    [InlineData("SIP/2.0 700 High")]
    [InlineData("SIP/2.0 20 Short")]
    [InlineData("SIP/2.0 2000 Long")]
    [InlineData("SIP/2.0 2x0 Bad")]
    [InlineData("SIP/2.0200 OK")]
    [InlineData("SIP/3.0 200 OK")]
    public void MalformedStatusLinesAreDropped(string statusLine)
    {
        SipParseError error = ParseError(Crlf(Ok.Replace("SIP/2.0 200 OK", statusLine, StringComparison.Ordinal)));
        Assert.Equal(0, error.StatusCode);
        Assert.False(error.CanRespond);
    }

    [Theory]
    [InlineData("OPTIONS sip:bob@example.com SIP/2.0 ", SipParseErrorKind.MalformedStartLine, 400)]
    [InlineData("OPTIONS  sip:bob@example.com SIP/2.0", SipParseErrorKind.MalformedStartLine, 400)]
    [InlineData("OPTIONS sip:bob@example.com", SipParseErrorKind.MalformedStartLine, 400)]
    [InlineData("OPTIONS sip:bob@example.com SIP/2.1", SipParseErrorKind.UnsupportedVersion, 505)]
    [InlineData("OPTIONS sip:bob@example.com SIP/20", SipParseErrorKind.MalformedStartLine, 400)]
    [InlineData("OPTIONS sip:bob@example.com HTTP/1.1", SipParseErrorKind.MalformedStartLine, 400)]
    [InlineData("OPTIONS <sip:bob@example.com> SIP/2.0", SipParseErrorKind.InvalidRequestUri, 400)]
    [InlineData("OPTIONS sip:bob@example.com?Subject=x SIP/2.0", SipParseErrorKind.InvalidRequestUri, 400)]
    [InlineData("OPT IONS sip:bob@example.com SIP/2.0", SipParseErrorKind.MalformedStartLine, 400)]
    [InlineData("OPTI\"NS sip:bob@example.com SIP/2.0", SipParseErrorKind.MalformedStartLine, 400)]
    public void MalformedRequestLines(string requestLine, SipParseErrorKind kind, int status)
    {
        SipParseError error = ParseError(Crlf(Options.Replace("OPTIONS sip:bob@example.com SIP/2.0", requestLine, StringComparison.Ordinal)));
        Assert.Equal(kind, error.Kind);
        Assert.Equal(status, error.StatusCode);
    }

    [Fact]
    public void LowerCaseVersionAndExtensionMethodsAreAccepted()
    {
        SipRequest request = ParseRequest(Crlf(Options.Replace("SIP/2.0\n", "sip/2.0\n", StringComparison.Ordinal)));
        Assert.Equal(SipMethod.Options, request.Method);

        SipParseError mismatch = ParseError(Crlf(Options.Replace("OPTIONS sip", "options sip", StringComparison.Ordinal)));
        Assert.Equal(SipParseErrorKind.CSeqMethodMismatch, mismatch.Kind);
        Assert.Equal(501, mismatch.StatusCode);
        SipRequest lower = ParseRequest(Crlf(Options.Replace("OPTIONS sip", "options sip", StringComparison.Ordinal).Replace("1 OPTIONS", "1 options", StringComparison.Ordinal)));
        Assert.Equal("options", lower.Method.Name);
    }

    [Theory]
    [InlineData("From", "From: <sip:x@example.com>;tag=2")]
    [InlineData("To", "To: <sip:y@example.com>")]
    [InlineData("Call-ID", "i: other@host")]
    [InlineData("CSeq", "CSeq: 2 OPTIONS")]
    [InlineData("Max-Forwards", "Max-Forwards: 69")]
    [InlineData("Content-Length", "l: 0")]
    [InlineData("Content-Type", "Content-Type: text/plain\nc: text/plain")]
    public void DuplicateSingleValueHeadersAre400(string header, string extra)
    {
        _ = header;
        SipParseError error = ParseError(Crlf(Options.Replace("\n\n", "\n" + extra + "\n\n", StringComparison.Ordinal)));
        Assert.Equal(SipParseErrorKind.DuplicateHeader, error.Kind);
        Assert.Equal(400, error.StatusCode);
    }

    [Theory]
    [InlineData("Max-Forwards: 70", "Max-Forwards: 256", SipParseErrorKind.NumberOutOfRange)]
    [InlineData("Max-Forwards: 70", "Max-Forwards: -1", SipParseErrorKind.InvalidHeaderValue)]
    [InlineData("Max-Forwards: 70", "Max-Forwards: seventy", SipParseErrorKind.InvalidHeaderValue)]
    [InlineData("CSeq: 1 OPTIONS", "CSeq: 4294967296 OPTIONS", SipParseErrorKind.NumberOutOfRange)]
    [InlineData("CSeq: 1 OPTIONS", "CSeq: 99999999999999999999999 OPTIONS", SipParseErrorKind.NumberOutOfRange)]
    [InlineData("CSeq: 1 OPTIONS", "CSeq: OPTIONS", SipParseErrorKind.InvalidHeaderValue)]
    [InlineData("Content-Length: 0", "Content-Length: 0x10", SipParseErrorKind.InvalidContentLength)]
    [InlineData("Call-ID: opt-1@192.0.2.1", "Call-ID: opt 1@192.0.2.1", SipParseErrorKind.InvalidHeaderValue)]
    [InlineData("To: <sip:bob@example.com>", "To: \"unterminated <sip:bob@example.com>", SipParseErrorKind.InvalidHeaderValue)]
    [InlineData("Via: SIP/2.0/UDP 192.0.2.1;branch=z9hG4bKopt1", "Via: SIP/2.0/UDP 192.0.2.1;branch=z9hG4bK", SipParseErrorKind.InvalidBranch)]
    [InlineData("Via: SIP/2.0/UDP 192.0.2.1;branch=z9hG4bKopt1", "Via: garbage", SipParseErrorKind.InvalidHeaderValue)]
    [InlineData("Via: SIP/2.0/UDP 192.0.2.1;branch=z9hG4bKopt1\n", "", SipParseErrorKind.MissingHeader)]
    [InlineData("CSeq: 1 OPTIONS\n", "", SipParseErrorKind.MissingHeader)]
    public void MandatoryHeaderErrors(string original, string replacement, SipParseErrorKind kind)
    {
        SipParseError error = ParseError(Crlf(Options.Replace(original, replacement, StringComparison.Ordinal)));
        Assert.Equal(kind, error.Kind);
    }

    [Fact]
    public void MaxForwardsZeroAndAbsentAreAccepted()
    {
        Assert.Equal(0, ParseRequest(Crlf(Options.Replace("Max-Forwards: 70", "Max-Forwards: 0", StringComparison.Ordinal))).MaxForwards);
        Assert.Null(ParseRequest(Crlf(Options.Replace("Max-Forwards: 70\n", "", StringComparison.Ordinal))).MaxForwards);
        Assert.Equal(4294967295u, ParseRequest(Crlf(Options.Replace("CSeq: 1 OPTIONS", "CSeq: 4294967295 OPTIONS", StringComparison.Ordinal))).CSeq.Number);
    }

    [Fact]
    public void ErrorsInResponsesAndAcksAreNeverAnswered()
    {
        SipParseError response = ParseError(Crlf(Ok.Replace("CSeq: 1 OPTIONS", "CSeq: x OPTIONS", StringComparison.Ordinal)));
        Assert.False(response.CanRespond);
        Assert.Throws<InvalidOperationException>(() => response.CreateResponse());

        string ack = Options.Replace("OPTIONS", "ACK", StringComparison.Ordinal).Replace("Max-Forwards: 70", "Max-Forwards: 999", StringComparison.Ordinal);
        SipParseError ackError = ParseError(Crlf(ack));
        Assert.Equal(SipParseErrorKind.NumberOutOfRange, ackError.Kind);
        Assert.False(ackError.CanRespond);
        Assert.Equal(0, ackError.StatusCode);

        Assert.False(ParseError(Crlf(Ok.Replace("Via: SIP/2.0/UDP 192.0.2.1;branch=z9hG4bKopt1\n", "", StringComparison.Ordinal))).CanRespond);
    }

    [Fact]
    public void RequestWithoutViaIsDropped()
    {
        SipParseError error = ParseError(Crlf(Options.Replace("Via: SIP/2.0/UDP 192.0.2.1;branch=z9hG4bKopt1\n", "", StringComparison.Ordinal)));
        Assert.Equal(SipParseErrorKind.MissingHeader, error.Kind);
        Assert.False(error.CanRespond);
    }

    [Fact]
    public void DatagramContentLengthRules()
    {
        string withBody = Options.Replace("Content-Length: 0", "Content-Length: 5", StringComparison.Ordinal);
        Assert.Equal("hello", Encoding.ASCII.GetString(ParseOk(Crlf(withBody + "hello world")).Body.Span));
        Assert.Equal(SipParseErrorKind.BodyTruncated, ParseError(Crlf(withBody + "hell")).Kind);
        Assert.Equal("rest of datagram", Encoding.ASCII.GetString(ParseOk(Crlf(Options.Replace("Content-Length: 0\n", "", StringComparison.Ordinal) + "rest of datagram")).Body.Span));
        Assert.Equal(SipParseErrorKind.MessageTooLarge, ParseError(Crlf(Options.Replace("Content-Length: 0", "Content-Length: 70000", StringComparison.Ordinal))).Kind);
        Assert.Equal(SipParseErrorKind.MessageTooLarge, ParseError(Crlf(Options.Replace("Content-Length: 0", "Content-Length: 99999999999999999999999999", StringComparison.Ordinal))).Kind);
    }

    [Fact]
    public void DatagramWithoutBlankLineEndsAtTheDatagram()
    {
        SipRequest request = ParseRequest(Crlf(Options.TrimEnd('\n')));
        Assert.True(request.Body.IsEmpty);
        Assert.Equal(SipParseErrorKind.BodyTruncated, ParseError(Crlf(Options.Replace("Content-Length: 0", "Content-Length: 3", StringComparison.Ordinal).TrimEnd('\n'))).Kind);
    }

    [Fact]
    public void StreamModeNeedsTheWholeMessageAtEveryByteOffset()
    {
        byte[] bytes = TypicalInvite;
        for (int length = 0; length < bytes.Length; length++)
        {
            SipParseResult partial = Stream(bytes[..length]);
            Assert.True(partial.Status == SipParseStatus.Incomplete, $"length {length}: {partial.Status} {partial.Error}");
        }

        SipParseResult whole = Stream([.. bytes, .. Crlf(Options)]);
        Assert.Equal(SipParseStatus.Success, whole.Status);
        Assert.Equal(bytes.Length, whole.BytesConsumed);
    }

    [Fact]
    public void StreamModeFramingErrors()
    {
        SipParseResult missing = Stream(Crlf(Options.Replace("Content-Length: 0\n", "", StringComparison.Ordinal)));
        Assert.Equal(SipParseStatus.Error, missing.Status);
        Assert.Equal(SipParseErrorKind.InvalidContentLength, missing.Error!.Kind);
        Assert.True(missing.Error.ClosesConnection);
        Assert.Equal(400, missing.Error.StatusCode);

        SipParseResult duplicate = Stream(Crlf(Options.Replace("Content-Length: 0", "Content-Length: 0\nl: 5", StringComparison.Ordinal)));
        Assert.True(duplicate.Error!.ClosesConnection);

        // A body over the limit with a valid head keeps the connection: 513 and the offset of the next message.
        byte[] large = Crlf(Options.Replace("Content-Length: 0", "Content-Length: 70000", StringComparison.Ordinal));
        SipParseResult tooLarge = Stream(large);
        Assert.Equal(SipParseErrorKind.MessageTooLarge, tooLarge.Error!.Kind);
        Assert.Equal(513, tooLarge.Error.StatusCode);
        Assert.False(tooLarge.Error.ClosesConnection);
        Assert.Equal(large.Length + 70000, tooLarge.BytesConsumed);
        Assert.Equal(SipParseStatus.Incomplete, Stream("\r\n\r\n"u8.ToArray()).Status);
    }

    [Fact]
    public void LongStartLineWithoutLineFeedIsRejected()
    {
        // libre's DoS case (re/test/sip.c:1615-1663): a 64 KiB start line with no LF.
        byte[] bytes = Encoding.ASCII.GetBytes("INVITE sip:" + new string('a', 65_000));
        SipParseError datagram = ParseError(bytes);
        Assert.Equal(SipParseErrorKind.MessageTooLarge, datagram.Kind);
        Assert.False(datagram.CanRespond);

        SipParseResult stream = Stream(bytes);
        Assert.Equal(SipParseStatus.Error, stream.Status);
        Assert.True(stream.Error!.ClosesConnection);
        Assert.Equal(SipParseStatus.Incomplete, Stream(Encoding.ASCII.GetBytes("INVITE sip:" + new string('a', 1000))).Status);
        Assert.Equal(SipParseErrorKind.MalformedStartLine, ParseError(Encoding.ASCII.GetBytes("INVITE sip:a@b SIP/2.0")).Kind);
    }

    [Fact]
    public void Limits()
    {
        var limits = new SipParserLimits { MaxHeaders = 8, MaxVia = 2, MaxHeaderLineBytes = 200, MaxStartLineBytes = 100, MaxParametersPerValue = 3, MaxMessageBytes = 2000 };
        limits.Validate();
        Assert.Equal(SipParseStatus.Success, Datagram(Crlf(Options), limits).Status);

        Assert.Equal(SipParseErrorKind.TooManyElements, Datagram(Crlf(Options.Replace("\n\n", "\nX-A: 1\nX-B: 2\n\n", StringComparison.Ordinal)), limits).Error!.Kind);
        Assert.Equal(SipParseErrorKind.TooManyElements, Datagram(Crlf(Options.Replace("Via: SIP/2.0/UDP 192.0.2.1;branch=z9hG4bKopt1", "Via: SIP/2.0/UDP 192.0.2.1;branch=z9hG4bKopt1, SIP/2.0/UDP a, SIP/2.0/UDP b", StringComparison.Ordinal)), limits).Error!.Kind);
        Assert.Equal(SipParseErrorKind.TooManyElements, Datagram(Crlf(Options.Replace("tag=a1", "tag=a1;b;c;d", StringComparison.Ordinal)), limits).Error!.Kind);
        SipParseError longLine = Datagram(Crlf(Options.Replace("\n\n", "\nSubject: " + new string('x', 300) + "\n\n", StringComparison.Ordinal)), limits).Error!;
        Assert.Equal((SipParseErrorKind.MessageTooLarge, 513), (longLine.Kind, longLine.StatusCode));
        Assert.Equal(SipParseErrorKind.MessageTooLarge, Datagram(Crlf("OPTIONS sip:" + new string('a', 120) + "@b SIP/2.0\n\n"), limits).Error!.Kind);
        Assert.Equal(SipParseErrorKind.MessageTooLarge, Datagram(new byte[2001], limits).Error!.Kind);
        Assert.Throws<ArgumentOutOfRangeException>(() => new SipParserLimits { MaxHeaders = 0 }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new SipParserLimits { MaxStartLineBytes = 100_000 }.Validate());
    }

    [Fact]
    public void TheDefaultLimitsAdmitTheLargestTortureMessage()
    {
        Assert.Equal(65_535, SipParserLimits.Default.MaxMessageBytes);
        Assert.Equal(SipParseStatus.Success, Datagram(Rfc4475("longreq")).Status);
    }

    [Fact]
    public void MalformedHeaderLines()
    {
        Assert.Equal(SipParseErrorKind.MalformedHeader, ParseError(Crlf(Options.Replace("\n\n", "\nNo colon here\n\n", StringComparison.Ordinal))).Kind);
        Assert.Equal(SipParseErrorKind.MalformedHeader, ParseError(Crlf(Options.Replace("\n\n", "\nBad Name: x\n\n", StringComparison.Ordinal))).Kind);
        Assert.Equal(SipParseErrorKind.MalformedHeader, ParseError(Crlf(Options.Replace("\n\n", "\n: x\n\n", StringComparison.Ordinal))).Kind);
        Assert.Equal(SipParseErrorKind.MalformedHeader, ParseError(Crlf("OPTIONS sip:a@b SIP/2.0\n continuation\n\n")).Kind);
        Assert.Equal(SipParseErrorKind.Empty, ParseError("\r\n\r\n"u8.ToArray()).Kind);
        Assert.Equal(SipParseErrorKind.Empty, ParseError([]).Kind);
    }

    [Fact]
    public void UnknownAndUnusedMalformedHeadersAreKeptRaw()
    {
        SipRequest request = ParseRequest(Crlf(Options.Replace("\n\n", "\nContact: <<<not a uri\nExpires: banana\nX-Weird: \"unterminated\nRSeq: 0\n\n", StringComparison.Ordinal)));
        Assert.Equal("<<<not a uri", request.Headers.Get("Contact"));
        Assert.False(request.Headers.TryGet(SipHeaderFields.Expires, out _));
        Assert.Equal("\"unterminated", request.Headers.Get("X-Weird"));
        Assert.False(request.Headers.TryGet(SipHeaderFields.RSeq, out _));
    }

    [Fact]
    public void Utf8InHeaderValuesIsDecoded()
    {
        SipRequest request = ParseRequest(Crlf(Options.Replace("From: <sip:alice@example.com>", "From: \"Zoë Ångström\" <sip:alice@example.com>", StringComparison.Ordinal)));
        Assert.Equal("Zoë Ångström", request.From.DisplayName);
    }
}

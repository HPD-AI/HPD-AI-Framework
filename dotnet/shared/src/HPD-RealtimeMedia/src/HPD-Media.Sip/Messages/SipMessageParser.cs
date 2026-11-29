#nullable enable

using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;

namespace HPD.Media.Sip;

/// <summary>How the bytes handed to <see cref="SipMessageParser"/> were framed (RFC 3261 section 18.3).</summary>
public enum SipParseMode
{
    /// <summary>
    /// One UDP datagram: Content-Length is optional (absent: the body is the rest of the datagram); octets after the
    /// declared body are ignored (RFC 4475 section 3.1.1.8); a shorter body is an error (section 3.1.2.2).
    /// </summary>
    Datagram = 0,

    /// <summary>
    /// A stream buffer (TCP, TLS): Content-Length is required, the message ends exactly after the declared body, and a
    /// buffer that does not hold the whole message yet is <see cref="SipParseStatus.Incomplete"/>.
    /// </summary>
    Stream = 1
}

/// <summary>Parser limits against oversized and abusive messages.</summary>
public sealed record SipParserLimits
{
    /// <summary>Gets the default limits.</summary>
    public static SipParserLimits Default { get; } = new();

    /// <summary>Gets the largest message in bytes, start line through body (65,535: the UDP ceiling).</summary>
    public int MaxMessageBytes { get; init; } = 65_535;

    /// <summary>Gets the longest start line in bytes.</summary>
    public int MaxStartLineBytes { get; init; } = 8_192;

    /// <summary>Gets the longest header line in bytes, folded continuation lines included.</summary>
    public int MaxHeaderLineBytes { get; init; } = 8_192;

    /// <summary>Gets the most header lines in one message.</summary>
    public int MaxHeaders { get; init; } = 256;

    /// <summary>Gets the most parameters in one header value or URI.</summary>
    public int MaxParametersPerValue { get; init; } = 100;

    /// <summary>Gets the most Via values in one message (one per hop).</summary>
    public int MaxVia { get; init; } = 70;

    /// <summary>Gets the most parts in one multipart body.</summary>
    public int MaxBodyParts { get; init; } = 16;

    /// <summary>Throws when a limit is not positive or the line limits exceed the message limit.</summary>
    /// <exception cref="ArgumentOutOfRangeException">A limit is out of range.</exception>
    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxMessageBytes, 64, nameof(MaxMessageBytes));
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxStartLineBytes, 32, nameof(MaxStartLineBytes));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaxStartLineBytes, MaxMessageBytes, nameof(MaxStartLineBytes));
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxHeaderLineBytes, 32, nameof(MaxHeaderLineBytes));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaxHeaderLineBytes, MaxMessageBytes, nameof(MaxHeaderLineBytes));
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxHeaders, 6, nameof(MaxHeaders));
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxParametersPerValue, 1, nameof(MaxParametersPerValue));
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxVia, 1, nameof(MaxVia));
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxBodyParts, 1, nameof(MaxBodyParts));
    }
}

/// <summary>What went wrong with a message the parser rejected.</summary>
public enum SipParseErrorKind
{
    /// <summary>Nothing but line breaks, or no bytes.</summary>
    Empty = 0,

    /// <summary>The start line is not <c>Method SP Request-URI SP SIP/2.0</c> or <c>SIP/2.0 SP code SP reason</c> (RFC 4475 sections 3.1.2.7-3.1.2.10).</summary>
    MalformedStartLine,

    /// <summary>The version is well formed but not SIP/2.0 (RFC 4475 section 3.1.2.16); answered 505.</summary>
    UnsupportedVersion,

    /// <summary>The status code is not three digits from 100 to 699 (RFC 4475 sections 3.1.2.5, 3.1.2.19); dropped.</summary>
    InvalidStatusCode,

    /// <summary>The Request-URI is malformed, or a sip/sips Request-URI carries headers (RFC 3261 section 19.1.5; RFC 4475 section 3.1.2.11).</summary>
    InvalidRequestUri,

    /// <summary>A header line has no colon or its name is not a token.</summary>
    MalformedHeader,

    /// <summary>A mandatory header (Via, From, To, Call-ID, CSeq, Max-Forwards, Content-Length, Content-Type) is malformed (RFC 4475 sections 3.1.2.1, 3.1.2.6, 3.1.2.14, 3.1.2.15).</summary>
    InvalidHeaderValue,

    /// <summary>A required header is missing (RFC 4475 section 3.3.1).</summary>
    MissingHeader,

    /// <summary>A single-value header appears more than once (RFC 4475 sections 3.3.8, 3.3.9).</summary>
    DuplicateHeader,

    /// <summary>A number is out of range: CSeq above 2^32-1, Max-Forwards above 255 (RFC 4475 section 3.1.2.4).</summary>
    NumberOutOfRange,

    /// <summary>The CSeq method differs from the request method (RFC 4475 sections 3.1.2.17, 3.1.2.18).</summary>
    CSeqMethodMismatch,

    /// <summary>The top Via branch is only the magic cookie <c>z9hG4bK</c> (RFC 4475 section 3.2.1).</summary>
    InvalidBranch,

    /// <summary>Content-Length is negative, not a number, or missing on a stream (RFC 4475 section 3.1.2.3; RFC 3261 section 18.3).</summary>
    InvalidContentLength,

    /// <summary>A datagram ends before the body Content-Length declares (RFC 4475 section 3.1.2.2).</summary>
    BodyTruncated,

    /// <summary>The message, start line, or a header line exceeds its size limit; answered 513.</summary>
    MessageTooLarge,

    /// <summary>Too many header lines, Via values, or parameters in one value.</summary>
    TooManyElements
}

/// <summary>
/// A rejected message: why, which status a stateless response carries (0 when the message must be dropped: responses,
/// ACKs, and messages without a Via), and whether a stream connection has lost its framing.
/// </summary>
public sealed class SipParseError
{
    private readonly string[] viaValues;
    private readonly string? from;
    private readonly string? to;
    private readonly string? callId;
    private readonly string? cseq;

    internal SipParseError(
        SipParseErrorKind kind,
        int statusCode,
        string detail,
        bool isRequest,
        SipMethod method,
        bool closesConnection,
        string[] viaValues,
        string? from,
        string? to,
        string? callId,
        string? cseq)
    {
        Kind = kind;
        Detail = detail;
        IsRequest = isRequest;
        Method = method;
        ClosesConnection = closesConnection;
        this.viaValues = viaValues;
        this.from = from;
        this.to = to;
        this.callId = callId;
        this.cseq = cseq;
        CanRespond = isRequest && method != SipMethod.Ack && viaValues.Length > 0 && statusCode != 0;
        StatusCode = CanRespond ? statusCode : 0;
    }

    /// <summary>Gets what went wrong.</summary>
    public SipParseErrorKind Kind { get; }

    /// <summary>Gets the status of the stateless response to send (400, 413, 416, 501, 505, 513), or 0 to drop the message.</summary>
    public int StatusCode { get; }

    /// <summary>Gets a short description, used as the Warning text of the response.</summary>
    public string Detail { get; }

    /// <summary>Gets whether the start line was a request line.</summary>
    public bool IsRequest { get; }

    /// <summary>Gets the request method when the request line was readable; default otherwise.</summary>
    public SipMethod Method { get; }

    /// <summary>Gets whether a stream connection must be closed after the response because framing is lost (RFC 4475 section 3.1.2.3).</summary>
    public bool ClosesConnection { get; }

    /// <summary>
    /// Gets whether a stateless response can be addressed: a request (not ACK) with at least one Via. The response copies
    /// every Via and whichever of From, To, Call-ID, and CSeq are present, so RFC 3261 clients match it by branch.
    /// </summary>
    public bool CanRespond { get; }

    /// <summary>
    /// Creates the stateless error response (RFC 3261 section 8.2.6): the headers above, a To tag when To parses and has
    /// none, and <c>Warning: 399 agent "detail"</c> when <paramref name="warningAgent"/> is given.
    /// </summary>
    /// <exception cref="InvalidOperationException"><see cref="CanRespond"/> is false.</exception>
    public SipResponse CreateResponse(string? warningAgent = null)
    {
        if (!CanRespond)
        {
            throw new InvalidOperationException("This message cannot be answered; drop it.");
        }

        var response = new SipResponse(StatusCode);
        foreach (string via in viaValues)
        {
            response.Headers.Add(SipHeaderNames.Via, via);
        }

        if (from is not null)
        {
            response.Headers.Add(SipHeaderNames.From, from);
        }

        if (to is not null)
        {
            string value = to;
            if (SipNameAddress.TryParse(to, out SipNameAddress? address) && address.Tag is null)
            {
                value = to + ";tag=" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6));
            }

            response.Headers.Add(SipHeaderNames.To, value);
        }

        if (callId is not null)
        {
            response.Headers.Add(SipHeaderNames.CallId, callId);
        }

        if (cseq is not null)
        {
            response.Headers.Add(SipHeaderNames.CSeq, cseq);
        }

        if (warningAgent is not null)
        {
            response.Headers.Add(SipHeaderNames.Warning, new SipWarning(399, warningAgent, Detail).ToString());
        }

        return response;
    }

    /// <inheritdoc />
    public override string ToString() => $"{Kind} ({(StatusCode == 0 ? "drop" : StatusCode.ToString(System.Globalization.CultureInfo.InvariantCulture))}): {Detail}";
}

/// <summary>The outcome of <see cref="SipMessageParser.Parse"/>.</summary>
public enum SipParseStatus
{
    /// <summary>A message was parsed.</summary>
    Success = 0,

    /// <summary>Stream mode only: the buffer does not hold a whole message yet.</summary>
    Incomplete = 1,

    /// <summary>The message is malformed; see <see cref="SipParseResult.Error"/>.</summary>
    Error = 2
}

/// <summary>The result of parsing: a message, a need for more bytes, or an error.</summary>
public readonly struct SipParseResult
{
    internal SipParseResult(SipParseStatus status, SipMessage? message, SipParseError? error, int bytesConsumed)
    {
        Status = status;
        Message = message;
        Error = error;
        BytesConsumed = bytesConsumed;
    }

    /// <summary>Gets the outcome.</summary>
    public SipParseStatus Status { get; }

    /// <summary>Gets the message when <see cref="Status"/> is <see cref="SipParseStatus.Success"/>.</summary>
    public SipMessage? Message { get; }

    /// <summary>Gets the error when <see cref="Status"/> is <see cref="SipParseStatus.Error"/>.</summary>
    public SipParseError? Error { get; }

    /// <summary>
    /// Gets how many bytes the message occupied: the whole datagram in datagram mode; in stream mode the leading line
    /// breaks, head, and body. For a stream error that keeps the connection (a body over the size limit) it is where the
    /// next message starts, which may lie beyond the buffer; 0 when the error closes the connection or more bytes are needed.
    /// </summary>
    public int BytesConsumed { get; }
}

/// <summary>
/// Parses SIP messages from bytes (RFC 3261 section 7). The start line and the mandatory headers are checked
/// strictly; other headers are kept raw and parsed when first read. The parsed message references the given memory
/// without copying, so the caller hands it over: the bytes must stay unchanged while the message is in use.
/// </summary>
public static class SipMessageParser
{
    /// <summary>Parses one message.</summary>
    /// <param name="data">A datagram, or the start of a stream buffer.</param>
    /// <param name="mode">How <paramref name="data"/> is framed.</param>
    /// <param name="limits">The limits, or null for <see cref="SipParserLimits.Default"/>.</param>
    /// <param name="transport">Where the bytes came from; stored on the message.</param>
    public static SipParseResult Parse(ReadOnlyMemory<byte> data, SipParseMode mode, SipParserLimits? limits = null, SipTransportInfo? transport = null)
    {
        var parser = new Parser(data, mode, limits ?? SipParserLimits.Default, transport);
        try
        {
            return parser.Run();
        }
        finally
        {
            parser.Release();
        }
    }

    /// <summary>Parses one datagram with the default limits.</summary>
    public static bool TryParse(ReadOnlyMemory<byte> datagram, [NotNullWhen(true)] out SipMessage? message, [NotNullWhen(false)] out SipParseError? error)
    {
        SipParseResult result = Parse(datagram, SipParseMode.Datagram);
        message = result.Message;
        error = result.Error;
        return result.Status == SipParseStatus.Success;
    }

    /// <summary>
    /// Reads the transaction-matching fields of a datagram without allocating (for retransmission absorption): start line
    /// kind, method or status, top Via branch and sent-by, CSeq, Call-ID, and the From and To tags. Nothing is validated
    /// beyond what is needed to find them.
    /// </summary>
    internal static bool TryPeek(ReadOnlySpan<byte> data, out SipMessagePeek peek)
    {
        peek = default;
        peek.TopViaBranch = peek.TopViaHost = peek.CallId = peek.FromTag = peek.ToTag = peek.Method = peek.CSeqMethod = SipTextRange.None;
        peek.TopViaPort = -1;
        int position = 0;
        while (position < data.Length && data[position] is (byte)'\r' or (byte)'\n')
        {
            position++;
        }

        int lineEnd = data[position..].IndexOf((byte)'\n');
        if (lineEnd <= 0)
        {
            return false;
        }

        ReadOnlySpan<byte> line = data.Slice(position, lineEnd);
        if (line.StartsWith("SIP/2.0 "u8))
        {
            if (line.Length < 11 || !TryParseStatus(line.Slice(8, 3), out int status))
            {
                return false;
            }

            peek.StatusCode = status;
        }
        else
        {
            int space = line.IndexOf((byte)' ');
            if (space <= 0)
            {
                return false;
            }

            peek.IsRequest = true;
            peek.Method = new SipTextRange(position, space);
        }

        Span<char> buffer = stackalloc char[512];
        var reader = new SipHeaderLineReader(data, position + lineEnd + 1, datagram: true);
        bool viaSeen = false;
        while (reader.Next(out SipHeaderLine header) == SipHeaderLineStatus.Header)
        {
            ReadOnlySpan<byte> nameBytes = data.Slice(header.NameStart, header.NameLength);
            if (nameBytes.Length > 32 || header.Folded || header.ValueLength > buffer.Length)
            {
                continue;
            }

            Span<char> name = buffer[..nameBytes.Length];
            Latin1(nameBytes, name);
            SipHeaderId id = SipHeaderTable.Lookup(name);
            if (id is not (SipHeaderId.Via or SipHeaderId.CSeq or SipHeaderId.CallId or SipHeaderId.From or SipHeaderId.To) ||
                (id == SipHeaderId.Via && viaSeen))
            {
                continue;
            }

            Span<char> value = buffer[..header.ValueLength];
            Latin1(data.Slice(header.ValueStart, header.ValueLength), value);
            switch (id)
            {
                case SipHeaderId.Via:
                {
                    viaSeen = true;
                    int comma = SipTextScanner.IndexOfTopLevelComma(value);
                    ReadOnlySpan<char> first = comma < 0 ? value : value[..comma];
                    if (SipViaSyntax.TryScan(first, int.MaxValue, null, out SipViaRanges via, out _))
                    {
                        peek.TopViaBranch = via.Branch.Offset(header.ValueStart);
                        peek.TopViaHost = via.Host.Offset(header.ValueStart);
                        peek.TopViaPort = via.Port;
                    }

                    break;
                }

                case SipHeaderId.CSeq:
                    if (SipCSeqSyntax.TryScan(value, out SipTextRange number, out SipTextRange method) &&
                        SipTextScanner.TryParseUInt32(number.Slice(value), out uint sequence))
                    {
                        peek.CSeqNumber = sequence;
                        peek.CSeqMethod = method.Offset(header.ValueStart);
                    }

                    break;
                case SipHeaderId.CallId:
                    peek.CallId = new SipTextRange(header.ValueStart, header.ValueLength);
                    break;
                default:
                    if (SipNameAddressSyntax.TryScan(value, false, int.MaxValue, null, out SipNameAddressRanges address, out _))
                    {
                        if (id == SipHeaderId.From)
                        {
                            peek.FromTag = address.Tag.Offset(header.ValueStart);
                        }
                        else
                        {
                            peek.ToTag = address.Tag.Offset(header.ValueStart);
                        }
                    }

                    break;
            }
        }

        return viaSeen;
    }

    internal static void Latin1(ReadOnlySpan<byte> source, Span<char> destination) => Encoding.Latin1.GetChars(source, destination);

    private static bool TryParseStatus(ReadOnlySpan<byte> digits, out int status)
    {
        status = 0;
        foreach (byte b in digits)
        {
            if ((uint)(b - '0') > 9)
            {
                return false;
            }

            status = (status * 10) + (b - '0');
        }

        return status is >= 100 and <= 699;
    }

    /// <summary>One parse: state shared by the start line, header, and body steps.</summary>
    private struct Parser
    {
        private readonly ReadOnlyMemory<byte> memory;
        private readonly SipParseMode mode;
        private readonly SipParserLimits limits;
        private readonly SipTransportInfo? transport;
        private char[]? chars;
        private SipHeaders.Entry[]? entries;
        private int entryCount;

        // Start line.
        private bool isRequest;
        private SipMethod method;
        private SipTextRange requestUri;
        private int statusCode;
        private SipTextRange reason;

        // First error.
        private SipParseErrorKind errorKind;
        private int errorStatus;
        private string? errorDetail;
        private bool closesConnection;

        // Mandatory headers.
        private int viaCount;
        private int fromCount;
        private int toCount;
        private int callIdCount;
        private int cseqCount;
        private int maxForwardsCount;
        private int contentLengthCount;
        private int contentTypeCount;
        private long contentLength;
        private SipMessage.ReceivedInfo info;

        public Parser(ReadOnlyMemory<byte> memory, SipParseMode mode, SipParserLimits limits, SipTransportInfo? transport)
        {
            this.memory = memory;
            this.mode = mode;
            this.limits = limits;
            this.transport = transport;
            chars = null;
            entries = null;
            entryCount = 0;
            isRequest = false;
            method = default;
            requestUri = SipTextRange.None;
            statusCode = 0;
            reason = SipTextRange.None;
            errorKind = default;
            errorStatus = -1;
            errorDetail = null;
            closesConnection = false;
            viaCount = fromCount = toCount = callIdCount = cseqCount = maxForwardsCount = contentLengthCount = contentTypeCount = 0;
            contentLength = -1;
            info = new SipMessage.ReceivedInfo();
        }

        private readonly bool Datagram => mode == SipParseMode.Datagram;

        private readonly bool HasError => errorStatus >= 0;

        public void Release()
        {
            if (chars is not null)
            {
                ArrayPool<char>.Shared.Return(chars);
                chars = null;
            }

            if (entries is not null)
            {
                ArrayPool<SipHeaders.Entry>.Shared.Return(entries);
                entries = null;
            }
        }

        public SipParseResult Run()
        {
            ReadOnlySpan<byte> data = memory.Span;
            if (Datagram && data.Length > limits.MaxMessageBytes)
            {
                return Fail(SipParseErrorKind.MessageTooLarge, 0, "The datagram exceeds the message size limit.");
            }

            // Leading CRLFs are skipped (RFC 3261 section 7.5).
            int start = 0;
            while (start < data.Length && data[start] is (byte)'\r' or (byte)'\n')
            {
                start++;
            }

            if (start == data.Length)
            {
                return Datagram
                    ? Fail(SipParseErrorKind.Empty, 0, "The datagram holds no message.")
                    : new SipParseResult(SipParseStatus.Incomplete, null, null, 0);
            }

            int lineFeed = data[start..].IndexOf((byte)'\n');
            if (lineFeed < 0 || lineFeed > limits.MaxStartLineBytes)
            {
                if (lineFeed < 0 && !Datagram && data.Length - start <= limits.MaxStartLineBytes)
                {
                    return new SipParseResult(SipParseStatus.Incomplete, null, null, 0);
                }

                bool tooLong = lineFeed > limits.MaxStartLineBytes || data.Length - start > limits.MaxStartLineBytes;
                closesConnection = !Datagram;
                return Fail(
                    tooLong ? SipParseErrorKind.MessageTooLarge : SipParseErrorKind.MalformedStartLine,
                    0,
                    tooLong ? "The start line exceeds its size limit." : "The start line is not terminated.");
            }

            int startLineEnd = start + lineFeed;
            int contentEnd = startLineEnd > start && data[startLineEnd - 1] == (byte)'\r' ? startLineEnd - 1 : startLineEnd;
            chars = ArrayPool<char>.Shared.Rent(Math.Max(Math.Min(limits.MaxHeaderLineBytes, data.Length), limits.MaxStartLineBytes) + 1);
            ParseStartLine(data, start, contentEnd);

            // Headers.
            entries = ArrayPool<SipHeaders.Entry>.Shared.Rent(32);
            var reader = new SipHeaderLineReader(data, startLineEnd + 1, Datagram);
            int bodyStart;
            while (true)
            {
                SipHeaderLineStatus status = reader.Next(out SipHeaderLine line);
                if (status == SipHeaderLineStatus.End)
                {
                    bodyStart = reader.BodyStart;
                    break;
                }

                if (status == SipHeaderLineStatus.Incomplete)
                {
                    if (reader.Position - start > limits.MaxMessageBytes || data.Length - reader.Position > limits.MaxHeaderLineBytes)
                    {
                        closesConnection = true;
                        return Fail(SipParseErrorKind.MessageTooLarge, 0, "The message head exceeds its size limit.");
                    }

                    return new SipParseResult(SipParseStatus.Incomplete, null, null, 0);
                }

                if (status == SipHeaderLineStatus.Malformed)
                {
                    closesConnection = !Datagram;
                    SetError(SipParseErrorKind.MalformedHeader, 400, "A header line is malformed.");
                    return Finish(data, start, data.Length, data.Length);
                }

                if (line.RawLength > limits.MaxHeaderLineBytes)
                {
                    closesConnection = !Datagram;
                    SetError(SipParseErrorKind.MessageTooLarge, 513, "A header line exceeds its size limit.");
                    return Finish(data, start, data.Length, data.Length);
                }

                if (entryCount == limits.MaxHeaders)
                {
                    closesConnection = !Datagram;
                    SetError(SipParseErrorKind.TooManyElements, 400, "The message has too many header lines.");
                    return Finish(data, start, data.Length, data.Length);
                }

                AddHeader(data, line);
            }

            if (bodyStart - start > limits.MaxMessageBytes)
            {
                closesConnection = !Datagram;
                SetError(SipParseErrorKind.MessageTooLarge, 513, "The message head exceeds the message size limit.");
                return Finish(data, start, bodyStart, data.Length);
            }

            // Body framing.
            int bodyEnd;
            int consumed;
            if (contentLength < 0 && contentLengthCount == 0)
            {
                if (!Datagram)
                {
                    closesConnection = true;
                    SetError(SipParseErrorKind.InvalidContentLength, 400, "Content-Length is required on a stream.");
                    return Finish(data, start, bodyStart, bodyStart);
                }

                bodyEnd = data.Length;
                consumed = data.Length;
            }
            else if (contentLength < 0)
            {
                // A malformed or duplicated Content-Length: the error is already recorded; on a stream framing is lost.
                closesConnection = !Datagram;
                return Finish(data, start, bodyStart, Datagram ? data.Length : 0);
            }
            else if (bodyStart - start + contentLength > limits.MaxMessageBytes)
            {
                long next = bodyStart + contentLength;
                closesConnection = !Datagram && next > int.MaxValue;
                SetError(SipParseErrorKind.MessageTooLarge, 513, "The body exceeds the message size limit.");
                return Finish(data, start, bodyStart, Datagram ? data.Length : closesConnection ? 0 : (int)next);
            }
            else if (bodyStart + contentLength > data.Length)
            {
                if (!Datagram)
                {
                    return HasError && closesConnection
                        ? Finish(data, start, bodyStart, 0)
                        : new SipParseResult(SipParseStatus.Incomplete, null, null, 0);
                }

                SetError(SipParseErrorKind.BodyTruncated, 400, "The datagram is shorter than Content-Length declares.");
                return Finish(data, start, bodyStart, data.Length);
            }
            else
            {
                bodyEnd = bodyStart + (int)contentLength;
                consumed = Datagram ? data.Length : bodyEnd;
            }

            if (!HasError)
            {
                ValidateMessage(data);
            }

            if (HasError)
            {
                return Finish(data, start, bodyEnd, consumed);
            }

            return Build(start, bodyStart, bodyEnd, consumed);
        }

        private void ParseStartLine(ReadOnlySpan<byte> data, int start, int end)
        {
            ReadOnlySpan<byte> lineBytes = data[start..end];
            Span<char> line = chars.AsSpan(0, lineBytes.Length);
            Latin1(lineBytes, line);
            if (line.IndexOf('\r') >= 0)
            {
                isRequest = !(line.Length >= 4 && SipTextScanner.EqualsIgnoreCase(line[..4], "SIP/"));
                SetError(SipParseErrorKind.MalformedStartLine, isRequest ? 400 : 0, "The start line contains a bare CR.");
                return;
            }

            if (line.Length >= 4 && SipTextScanner.EqualsIgnoreCase(line[..4], "SIP/"))
            {
                // Status-Line = SIP-Version SP Status-Code SP Reason-Phrase
                isRequest = false;
                int space = line.IndexOf(' ');
                if (space < 0)
                {
                    SetError(SipParseErrorKind.MalformedStartLine, 0, "The status line is malformed.");
                    return;
                }

                if (!CheckVersion(line[..space]))
                {
                    return;
                }

                ReadOnlySpan<char> rest = line[(space + 1)..];
                int codeLength = 0;
                while (codeLength < rest.Length && SipTextScanner.IsDigit(rest[codeLength]))
                {
                    codeLength++;
                }

                // An empty reason needs its SP (RFC 4475 section 3.1.1.13); a missing SP is accepted, as a liberal receiver would.
                if (codeLength != 3 || (rest.Length > 3 && rest[3] != ' '))
                {
                    SetError(SipParseErrorKind.InvalidStatusCode, 0, "The status code is not three digits.");
                    return;
                }

                statusCode = ((rest[0] - '0') * 100) + ((rest[1] - '0') * 10) + (rest[2] - '0');
                if (statusCode is < 100 or > 699)
                {
                    SetError(SipParseErrorKind.InvalidStatusCode, 0, "The status code is outside 100-699.");
                    return;
                }

                int reasonStart = start + space + 1 + Math.Min(4, rest.Length);
                reason = new SipTextRange(reasonStart, end - reasonStart);
                return;
            }

            // Request-Line = Method SP Request-URI SP SIP-Version: exactly one SP between elements, none trailing.
            isRequest = true;
            int first = line.IndexOf(' ');
            if (first <= 0 || !SipMethod.TryParse(line[..first], out method))
            {
                method = default;
                SetError(SipParseErrorKind.MalformedStartLine, 400, "The request line is malformed.");
                return;
            }

            ReadOnlySpan<char> afterMethod = line[(first + 1)..];
            int second = afterMethod.IndexOf(' ');
            if (second <= 0)
            {
                SetError(SipParseErrorKind.MalformedStartLine, 400, "The request line is malformed.");
                return;
            }

            ReadOnlySpan<char> version = afterMethod[(second + 1)..];
            if (version.IndexOfAny(' ', '\t') >= 0 || version.IsEmpty)
            {
                SetError(SipParseErrorKind.MalformedStartLine, 400, "The request line has extra whitespace.");
                return;
            }

            ReadOnlySpan<char> uriText = afterMethod[..second];
            requestUri = new SipTextRange(start + first + 1, second);
            info.RequestUri = requestUri;
            if (!CheckVersion(version))
            {
                return;
            }

            if (!SipUriSyntax.TryScan(uriText, limits.MaxParametersPerValue, out SipUriRanges uri, out bool tooMany))
            {
                SetError(
                    tooMany ? SipParseErrorKind.TooManyElements : SipParseErrorKind.InvalidRequestUri,
                    400,
                    tooMany ? "The Request-URI has too many parameters." : "The Request-URI is malformed.");
                return;
            }

            if (uri.Scheme is SipUriScheme.Sip or SipUriScheme.Sips && uri.Headers.IsPresent)
            {
                SetError(SipParseErrorKind.InvalidRequestUri, 400, "Headers are not allowed in a Request-URI.");
            }
        }

        private bool CheckVersion(ReadOnlySpan<char> version)
        {
            if (SipTextScanner.EqualsIgnoreCase(version, "SIP/2.0"))
            {
                return true;
            }

            // SIP-Version = "SIP" "/" 1*DIGIT "." 1*DIGIT: well formed but different is 505; anything else is 400.
            bool wellFormed = version.Length >= 7 && SipTextScanner.EqualsIgnoreCase(version[..4], "SIP/");
            if (wellFormed)
            {
                ReadOnlySpan<char> numbers = version[4..];
                int dot = numbers.IndexOf('.');
                wellFormed = dot > 0 && dot < numbers.Length - 1 &&
                             IsDigits(numbers[..dot]) && IsDigits(numbers[(dot + 1)..]);
            }

            if (wellFormed)
            {
                SetError(SipParseErrorKind.UnsupportedVersion, isRequest ? 505 : 0, "The SIP version is not supported.");
            }
            else
            {
                SetError(SipParseErrorKind.MalformedStartLine, isRequest ? 400 : 0, "The SIP version is malformed.");
            }

            return false;
        }

        private void AddHeader(ReadOnlySpan<byte> data, in SipHeaderLine line)
        {
            Span<char> name = chars.AsSpan(0, line.NameLength);
            Latin1(data.Slice(line.NameStart, line.NameLength), name);
            SipHeaderId id = SipHeaderTable.Lookup(name);
            if (entryCount == entries!.Length)
            {
                SipHeaders.Entry[] larger = ArrayPool<SipHeaders.Entry>.Shared.Rent(entries.Length * 2);
                entries.AsSpan(0, entryCount).CopyTo(larger);
                ArrayPool<SipHeaders.Entry>.Shared.Return(entries);
                entries = larger;
            }

            entries[entryCount++] = new SipHeaders.Entry
            {
                NameStart = line.NameStart,
                NameLength = line.NameLength,
                ValueStart = line.ValueStart,
                ValueLength = line.ValueLength,
                Id = id,
                Folded = line.Folded
            };

            if (id is not (SipHeaderId.Via or SipHeaderId.From or SipHeaderId.To or SipHeaderId.CallId or SipHeaderId.CSeq
                or SipHeaderId.MaxForwards or SipHeaderId.ContentLength or SipHeaderId.ContentType))
            {
                return;
            }

            // The value, unfolded, as Latin-1 chars (one char per byte, so unfolded offsets map to the bytes).
            int length = Unfold(data.Slice(line.ValueStart, line.ValueLength), chars!);
            ReadOnlySpan<char> value = chars.AsSpan(0, length);
            int rawBase = line.Folded ? -1 : line.ValueStart;
            switch (id)
            {
                case SipHeaderId.Via:
                    ValidateVia(value, rawBase);
                    break;
                case SipHeaderId.From:
                case SipHeaderId.To:
                {
                    bool isFrom = id == SipHeaderId.From;
                    if (++(isFrom ? ref fromCount : ref toCount) > 1)
                    {
                        SetError(SipParseErrorKind.DuplicateHeader, 400, isFrom ? "From appears more than once." : "To appears more than once.");
                        break;
                    }

                    if (!SipNameAddressSyntax.TryScan(value, true, limits.MaxParametersPerValue, null, out SipNameAddressRanges address, out bool tooMany))
                    {
                        SetError(
                            tooMany ? SipParseErrorKind.TooManyElements : SipParseErrorKind.InvalidHeaderValue,
                            400,
                            isFrom ? "From is malformed." : "To is malformed.");
                        break;
                    }

                    SipTextRange tag = rawBase >= 0 ? address.Tag.Offset(rawBase) : SipTextRange.None;
                    if (isFrom)
                    {
                        info.FromTag = tag;
                    }
                    else
                    {
                        info.ToTag = tag;
                    }

                    break;
                }

                case SipHeaderId.CallId:
                    if (++callIdCount > 1)
                    {
                        SetError(SipParseErrorKind.DuplicateHeader, 400, "Call-ID appears more than once.");
                    }
                    else if (!SipCallIdSyntax.IsValid(value))
                    {
                        SetError(SipParseErrorKind.InvalidHeaderValue, 400, "Call-ID is malformed.");
                    }
                    else if (rawBase >= 0)
                    {
                        info.CallId = new SipTextRange(rawBase, length);
                    }

                    break;
                case SipHeaderId.CSeq:
                    if (++cseqCount > 1)
                    {
                        SetError(SipParseErrorKind.DuplicateHeader, 400, "CSeq appears more than once.");
                    }
                    else if (!SipCSeqSyntax.TryScan(value, out SipTextRange number, out SipTextRange cseqMethod) ||
                             !SipMethod.TryParse(cseqMethod.Slice(value), out SipMethod parsedMethod))
                    {
                        SetError(SipParseErrorKind.InvalidHeaderValue, 400, "CSeq is malformed.");
                    }
                    else if (!SipTextScanner.TryParseUInt32(number.Slice(value), out uint sequence))
                    {
                        SetError(SipParseErrorKind.NumberOutOfRange, 400, "The CSeq number exceeds 2^32-1.");
                    }
                    else
                    {
                        info.CSeq = new SipCSeq(sequence, parsedMethod);
                    }

                    break;
                case SipHeaderId.MaxForwards:
                {
                    ReadOnlySpan<char> trimmed = SipTextScanner.TrimLws(value);
                    if (++maxForwardsCount > 1)
                    {
                        SetError(SipParseErrorKind.DuplicateHeader, 400, "Max-Forwards appears more than once.");
                    }
                    else if (!IsDigits(trimmed))
                    {
                        SetError(SipParseErrorKind.InvalidHeaderValue, 400, "Max-Forwards is malformed.");
                    }
                    else if (!SipTextScanner.TryParseDecimal(trimmed, 255, out ulong hops))
                    {
                        SetError(SipParseErrorKind.NumberOutOfRange, 400, "Max-Forwards exceeds 255.");
                    }
                    else
                    {
                        info.MaxForwards = (int)hops;
                    }

                    break;
                }

                case SipHeaderId.ContentLength:
                {
                    ReadOnlySpan<char> trimmed = SipTextScanner.TrimLws(value);
                    if (++contentLengthCount > 1)
                    {
                        contentLength = -1;
                        SetError(SipParseErrorKind.DuplicateHeader, 400, "Content-Length appears more than once.");
                    }
                    else if (!IsDigits(trimmed))
                    {
                        SetError(SipParseErrorKind.InvalidContentLength, 400, "Content-Length is negative or not a number.");
                    }
                    else
                    {
                        // Anything above the message limit is too large; keep the exact value when it fits a long.
                        contentLength = SipTextScanner.TryParseDecimal(trimmed, long.MaxValue / 2, out ulong declared)
                            ? (long)declared
                            : long.MaxValue / 2;
                        info.ContentLength = contentLength > int.MaxValue ? int.MaxValue : (int)contentLength;
                    }

                    break;
                }

                case SipHeaderId.ContentType:
                    if (++contentTypeCount > 1)
                    {
                        SetError(SipParseErrorKind.DuplicateHeader, 400, "Content-Type appears more than once.");
                    }
                    else if (!SipMediaTypeSyntax.TryScan(value, true, null, out _, out _))
                    {
                        SetError(SipParseErrorKind.InvalidHeaderValue, 400, "Content-Type is malformed.");
                    }

                    break;
            }
        }

        private void ValidateVia(ReadOnlySpan<char> value, int rawBase)
        {
            int offset = 0;
            while (offset <= value.Length)
            {
                ReadOnlySpan<char> rest = value[offset..];
                int comma = SipTextScanner.IndexOfTopLevelComma(rest);
                ReadOnlySpan<char> element = comma < 0 ? rest : rest[..comma];
                if (!SipTextScanner.TrimLws(element).IsEmpty)
                {
                    if (++viaCount > limits.MaxVia)
                    {
                        SetError(SipParseErrorKind.TooManyElements, 400, "The message has too many Via values.");
                        return;
                    }

                    if (!SipViaSyntax.TryScan(element, limits.MaxParametersPerValue, null, out SipViaRanges via, out bool tooMany))
                    {
                        SetError(
                            tooMany ? SipParseErrorKind.TooManyElements : SipParseErrorKind.InvalidHeaderValue,
                            400,
                            tooMany ? "A Via value has too many parameters." : "Via is malformed.");
                        return;
                    }

                    if (viaCount == 1 && rawBase >= 0)
                    {
                        int elementBase = rawBase + offset;
                        info.TopViaBranch = via.Branch.Offset(elementBase);
                        info.TopViaHost = via.Host.Offset(elementBase);
                        info.TopViaPort = via.Port;
                        info.TopViaTransport = via.Transport.Offset(elementBase);
                    }

                    if (viaCount == 1 && isRequest && via.Branch.IsPresent)
                    {
                        ReadOnlySpan<char> branch = via.Branch.Slice(element);
                        if (SipTextScanner.EqualsIgnoreCase(branch, SipVia.MagicCookie))
                        {
                            SetError(SipParseErrorKind.InvalidBranch, 400, "The branch is only the magic cookie.");
                        }
                    }
                }

                if (comma < 0)
                {
                    return;
                }

                offset += comma + 1;
            }
        }

        private void ValidateMessage(ReadOnlySpan<byte> data)
        {
            if (viaCount == 0)
            {
                SetError(SipParseErrorKind.MissingHeader, 400, "Via is missing.");
                return;
            }

            if (fromCount == 0 || toCount == 0 || callIdCount == 0 || cseqCount == 0)
            {
                string missing = fromCount == 0 ? "From" : toCount == 0 ? "To" : callIdCount == 0 ? "Call-ID" : "CSeq";
                SetError(SipParseErrorKind.MissingHeader, 400, missing + " is missing.");
                return;
            }

            // The CSeq method equals the request method (RFC 3261 section 8.1.1.5). With an unknown method the request
            // is answered 501, which RFC 4475 section 3.1.2.18 prefers to 400.
            if (isRequest && info.CSeq.Method != method)
            {
                SetError(SipParseErrorKind.CSeqMethodMismatch, method.IsKnown ? 400 : 501, "The CSeq method does not match the request method.");
            }
        }

        private readonly SipParseResult Build(int start, int bodyStart, int bodyEnd, int consumed)
        {
            info.Raw = memory[start..bodyEnd];
            var headerEntries = new SipHeaders.Entry[entryCount];
            entries.AsSpan(0, entryCount).CopyTo(headerEntries);

            // Offsets recorded against the whole buffer are rebased onto Raw.
            Rebase(headerEntries, start);
            RebaseInfo(info, start);
            var headers = new SipHeaders(info.Raw, headerEntries, entryCount);
            ReadOnlyMemory<byte> body = memory[bodyStart..bodyEnd];
            SipMessage message;
            if (isRequest)
            {
                message = new SipRequest(method, headers, body, info, transport);
            }
            else
            {
                message = new SipResponse(statusCode, ReasonPhrase(), headers, body, info, transport);
            }

            return new SipParseResult(SipParseStatus.Success, message, null, consumed);
        }

        private readonly string ReasonPhrase()
        {
            ReadOnlySpan<byte> bytes = reason.Slice(memory.Span);
            string standard = SipStatusCodes.GetReasonPhrase(statusCode);
            if (bytes.Length == standard.Length)
            {
                bool same = true;
                for (int i = 0; i < bytes.Length && same; i++)
                {
                    same = bytes[i] == standard[i];
                }

                if (same)
                {
                    return standard;
                }
            }

            return bytes.IsEmpty ? string.Empty : Encoding.UTF8.GetString(bytes);
        }

        private SipParseResult Finish(ReadOnlySpan<byte> data, int start, int end, int consumed)
        {
            // Collect what a stateless response copies (RFC 3261 section 8.2.6.2).
            var vias = new List<string>();
            string? from = null, to = null, callId = null, cseq = null;
            for (int i = 0; i < entryCount; i++)
            {
                SipHeaders.Entry entry = entries![i];
                if (entry.Id is not (SipHeaderId.Via or SipHeaderId.From or SipHeaderId.To or SipHeaderId.CallId or SipHeaderId.CSeq))
                {
                    continue;
                }

                string value = DecodeValue(data, entry);
                switch (entry.Id)
                {
                    case SipHeaderId.Via:
                        vias.Add(value);
                        break;
                    case SipHeaderId.From:
                        from ??= value;
                        break;
                    case SipHeaderId.To:
                        to ??= value;
                        break;
                    case SipHeaderId.CallId:
                        callId ??= value;
                        break;
                    default:
                        cseq ??= value;
                        break;
                }
            }

            var error = new SipParseError(
                errorKind,
                isRequest ? errorStatus : 0,
                errorDetail ?? "The message is malformed.",
                isRequest,
                method,
                closesConnection,
                vias.ToArray(),
                from,
                to,
                callId,
                cseq);
            return new SipParseResult(SipParseStatus.Error, null, error, closesConnection ? 0 : consumed);
        }

        private SipParseResult Fail(SipParseErrorKind kind, int status, string detail)
        {
            SetError(kind, status, detail);
            return Finish(memory.Span, 0, 0, Datagram ? memory.Length : 0);
        }

        private void SetError(SipParseErrorKind kind, int status, string detail)
        {
            if (HasError)
            {
                return;
            }

            errorKind = kind;
            errorStatus = status;
            errorDetail = detail;
        }

        private static string DecodeValue(ReadOnlySpan<byte> data, SipHeaders.Entry entry)
        {
            ReadOnlySpan<byte> bytes = data.Slice(entry.ValueStart, entry.ValueLength);
            string value = Encoding.UTF8.GetString(bytes);
            return entry.Folded ? string.Join(' ', value.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim(' ', '\t'))) : value;
        }

        private static void Rebase(SipHeaders.Entry[] headerEntries, int start)
        {
            if (start == 0)
            {
                return;
            }

            for (int i = 0; i < headerEntries.Length; i++)
            {
                headerEntries[i].NameStart -= start;
                headerEntries[i].ValueStart -= start;
            }
        }

        private static void RebaseInfo(SipMessage.ReceivedInfo received, int start)
        {
            if (start == 0)
            {
                return;
            }

            received.RequestUri = received.RequestUri.Offset(-start);
            received.CallId = received.CallId.Offset(-start);
            received.FromTag = received.FromTag.Offset(-start);
            received.ToTag = received.ToTag.Offset(-start);
            received.TopViaBranch = received.TopViaBranch.Offset(-start);
            received.TopViaHost = received.TopViaHost.Offset(-start);
            received.TopViaTransport = received.TopViaTransport.Offset(-start);
        }

        /// <summary>Copies a value as Latin-1 chars, turning each line break and the whitespace after it into one SP.</summary>
        private static int Unfold(ReadOnlySpan<byte> bytes, char[] destination)
        {
            int written = 0;
            for (int i = 0; i < bytes.Length; i++)
            {
                byte b = bytes[i];
                if (b is (byte)'\r' or (byte)'\n')
                {
                    while (i + 1 < bytes.Length && bytes[i + 1] is (byte)'\r' or (byte)'\n' or (byte)' ' or (byte)'\t')
                    {
                        i++;
                    }

                    destination[written++] = ' ';
                    continue;
                }

                destination[written++] = (char)b;
            }

            return written;
        }

        private static bool IsDigits(ReadOnlySpan<char> text)
        {
            if (text.IsEmpty)
            {
                return false;
            }

            foreach (char c in text)
            {
                if (!SipTextScanner.IsDigit(c))
                {
                    return false;
                }
            }

            return true;
        }
    }
}

/// <summary>The transaction-matching fields of a datagram, as offsets into it (see <see cref="SipMessageParser.TryPeek"/>).</summary>
internal struct SipMessagePeek
{
    public bool IsRequest;
    public SipTextRange Method;
    public int StatusCode;
    public SipTextRange TopViaBranch;
    public SipTextRange TopViaHost;
    public int TopViaPort;
    public uint CSeqNumber;
    public SipTextRange CSeqMethod;
    public SipTextRange CallId;
    public SipTextRange FromTag;
    public SipTextRange ToTag;
}

/// <summary>What <see cref="SipHeaderLineReader.Next"/> found.</summary>
internal enum SipHeaderLineStatus
{
    Header,
    End,
    Incomplete,
    Malformed
}

/// <summary>One logical header line (continuation lines included) as offsets into the message bytes.</summary>
internal struct SipHeaderLine
{
    public int NameStart;
    public int NameLength;
    public int ValueStart;
    public int ValueLength;
    public bool Folded;
    public int RawLength;
}

/// <summary>
/// Iterates header lines over bytes. Lines end with CRLF or a bare LF (RFC 5118's archive and some peers use LF only;
/// pjsip accepts both, <c>pjlib-util/scanner.c</c>); a line starting with SP or HTAB continues the previous one (RFC 3261
/// section 7.3.1). In datagram mode the end of the datagram also ends the head when the blank line is missing.
/// </summary>
internal ref struct SipHeaderLineReader
{
    private readonly ReadOnlySpan<byte> data;
    private readonly bool datagram;
    private int position;

    public SipHeaderLineReader(ReadOnlySpan<byte> data, int start, bool datagram)
    {
        this.data = data;
        this.datagram = datagram;
        position = Math.Min(start, data.Length);
        BodyStart = -1;
    }

    /// <summary>Gets the offset of the first body byte once <see cref="SipHeaderLineStatus.End"/> was returned.</summary>
    public int BodyStart { get; private set; }

    /// <summary>Gets the offset of the next line.</summary>
    public readonly int Position => position;

    public SipHeaderLineStatus Next(out SipHeaderLine line)
    {
        line = default;
        if (position >= data.Length)
        {
            if (datagram)
            {
                BodyStart = data.Length;
                return SipHeaderLineStatus.End;
            }

            return SipHeaderLineStatus.Incomplete;
        }

        byte first = data[position];
        if (first == (byte)'\n')
        {
            BodyStart = position + 1;
            return SipHeaderLineStatus.End;
        }

        if (first == (byte)'\r')
        {
            if (position + 1 >= data.Length)
            {
                if (datagram)
                {
                    BodyStart = data.Length;
                    return SipHeaderLineStatus.End;
                }

                return SipHeaderLineStatus.Incomplete;
            }

            if (data[position + 1] == (byte)'\n')
            {
                BodyStart = position + 2;
                return SipHeaderLineStatus.End;
            }

            return SipHeaderLineStatus.Malformed;
        }

        if (first is (byte)' ' or (byte)'\t')
        {
            return SipHeaderLineStatus.Malformed;
        }

        int search = position;
        bool folded = false;
        int lineEnd;
        int next;
        while (true)
        {
            int lf = data[search..].IndexOf((byte)'\n');
            if (lf < 0)
            {
                if (!datagram)
                {
                    return SipHeaderLineStatus.Incomplete;
                }

                lineEnd = data.Length;
                next = data.Length;
                break;
            }

            int lfPosition = search + lf;
            if (lfPosition + 1 >= data.Length && !datagram)
            {
                return SipHeaderLineStatus.Incomplete;
            }

            if (lfPosition + 1 < data.Length && data[lfPosition + 1] is (byte)' ' or (byte)'\t')
            {
                folded = true;
                search = lfPosition + 1;
                continue;
            }

            lineEnd = lfPosition;
            next = lfPosition + 1;
            break;
        }

        if (lineEnd > position && data[lineEnd - 1] == (byte)'\r')
        {
            lineEnd--;
        }

        ReadOnlySpan<byte> raw = data[position..lineEnd];

        // A CR is only allowed as part of a line break; a bare CR would let a value smuggle a line into a message that
        // copies it (RFC 3261 section 7.3.1).
        for (int i = raw.IndexOf((byte)'\r'); i >= 0 && i < raw.Length; i++)
        {
            if (raw[i] == (byte)'\r' && (i + 1 >= raw.Length || raw[i + 1] != (byte)'\n'))
            {
                return SipHeaderLineStatus.Malformed;
            }
        }

        int colon = raw.IndexOf((byte)':');
        if (colon <= 0)
        {
            return SipHeaderLineStatus.Malformed;
        }

        int nameEnd = colon;
        while (nameEnd > 0 && raw[nameEnd - 1] is (byte)' ' or (byte)'\t')
        {
            nameEnd--;
        }

        for (int i = 0; i < nameEnd; i++)
        {
            if (!SipTextScanner.IsTokenChar((char)raw[i]))
            {
                return SipHeaderLineStatus.Malformed;
            }
        }

        if (nameEnd == 0)
        {
            return SipHeaderLineStatus.Malformed;
        }

        int valueStart = colon + 1;
        int valueEnd = raw.Length;
        while (valueStart < valueEnd && raw[valueStart] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
        {
            valueStart++;
        }

        while (valueEnd > valueStart && raw[valueEnd - 1] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
        {
            valueEnd--;
        }

        if (folded)
        {
            folded = raw[valueStart..valueEnd].IndexOfAny((byte)'\r', (byte)'\n') >= 0;
        }

        line = new SipHeaderLine
        {
            NameStart = position,
            NameLength = nameEnd,
            ValueStart = position + valueStart,
            ValueLength = valueEnd - valueStart,
            Folded = folded,
            RawLength = lineEnd - position
        };
        position = next;
        return SipHeaderLineStatus.Header;
    }
}

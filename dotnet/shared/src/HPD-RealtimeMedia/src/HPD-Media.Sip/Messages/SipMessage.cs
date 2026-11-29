#nullable enable

using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Text;

namespace HPD.Media.Sip;

/// <summary>Where a received message came from, or how a message was sent.</summary>
/// <param name="Protocol">The transport.</param>
/// <param name="LocalEndPoint">The local address and port of the listener or connection.</param>
/// <param name="RemoteEndPoint">The peer's address and port as seen on the socket.</param>
/// <param name="ConnectionId">The stream connection's identifier (TCP, TLS), or null for UDP.</param>
public sealed record SipTransportInfo(
    SipTransportProtocol Protocol,
    IPEndPoint LocalEndPoint,
    IPEndPoint RemoteEndPoint,
    string? ConnectionId = null)
{
    /// <summary>Gets whether the transport is reliable (TCP or TLS), so transactions do not retransmit (RFC 3261 section 17).</summary>
    public bool IsReliable => Protocol != SipTransportProtocol.Udp;

    /// <summary>Gets whether the transport is TLS.</summary>
    public bool IsSecure => Protocol == SipTransportProtocol.Tls;
}

/// <summary>A message body: its content type and bytes. The SIP core treats bodies as opaque.</summary>
/// <param name="ContentType">The Content-Type value, such as <c>application/sdp</c>.</param>
/// <param name="Content">The body bytes.</param>
public sealed record SipBody(string ContentType, ReadOnlyMemory<byte> Content)
{
    /// <summary>Gets the Content-Disposition value, or null.</summary>
    public string? ContentDisposition { get; init; }

    /// <summary>Creates an <c>application/sdp</c> body from UTF-8 text.</summary>
    public static SipBody Sdp(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return new SipBody("application/sdp", Encoding.UTF8.GetBytes(text));
    }

    /// <summary>Decodes the body as UTF-8 text.</summary>
    public string GetText() => Encoding.UTF8.GetString(Content.Span);
}

/// <summary>
/// A SIP request or response (RFC 3261 section 7). Received messages keep their bytes, are validated when parsed (the
/// mandatory headers eagerly, the others when first read), and cannot change; messages built by the application are
/// mutable through <see cref="Headers"/>, <see cref="Body"/>, and <see cref="SetBody"/>.
/// </summary>
public abstract class SipMessage
{
    private ReadOnlyMemory<byte> body;
    private readonly ReceivedInfo? received;

    private protected SipMessage(SipHeaders headers, ReadOnlyMemory<byte> body, ReceivedInfo? received, SipTransportInfo? transport)
    {
        Headers = headers;
        this.body = body;
        this.received = received;
        Transport = transport;
    }

    /// <summary>Gets the header lines.</summary>
    public SipHeaders Headers { get; }

    /// <summary>Gets or sets the body bytes. The Content-Length written on the wire is always computed from this.</summary>
    /// <exception cref="InvalidOperationException">Setting the body of a received message.</exception>
    public ReadOnlyMemory<byte> Body
    {
        get => body;
        set
        {
            ThrowIfReceived();
            body = value;
        }
    }

    /// <summary>Gets whether the message was parsed from the network (and is therefore immutable).</summary>
    public bool IsReceived => received is not null;

    /// <summary>Gets the received bytes, from the start line through the body; empty for built messages.</summary>
    public ReadOnlyMemory<byte> Raw => received?.Raw ?? default;

    /// <summary>Gets where a received message came from, or null for built messages.</summary>
    public SipTransportInfo? Transport { get; }

    /// <summary>Gets whether this is a request.</summary>
    public abstract bool IsRequest { get; }

    /// <summary>Gets every Via value, top first; empty when there is none.</summary>
    /// <exception cref="FormatException">A Via value of a built message is malformed.</exception>
    public IReadOnlyList<SipVia> Via => GetList(SipHeaderFields.Via);

    /// <summary>Gets the top Via, or null when there is none.</summary>
    public SipVia? TopVia => Via is { Count: > 0 } via ? via[0] : null;

    /// <summary>Gets From.</summary>
    /// <exception cref="InvalidOperationException">A built message has no valid From.</exception>
    public SipNameAddress From => GetRequired(SipHeaderFields.From);

    /// <summary>Gets To.</summary>
    /// <exception cref="InvalidOperationException">A built message has no valid To.</exception>
    public SipNameAddress To => GetRequired(SipHeaderFields.To);

    /// <summary>Gets Call-ID.</summary>
    /// <exception cref="InvalidOperationException">A built message has no valid Call-ID.</exception>
    public string CallId => GetRequired(SipHeaderFields.CallId);

    /// <summary>Gets CSeq.</summary>
    /// <exception cref="InvalidOperationException">A built message has no valid CSeq.</exception>
    public SipCSeq CSeq => received is not null ? received.CSeq : GetRequiredStruct(SipHeaderFields.CSeq);

    /// <summary>Gets Content-Type, or null when absent.</summary>
    public SipMediaType? ContentType => Headers.TryGet(SipHeaderFields.ContentType, out SipMediaType? value) ? value : null;

    /// <summary>Gets every Contact value; empty when absent.</summary>
    /// <exception cref="FormatException">A Contact value is malformed; <see cref="SipHeaders.TryGet{T}"/> tests without throwing.</exception>
    public IReadOnlyList<SipContact> Contact => GetList(SipHeaderFields.Contact);

    /// <summary>Gets every Route value; empty when absent.</summary>
    /// <exception cref="FormatException">A Route value is malformed.</exception>
    public IReadOnlyList<SipNameAddress> Route => GetList(SipHeaderFields.Route);

    /// <summary>Gets every Record-Route value; empty when absent.</summary>
    /// <exception cref="FormatException">A Record-Route value is malformed.</exception>
    public IReadOnlyList<SipNameAddress> RecordRoute => GetList(SipHeaderFields.RecordRoute);

    internal ReceivedInfo? Received => received;

    /// <summary>Gets the body with its Content-Type and Content-Disposition, or null when the body is empty.</summary>
    public SipBody? GetBody()
    {
        if (body.IsEmpty)
        {
            return null;
        }

        return new SipBody(Headers.Get(SipHeaderNames.ContentType) ?? string.Empty, body)
        {
            ContentDisposition = Headers.Get(SipHeaderNames.ContentDisposition)
        };
    }

    /// <summary>Sets the body and its Content-Type (and Content-Disposition when given); null removes all three.</summary>
    /// <exception cref="InvalidOperationException">The message is received.</exception>
    public void SetBody(SipBody? value)
    {
        ThrowIfReceived();
        if (value is null)
        {
            body = default;
            Headers.Remove(SipHeaderNames.ContentType);
            Headers.Remove(SipHeaderNames.ContentDisposition);
            return;
        }

        body = value.Content;
        Headers.Set(SipHeaderNames.ContentType, value.ContentType);
        if (value.ContentDisposition is null)
        {
            Headers.Remove(SipHeaderNames.ContentDisposition);
        }
        else
        {
            Headers.Set(SipHeaderNames.ContentDisposition, value.ContentDisposition);
        }
    }

    /// <summary>Returns a writable deep copy (headers, body, and start line).</summary>
    public abstract SipMessage Clone();

    /// <summary>Writes the message and returns the text; for diagnostics and tests.</summary>
    public override string ToString() => Encoding.UTF8.GetString(SipMessageWriter.ToArray(this));

    private protected void ThrowIfReceived()
    {
        if (received is not null)
        {
            throw new InvalidOperationException("A received message cannot change; use Clone() for a writable copy.");
        }
    }

    private protected ReadOnlyMemory<byte> CopyBody() => body.IsEmpty ? default : body.ToArray();

    private IReadOnlyList<T> GetList<T>(SipHeaderField<IReadOnlyList<T>> field)
    {
        if (Headers.TryGet(field, out IReadOnlyList<T>? value))
        {
            return value;
        }

        return Headers.Contains(field.Name)
            ? throw new FormatException($"The {field.Name} header is malformed.")
            : Array.Empty<T>();
    }

    private T GetRequired<T>(SipHeaderField<T> field)
        where T : class =>
        Headers.TryGet(field, out T? value)
            ? value
            : throw new InvalidOperationException($"The message has no valid {field.Name} header.");

    private T GetRequiredStruct<T>(SipHeaderField<T> field)
        where T : struct =>
        Headers.TryGet(field, out T value)
            ? value
            : throw new InvalidOperationException($"The message has no valid {field.Name} header.");

    /// <summary>
    /// What the parser recorded about a received message: its bytes and the offsets of the transaction and dialog keys,
    /// so the transaction layer can match without materializing strings.
    /// </summary>
    internal sealed class ReceivedInfo
    {
        public ReadOnlyMemory<byte> Raw;
        public SipCSeq CSeq;
        public int MaxForwards = -1;
        public int ContentLength = -1;
        public SipTextRange RequestUri = SipTextRange.None;
        public SipTextRange CallId = SipTextRange.None;
        public SipTextRange FromTag = SipTextRange.None;
        public SipTextRange ToTag = SipTextRange.None;
        public SipTextRange TopViaBranch = SipTextRange.None;
        public SipTextRange TopViaHost = SipTextRange.None;
        public int TopViaPort = -1;
        public SipTextRange TopViaTransport = SipTextRange.None;
    }
}

/// <summary>A SIP request (RFC 3261 section 7.1).</summary>
public sealed class SipRequest : SipMessage
{
    private SipUri? requestUri;

    /// <summary>Creates a request with no headers.</summary>
    public SipRequest(SipMethod method, SipUri requestUri)
        : base(new SipHeaders(), default, null, null)
    {
        if (method.IsDefault)
        {
            throw new ArgumentException("A method is required.", nameof(method));
        }

        ArgumentNullException.ThrowIfNull(requestUri);
        Method = method;
        this.requestUri = requestUri;
    }

    internal SipRequest(SipMethod method, SipHeaders headers, ReadOnlyMemory<byte> body, ReceivedInfo received, SipTransportInfo? transport)
        : base(headers, body, received, transport)
    {
        Method = method;
    }

    /// <inheritdoc />
    public override bool IsRequest => true;

    /// <summary>Gets the method.</summary>
    public SipMethod Method { get; }

    /// <summary>Gets or sets the Request-URI.</summary>
    /// <exception cref="InvalidOperationException">Setting the Request-URI of a received request.</exception>
    public SipUri RequestUri
    {
        get => requestUri ?? MaterializeRequestUri();
        set
        {
            ThrowIfReceived();
            ArgumentNullException.ThrowIfNull(value);
            requestUri = value;
        }
    }

    /// <summary>Gets Max-Forwards, or null when absent (RFC 2543 peers omit it, RFC 4475 section 3.4.1).</summary>
    public int? MaxForwards
    {
        get
        {
            if (Received is { } info)
            {
                return info.MaxForwards >= 0 ? info.MaxForwards : null;
            }

            return Headers.TryGet(SipHeaderFields.MaxForwards, out int value) ? value : null;
        }
    }

    /// <summary>
    /// Creates a request with the headers RFC 3261 section 8.1.1 requires apart from Via and Contact: From, To, Call-ID,
    /// CSeq, and Max-Forwards 70.
    /// </summary>
    public static SipRequest Create(SipMethod method, SipUri requestUri, SipNameAddress from, SipNameAddress to, string callId, SipCSeq cseq)
    {
        ArgumentNullException.ThrowIfNull(from);
        ArgumentNullException.ThrowIfNull(to);
        ArgumentException.ThrowIfNullOrEmpty(callId);
        if (!SipCallIdSyntax.IsValid(callId))
        {
            throw new ArgumentException($"'{callId}' is not a valid Call-ID.", nameof(callId));
        }

        if (cseq.Method != method)
        {
            throw new ArgumentException("The CSeq method must equal the request method.", nameof(cseq));
        }

        var request = new SipRequest(method, requestUri);
        request.Headers.Add(SipHeaderNames.MaxForwards, "70");
        request.Headers.Add(SipHeaderNames.From, from.ToString());
        request.Headers.Add(SipHeaderNames.To, to.ToString());
        request.Headers.Add(SipHeaderNames.CallId, callId);
        request.Headers.Add(SipHeaderNames.CSeq, cseq.ToString());
        return request;
    }

    /// <summary>Returns a writable deep copy (headers, body, Request-URI).</summary>
    public override SipRequest Clone()
    {
        var copy = new SipRequest(Method, RequestUri);
        for (int i = 0; i < Headers.Count; i++)
        {
            copy.Headers.Add(Headers.GetName(i), Headers.GetValue(i));
        }

        copy.Body = CopyBody();
        return copy;
    }

    private SipUri MaterializeRequestUri()
    {
        ReceivedInfo info = Received!;
        string text = Encoding.UTF8.GetString(info.RequestUri.Slice(info.Raw.Span));
        if (!SipUriSyntax.TryScan(text, int.MaxValue, out SipUriRanges ranges, out _) ||
            SipUri.FromRanges(text, ranges, text) is not { } uri)
        {
            throw new InvalidOperationException("The received Request-URI cannot be materialized.");
        }

        Interlocked.CompareExchange(ref requestUri, uri, null);
        return requestUri;
    }
}

/// <summary>A SIP response (RFC 3261 section 7.2).</summary>
public sealed class SipResponse : SipMessage
{
    private string reasonPhrase;

    /// <summary>Creates a response with no headers.</summary>
    /// <param name="statusCode">The status code, 100-699.</param>
    /// <param name="reasonPhrase">The reason phrase; null uses the RFC phrase for the code.</param>
    public SipResponse(int statusCode, string? reasonPhrase = null)
        : base(new SipHeaders(), default, null, null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(statusCode, 100);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(statusCode, 699);
        StatusCode = statusCode;
        this.reasonPhrase = ValidateReason(reasonPhrase ?? SipStatusCodes.GetReasonPhrase(statusCode));
    }

    internal SipResponse(int statusCode, string reasonPhrase, SipHeaders headers, ReadOnlyMemory<byte> body, ReceivedInfo received, SipTransportInfo? transport)
        : base(headers, body, received, transport)
    {
        StatusCode = statusCode;
        this.reasonPhrase = reasonPhrase;
    }

    /// <inheritdoc />
    public override bool IsRequest => false;

    /// <summary>Gets the status code.</summary>
    public int StatusCode { get; }

    /// <summary>Gets or sets the reason phrase (any UTF-8 text, possibly empty, RFC 4475 sections 3.1.1.12-13).</summary>
    /// <exception cref="InvalidOperationException">Setting the phrase of a received response.</exception>
    public string ReasonPhrase
    {
        get => reasonPhrase;
        set
        {
            ThrowIfReceived();
            reasonPhrase = ValidateReason(value);
        }
    }

    /// <summary>Gets whether the status is 1xx.</summary>
    public bool IsProvisional => StatusCode < 200;

    /// <summary>Gets whether the status is 2xx.</summary>
    public bool IsSuccess => StatusCode is >= 200 and < 300;

    /// <summary>Gets whether the status is final (200-699).</summary>
    public bool IsFinal => StatusCode >= 200;

    /// <summary>
    /// Creates a response to <paramref name="request"/> (RFC 3261 section 8.2.6.2): every Via in order, From, To, Call-ID,
    /// and CSeq are copied. The To tag is added by the layer that owns the dialog.
    /// </summary>
    public static SipResponse Create(SipRequest request, int statusCode, string? reasonPhrase = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        var response = new SipResponse(statusCode, reasonPhrase);
        SipHeaders source = request.Headers;
        for (int i = 0; i < source.Count; i++)
        {
            if (source.GetId(i) == SipHeaderId.Via)
            {
                response.Headers.Add(SipHeaderNames.Via, source.GetValue(i));
            }
        }

        CopyFirst(source, response.Headers, SipHeaderId.From, SipHeaderNames.From);
        CopyFirst(source, response.Headers, SipHeaderId.To, SipHeaderNames.To);
        CopyFirst(source, response.Headers, SipHeaderId.CallId, SipHeaderNames.CallId);
        CopyFirst(source, response.Headers, SipHeaderId.CSeq, SipHeaderNames.CSeq);
        return response;
    }

    /// <summary>Returns a writable deep copy.</summary>
    public override SipResponse Clone()
    {
        var copy = new SipResponse(StatusCode, ReasonPhrase);
        for (int i = 0; i < Headers.Count; i++)
        {
            copy.Headers.Add(Headers.GetName(i), Headers.GetValue(i));
        }

        copy.Body = CopyBody();
        return copy;
    }

    internal static void CopyFirst(SipHeaders source, SipHeaders target, SipHeaderId id, string name)
    {
        int index = source.IndexOf(id, name, 0);
        if (index >= 0)
        {
            target.Add(name, source.GetValue(index));
        }
    }

    [return: NotNull]
    private static string ValidateReason(string? reason)
    {
        ArgumentNullException.ThrowIfNull(reason);
        if (reason.AsSpan().IndexOfAny('\r', '\n') >= 0)
        {
            throw new ArgumentException("The reason phrase must not contain CR or LF.", nameof(reason));
        }

        return reason;
    }
}

#nullable enable

using System.Globalization;
using System.Text;

namespace HPD.Media.Sip;

/// <summary>
/// Builds the lookup keys of the transaction layer as text, so a received message is matched by composing its key into a
/// stack buffer and looking it up through a span-keyed alternate lookup, without allocating.
/// </summary>
/// <remarks>
/// <para>
/// Keys (fields separated by LF, which no header value contains):
/// </para>
/// <list type="bullet">
/// <item><description>
/// Server, RFC 3261 (section 17.2.3): branch, sent-by host and port, and the CSeq method with ACK mapped to INVITE. The
/// branch and host are compared ASCII case-insensitively (pjsip lowers the whole key, <c>pj/sip_transaction.c:609, 1691</c>).
/// Sent-by stays in the key (libre <c>re/sip/strans.c:68-122</c>; sipgo <c>sg/sip/transaction.go:343-362</c>); pjsip omits
/// it (<c>pj/sip_transaction.c:367-398</c>), so two clients that pick the same branch collide there.
/// </description></item>
/// <item><description>
/// Server, RFC 2543 fallback (section 17.2.3): Request-URI as written, From tag, Call-ID, CSeq number, top Via
/// sent-by, and the CSeq method with ACK mapped to INVITE. The To tag is checked separately (the ACK carries the tag of our
/// final response; <c>pj/sip_transaction.c:277-363</c> leaves out the Request-URI and To tag despite its comment).
/// </description></item>
/// <item><description>Client (section 17.1.3): branch and CSeq method (libre <c>re/sip/ctrans.c:125-137</c>).</description></item>
/// <item><description>Merged requests (section 8.2.2.2): Call-ID, From tag, CSeq number and method.</description></item>
/// <item><description>
/// INVITE dialog index: Call-ID, From tag, To tag of our final response, CSeq number. It finds the INVITE server
/// transaction of an ACK sent with a new branch (Cisco phones after a non-2xx; every ACK for a 2xx).
/// </description></item>
/// </list>
/// </remarks>
internal static class SipTransactionKey
{
    /// <summary>The length of the stack buffer callers compose keys into; longer keys fall back to a heap string.</summary>
    public const int StackLength = 512;

    private const char Separator = '\n';

    /// <summary>Gets whether <paramref name="branch"/> starts with the magic cookie (case-insensitive) and has more after it (RFC 3261 section 17.2.3).</summary>
    public static bool IsRfc3261Branch(ReadOnlySpan<char> branch) =>
        branch.Length > SipVia.MagicCookie.Length && branch.StartsWith(SipVia.MagicCookie, StringComparison.OrdinalIgnoreCase);

    /// <summary>Gets whether <paramref name="branch"/> starts with the magic cookie (case-insensitive) and has more after it.</summary>
    public static bool IsRfc3261Branch(ReadOnlySpan<byte> branch)
    {
        if (branch.Length <= 7)
        {
            return false;
        }

        ReadOnlySpan<byte> cookie = "z9hg4bk"u8;
        for (int i = 0; i < cookie.Length; i++)
        {
            if ((branch[i] | 0x20) != cookie[i])
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Maps the CSeq method of a server key: ACK matches the INVITE transaction (RFC 3261 section 17.2.3).</summary>
    public static SipMethod ServerMethod(SipMethod method) => method == SipMethod.Ack ? SipMethod.Invite : method;

    /// <summary>Composes an RFC 3261 server key from text.</summary>
    public static int Server(Span<char> destination, ReadOnlySpan<char> branch, ReadOnlySpan<char> host, int port, ReadOnlySpan<char> method)
    {
        var writer = new Writer(destination);
        writer.AppendLower(branch);
        writer.Append(Separator);
        writer.AppendLower(host);
        writer.Append(':');
        writer.AppendPort(port);
        writer.Append(Separator);
        writer.Append(method);
        return writer.Length;
    }

    /// <summary>Composes an RFC 3261 server key from received bytes (method already mapped).</summary>
    public static int Server(Span<char> destination, ReadOnlySpan<byte> branch, ReadOnlySpan<byte> host, int port, ReadOnlySpan<char> method)
    {
        var writer = new Writer(destination);
        writer.AppendLower(branch);
        writer.Append(Separator);
        writer.AppendLower(host);
        writer.Append(':');
        writer.AppendPort(port);
        writer.Append(Separator);
        writer.Append(method);
        return writer.Length;
    }

    /// <summary>Composes an RFC 2543 server key.</summary>
    public static int Server2543(
        Span<char> destination,
        ReadOnlySpan<char> requestUri,
        ReadOnlySpan<char> fromTag,
        ReadOnlySpan<char> callId,
        uint cseq,
        ReadOnlySpan<char> viaHost,
        int viaPort,
        ReadOnlySpan<char> method)
    {
        var writer = new Writer(destination);
        writer.Append(requestUri);
        writer.Append(Separator);
        writer.Append(fromTag);
        writer.Append(Separator);
        writer.Append(callId);
        writer.Append(Separator);
        writer.AppendNumber(cseq);
        writer.Append(Separator);
        writer.AppendLower(viaHost);
        writer.Append(':');
        writer.AppendPort(viaPort);
        writer.Append(Separator);
        writer.Append(method);
        return writer.Length;
    }

    /// <summary>Composes a client key from text.</summary>
    public static int Client(Span<char> destination, ReadOnlySpan<char> branch, ReadOnlySpan<char> method)
    {
        var writer = new Writer(destination);
        writer.AppendLower(branch);
        writer.Append(Separator);
        writer.Append(method);
        return writer.Length;
    }

    /// <summary>Composes a client key from received bytes.</summary>
    public static int Client(Span<char> destination, ReadOnlySpan<byte> branch, ReadOnlySpan<byte> method)
    {
        var writer = new Writer(destination);
        writer.AppendLower(branch);
        writer.Append(Separator);
        writer.Append(method);
        return writer.Length;
    }

    /// <summary>Composes a merged-request key.</summary>
    public static int Merge(Span<char> destination, ReadOnlySpan<char> callId, ReadOnlySpan<char> fromTag, uint cseq, ReadOnlySpan<char> method)
    {
        var writer = new Writer(destination);
        writer.Append(callId);
        writer.Append(Separator);
        writer.Append(fromTag);
        writer.Append(Separator);
        writer.AppendNumber(cseq);
        writer.Append(Separator);
        writer.Append(method);
        return writer.Length;
    }

    /// <summary>Composes an INVITE dialog index key.</summary>
    public static int Dialog(Span<char> destination, ReadOnlySpan<char> callId, ReadOnlySpan<char> fromTag, ReadOnlySpan<char> toTag, uint cseq)
    {
        var writer = new Writer(destination);
        writer.Append(callId);
        writer.Append(Separator);
        writer.Append(fromTag);
        writer.Append(Separator);
        writer.Append(toTag);
        writer.Append(Separator);
        writer.AppendNumber(cseq);
        return writer.Length;
    }

    /// <summary>
    /// Composes a key with <paramref name="compose"/> into a stack buffer, or into a heap buffer when it does not fit, and
    /// returns it as a string (for inserting into a table).
    /// </summary>
    public static string ToKeyString(SpanComposer compose)
    {
        Span<char> buffer = stackalloc char[StackLength];
        int length = compose(buffer);
        if (length >= 0)
        {
            return new string(buffer[..length]);
        }

        char[] heap = new char[-length];
        int written = compose(heap);
        return new string(heap, 0, written);
    }

    /// <summary>
    /// Writes a key into a span. Returns the length written, or the negated required length when the span is too short
    /// (nothing usable is written then).
    /// </summary>
    public delegate int SpanComposer(Span<char> destination);

    /// <summary>
    /// Appends key fields to a span. When the span is too short the writer keeps counting, so the caller learns the length to
    /// allocate; <see cref="Length"/> is then negative.
    /// </summary>
    private ref struct Writer
    {
        private readonly Span<char> destination;
        private int position;

        public Writer(Span<char> destination)
        {
            this.destination = destination;
            position = 0;
        }

        /// <summary>Gets the length written, or the negated required length when the destination was too short.</summary>
        public readonly int Length => position <= destination.Length ? position : -position;

        public void Append(char value)
        {
            if (position < destination.Length)
            {
                destination[position] = value;
            }

            position++;
        }

        public void Append(ReadOnlySpan<char> value)
        {
            if (position + value.Length <= destination.Length)
            {
                value.CopyTo(destination[position..]);
            }

            position += value.Length;
        }

        public void Append(ReadOnlySpan<byte> value)
        {
            if (position + value.Length <= destination.Length)
            {
                Span<char> target = destination.Slice(position, value.Length);
                for (int i = 0; i < value.Length; i++)
                {
                    target[i] = (char)value[i];
                }
            }

            position += value.Length;
        }

        public void AppendLower(ReadOnlySpan<char> value)
        {
            if (position + value.Length <= destination.Length)
            {
                Span<char> target = destination.Slice(position, value.Length);
                for (int i = 0; i < value.Length; i++)
                {
                    char c = value[i];
                    target[i] = c is >= 'A' and <= 'Z' ? (char)(c | 0x20) : c;
                }
            }

            position += value.Length;
        }

        public void AppendLower(ReadOnlySpan<byte> value)
        {
            if (position + value.Length <= destination.Length)
            {
                Span<char> target = destination.Slice(position, value.Length);
                for (int i = 0; i < value.Length; i++)
                {
                    byte b = value[i];
                    target[i] = b is >= (byte)'A' and <= (byte)'Z' ? (char)(b | 0x20) : (char)b;
                }
            }

            position += value.Length;
        }

        public void AppendPort(int port)
        {
            if (port >= 0)
            {
                AppendNumber((uint)port);
            }
        }

        public void AppendNumber(uint value)
        {
            int length = 1;
            for (uint rest = value / 10; rest > 0; rest /= 10)
            {
                length++;
            }

            if (position + length <= destination.Length)
            {
                value.TryFormat(destination.Slice(position, length), out _, default, CultureInfo.InvariantCulture);
            }

            position += length;
        }
    }
}

/// <summary>
/// The transaction-matching fields of a parsed message, read once (strings, since the slow path materializes the message
/// anyway).
/// </summary>
internal readonly struct SipMessageKeys
{
    private SipMessageKeys(string branch, string viaHost, int viaPort, string callId, string fromTag, string toTag, SipCSeq cseq, string requestUri)
    {
        Branch = branch;
        ViaHost = viaHost;
        ViaPort = viaPort;
        CallId = callId;
        FromTag = fromTag;
        ToTag = toTag;
        CSeq = cseq;
        RequestUri = requestUri;
    }

    /// <summary>Gets the top Via branch, or empty.</summary>
    public string Branch { get; }

    /// <summary>Gets the top Via sent-by host (IPv6 without brackets).</summary>
    public string ViaHost { get; }

    /// <summary>Gets the top Via sent-by port, or -1.</summary>
    public int ViaPort { get; }

    /// <summary>Gets the Call-ID.</summary>
    public string CallId { get; }

    /// <summary>Gets the From tag, or empty.</summary>
    public string FromTag { get; }

    /// <summary>Gets the To tag, or empty.</summary>
    public string ToTag { get; }

    /// <summary>Gets CSeq.</summary>
    public SipCSeq CSeq { get; }

    /// <summary>Gets the Request-URI as written (requests), or empty.</summary>
    public string RequestUri { get; }

    /// <summary>Gets whether the branch is an RFC 3261 branch.</summary>
    public bool HasRfc3261Branch => SipTransactionKey.IsRfc3261Branch(Branch);

    /// <summary>Reads the keys of a message whose mandatory headers parsed.</summary>
    public static bool TryRead(SipMessage message, out SipMessageKeys keys)
    {
        keys = default;
        try
        {
            SipVia? via = message.TopVia;
            if (via is null)
            {
                return false;
            }

            string requestUri = string.Empty;
            if (message is SipRequest request)
            {
                requestUri = request.Received is { } info && info.RequestUri.IsPresent
                    ? Encoding.UTF8.GetString(info.RequestUri.Slice(info.Raw.Span))
                    : request.RequestUri.ToString();
            }

            keys = new SipMessageKeys(
                via.Branch ?? string.Empty,
                via.Host,
                via.Port ?? -1,
                message.CallId,
                message.From.Tag ?? string.Empty,
                message.To.Tag ?? string.Empty,
                message.CSeq,
                requestUri);
            return true;
        }
        catch (Exception exception) when (exception is FormatException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>Gets the server key of the request (RFC 3261 branch, else the RFC 2543 fallback) for <paramref name="method"/>.</summary>
    public string ServerKey(SipMethod method)
    {
        SipMessageKeys self = this;
        string name = SipTransactionKey.ServerMethod(method).Name;
        return HasRfc3261Branch
            ? SipTransactionKey.ToKeyString(buffer => SipTransactionKey.Server(buffer, self.Branch, self.ViaHost, self.ViaPort, name))
            : SipTransactionKey.ToKeyString(buffer => SipTransactionKey.Server2543(buffer, self.RequestUri, self.FromTag, self.CallId, self.CSeq.Number, self.ViaHost, self.ViaPort, name));
    }

    /// <summary>Gets the client key of a response.</summary>
    public string ClientKey()
    {
        SipMessageKeys self = this;
        return SipTransactionKey.ToKeyString(buffer => SipTransactionKey.Client(buffer, self.Branch, self.CSeq.Method.Name));
    }

    /// <summary>Gets the merged-request key.</summary>
    public string MergeKey()
    {
        SipMessageKeys self = this;
        return SipTransactionKey.ToKeyString(buffer => SipTransactionKey.Merge(buffer, self.CallId, self.FromTag, self.CSeq.Number, self.CSeq.Method.Name));
    }

    /// <summary>Gets the INVITE dialog index key for an ACK (its own To tag).</summary>
    public string DialogKey()
    {
        SipMessageKeys self = this;
        return SipTransactionKey.ToKeyString(buffer => SipTransactionKey.Dialog(buffer, self.CallId, self.FromTag, self.ToTag, self.CSeq.Number));
    }
}

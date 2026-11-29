#nullable enable

using System.Buffers;
using System.Text;

namespace HPD.Media.Sip;

/// <summary>
/// What a message trace hides: the secrets in credential headers and the SDES keys in
/// SDP <c>a=crypto</c> lines. <see cref="Default"/> hides both; <see cref="None"/> is for local debugging only.
/// </summary>
/// <remarks>
/// <para>
/// Credentials: in <c>Authorization</c>, <c>Proxy-Authorization</c>, and <c>Authentication-Info</c> the digest
/// <c>response</c>, <c>cnonce</c>, <c>nonce</c>, <c>nextnonce</c>, and <c>rspauth</c> become <c>***</c>, while
/// <c>username</c>, <c>realm</c>, <c>uri</c>, <c>algorithm</c>, and the other parameters stay readable; a value of another
/// scheme (Basic, Bearer) is masked after its scheme name. Folded header lines are unfolded first.
/// </para>
/// <para>
/// SDES keys (RFC 4568 section 6.1): every <c>inline:</c> key parameter of an <c>a=crypto</c> line becomes
/// <c>inline:***</c>, its lifetime and MKI included, in a plain body and in every part of a multipart body. The crypto
/// suite and tag stay readable.
/// </para>
/// </remarks>
public sealed record SipRedaction
{
    /// <summary>The text written in place of a secret.</summary>
    public const string Mask = "***";

    /// <summary>Gets the default redaction: credentials and SDES keys hidden.</summary>
    public static SipRedaction Default { get; } = new();

    /// <summary>Gets a redaction that hides nothing; messages are traced exactly as sent and received.</summary>
    public static SipRedaction None { get; } = new() { Credentials = false, SdesKeys = false };

    /// <summary>Gets a value indicating whether the secrets of credential headers are masked.</summary>
    public bool Credentials { get; init; } = true;

    /// <summary>Gets a value indicating whether SDES key material in <c>a=crypto</c> lines is masked.</summary>
    public bool SdesKeys { get; init; } = true;

    /// <summary>
    /// Returns <paramref name="message"/> with the configured secrets masked. When nothing needs masking the same memory is
    /// returned without copying.
    /// </summary>
    /// <param name="message">The encoded SIP message: start line, headers, blank line, body.</param>
    public ReadOnlyMemory<byte> Apply(ReadOnlyMemory<byte> message)
    {
        if ((!Credentials && !SdesKeys) || message.IsEmpty)
        {
            return message;
        }

        ReadOnlySpan<byte> span = message.Span;
        bool credentials = Credentials && ContainsCredentialHeader(span);
        bool keys = SdesKeys && span.IndexOf("a=crypto:"u8) >= 0;
        if (!credentials && !keys)
        {
            return message;
        }

        return Redact(span, credentials, keys);
    }

    /// <summary>Returns <paramref name="message"/> (SIP text) with the configured secrets masked.</summary>
    /// <param name="message">The SIP message as text.</param>
    public string Apply(string message)
    {
        ArgumentNullException.ThrowIfNull(message);
        byte[] bytes = Encoding.UTF8.GetBytes(message);
        ReadOnlyMemory<byte> redacted = Apply(bytes);
        return redacted.Span.SequenceEqual(bytes) ? message : Encoding.UTF8.GetString(redacted.Span);
    }

    private static bool ContainsCredentialHeader(ReadOnlySpan<byte> span) =>
        IndexOfIgnoreCase(span, "authorization"u8) >= 0 || IndexOfIgnoreCase(span, "authentication-info"u8) >= 0;

    private static byte[] Redact(ReadOnlySpan<byte> message, bool credentials, bool keys)
    {
        var output = new ArrayBufferWriter<byte>(message.Length + 64);
        int headEnd = FindHeadEnd(message, out int separatorLength);
        ReadOnlySpan<byte> head = headEnd < 0 ? message : message[..headEnd];
        ReadOnlySpan<byte> body = headEnd < 0 ? default : message[(headEnd + separatorLength)..];

        if (credentials)
        {
            RedactHead(head, output);
        }
        else
        {
            output.Write(head);
        }

        if (headEnd < 0)
        {
            return output.WrittenSpan.ToArray();
        }

        output.Write(message.Slice(headEnd, separatorLength));
        if (keys)
        {
            RedactCryptoLines(body, output);
        }
        else
        {
            output.Write(body);
        }

        return output.WrittenSpan.ToArray();
    }

    private static int FindHeadEnd(ReadOnlySpan<byte> message, out int separatorLength)
    {
        int crlf = message.IndexOf("\r\n\r\n"u8);
        int lf = message.IndexOf("\n\n"u8);
        if (crlf >= 0 && (lf < 0 || crlf <= lf))
        {
            separatorLength = 4;
            return crlf;
        }

        separatorLength = 2;
        return lf;
    }

    /// <summary>Writes the header block, replacing each credential header (with its folded continuation lines) by its redacted value.</summary>
    private static void RedactHead(ReadOnlySpan<byte> head, ArrayBufferWriter<byte> output)
    {
        int position = 0;
        bool first = true;
        while (position < head.Length)
        {
            int lineEnd = LineEnd(head, position, out int terminator);

            // A header field: the line plus every continuation line that starts with SP or HT (RFC 3261 section 7.3.1).
            int fieldEnd = lineEnd;
            int fieldTerminator = terminator;
            while (!first && fieldEnd + fieldTerminator < head.Length && head[fieldEnd + fieldTerminator] is (byte)' ' or (byte)'\t')
            {
                fieldEnd = LineEnd(head, fieldEnd + fieldTerminator, out fieldTerminator);
            }

            ReadOnlySpan<byte> field = head[position..fieldEnd];
            if (!first && TrySplitHeader(field, out ReadOnlySpan<byte> name, out ReadOnlySpan<byte> value) && IsCredentialHeader(name))
            {
                output.Write(name);
                output.Write(": "u8);
                string unfolded = Unfold(value);
                output.Write(Encoding.UTF8.GetBytes(SipDigestRedaction.Redact(unfolded)));
            }
            else
            {
                output.Write(field);
            }

            output.Write(head.Slice(fieldEnd, fieldTerminator));
            position = fieldEnd + fieldTerminator;
            first = false;
        }
    }

    private static void RedactCryptoLines(ReadOnlySpan<byte> body, ArrayBufferWriter<byte> output)
    {
        int position = 0;
        while (position < body.Length)
        {
            int lineEnd = LineEnd(body, position, out int terminator);
            ReadOnlySpan<byte> line = body[position..lineEnd];
            if (line.StartsWith("a=crypto:"u8))
            {
                WriteMaskedCrypto(line, output);
            }
            else
            {
                output.Write(line);
            }

            output.Write(body.Slice(lineEnd, terminator));
            position = lineEnd + terminator;
        }
    }

    /// <summary>Writes an <c>a=crypto</c> line with every <c>inline:</c> key-info masked up to the next space (RFC 4568 section 9.1).</summary>
    private static void WriteMaskedCrypto(ReadOnlySpan<byte> line, ArrayBufferWriter<byte> output)
    {
        int position = 0;
        while (true)
        {
            int found = IndexOfIgnoreCase(line[position..], "inline:"u8);
            if (found < 0)
            {
                output.Write(line[position..]);
                return;
            }

            int keyStart = position + found + "inline:"u8.Length;
            output.Write(line[position..keyStart]);
            output.Write("***"u8);
            int keyEnd = keyStart;
            while (keyEnd < line.Length && line[keyEnd] is not ((byte)' ' or (byte)'\t' or (byte)';'))
            {
                keyEnd++;
            }

            position = keyEnd;
        }
    }

    private static int LineEnd(ReadOnlySpan<byte> text, int start, out int terminator)
    {
        int index = text[start..].IndexOf((byte)'\n');
        if (index < 0)
        {
            terminator = 0;
            return text.Length;
        }

        int end = start + index;
        if (end > start && text[end - 1] == (byte)'\r')
        {
            terminator = 2;
            return end - 1;
        }

        terminator = 1;
        return end;
    }

    private static bool TrySplitHeader(ReadOnlySpan<byte> field, out ReadOnlySpan<byte> name, out ReadOnlySpan<byte> value)
    {
        int colon = field.IndexOf((byte)':');
        if (colon <= 0)
        {
            name = default;
            value = default;
            return false;
        }

        name = field[..colon].TrimEnd(" \t"u8);
        value = field[(colon + 1)..];
        return true;
    }

    private static bool IsCredentialHeader(ReadOnlySpan<byte> name) =>
        EqualsIgnoreCase(name, "Authorization"u8) ||
        EqualsIgnoreCase(name, "Proxy-Authorization"u8) ||
        EqualsIgnoreCase(name, "Authentication-Info"u8);

    private static string Unfold(ReadOnlySpan<byte> value)
    {
        var builder = new StringBuilder(value.Length);
        bool pendingSpace = false;
        foreach (char c in Encoding.UTF8.GetString(value))
        {
            if (c is '\r' or '\n' or ' ' or '\t')
            {
                pendingSpace = builder.Length > 0;
                continue;
            }

            if (pendingSpace)
            {
                builder.Append(' ');
                pendingSpace = false;
            }

            builder.Append(c);
        }

        return builder.ToString();
    }

    private static bool EqualsIgnoreCase(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        if (a.Length != b.Length)
        {
            return false;
        }

        for (int i = 0; i < a.Length; i++)
        {
            if (ToLower(a[i]) != ToLower(b[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static int IndexOfIgnoreCase(ReadOnlySpan<byte> text, ReadOnlySpan<byte> lowerNeedle)
    {
        for (int i = 0; i + lowerNeedle.Length <= text.Length; i++)
        {
            int j = 0;
            while (j < lowerNeedle.Length && ToLower(text[i + j]) == ToLower(lowerNeedle[j]))
            {
                j++;
            }

            if (j == lowerNeedle.Length)
            {
                return i;
            }
        }

        return -1;
    }

    private static byte ToLower(byte value) => value is >= (byte)'A' and <= (byte)'Z' ? (byte)(value | 0x20) : value;
}

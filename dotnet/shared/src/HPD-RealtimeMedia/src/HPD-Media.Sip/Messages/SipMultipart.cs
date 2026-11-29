#nullable enable

using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace HPD.Media.Sip;

/// <summary>
/// A multipart MIME body (RFC 2046 section 5.1, RFC 5621): carrier SIP-I sends SDP with ISUP, and RFC 4475 section
/// 3.1.1.11 sends binary parts. Parts reference the original body bytes. The SIP core only needs to find the
/// <c>application/sdp</c> part; it never interprets the parts' content.
/// </summary>
public sealed class SipMultipart
{
    private const int MaxNesting = 2;

    private SipMultipart(SipMediaType contentType, IReadOnlyList<SipBody> parts)
    {
        ContentType = contentType;
        Parts = parts;
    }

    /// <summary>Gets the multipart media type, with its <c>boundary</c>.</summary>
    public SipMediaType ContentType { get; }

    /// <summary>Gets the parts in order; a part without Content-Type is <c>text/plain</c> (RFC 2046 section 5.1).</summary>
    public IReadOnlyList<SipBody> Parts { get; }

    /// <summary>
    /// Parses a <c>multipart/*</c> body. Fails when the content type is not multipart, has no boundary, the first or closing
    /// delimiter is missing, or there are more than <paramref name="maxParts"/> parts.
    /// </summary>
    public static bool TryParse(SipBody body, [NotNullWhen(true)] out SipMultipart? multipart, int maxParts = 16)
    {
        ArgumentNullException.ThrowIfNull(body);
        multipart = null;
        if (!SipMediaType.TryParse(body.ContentType, out SipMediaType? type) ||
            !type.Type.Equals("multipart", StringComparison.OrdinalIgnoreCase) ||
            type.Parameters.GetUnquoted("boundary") is not { Length: > 0 and <= 70 } boundary)
        {
            return false;
        }

        var parts = new List<SipBody>();
        if (!TrySplit(body.Content, Encoding.ASCII.GetBytes("--" + boundary), maxParts, parts))
        {
            return false;
        }

        multipart = new SipMultipart(type, parts);
        return true;
    }

    /// <summary>Returns the first part of the given type (ASCII case-insensitive), or null.</summary>
    public SipBody? Find(string type, string subtype)
    {
        foreach (SipBody part in Parts)
        {
            if (SipMediaType.TryParse(part.ContentType, out SipMediaType? partType) && partType.Is(type, subtype))
            {
                return part;
            }
        }

        return null;
    }

    /// <summary>
    /// Returns the session description in <paramref name="body"/>: the body itself when it is <c>application/sdp</c>, or the
    /// first <c>application/sdp</c> part of a multipart body (one nested multipart level is searched too).
    /// </summary>
    public static bool TryGetSessionDescription(SipBody body, [NotNullWhen(true)] out SipBody? sdp, int maxParts = 16) =>
        TryFind(body, maxParts, 0, out sdp);

    private static bool TryFind(SipBody body, int maxParts, int depth, [NotNullWhen(true)] out SipBody? sdp)
    {
        sdp = null;
        if (!SipMediaType.TryParse(body.ContentType, out SipMediaType? type))
        {
            return false;
        }

        if (type.Is("application", "sdp"))
        {
            sdp = body;
            return true;
        }

        if (depth >= MaxNesting || !TryParse(body, out SipMultipart? multipart, maxParts))
        {
            return false;
        }

        foreach (SipBody part in multipart.Parts)
        {
            if (TryFind(part, maxParts, depth + 1, out sdp))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TrySplit(ReadOnlyMemory<byte> content, byte[] delimiter, int maxParts, List<SipBody> parts)
    {
        ReadOnlySpan<byte> data = content.Span;

        // The first delimiter is at the start or after a line break (anything before it is preamble).
        int position = FindDelimiter(data, 0, delimiter, atStartAllowed: true);
        if (position < 0)
        {
            return false;
        }

        while (true)
        {
            int afterDelimiter = position + delimiter.Length;
            if (afterDelimiter + 1 < data.Length && data[afterDelimiter] == (byte)'-' && data[afterDelimiter + 1] == (byte)'-')
            {
                return parts.Count > 0;
            }

            // Transport padding, then the line break that ends the delimiter line.
            int lineStart = afterDelimiter;
            while (lineStart < data.Length && data[lineStart] is (byte)' ' or (byte)'\t')
            {
                lineStart++;
            }

            if (lineStart < data.Length && data[lineStart] == (byte)'\r')
            {
                lineStart++;
            }

            if (lineStart >= data.Length || data[lineStart] != (byte)'\n')
            {
                return false;
            }

            int partStart = lineStart + 1;
            int next = FindDelimiter(data, partStart, delimiter, atStartAllowed: false);
            if (next < 0)
            {
                return false;
            }

            // The line break before the delimiter belongs to the delimiter.
            int partEnd = next;
            if (partEnd > partStart && data[partEnd - 1] == (byte)'\n')
            {
                partEnd--;
                if (partEnd > partStart && data[partEnd - 1] == (byte)'\r')
                {
                    partEnd--;
                }
            }

            if (parts.Count == maxParts)
            {
                return false;
            }

            parts.Add(ReadPart(content.Slice(partStart, partEnd - partStart)));
            position = next;
        }
    }

    private static int FindDelimiter(ReadOnlySpan<byte> data, int start, byte[] delimiter, bool atStartAllowed)
    {
        int search = start;
        while (search <= data.Length - delimiter.Length)
        {
            int index = data[search..].IndexOf(delimiter);
            if (index < 0)
            {
                return -1;
            }

            int found = search + index;
            if ((found == start && atStartAllowed) || (found > 0 && data[found - 1] == (byte)'\n'))
            {
                return found;
            }

            search = found + 1;
        }

        return -1;
    }

    private static SipBody ReadPart(ReadOnlyMemory<byte> part)
    {
        ReadOnlySpan<byte> data = part.Span;
        string contentType = "text/plain";
        string? disposition = null;
        int bodyStart = 0;

        // A part that starts with a blank line has no headers.
        if (data.StartsWith("\r\n"u8))
        {
            bodyStart = 2;
        }
        else if (data.StartsWith("\n"u8))
        {
            bodyStart = 1;
        }
        else
        {
            var reader = new SipHeaderLineReader(data, 0, datagram: true);
            while (true)
            {
                SipHeaderLineStatus status = reader.Next(out SipHeaderLine line);
                if (status != SipHeaderLineStatus.Header)
                {
                    bodyStart = status == SipHeaderLineStatus.End ? reader.BodyStart : data.Length;
                    break;
                }

                string name = Encoding.ASCII.GetString(data.Slice(line.NameStart, line.NameLength));
                if (name.Equals(SipHeaderNames.ContentType, StringComparison.OrdinalIgnoreCase) || name.Equals("c", StringComparison.OrdinalIgnoreCase))
                {
                    contentType = Unfold(Encoding.UTF8.GetString(data.Slice(line.ValueStart, line.ValueLength)));
                }
                else if (name.Equals(SipHeaderNames.ContentDisposition, StringComparison.OrdinalIgnoreCase))
                {
                    disposition = Unfold(Encoding.UTF8.GetString(data.Slice(line.ValueStart, line.ValueLength)));
                }
            }
        }

        return new SipBody(contentType, part[Math.Min(bodyStart, part.Length)..]) { ContentDisposition = disposition };
    }

    private static string Unfold(string value) =>
        value.AsSpan().IndexOfAny('\r', '\n') < 0
            ? value
            : string.Join(' ', value.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim(' ', '\t')));
}

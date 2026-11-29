#nullable enable

using System.Buffers;
using System.Globalization;
using System.Text;

namespace HPD.Media.Sip;

/// <summary>
/// Serializes messages: full header names, one line per Via, Route, Record-Route, and Contact
/// value, other list headers comma-joined on one line, a Content-Length computed from the body, and the order Via, Route,
/// Max-Forwards, From, To, Call-ID, CSeq, Contact, the remaining headers as inserted, Content-Type, Content-Length.
/// </summary>
public static class SipMessageWriter
{
    private static ReadOnlySpan<byte> CrLf => "\r\n"u8;

    private static ReadOnlySpan<byte> Separator => ": "u8;

    /// <summary>
    /// Writes <paramref name="message"/> to <paramref name="writer"/>. Writing a built message allocates nothing beyond what
    /// <paramref name="writer"/> allocates.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// A Via sent-by, Contact, or Record-Route host is an unspecified address (<c>0.0.0.0</c>, <c>::</c>,
    /// <c>::ffff:0.0.0.0</c>), which must never be sent.
    /// </exception>
    public static void Write(SipMessage message, IBufferWriter<byte> writer)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(writer);
        Write(message, writer, enforceAddressGuard: true);
    }

    /// <summary>Writes <paramref name="message"/> into a new array (see <see cref="Write(SipMessage, IBufferWriter{byte})"/>).</summary>
    public static byte[] ToArray(SipMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        var buffer = new ArrayBufferWriter<byte>(512 + message.Body.Length);
        Write(message, buffer, enforceAddressGuard: false);
        return buffer.WrittenSpan.ToArray();
    }

    internal static void Write(SipMessage message, IBufferWriter<byte> writer, bool enforceAddressGuard)
    {
        if (message is SipRequest request)
        {
            WriteText(writer, request.Method.Name);
            WriteByte(writer, (byte)' ');
            WriteText(writer, request.RequestUri.ToString());
            WriteBytes(writer, " SIP/2.0\r\n"u8);
        }
        else
        {
            var response = (SipResponse)message;
            WriteBytes(writer, "SIP/2.0 "u8);
            Span<byte> code = writer.GetSpan(4);
            response.StatusCode.TryFormat(code, out int written, default, CultureInfo.InvariantCulture);
            code[written++] = (byte)' ';
            writer.Advance(written);
            WriteText(writer, response.ReasonPhrase);
            WriteBytes(writer, CrLf);
        }

        SipHeaders headers = message.Headers;
        WriteGroup(writer, headers, SipHeaderId.Via, enforceAddressGuard);
        WriteGroup(writer, headers, SipHeaderId.Route, enforceAddressGuard);
        WriteGroup(writer, headers, SipHeaderId.MaxForwards, enforceAddressGuard);
        WriteGroup(writer, headers, SipHeaderId.From, enforceAddressGuard);
        WriteGroup(writer, headers, SipHeaderId.To, enforceAddressGuard);
        WriteGroup(writer, headers, SipHeaderId.CallId, enforceAddressGuard);
        WriteGroup(writer, headers, SipHeaderId.CSeq, enforceAddressGuard);
        WriteGroup(writer, headers, SipHeaderId.Contact, enforceAddressGuard);
        for (int i = 0; i < headers.Count; i++)
        {
            SipHeaderId id = headers.GetId(i);
            if (id is SipHeaderId.Via or SipHeaderId.Route or SipHeaderId.MaxForwards or SipHeaderId.From or SipHeaderId.To
                or SipHeaderId.CallId or SipHeaderId.CSeq or SipHeaderId.Contact or SipHeaderId.ContentType or SipHeaderId.ContentLength)
            {
                continue;
            }

            if (id == SipHeaderId.Unknown)
            {
                WriteLine(writer, headers.GetName(i), headers.GetValue(i));
                continue;
            }

            if (id == SipHeaderId.RecordRoute)
            {
                WriteSplit(writer, SipHeaderTable.FullName(id), id, headers.GetValue(i), enforceAddressGuard);
                continue;
            }

            if (SipHeaderTable.IsList(id))
            {
                // Comma-join every line of the header at the position of its first line.
                if (FirstIndex(headers, id) == i)
                {
                    WriteJoined(writer, headers, id, i);
                }

                continue;
            }

            WriteLine(writer, SipHeaderTable.FullName(id), headers.GetValue(i));
        }

        WriteGroup(writer, headers, SipHeaderId.ContentType, enforceAddressGuard);

        WriteBytes(writer, "Content-Length: "u8);
        Span<byte> digits = writer.GetSpan(16);
        message.Body.Length.TryFormat(digits, out int length, default, CultureInfo.InvariantCulture);
        writer.Advance(length);
        WriteBytes(writer, "\r\n\r\n"u8);
        if (!message.Body.IsEmpty)
        {
            WriteBytes(writer, message.Body.Span);
        }
    }

    private static void WriteGroup(IBufferWriter<byte> writer, SipHeaders headers, SipHeaderId id, bool guard)
    {
        string name = SipHeaderTable.FullName(id);
        bool split = id is SipHeaderId.Via or SipHeaderId.Route or SipHeaderId.Contact;
        for (int i = 0; i < headers.Count; i++)
        {
            if (headers.GetId(i) != id)
            {
                continue;
            }

            if (split)
            {
                WriteSplit(writer, name, id, headers.GetValue(i), guard);
            }
            else
            {
                WriteLine(writer, name, headers.GetValue(i));
            }
        }
    }

    private static void WriteSplit(IBufferWriter<byte> writer, string name, SipHeaderId id, string value, bool guard)
    {
        ReadOnlySpan<char> rest = value;
        while (true)
        {
            int comma = SipTextScanner.IndexOfTopLevelComma(rest);
            ReadOnlySpan<char> element = SipTextScanner.TrimLws(comma < 0 ? rest : rest[..comma]);
            if (!element.IsEmpty)
            {
                if (guard)
                {
                    CheckAddress(id, element);
                }

                WriteLine(writer, name, element);
            }

            if (comma < 0)
            {
                return;
            }

            rest = rest[(comma + 1)..];
        }
    }

    private static void WriteJoined(IBufferWriter<byte> writer, SipHeaders headers, SipHeaderId id, int first)
    {
        WriteText(writer, SipHeaderTable.FullName(id));
        WriteBytes(writer, Separator);
        bool any = false;
        for (int i = first; i < headers.Count; i++)
        {
            if (headers.GetId(i) != id)
            {
                continue;
            }

            string value = headers.GetValue(i);
            if (value.Length == 0)
            {
                continue;
            }

            if (any)
            {
                WriteBytes(writer, ", "u8);
            }

            WriteText(writer, value);
            any = true;
        }

        WriteBytes(writer, CrLf);
    }

    private static int FirstIndex(SipHeaders headers, SipHeaderId id)
    {
        for (int i = 0; i < headers.Count; i++)
        {
            if (headers.GetId(i) == id)
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>Throws when a Via sent-by or a Contact or Record-Route URI host is an unspecified address (finding 15).</summary>
    private static void CheckAddress(SipHeaderId id, ReadOnlySpan<char> element)
    {
        if (id == SipHeaderId.Via)
        {
            if (SipViaSyntax.TryScan(element, int.MaxValue, null, out SipViaRanges via, out _) &&
                SipHost.IsUnspecified(via.Host.Slice(element)))
            {
                throw new InvalidOperationException($"Refusing to send an unspecified address in Via: '{element.ToString()}'.");
            }

            return;
        }

        if (id is SipHeaderId.Contact or SipHeaderId.RecordRoute && !(element.Length == 1 && element[0] == '*') &&
            SipNameAddressSyntax.TryScan(element, false, int.MaxValue, null, out SipNameAddressRanges address, out _) &&
            address.UriRanges.Host.IsPresent &&
            SipHost.IsUnspecified(address.UriRanges.Host.Slice(address.Uri.Slice(element))))
        {
            string name = id == SipHeaderId.Contact ? "Contact" : "Record-Route";
            throw new InvalidOperationException($"Refusing to send an unspecified address in {name}: '{element.ToString()}'.");
        }
    }

    private static void WriteLine(IBufferWriter<byte> writer, string name, ReadOnlySpan<char> value)
    {
        WriteText(writer, name);
        WriteBytes(writer, Separator);
        WriteText(writer, value);
        WriteBytes(writer, CrLf);
    }

    private static void WriteText(IBufferWriter<byte> writer, ReadOnlySpan<char> text)
    {
        if (text.IsEmpty)
        {
            return;
        }

        Span<byte> destination = writer.GetSpan(Encoding.UTF8.GetMaxByteCount(text.Length));
        int written = Encoding.UTF8.GetBytes(text, destination);
        writer.Advance(written);
    }

    private static void WriteBytes(IBufferWriter<byte> writer, ReadOnlySpan<byte> bytes)
    {
        Span<byte> destination = writer.GetSpan(bytes.Length);
        bytes.CopyTo(destination);
        writer.Advance(bytes.Length);
    }

    private static void WriteByte(IBufferWriter<byte> writer, byte value)
    {
        writer.GetSpan(1)[0] = value;
        writer.Advance(1);
    }
}

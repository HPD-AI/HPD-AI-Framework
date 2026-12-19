#nullable enable

using System.Buffers.Binary;

namespace HPD.Media.RtpTransport;

/// <summary>
/// The negotiated header extensions of a transport, resolved for the egress writer and the receive reader: one identifier
/// space (RFC 9143 section 12), with the identifiers of the extensions this release writes and reads.
/// </summary>
/// <remarks>Immutable; the transport swaps whole instances.</remarks>
internal sealed class RtpHeaderExtensionMap
{
    public static readonly RtpHeaderExtensionMap Empty = new([], allowMixed: false);

    private readonly System.Collections.ObjectModel.ReadOnlyCollection<RtpHeaderExtension> entries;

    public RtpHeaderExtensionMap(RtpHeaderExtension[] entries, bool allowMixed)
    {
        this.entries = Array.AsReadOnly(entries);
        AllowMixed = allowMixed;
        foreach (RtpHeaderExtension entry in entries)
        {
            if (string.Equals(entry.Uri, RtpHeaderExtension.AudioLevelUri, StringComparison.Ordinal))
            {
                AudioLevelSendId = entry.CanSend ? entry.Id : 0;
                AudioLevelReceiveId = entry.CanReceive ? entry.Id : 0;
            }
            else if (string.Equals(entry.Uri, RtpHeaderExtension.MidUri, StringComparison.Ordinal))
            {
                MidSendId = entry.CanSend ? entry.Id : 0;
                MidReceiveId = entry.CanReceive ? entry.Id : 0;
            }
        }
    }

    /// <summary>Gets a value indicating whether <c>a=extmap-allow-mixed</c> was negotiated (RFC 8285 section 6).</summary>
    public bool AllowMixed { get; }

    /// <summary>Gets the identifier the audio level is written with, or 0 when it is not negotiated for sending.</summary>
    public int AudioLevelSendId { get; }

    /// <summary>Gets the identifier the audio level is read with, or 0.</summary>
    public int AudioLevelReceiveId { get; }

    /// <summary>Gets the identifier the media identifier is written with, or 0.</summary>
    public int MidSendId { get; }

    /// <summary>Gets the identifier the media identifier is read with, or 0.</summary>
    public int MidReceiveId { get; }

    /// <summary>Gets the negotiated entries, for <see cref="RtpSendParameters.HeaderExtensions"/>.</summary>
    public IReadOnlyList<RtpHeaderExtension> Entries => entries;

    /// <summary>
    /// Validates and resolves negotiated extensions: identifiers are 1-255 and unique, URIs are unique (one identifier
    /// space, RFC 9143 section 12).
    /// </summary>
    public static RtpHeaderExtensionMap Create(IReadOnlyList<RtpHeaderExtension> extensions, bool allowMixed)
    {
        ArgumentNullException.ThrowIfNull(extensions);
        var copy = new RtpHeaderExtension[extensions.Count];
        for (int i = 0; i < copy.Length; i++)
        {
            RtpHeaderExtension extension = extensions[i] ?? throw new ArgumentException("A header extension is null.", nameof(extensions));
            if (extension.Id is < 1 or > 255)
            {
                throw new ArgumentOutOfRangeException(nameof(extensions), extension.Id, "A header extension identifier must be 1 to 255 (RFC 8285 sections 4.2 and 4.3).");
            }

            ArgumentException.ThrowIfNullOrWhiteSpace(extension.Uri, nameof(extensions));
            if (!Enum.IsDefined(extension.Direction))
            {
                throw new ArgumentOutOfRangeException(nameof(extensions), extension.Direction, "The header extension direction is not defined.");
            }

            for (int j = 0; j < i; j++)
            {
                if (copy[j].Id == extension.Id)
                {
                    throw new ArgumentException($"The header extension identifier {extension.Id} is used twice.", nameof(extensions));
                }

                if (string.Equals(copy[j].Uri, extension.Uri, StringComparison.Ordinal))
                {
                    throw new ArgumentException($"The header extension '{extension.Uri}' is listed twice.", nameof(extensions));
                }
            }

            copy[i] = extension;
        }

        return new RtpHeaderExtensionMap(copy, allowMixed);
    }

    /// <summary>
    /// Gets the most bytes the extension block of one packet of a sender with media identifier length
    /// <paramref name="midLength"/> can need: the four-byte block header, the elements, and padding to a word boundary.
    /// </summary>
    public int MaximumBlockBytes(int midLength)
    {
        int oneByte = 0;
        int twoByte = 0;
        int elements = 0;
        void Count(int id, int length)
        {
            if (id == 0)
            {
                return;
            }

            elements++;
            twoByte += 2 + length;
            if (id <= 14 && length is >= 1 and <= 16)
            {
                oneByte += 1 + length;
            }
            else if (!AllowMixed)
            {
                // Left out when it does not fit the one-byte form.
                twoByte -= 2 + length;
            }
        }

        Count(AudioLevelSendId, 1);
        Count(MidSendId, midLength);
        if (elements == 0)
        {
            return 0;
        }

        int worst = AllowMixed ? Math.Max(oneByte, twoByte) : oneByte;
        return worst == 0 ? 0 : 4 + ((worst + 3) & ~3);
    }
}

/// <summary>Writes RTP header extension elements for the egress path (RFC 8285).</summary>
internal static class RtpHeaderExtensionWriter
{
    private const int FixedHeaderLength = 12;
    private const ushort OneByteProfile = 0xBEDE;
    private const ushort TwoByteProfile = 0x1000;

    /// <summary>
    /// Copies a plaintext RTP packet that carries no header extension (<paramref name="packet"/>: header and payload) to
    /// <paramref name="destination"/> with the negotiated extensions it has values for.
    /// </summary>
    /// <remarks>
    /// The one-byte form is used when every element fits it, as RFC 8285 section 4.1.2 asks ("Transmitters SHOULD NOT use
    /// the two-byte header form when all extensions are small enough for the one-byte header form"). When an element needs
    /// the two-byte form (an identifier above 14, or a length of 0 or above 16), the whole packet uses it if
    /// <c>extmap-allow-mixed</c> was negotiated; otherwise the element is left out and counted in <paramref name="omitted"/>
    /// (RFC 8285 section 6: without it, a stream carries one form only, and the one-byte form must be supported).
    /// </remarks>
    /// <param name="map">The negotiated extensions.</param>
    /// <param name="packet">The RTP packet without extension, with no CSRCs.</param>
    /// <param name="values">The packet's extension values.</param>
    /// <param name="mid">The media identifier (UTF-8), or empty when the packet carries none.</param>
    /// <param name="destination">Where the packet is written.</param>
    /// <param name="written">The bytes written.</param>
    /// <param name="omitted">The elements left out because they did not fit.</param>
    public static bool TryWrite(
        RtpHeaderExtensionMap map,
        ReadOnlySpan<byte> packet,
        in RtpExtensionValues values,
        ReadOnlySpan<byte> mid,
        Span<byte> destination,
        out int written,
        out int omitted)
    {
        written = 0;
        omitted = 0;
        if (packet.Length < FixedHeaderLength || (packet[0] & 0x1F) != 0)
        {
            // The sender writes headers without CSRCs or extensions; a packet that already has either is not ours to rewrite.
            return false;
        }

        Span<Element> elements = stackalloc Element[2];
        int count = 0;
        Span<byte> levelByte = stackalloc byte[1];
        if (map.AudioLevelSendId != 0 && values.AudioLevel.HasValue)
        {
            levelByte[0] = values.AudioLevel.ToExtensionByte();
            elements[count++] = new Element(map.AudioLevelSendId, levelByte.Length, 0);
        }

        if (map.MidSendId != 0 && mid.Length > 0)
        {
            elements[count++] = new Element(map.MidSendId, mid.Length, 1);
        }

        bool needsTwoByte = false;
        for (int i = 0; i < count; i++)
        {
            if (!elements[i].FitsOneByte)
            {
                needsTwoByte = true;
            }
        }

        if (needsTwoByte && !map.AllowMixed)
        {
            int kept = 0;
            for (int i = 0; i < count; i++)
            {
                if (elements[i].FitsOneByte)
                {
                    elements[kept++] = elements[i];
                }
                else
                {
                    omitted++;
                }
            }

            count = kept;
            needsTwoByte = false;
        }

        if (count == 0)
        {
            if (destination.Length < packet.Length)
            {
                return false;
            }

            packet.CopyTo(destination);
            written = packet.Length;
            return true;
        }

        int elementBytes = 0;
        for (int i = 0; i < count; i++)
        {
            elementBytes += (needsTwoByte ? 2 : 1) + elements[i].Length;
        }

        int padded = (elementBytes + 3) & ~3;
        int total = packet.Length + 4 + padded;
        if (destination.Length < total || padded / 4 > ushort.MaxValue)
        {
            return false;
        }

        packet[..FixedHeaderLength].CopyTo(destination);
        destination[0] |= 0x10;
        BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(FixedHeaderLength, 2), needsTwoByte ? TwoByteProfile : OneByteProfile);
        BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(FixedHeaderLength + 2, 2), (ushort)(padded / 4));
        int cursor = FixedHeaderLength + 4;
        for (int i = 0; i < count; i++)
        {
            Element element = elements[i];
            if (needsTwoByte)
            {
                destination[cursor++] = (byte)element.Id;
                destination[cursor++] = (byte)element.Length;
            }
            else
            {
                destination[cursor++] = (byte)((element.Id << 4) | (element.Length - 1));
            }

            (element.Source == 0 ? (ReadOnlySpan<byte>)levelByte : mid).CopyTo(destination[cursor..]);
            cursor += element.Length;
        }

        destination[cursor..(FixedHeaderLength + 4 + padded)].Clear();
        packet[FixedHeaderLength..].CopyTo(destination[(FixedHeaderLength + 4 + padded)..]);
        written = total;
        return true;
    }

    private readonly record struct Element(int Id, int Length, int Source)
    {
        public bool FitsOneByte => Id is >= 1 and <= 14 && Length is >= 1 and <= 16;
    }
}

/// <summary>Reads RTP header extension elements without allocating (RFC 8285 sections 4.1.2 to 4.3).</summary>
internal static class RtpHeaderExtensionReader
{
    /// <summary>The "defined by profile" value of the one-byte form (RFC 8285 section 4.2).</summary>
    public const ushort OneByteProfile = 0xBEDE;

    /// <summary>The "defined by profile" value of the two-byte form with the application bits cleared (RFC 8285 section 4.3).</summary>
    public const ushort TwoByteProfile = 0x1000;

    /// <summary>The mask that clears the application bits of the two-byte profile.</summary>
    public const ushort TwoByteProfileMask = 0xFFF0;

    /// <summary>
    /// Finds the data of the element <paramref name="id"/> in an extension block.
    /// </summary>
    /// <remarks>
    /// Padding bytes are skipped. Parsing stops, keeping the elements before the stopping point (RFC 8285 section 4.1.2),
    /// at an element with identifier 0 and a length field above 0, at identifier 15 in the one-byte form (section 4.2),
    /// and at an element that runs past the block. Elements with identifiers nothing asked for are ignored
    /// (RFC 8834 section 4.1: unknown header extensions are ignored).
    /// </remarks>
    public static bool TryFind(ushort profile, ReadOnlySpan<byte> block, int id, out ReadOnlySpan<byte> data)
    {
        data = default;
        if (id <= 0)
        {
            return false;
        }

        if (profile == OneByteProfile)
        {
            return TryFindOneByte(block, id, out data);
        }

        return (profile & TwoByteProfileMask) == TwoByteProfile && TryFindTwoByte(block, id, out data);
    }

    private static bool TryFindOneByte(ReadOnlySpan<byte> block, int id, out ReadOnlySpan<byte> data)
    {
        data = default;
        while (!block.IsEmpty)
        {
            byte descriptor = block[0];
            block = block[1..];
            if (descriptor == 0)
            {
                continue;
            }

            int elementId = descriptor >> 4;
            if (elementId is 0 or 15)
            {
                // ID 0 with a length above 0, and the reserved ID 15: processing of the whole extension terminates.
                return false;
            }

            int length = (descriptor & 0x0F) + 1;
            if (block.Length < length)
            {
                return false;
            }

            if (elementId == id)
            {
                data = block[..length];
                return true;
            }

            block = block[length..];
        }

        return false;
    }

    private static bool TryFindTwoByte(ReadOnlySpan<byte> block, int id, out ReadOnlySpan<byte> data)
    {
        data = default;
        while (!block.IsEmpty)
        {
            byte elementId = block[0];
            if (elementId == 0)
            {
                block = block[1..];
                continue;
            }

            if (block.Length < 2)
            {
                return false;
            }

            int length = block[1];
            block = block[2..];
            if (block.Length < length)
            {
                return false;
            }

            if (elementId == id)
            {
                data = block[..length];
                return true;
            }

            block = block[length..];
        }

        return false;
    }
}

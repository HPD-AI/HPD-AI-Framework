#nullable enable

namespace HPD.Media.Rtp.Video;

/// <summary>
/// The VP8 payload descriptor (RFC 7741 section 4.2).
/// </summary>
public readonly record struct Vp8RtpDescriptor
{
    /// <summary>Gets a value indicating whether no other frame depends on this one (the N bit).</summary>
    public bool NonReference { get; init; }

    /// <summary>Gets a value indicating whether a partition starts in this packet (the S bit).</summary>
    public bool StartOfPartition { get; init; }

    /// <summary>Gets the partition index, 0 to 7.</summary>
    public byte PartitionId { get; init; }

    /// <summary>Gets the PictureID, when present.</summary>
    public ushort? PictureId { get; init; }

    /// <summary>Gets a value indicating whether the PictureID has 15 bits (the M bit) rather than 7.</summary>
    public bool HasLongPictureId { get; init; }

    /// <summary>Gets the temporal level zero index, when present.</summary>
    public byte? Tl0PicIdx { get; init; }

    /// <summary>Gets the temporal layer, 0 to 3, when present.</summary>
    public byte? TemporalId { get; init; }

    /// <summary>Gets the layer sync (Y) bit, which is carried with a temporal layer or a key index.</summary>
    public bool LayerSync { get; init; }

    /// <summary>Gets the temporal key frame index, 0 to 31, when present.</summary>
    public byte? KeyIndex { get; init; }

    /// <summary>Gets the number of bytes of the descriptor.</summary>
    public int Length
    {
        get
        {
            int extensions =
                (PictureId is null ? 0 : HasLongPictureId ? 2 : 1) +
                (Tl0PicIdx is null ? 0 : 1) +
                (TemporalId is null && KeyIndex is null ? 0 : 1);
            return extensions == 0 ? 1 : 2 + extensions;
        }
    }

    /// <summary>
    /// Reads a descriptor. The reserved bits are ignored, as RFC 7741 requires, and TL0PICIDX is accepted without a temporal
    /// layer.
    /// </summary>
    /// <param name="payload">The RTP payload.</param>
    /// <param name="descriptor">The descriptor.</param>
    /// <param name="length">Its length; the VP8 bytes follow it.</param>
    /// <returns>False when the payload ends inside the descriptor.</returns>
    public static bool TryParse(ReadOnlySpan<byte> payload, out Vp8RtpDescriptor descriptor, out int length)
    {
        descriptor = default;
        length = 0;
        if (payload.IsEmpty)
        {
            return false;
        }

        byte first = payload[0];
        int at = 1;
        ushort? pictureId = null;
        bool longPictureId = false;
        byte? tl0PicIdx = null;
        byte? temporalId = null;
        bool layerSync = false;
        byte? keyIndex = null;
        if ((first & 0x80) != 0)
        {
            if (at >= payload.Length)
            {
                return false;
            }

            byte extensions = payload[at++];
            if ((extensions & 0x80) != 0)
            {
                if (at >= payload.Length)
                {
                    return false;
                }

                byte high = payload[at++];
                longPictureId = (high & 0x80) != 0;
                if (!longPictureId)
                {
                    pictureId = high;
                }
                else if (at < payload.Length)
                {
                    pictureId = (ushort)(((high & 0x7F) << 8) | payload[at++]);
                }
                else
                {
                    return false;
                }
            }

            if ((extensions & 0x40) != 0)
            {
                if (at >= payload.Length)
                {
                    return false;
                }

                tl0PicIdx = payload[at++];
            }

            if ((extensions & 0x30) != 0)
            {
                if (at >= payload.Length)
                {
                    return false;
                }

                byte layers = payload[at++];
                temporalId = (extensions & 0x20) != 0 ? (byte)(layers >> 6) : null;
                layerSync = (layers & 0x20) != 0;
                keyIndex = (extensions & 0x10) != 0 ? (byte)(layers & 0x1F) : null;
            }
        }

        descriptor = new Vp8RtpDescriptor
        {
            NonReference = (first & 0x20) != 0,
            StartOfPartition = (first & 0x10) != 0,
            PartitionId = (byte)(first & 0x07),
            PictureId = pictureId,
            HasLongPictureId = longPictureId,
            Tl0PicIdx = tl0PicIdx,
            TemporalId = temporalId,
            LayerSync = layerSync,
            KeyIndex = keyIndex,
        };
        length = at;
        return true;
    }

    /// <summary>Writes the descriptor, its reserved bits zero.</summary>
    /// <param name="destination">Receives <see cref="Length"/> bytes.</param>
    /// <param name="bytesWritten">The bytes written.</param>
    /// <returns>
    /// False, with nothing written, when <paramref name="destination"/> is too small, a value is out of its range, TL0PICIDX
    /// has no temporal layer (RFC 7741 requires one), or the layer sync bit has no byte to be in.
    /// </returns>
    public bool TryWrite(Span<byte> destination, out int bytesWritten)
    {
        bytesWritten = 0;
        bool hasLayers = TemporalId is not null || KeyIndex is not null;
        if (destination.Length < Length ||
            PartitionId > 7 ||
            PictureId > (HasLongPictureId ? 0x7FFF : 0x7F) ||
            TemporalId > 3 ||
            KeyIndex > 31 ||
            (Tl0PicIdx is not null && TemporalId is null) ||
            (LayerSync && !hasLayers))
        {
            return false;
        }

        bool extended = PictureId is not null || Tl0PicIdx is not null || hasLayers;
        destination[0] = (byte)((extended ? 0x80 : 0) | (NonReference ? 0x20 : 0) | (StartOfPartition ? 0x10 : 0) | PartitionId);
        int at = 1;
        if (extended)
        {
            destination[at++] = (byte)(
                (PictureId is null ? 0 : 0x80) |
                (Tl0PicIdx is null ? 0 : 0x40) |
                (TemporalId is null ? 0 : 0x20) |
                (KeyIndex is null ? 0 : 0x10));
            if (PictureId is { } pictureId)
            {
                if (HasLongPictureId)
                {
                    destination[at++] = (byte)(0x80 | (pictureId >> 8));
                }

                destination[at++] = (byte)pictureId;
            }

            if (Tl0PicIdx is { } tl0PicIdx)
            {
                destination[at++] = tl0PicIdx;
            }

            if (hasLayers)
            {
                destination[at++] = (byte)(((TemporalId ?? 0) << 6) | (LayerSync ? 0x20 : 0) | (KeyIndex ?? 0));
            }
        }

        bytesWritten = at;
        return true;
    }
}

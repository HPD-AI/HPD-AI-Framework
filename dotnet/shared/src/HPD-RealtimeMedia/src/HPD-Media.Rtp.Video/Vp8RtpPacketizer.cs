#nullable enable

using HPD.Video.Codecs;

namespace HPD.Media.Rtp.Video;

/// <summary>
/// Splits VP8 frames into RTP payloads (RFC 7741), about equally, without regard to partitions.
/// </summary>
/// <remarks>
/// Every packet has a descriptor with a 15-bit PictureID, which goes up by one for each frame begun with success and wraps
/// from 0x7FFF to 0. A gap would stall a receiver that follows it, so a frame that is not sent is not begun. The temporal layer
/// and TL0PICIDX, which goes up by one for each frame of the base layer, are written for a stream with temporal layers
/// (<see cref="EncodedVideoFrame.Dependencies"/>); the key index never is.
/// </remarks>
public sealed class Vp8RtpPacketizer : IRtpVideoPacketizer
{
    private const int KeyFrameHeaderLength = 10;
    private const int InterFrameHeaderLength = 3;

    private ReadOnlyMemory<byte> data;
    private Vp8RtpDescriptor descriptor;
    private PayloadSplitter splitter;
    private int offset;
    private ushort nextPictureId;
    private byte tl0PicIdx = (byte)Random.Shared.Next(0x100);

    /// <summary>Initializes a stream whose PictureID starts at a random value.</summary>
    public Vp8RtpPacketizer()
        : this((ushort)Random.Shared.Next(0x8000))
    {
    }

    /// <summary>Initializes a stream with the PictureID of its first frame.</summary>
    /// <param name="firstPictureId">From 0 to 0x7FFF.</param>
    public Vp8RtpPacketizer(ushort firstPictureId)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(firstPictureId, (ushort)0x7FFF);
        nextPictureId = firstPictureId;
    }

    /// <inheritdoc />
    public VideoCodecStatus Begin(in EncodedVideoFrame frame, in RtpVideoPayloadLimits limits)
    {
        data = default;
        splitter = default;
        offset = 0;

        if (frame.Format.Encoding != VideoEncoding.Vp8)
        {
            return VideoCodecStatus.UnsupportedFormat;
        }

        Vp8Info info = frame.CodecInfo.Vp8 ?? default;
        bool layered = frame.Dependencies is { TemporalLayers: > 1 };
        if (frame.Data.IsEmpty || frame.Layers.TemporalId > 3)
        {
            return VideoCodecStatus.InvalidInput;
        }

        if (!limits.IsValid)
        {
            return VideoCodecStatus.UnsupportedConfiguration;
        }

        var next = new Vp8RtpDescriptor
        {
            NonReference = info.NonReference,
            PictureId = nextPictureId,
            HasLongPictureId = true,
            Tl0PicIdx = layered ? (byte)(tl0PicIdx + (frame.Layers.TemporalId == 0 ? 1 : 0)) : null,
            TemporalId = layered ? frame.Layers.TemporalId : null,
            LayerSync = layered && frame.Layers.LayerSync,
        };

        // A receiver reads the VP8 payload header from the first packet alone, so it is not split.
        int header = (frame.Data.Span[0] & 0x01) == 0 ? KeyFrameHeaderLength : InterFrameHeaderLength;
        int room = limits.MaxPayloadLength - next.Length;
        if (!PayloadSplitter.TryCreate(
                frame.Data.Length,
                room,
                limits.FirstPacketReduction,
                limits.LastPacketReduction,
                limits.SinglePacketReduction,
                header,
                allowSingle: true,
                out PayloadSplitter split) ||
            split.Peek() < Math.Min(header, frame.Data.Length))
        {
            return VideoCodecStatus.UnsupportedConfiguration;
        }

        data = frame.Data;
        descriptor = next;
        splitter = split;
        nextPictureId = (ushort)((nextPictureId + 1) & 0x7FFF);
        tl0PicIdx = next.Tl0PicIdx ?? tl0PicIdx;
        return VideoCodecStatus.Success;
    }

    /// <inheritdoc />
    public bool TryNext(Span<byte> payload, out int length, out bool marker)
    {
        length = 0;
        marker = false;
        if (!splitter.HasNext)
        {
            return false;
        }

        int chunk = splitter.Peek();
        Vp8RtpDescriptor current = descriptor with { StartOfPartition = offset == 0 };
        int headerLength = current.Length;
        if (payload.Length < headerLength + chunk)
        {
            throw new ArgumentException("The destination is shorter than the next payload.", nameof(payload));
        }

        current.TryWrite(payload, out _);
        data.Span.Slice(offset, chunk).CopyTo(payload[headerLength..]);
        splitter.Next();
        offset += chunk;
        length = headerLength + chunk;
        marker = !splitter.HasNext;
        if (marker)
        {
            data = default;
        }

        return true;
    }
}

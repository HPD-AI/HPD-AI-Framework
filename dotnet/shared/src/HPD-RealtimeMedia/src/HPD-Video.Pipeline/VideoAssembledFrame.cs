#nullable enable

using HPD.Video.Codecs;
using HPD.Video.Primitives;

namespace HPD.Video.Pipeline;

/// <summary>The delay from capture to display a sender asks for (the playout-delay header extension).</summary>
internal readonly record struct VideoPlayoutDelay(TimeSpan Minimum, TimeSpan Maximum);

/// <summary>One RTP packet of a video stream, as the assembler takes it. The payload is copied before the call returns.</summary>
internal readonly ref struct VideoRtpPacket
{
    /// <summary>Gets the sequence number, extended past its 16 bits.</summary>
    public required long SequenceNumber { get; init; }

    public required uint Timestamp { get; init; }

    public bool Marker { get; init; }

    public ReadOnlySpan<byte> Payload { get; init; }

    public required DateTimeOffset Arrival { get; init; }

    /// <summary>Gets a value indicating whether the packet carries no media: the transport skipped it, or it is padding.</summary>
    public bool Skipped { get; init; }

    public VideoRotation? Rotation { get; init; }

    public VideoPlayoutDelay? PlayoutDelay { get; init; }
}

/// <summary>A set of small numbers, 0 to 255, without an allocation.</summary>
internal struct IdSet
{
    private ulong a;
    private ulong b;
    private ulong c;
    private ulong d;

    public readonly bool IsEmpty => (a | b | c | d) == 0;

    public void Add(int id)
    {
        ulong bit = 1UL << (id & 63);
        switch (id >> 6)
        {
            case 0: a |= bit; break;
            case 1: b |= bit; break;
            case 2: c |= bit; break;
            default: d |= bit; break;
        }
    }

    public readonly bool Contains(int id) =>
        (((id >> 6) switch { 0 => a, 1 => b, 2 => c, _ => d }) & (1UL << (id & 63))) != 0;
}

/// <summary>
/// A whole frame: every packet from a proven start to the marker. It is recycled; after
/// <see cref="VideoFrameAssembler.Recycle"/> nothing of it may be used.
/// </summary>
internal sealed class VideoAssembledFrame
{
    /// <summary>Gets the stream's generation: it changes when the stream restarts, and a frame of an older one is never decoded.</summary>
    public int Epoch { get; set; }

    public long FirstSequenceNumber { get; set; }

    public long LastSequenceNumber { get; set; }

    public uint Timestamp { get; set; }

    public bool IsKeyFrame { get; set; }

    public DateTimeOffset FirstArrival { get; set; }

    public DateTimeOffset LastArrival { get; set; }

    /// <summary>Gets a value indicating whether a packet of the frame arrived after a later one.</summary>
    public bool Reordered { get; set; }

    public int PacketCount { get; set; }

    /// <summary>Gets the rotation of the last packet; none when it carried none.</summary>
    public VideoRotation Rotation { get; set; }

    /// <summary>Gets the playout delay of the first packet.</summary>
    public VideoPlayoutDelay? PlayoutDelay { get; set; }

    /// <summary>Gets the width the frame says, or zero.</summary>
    public int Width { get; set; }

    /// <summary>Gets the height the frame says, or zero.</summary>
    public int Height { get; set; }

    /// <summary>Gets the VP8 descriptor of the first packet; null for H.264.</summary>
    public HPD.Media.Rtp.Video.Vp8RtpDescriptor? Vp8 { get; set; }

    /// <summary>Gets the PictureID extended past its 7 or 15 bits.</summary>
    public long ExtendedPictureId { get; set; }

    /// <summary>Gets the TL0PICIDX extended past its 8 bits.</summary>
    public long ExtendedTl0PicIdx { get; set; }

    // The frame as its packets wrote it: VP8 bytes, or an Annex B access unit.
    public byte[]? Buffer { get; set; }

    public int Length { get; set; }

    // Stored parameter sets that go in front of the first PPS or slice of the access unit.
    public byte[]? Prefix { get; set; }

    public int PrefixLength { get; set; }

    public int PrefixOffset { get; set; }

    // What the access unit names and does not hold, and what it holds.
    public IdSet ExternalPps;
    public IdSet InlineSps;
    public IdSet InlinePps;
    public IdSet ExternalSps;
    public bool Diagnosed { get; set; }

    // It was found waiting for parameter sets that are certain to be current, and reported.
    public bool HeldForSets { get; set; }

    /// <summary>Gets the length of the decoder's input.</summary>
    public int DataLength => Length + PrefixLength;

    /// <summary>Writes the decoder's input: VP8 bytes, or an Annex B access unit with the parameter sets it needs.</summary>
    /// <returns>False, with nothing written, when <paramref name="destination"/> is shorter than <see cref="DataLength"/>.</returns>
    public bool TryWriteData(Span<byte> destination, out int bytesWritten)
    {
        bytesWritten = 0;
        if (destination.Length < DataLength)
        {
            return false;
        }

        ReadOnlySpan<byte> data = Buffer.AsSpan(0, Length);
        if (PrefixLength == 0)
        {
            data.CopyTo(destination);
        }
        else
        {
            data[..PrefixOffset].CopyTo(destination);
            Prefix.AsSpan(0, PrefixLength).CopyTo(destination[PrefixOffset..]);
            data[PrefixOffset..].CopyTo(destination[(PrefixOffset + PrefixLength)..]);
        }

        bytesWritten = DataLength;
        return true;
    }
}

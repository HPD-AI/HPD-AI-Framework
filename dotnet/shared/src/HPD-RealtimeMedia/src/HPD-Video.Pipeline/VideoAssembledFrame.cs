#nullable enable

using System.Runtime.CompilerServices;
using HPD.Media.Rtp.Video;
using HPD.Media.RtpTransport;
using HPD.Video.Codecs;
using HPD.Video.Primitives;

namespace HPD.Video.Pipeline;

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

    public RtpVideoOrientation? Orientation { get; init; }

    public RtpPlayoutDelay? PlayoutDelay { get; init; }

    /// <summary>Gets the dependency descriptor, unread, or empty.</summary>
    public ReadOnlySpan<byte> DependencyDescriptor { get; init; }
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
/// A whole frame: every packet from a proven start to its end, which is one spatial layer of one picture. When a picture is taken
/// its higher layers are joined to the lowest one (<see cref="Join"/>). It is recycled; after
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
    public RtpPlayoutDelay? PlayoutDelay { get; set; }

    /// <summary>Gets the width the frame says, or zero.</summary>
    public int Width { get; set; }

    /// <summary>Gets the height the frame says, or zero.</summary>
    public int Height { get; set; }

    /// <summary>Gets the VP8 descriptor of the first packet; null for H.264.</summary>
    public Vp8RtpDescriptor? Vp8 { get; set; }

    /// <summary>Gets a value indicating whether a dependency descriptor says what the frame is and refers to.</summary>
    public bool IsDescribed { get; set; }

    /// <summary>Gets the number of the frame in its stream, by which others refer to it; layers of one picture have their own.</summary>
    public long FrameId { get; set; }

    /// <summary>Gets how far back in <see cref="FrameId"/> the frames are that this one refers to.</summary>
    public RtpFrameDistances References { get; set; }

    public int SpatialId { get; set; }

    public int TemporalId { get; set; }

    /// <summary>Gets a value indicating whether the picture has no layer after this one.</summary>
    public bool EndsPicture { get; set; }

    /// <summary>Gets the number of layers joined here, this one included.</summary>
    public int LayerCount => joined + 1;

    /// <summary>Gets the PictureID extended past its 7 or 15 bits.</summary>
    public long ExtendedPictureId { get; set; }

    /// <summary>Gets the TL0PICIDX extended past its 8 bits.</summary>
    public long ExtendedTl0PicIdx { get; set; }

    // The frame as its packets wrote it: VP8 bytes, or an Annex B access unit.
    public byte[]? Buffer { get; set; }

    public int Length { get; set; }

    private LayerIds layerIds;
    private int joined;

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

    /// <summary>Gets the number of a layer that is joined here, the lowest first.</summary>
    public long LayerId(int index) => index == 0 ? FrameId : layerIds[index - 1];

    /// <summary>Whether a frame of this number is one of the layers here.</summary>
    public bool Holds(long id)
    {
        for (int i = 0; i < LayerCount; i++)
        {
            if (LayerId(i) == id)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Forgets the layers that were joined, for the next use of the frame.</summary>
    public void Separate() => joined = 0;

    /// <summary>
    /// Adds the next layer of the same picture: its bytes follow in <paramref name="buffer"/>, which takes the place of this frame's.
    /// The picture then is of the layer's size, and ends where the layer does.
    /// </summary>
    /// <returns>The buffer this frame had.</returns>
    public byte[] Join(VideoAssembledFrame layer, byte[] buffer)
    {
        byte[] old = Buffer!;
        old.AsSpan(0, Length).CopyTo(buffer);
        layer.Buffer.AsSpan(0, layer.Length).CopyTo(buffer.AsSpan(Length));
        Buffer = buffer;
        Length += layer.Length;
        layerIds[joined++] = layer.FrameId;
        LastSequenceNumber = layer.LastSequenceNumber;
        PacketCount += layer.PacketCount;
        Rotation = layer.Rotation;
        EndsPicture = layer.EndsPicture;
        Reordered |= layer.Reordered;
        FirstArrival = layer.FirstArrival < FirstArrival ? layer.FirstArrival : FirstArrival;
        LastArrival = layer.LastArrival > LastArrival ? layer.LastArrival : LastArrival;
        if (layer.Width > 0 && layer.Height > 0)
        {
            Width = layer.Width;
            Height = layer.Height;
        }

        return old;
    }

    /// <summary>The most layers of a picture.</summary>
    public const int MaxLayers = 8;

    [InlineArray(MaxLayers - 1)]
    private struct LayerIds
    {
        private long element0;
    }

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

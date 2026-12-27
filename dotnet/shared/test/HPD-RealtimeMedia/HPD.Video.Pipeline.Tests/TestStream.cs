#nullable enable

using HPD.Media.Rtp.Video;
using HPD.Video.Codecs;

namespace HPD.Video.Pipeline.Tests;

internal enum PictureIdKind
{
    None,
    Short,
    Long,

    /// <summary>Seven bits up to 127 and fifteen after, as LiveKit writes it.</summary>
    Mixed,
}

/// <summary>The shape of one stream of the loss test.</summary>
internal sealed record StreamShape
{
    public VideoEncoding Encoding { get; init; } = VideoEncoding.Vp8;

    public PictureIdKind PictureId { get; init; } = PictureIdKind.Long;

    public int Layers { get; init; } = 1;

    public bool Tl0 { get; init; } = true;

    public bool Sfu { get; init; }

    public H264PacketizationMode Mode { get; init; } = H264PacketizationMode.NonInterleaved;

    public int Slices { get; init; } = 1;

    public bool SizeChanges { get; init; }

    /// <summary>Gets a value indicating whether H.264 parameter sets are sent only with the keyframe that changes them.</summary>
    public bool SetsOnChange { get; init; }
}

internal sealed record SentPacket(long Sequence, uint Timestamp, bool Marker, byte[] Payload, TestFrame? Frame);

/// <summary>The sender: an encoder of the test codec, the real packetiser, padding, and a forwarding unit that drops layers.</summary>
internal sealed class TestSender
{
    private readonly StreamShape shape;
    private readonly Random random;
    private readonly IRtpVideoPacketizer packetizer;
    private readonly EncodedVideoFormat format;
    private readonly int[] newest = new int[3];
    private int nextId;
    private int position;
    private byte tl0;
    private byte keyIndex;
    private readonly bool useKeyIndex;
    private int setVersion;
    private int sentSetVersion = -1;
    private int forwardedLayer;
    private int targetLayer;
    private int droppedPictures;
    private long sequence;
    private uint timestamp;

    public TestSender(StreamShape shape, Random random)
    {
        this.shape = shape;
        this.random = random;
        format = Format(shape);
        packetizer = shape.Encoding == VideoEncoding.Vp8
            ? new Vp8RtpPacketizer((ushort)(random.Next(3) == 0 ? 0x7FF0 : random.Next(100)))
            : new H264RtpPacketizer(shape.Mode);
        tl0 = (byte)random.Next(256);
        useKeyIndex = random.Next(3) == 0;
        sequence = 1000 + random.Next(100_000);
        timestamp = (uint)random.NextInt64(uint.MaxValue);
        forwardedLayer = targetLayer = shape.Layers - 1;
    }

    public Dictionary<int, TestFrame> Frames { get; } = [];

    public bool KeyFrameRequested { get; set; } = true;

    public bool Padding { get; init; } = true;

    public static EncodedVideoFormat Format(StreamShape shape) => new()
    {
        Encoding = shape.Encoding,
        H264 = shape.Encoding == VideoEncoding.H264
            ? new H264Parameters { Profile = H264Profile.ConstrainedBaseline, Level = H264Level.Level3_1, Mode = shape.Mode }
            : null,
    };

    /// <summary>Encodes the next frame and returns the packets the receiver is sent for it, none when the layer is dropped.</summary>
    public List<SentPacket> Next(out TestFrame frame)
    {
        timestamp += 3000;
        bool keyFrame = KeyFrameRequested;
        KeyFrameRequested = false;
        if (keyFrame)
        {
            position = 0;
            keyIndex = (byte)((keyIndex + 1) & 31);
            if (shape.SizeChanges && random.Next(2) == 0)
            {
                setVersion++;
            }
        }

        int layer = shape.Layers switch { 2 => position & 1, 3 => (position & 3) switch { 0 => 0, 2 => 1, _ => 2 }, _ => 0 };
        position++;
        if (layer == 0)
        {
            tl0++;
        }

        // RFC 7741 section 4.2: with the Y bit a frame refers to the base frame of its TL0PICIDX only; without it, to the
        // newest frame of any layer up to its own, which may be older than that base frame.
        bool sync = keyFrame || (layer > 0 && random.Next(2) == 0);
        int[] references = keyFrame ? []
            : layer == 0 || sync ? [newest[0]]
            : [.. newest.Take(layer + 1).Distinct()];

        int id = nextId++;
        int size = keyFrame ? random.Next(600, 2400) : random.Next(30, 500);
        byte[] data;
        if (shape.Encoding == VideoEncoding.Vp8)
        {
            data = TestCodec.Vp8(id, references, keyFrame, size);
        }
        else
        {
            var units = new List<byte[]>();
            if (keyFrame && (!shape.SetsOnChange || setVersion != sentSetVersion))
            {
                units.Add(TestCodec.Sps(setVersion));
                units.Add(TestCodec.Pps(setVersion));
                sentSetVersion = setVersion;
            }
            else if (random.Next(8) == 0)
            {
                units.Add([0x09, 0xF0]);
            }

            for (int i = 0; i < shape.Slices; i++)
            {
                units.Add(TestCodec.Slice(id, references, keyFrame, setVersion, i * 20, Math.Min(size, 900) / shape.Slices + 20));
            }

            data = TestCodec.AnnexB(units);
        }

        frame = new TestFrame
        {
            Id = id,
            References = references,
            IsKeyFrame = keyFrame,
            SetVersion = setVersion,
            Data = data,
            TemporalId = (byte)layer,
            Tl0 = tl0,
            LayerSync = sync,
            KeyIndex = useKeyIndex ? keyIndex : null,
        };
        Frames.Add(id, frame);
        for (int i = keyFrame ? 0 : layer; i < (keyFrame ? newest.Length : layer + 1); i++)
        {
            newest[i] = id;
        }

        return Packetise(frame);
    }

    private List<SentPacket> Packetise(TestFrame frame)
    {
        bool layered = shape.Layers > 1 || (shape.Encoding == VideoEncoding.Vp8 && shape.Tl0 && shape.PictureId != PictureIdKind.None && shape.Sfu);
        var encoded = new EncodedVideoFrame
        {
            Format = format,
            Data = frame.Data,
            IsKeyFrame = frame.IsKeyFrame,
            Width = 320,
            Height = 240,
            CodecInfo = new VideoCodecInfo
            {
                Vp8 = layered ? new Vp8Info { TemporalId = frame.TemporalId, Tl0PicIdx = frame.Tl0, LayerSync = frame.LayerSync } : default(Vp8Info),
            },
        };
        var limits = new RtpVideoPayloadLimits
        {
            MaxPayloadLength = shape.Encoding == VideoEncoding.H264 && shape.Mode == H264PacketizationMode.SingleNal ? 1200 : 160,
        };
        Assert.Equal(VideoCodecStatus.Success, packetizer.Begin(encoded, limits));
        var payloads = new List<byte[]>();
        byte[] buffer = new byte[1200];
        while (packetizer.TryNext(buffer, out int length, out _))
        {
            payloads.Add(buffer.AsSpan(0, length).ToArray());
        }

        var packets = new List<SentPacket>();
        if (!Forward(frame))
        {
            droppedPictures++;

            // LiveKit puts padding in the place of a dropped packet that it could not close up.
            if (Padding && random.Next(10) == 0)
            {
                packets.Add(new SentPacket(sequence++, timestamp, false, [], null));
            }

            return packets;
        }

        for (int i = 0; i < payloads.Count; i++)
        {
            byte[] payload = shape.Encoding == VideoEncoding.Vp8 ? Rewrite(payloads[i], frame) : payloads[i];
            packets.Add(new SentPacket(sequence++, timestamp, i == payloads.Count - 1, payload, frame));
            if (Padding && random.Next(60) == 0)
            {
                packets.Add(new SentPacket(sequence++, timestamp, false, [], i == payloads.Count - 1 ? null : frame));
            }
        }

        return packets;
    }

    // A forwarding unit drops the upper layers, and takes one up again only at a frame of it that refers to the base alone.
    private bool Forward(TestFrame frame)
    {
        if (!shape.Sfu)
        {
            return true;
        }

        if (random.Next(90) == 0)
        {
            targetLayer = random.Next(shape.Layers);
        }

        forwardedLayer = frame.IsKeyFrame ? targetLayer : Math.Min(forwardedLayer, targetLayer);
        if (frame.TemporalId == forwardedLayer + 1 && forwardedLayer < targetLayer && frame.LayerSync)
        {
            forwardedLayer++;
        }

        return frame.TemporalId <= forwardedLayer;
    }

    private byte[] Rewrite(byte[] payload, TestFrame frame)
    {
        Assert.True(Vp8RtpDescriptor.TryParse(payload, out Vp8RtpDescriptor descriptor, out int length));
        int pictureId = (descriptor.PictureId!.Value - droppedPictures) & 0x7FFF;
        bool longId = shape.PictureId == PictureIdKind.Long || (shape.PictureId == PictureIdKind.Mixed && pictureId > 127);
        descriptor = descriptor with
        {
            PictureId = shape.PictureId == PictureIdKind.None ? null : (ushort)(longId ? pictureId : pictureId & 0x7F),
            HasLongPictureId = shape.PictureId != PictureIdKind.None && longId,
            KeyIndex = frame.KeyIndex,
        };
        if (!shape.Tl0)
        {
            descriptor = descriptor with { Tl0PicIdx = null };
        }

        byte[] result = new byte[descriptor.Length + payload.Length - length];
        Assert.True(descriptor.TryWrite(result, out int written));
        payload.AsSpan(length).CopyTo(result.AsSpan(written));
        return result;
    }
}

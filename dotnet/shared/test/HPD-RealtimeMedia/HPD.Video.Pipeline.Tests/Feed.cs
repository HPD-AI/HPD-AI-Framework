#nullable enable

using HPD.Media.Rtp.Video;
using HPD.Media.RtpTransport;
using HPD.Video.Codecs;
using HPD.Video.Primitives;

namespace HPD.Video.Pipeline.Tests;

/// <summary>Hand-made packets into an assembler, and what comes out decoded.</summary>
internal sealed class Feed
{
    public static readonly EncodedVideoFormat Vp8Format = new() { Encoding = VideoEncoding.Vp8 };

    public static EncodedVideoFormat H264Format => TestSender.Format(new StreamShape { Encoding = VideoEncoding.H264 });

    public Feed(VideoFrameAssembler assembler) => Assembler = assembler;

    public static Feed Vp8() => new(new VideoFrameAssembler(Vp8Format));

    public static Feed H264(bool requireSets = false, params byte[][] descriptionSets) =>
        new(new VideoFrameAssembler(H264Format, requireSets, [.. descriptionSets.Select(static set => (ReadOnlyMemory<byte>)set)]));

    public VideoFrameAssembler Assembler { get; }

    public VideoKeyFrameNeeds Needs() => Assembler.TakeKeyFrameNeeds();

    public void Packet(
        long sequence,
        uint timestamp,
        bool marker,
        byte[] payload,
        int at = 0,
        RtpVideoOrientation? orientation = null,
        RtpPlayoutDelay? delay = null,
        byte[]? descriptor = null) =>
        Assembler.Insert(new VideoRtpPacket
        {
            SequenceNumber = sequence,
            Timestamp = timestamp,
            Marker = marker,
            Payload = payload,
            Arrival = DateTimeOffset.UnixEpoch.AddMilliseconds(at),
            Orientation = orientation,
            PlayoutDelay = delay,
            DependencyDescriptor = descriptor,
        });

    public void Padding(long sequence, uint timestamp = 0) => Packet(sequence, timestamp, false, []);

    /// <summary>Takes and decodes everything that may be, and returns the first sequence number of each.</summary>
    public long[] Take() => [.. TakeData().Select(static frame => frame.First)];

    public List<(long First, byte[] Data, bool KeyFrame, int Width)> TakeData()
    {
        var taken = new List<(long, byte[], bool, int)>();
        while (Assembler.TryTakeDecodable(DateTimeOffset.MinValue, out VideoAssembledFrame frame))
        {
            byte[] data = new byte[frame.DataLength];
            Assert.True(frame.TryWriteData(data, out _));
            taken.Add((frame.FirstSequenceNumber, data, frame.IsKeyFrame, frame.Width));
            Assembler.Tracker.Decoded(frame);
            Assembler.Recycle(frame);
        }

        return taken;
    }

    /// <summary>A VP8 frame of one packet, or one packet of a frame.</summary>
    public static byte[] Vp8Payload(
        bool key = false,
        int? pictureId = null,
        bool longId = true,
        int? tid = null,
        int? tl0 = null,
        bool sync = false,
        int? keyIndex = null,
        bool start = true)
    {
        var descriptor = new Vp8RtpDescriptor
        {
            StartOfPartition = start,
            PictureId = (ushort?)pictureId,
            HasLongPictureId = pictureId is not null && longId,
            TemporalId = (byte?)tid,
            Tl0PicIdx = (byte?)tl0,
            LayerSync = sync,
            KeyIndex = (byte?)keyIndex,
        };
        byte[] body = TestCodec.Vp8(1, [], key, 40);
        byte[] payload = new byte[descriptor.Length + body.Length];
        Assert.True(descriptor.TryWrite(payload, out int length));
        body.CopyTo(payload.AsSpan(length));
        return payload;
    }

    /// <summary>Sends a whole one-packet VP8 frame and returns what became decodable.</summary>
    public long[] Frame(long sequence, byte[] payload)
    {
        Packet(sequence, (uint)sequence * 3000, true, payload);
        return Take();
    }

    public static byte[] Idr(int version = 0, uint ppsId = 0, int firstMacroblock = 0) =>
        TestCodec.Slice(1, [], true, version, firstMacroblock, 30, ppsId);

    public static byte[] P(int version = 0, uint ppsId = 0) => TestCodec.Slice(2, [], false, version, 0, 30, ppsId);

    public static byte[] Stap(params byte[][] units) =>
        [0x78, .. units.SelectMany(static unit => new[] { (byte)(unit.Length >> 8), (byte)unit.Length }.Concat(unit))];

    public static byte[] FuA(byte[] unit, bool start, bool end) =>
        [(byte)((unit[0] & 0xE0) | 28), (byte)((start ? 0x80 : 0) | (end ? 0x40 : 0) | (unit[0] & 0x1F)), .. unit.AsSpan(1, unit.Length / 2)];
}

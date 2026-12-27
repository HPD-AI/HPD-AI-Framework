#nullable enable

using HPD.Video.Codecs;
using HPD.Video.Codecs.Tests;

namespace HPD.Video.Pipeline.Tests;

/// <summary>One frame of the test codec, as its encoder made it.</summary>
internal sealed class TestFrame
{
    public required int Id { get; init; }

    public required int[] References { get; init; }

    public required bool IsKeyFrame { get; init; }

    /// <summary>The version of the H.264 parameter sets the frame was encoded with; it also sets the picture's width.</summary>
    public int SetVersion { get; init; }

    public byte[] Data { get; init; } = [];

    public byte TemporalId { get; init; }

    public byte Tl0 { get; init; }

    public bool LayerSync { get; init; }

    public byte? KeyIndex { get; init; }

    public int Width => 16 * (20 + SetVersion % 64);
}

/// <summary>
/// A codec whose frames say what they need: each carries its id, the ids it refers to and the version of its parameter
/// sets, in payloads the real VP8 and H.264 packetisers split.
/// </summary>
internal static class TestCodec
{
    public static byte[] Vp8(int id, int[] references, bool keyFrame, int size)
    {
        var data = new List<byte>();
        if (keyFrame)
        {
            data.AddRange([0x10, 0, 0, 0x9D, 0x01, 0x2A, 64, 1, 240, 0]);
        }
        else
        {
            data.AddRange([0x11, 0, 0]);
        }

        data.AddRange(BitConverter.GetBytes(id));
        data.Add((byte)references.Length);
        foreach (int reference in references)
        {
            data.AddRange(BitConverter.GetBytes(reference));
        }

        AddFiller(data, id, size);
        return [.. data];
    }

    public static byte[] Sps(int version) => new SpsSpec { WidthInMbs = (uint)(20 + version % 64), HeightInMapUnits = 15 }.Build();

    public static byte[] Pps(int version, uint id = 0, uint spsId = 0) =>
        new NalBitWriter().Ue(id).Ue(spsId).Bits((uint)version, 16).ToNalUnit(0x68);

    public static byte[] Slice(int id, int[] references, bool idr, int version, int firstMacroblock, int size, uint ppsId = 0)
    {
        var data = new List<byte>(new NalBitWriter().Ue((uint)firstMacroblock).Ue(idr ? 7u : 5u).Ue(ppsId).ToNalUnit(idr ? (byte)0x65 : (byte)0x41));
        AddFiller(data, id + firstMacroblock, size);
        foreach (int reference in references)
        {
            Add35(data, reference);
        }

        data.Add((byte)(0x80 | references.Length));
        Add35(data, version);
        Add35(data, id);
        return [.. data];
    }

    public static (int Id, int Version, int[] References) ReadSlice(ReadOnlySpan<byte> unit)
    {
        int at = unit.Length;
        int id = Read35(unit, ref at);
        int version = Read35(unit, ref at);
        int[] references = new int[unit[--at] & 0x7F];
        for (int i = references.Length - 1; i >= 0; i--)
        {
            references[i] = Read35(unit, ref at);
        }

        return (id, version, references);
    }

    public static byte[] AnnexB(IEnumerable<byte[]> units) =>
        [.. units.SelectMany(static unit => new byte[] { 0, 0, 0, 1 }.Concat(unit))];

    public static List<byte[]> Units(ReadOnlySpan<byte> accessUnit)
    {
        var units = new List<byte[]>();
        foreach (ReadOnlySpan<byte> unit in H264Nal.EnumerateAnnexB(accessUnit))
        {
            units.Add(unit.ToArray());
        }

        return units;
    }

    // Never zero, so no start code and no emulation prevention comes of it.
    private static void AddFiller(List<byte> data, int seed, int size)
    {
        for (int i = data.Count; i < size; i++)
        {
            data.Add((byte)(1 + (seed * 31 + i) % 251));
        }
    }

    private static void Add35(List<byte> data, int value)
    {
        for (int shift = 28; shift >= 0; shift -= 7)
        {
            data.Add((byte)(0x80 | ((value >> shift) & 0x7F)));
        }
    }

    private static int Read35(ReadOnlySpan<byte> unit, ref int at)
    {
        at -= 5;
        int value = 0;
        for (int i = 0; i < 5; i++)
        {
            value = (value << 7) | (unit[at + i] & 0x7F);
        }

        return value;
    }
}

/// <summary>
/// The checking decoder: it fails on a reference that was not decoded, on a parameter set of another version, on a frame
/// that is not newer than the last, and on a frame that is not the bytes that were encoded.
/// </summary>
internal sealed class CheckingDecoder
{
    private readonly IReadOnlyDictionary<int, TestFrame> sent;
    private readonly VideoEncoding encoding;
    private readonly HashSet<int> decoded = [];
    private readonly Dictionary<int, int> sequenceSets = [];
    private readonly Dictionary<int, int> pictureSets = [];

    public CheckingDecoder(VideoEncoding encoding, IReadOnlyDictionary<int, TestFrame> sent)
    {
        this.encoding = encoding;
        this.sent = sent;
    }

    public int LastId { get; private set; } = -1;

    public int Count { get; private set; }

    public HashSet<int> Decoded => decoded;

    public int Decode(VideoAssembledFrame frame)
    {
        byte[] data = new byte[frame.DataLength];
        Assert.True(frame.TryWriteData(data, out int written));
        Assert.Equal(data.Length, written);
        return Decode(data, frame.IsKeyFrame, frame.Width);
    }

    public int Decode(byte[] data, bool isKeyFrame, int width)
    {
        int id;
        int[] references;
        if (encoding == VideoEncoding.Vp8)
        {
            int at = (data[0] & 1) == 0 ? 10 : 3;
            id = BitConverter.ToInt32(data, at);
            references = new int[data[at + 4]];
            for (int i = 0; i < references.Length; i++)
            {
                references[i] = BitConverter.ToInt32(data, at + 5 + 4 * i);
            }

            Assert.True(data.AsSpan().SequenceEqual(sent[id].Data), $"Frame {id} is not what was encoded.");
        }
        else
        {
            (id, references) = DecodeH264(data);
        }

        TestFrame original = sent[id];
        Assert.True(id > LastId, $"Frame {id} is not newer than {LastId}.");
        Assert.Equal(original.IsKeyFrame, isKeyFrame);
        foreach (int reference in references)
        {
            Assert.True(decoded.Contains(reference), $"Frame {id} refers to {reference}, which was not decoded.");
        }

        if (original.IsKeyFrame)
        {
            decoded.Clear();
            Assert.Equal(encoding == VideoEncoding.H264 ? original.Width : 320, width);
        }

        decoded.Add(id);
        LastId = id;
        Count++;
        return id;
    }

    private (int, int[]) DecodeH264(byte[] data)
    {
        int id = -1;
        int[] references = [];
        var picture = new List<byte[]>();
        foreach (byte[] unit in TestCodec.Units(data))
        {
            switch (unit[0] & 0x1F)
            {
                case 7:
                    Assert.True(H264Sps.TryParse(unit, out H264Sps sps));
                    sequenceSets[sps.Id] = sps.Width / 16 - 20;
                    break;

                case 8:
                    Assert.True(H264Pps.TryParse(unit, out H264Pps pps));
                    var reader = new BitReader(unit.AsSpan(1));
                    reader.UnsignedExpGolomb();
                    reader.UnsignedExpGolomb();
                    pictureSets[pps.Id] = (int)reader.Bits(16);
                    break;

                case 1 or 5:
                    (int slice, int version, int[] needed) = TestCodec.ReadSlice(unit);
                    Assert.True(H264SliceHeader.TryParse(unit[0], unit.AsSpan(1), out H264SliceHeader header));
                    Assert.True(sequenceSets.TryGetValue(0, out int sequenceVersion) && sequenceVersion == version % 64,
                        $"Frame {slice} needs SPS {version}; the decoder has {sequenceVersion}.");
                    Assert.True(pictureSets.TryGetValue(header.PpsId, out int pictureVersion) && pictureVersion == version,
                        $"Frame {slice} needs PPS {version}; the decoder has {pictureVersion}.");
                    Assert.True(id < 0 || id == slice, "Slices of two frames.");
                    id = slice;
                    references = needed;
                    picture.Add(unit);
                    break;

                default:
                    picture.Add(unit);
                    break;
            }
        }

        byte[][] original = [.. TestCodec.Units(sent[id].Data).Where(static unit => (unit[0] & 0x1F) is not (7 or 8))];
        Assert.True(original.Length == picture.Count && original.Zip(picture).All(static pair => pair.First.AsSpan().SequenceEqual(pair.Second)),
            $"Frame {id} is not whole.");
        return (id, references);
    }

    // Exp-Golomb over a set that needed no emulation prevention before its version.
    private ref struct BitReader(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> data = data;
        private int at;

        public uint Bits(int count)
        {
            uint value = 0;
            for (int i = 0; i < count; i++, at++)
            {
                value = (value << 1) | (uint)((data[at >> 3] >> (7 - (at & 7))) & 1);
            }

            return value;
        }

        public uint UnsignedExpGolomb()
        {
            int zeros = 0;
            while (Bits(1) == 0)
            {
                zeros++;
            }

            return (1u << zeros) - 1 + Bits(zeros);
        }
    }
}

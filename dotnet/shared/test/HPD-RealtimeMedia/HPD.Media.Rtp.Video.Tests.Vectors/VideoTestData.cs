#nullable enable

using HPD.Video.Codecs;

namespace HPD.Media.Rtp.Video.Tests.Vectors;

internal static class VideoTestData
{
    // Written by OpenH264: a 1280x720 Constrained Baseline sequence parameter set.
    public static readonly byte[] Sps720 = Convert.FromHexString("6742c01f8c6805005ba01e1108d4");

    public static readonly byte[] Pps = Convert.FromHexString("68ce3c80");

    public static EncodedVideoFormat Vp8Format => new() { Encoding = VideoEncoding.Vp8 };

    public static EncodedVideoFormat H264Format(H264PacketizationMode mode) => new()
    {
        Encoding = VideoEncoding.H264,
        H264 = new H264Parameters { Profile = H264Profile.ConstrainedBaseline, Level = H264Level.Level3_1, Mode = mode },
    };

    public static RtpVideoPayloadLimits Limits(int max, int first = 0, int last = 0, int single = 0) => new()
    {
        MaxPayloadLength = max,
        FirstPacketReduction = first,
        LastPacketReduction = last,
        SinglePacketReduction = single,
    };

    public static EncodedVideoFrame Frame(EncodedVideoFormat format, byte[] data, Vp8Info? vp8 = null, VideoLayerIds layers = default, int temporalLayers = 1) => new()
    {
        Format = format,
        Data = data,
        IsKeyFrame = false,
        Width = 0,
        Height = 0,
        Layers = layers,
        Dependencies = new VideoFrameDependencies(temporalLayers),
        CodecInfo = new VideoCodecInfo { Vp8 = vp8 },
    };

    // A VP8 frame whose payload header the depacketiser accepts; the rest is a running pattern.
    public static byte[] Vp8Frame(int length, bool keyFrame = false)
    {
        byte[] data = Pattern(length, 7);
        data[0] = keyFrame ? (byte)0x10 : (byte)0x11;
        if (keyFrame)
        {
            byte[] header = [0x9D, 0x01, 0x2A, 0x80, 0x02, 0x68, 0x01];
            header.CopyTo(data, 3);
        }

        return data;
    }

    // A NAL unit with no zero bytes, so that it survives Annex B framing.
    public static byte[] Nal(byte header, int length)
    {
        byte[] unit = Pattern(length, header);
        unit[0] = header;
        return unit;
    }

    public static byte[] AnnexB(params byte[][] units)
    {
        var data = new List<byte>();
        foreach (byte[] unit in units)
        {
            data.AddRange([0, 0, 0, 1]);
            data.AddRange(unit);
        }

        return [.. data];
    }

    public static byte[] StapA(byte header, params byte[][] units)
    {
        var data = new List<byte> { header };
        foreach (byte[] unit in units)
        {
            data.Add((byte)(unit.Length >> 8));
            data.Add((byte)unit.Length);
            data.AddRange(unit);
        }

        return [.. data];
    }

    public static List<(byte[] Payload, bool Marker)> Drain(IRtpVideoPacketizer packetizer)
    {
        var packets = new List<(byte[], bool)>();
        byte[] buffer = new byte[70_000];
        while (packetizer.TryNext(buffer, out int length, out bool marker))
        {
            packets.Add((buffer[..length], marker));
        }

        return packets;
    }

    // Parses every packet and concatenates what each adds to the frame.
    public static byte[] Reassemble(IRtpVideoDepacketizer depacketizer, List<(byte[] Payload, bool Marker)> packets)
    {
        byte[] frame = new byte[packets.Sum(static packet => packet.Payload.Length + 64)];
        var assembly = new RtpVideoFrameAssembly(frame);
        foreach ((byte[] payload, bool marker) in packets)
        {
            Assert.True(depacketizer.TryParse(payload, marker, out RtpVideoPacketInfo info));
            int before = assembly.Length;
            Assert.True(assembly.TryAdd(info));
            Assert.InRange(assembly.Length - before, 0, info.MaxFrameDataLength);
        }

        Assert.True(assembly.IsWhole);
        return frame[..assembly.Length];
    }

    private static byte[] Pattern(int length, int seed)
    {
        byte[] data = new byte[length];
        for (int i = 0; i < length; i++)
        {
            data[i] = (byte)(((i + seed) % 251) + 1);
        }

        return data;
    }
}

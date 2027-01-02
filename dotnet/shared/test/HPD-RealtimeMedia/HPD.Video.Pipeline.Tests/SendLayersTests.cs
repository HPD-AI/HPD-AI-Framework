#nullable enable

using HPD.Media.Rtp.Video;
using HPD.Video.Codecs;

namespace HPD.Video.Pipeline.Tests;

/// <summary>Temporal layers as they are sent, with and without the dependency descriptor (design V-S7 sections 5.2 and 6.3).</summary>
public sealed class SendLayersTests
{
    [Fact]
    public async Task ADescriptor_SaysOfEachPacketWhatItIs_AndNoPacketGrowsPastItsSize()
    {
        await using SendRig rig = await SendRig.CreateAsync(new RigOptions { Descriptor = true });
        rig.Encoding(static encoding => encoding with { ScalabilityMode = "L1T3" });
        rig.Codecs.Size = static key => key ? 9_000 : 2_500;
        await rig.SourceAsync(1, 640, 360);

        RtpFrameDependencyStructure? structure = null;
        var layers = new List<int>();
        ushort? number = null;
        foreach (WireFrame frame in rig.Frames)
        {
            Assert.True(frame.Packets.Count > 1);
            for (int i = 0; i < frame.Packets.Count; i++)
            {
                WirePacket packet = frame.Packets[i];
                Assert.InRange(packet.Length, 1, 1200);
                Assert.True(RtpDependencyDescriptor.TryRead(packet.Descriptor, structure, out RtpDependencyDescriptor read));
                structure = read.AttachedStructure ?? structure;
                Assert.Equal((i == 0, i == frame.Packets.Count - 1), (read.StartOfFrame, read.EndOfFrame));
                Assert.Equal(layers.Count == 0 && i == 0, read.AttachedStructure is not null);
                Assert.Equal((640, 360), (read.Width, read.Height));
                Assert.Equal(number is { } last ? (ushort)(last + (i == 0 ? 1 : 0)) : read.FrameNumber, read.FrameNumber);
                number = read.FrameNumber;
                if (i == 0)
                {
                    layers.Add(read.TemporalId);
                }
            }
        }

        Assert.InRange(layers.Count, 28, 31);
        Assert.Equal(Enumerable.Range(0, layers.Count).Select(static i => (i % 4) switch { 0 => 0, 2 => 1, _ => 2 }), layers);

        // About as large as they may be: the room for the longer first descriptor is taken from that packet alone.
        Assert.InRange(rig.Frames[0].Packets.Max(static packet => packet.Length), 1100, 1200);
    }

    [Theory]
    [InlineData("L1T3", false)]
    [InlineData(null, true)]
    [InlineData("L1T1", true)]
    public async Task WithoutLayers_OrWithoutTheExtension_NoneIsSent(string? mode, bool negotiated)
    {
        await using SendRig rig = await SendRig.CreateAsync(new RigOptions { Descriptor = negotiated });
        rig.Encoding(encoding => encoding with { ScalabilityMode = mode });
        await rig.SourceAsync(1, 640, 360);

        Assert.True(rig.Packets.Count >= 5);
        Assert.All(rig.Packets, static packet => Assert.Null(packet.Descriptor));
    }

    // What a server on the way leaves out by the descriptor alone is missed by nobody: the receiving half decodes all of the rest.
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task AServerThatLeavesUpperLayersOut_LeavesAStreamThatDecodesWhole(int kept)
    {
        await using SendRig rig = await SendRig.CreateAsync(new RigOptions { Descriptor = true });
        rig.Encoding(static encoding => encoding with { ScalabilityMode = "L1T3" });
        await rig.SourceAsync(2, 640, 360);

        var assembler = new VideoFrameAssembler(Feed.Vp8Format);
        var decoder = new CheckingDecoder(VideoEncoding.Vp8, rig.Codecs.Frames);
        RtpFrameDependencyStructure? structure = null;
        long sequence = 10;
        int forwarded = 0;
        foreach (WirePacket packet in rig.Packets)
        {
            Assert.True(RtpDependencyDescriptor.TryRead(packet.Descriptor, structure, out RtpDependencyDescriptor read));
            structure = read.AttachedStructure ?? structure;
            if (read.TemporalId > kept)
            {
                continue;
            }

            forwarded += read.EndOfFrame ? 1 : 0;
            assembler.Insert(new VideoRtpPacket
            {
                SequenceNumber = sequence++,
                Timestamp = packet.Timestamp,
                Marker = packet.Marker,
                Payload = packet.Payload,
                Arrival = DateTimeOffset.UnixEpoch,
                DependencyDescriptor = packet.Descriptor,
            });
            while (assembler.TryTakeDecodable(DateTimeOffset.MinValue, out VideoAssembledFrame frame))
            {
                decoder.Decode(frame.Buffer.AsSpan(0, frame.Length).ToArray(), frame.IsKeyFrame, frame.IsKeyFrame ? 320 : 0);
                assembler.Tracker.Decoded(frame);
                assembler.Recycle(frame);
            }
        }

        Assert.Equal(forwarded, decoder.Count);
        Assert.InRange(forwarded / (double)rig.Frames.Count, (0.25 * (1 << kept)) - 0.02, (0.25 * (1 << kept)) + 0.02);
        Assert.Equal(VideoKeyFrameNeeds.None, assembler.TakeKeyFrameNeeds());
    }
}

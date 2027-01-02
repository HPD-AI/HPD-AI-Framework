#nullable enable

using System.Buffers.Binary;

namespace HPD.Video.Pipeline.Tests;

/// <summary>Design section 7: nothing is allocated per packet or per frame, from the datagram to the sink.</summary>
[Collection(nameof(AllocationCollection))]
public sealed class AllocationTests
{
    // The second row maps every frame onto a call's timeline (design section 5.3); the third drops every other frame for a
    // frame rate that was asked for.
    [ReleaseOnlyTheory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(false, 15.0)]
    public void TheSteadyReceiveHalfAllocatesNothing(bool timeline, double? maxFrameRate)
    {
        using PipelineKit kit = PipelineKit.Create(roundTrip: 40, timeline: timeline);
        kit.Sink.Records = false;
        kit.Pipeline.SetReceiving(false, maxFrameRate);
        int share = maxFrameRate is null ? 1 : 2;
        byte[] keyFrame = Vp8Peer.Payload(1, true, TestCodec.Vp8(1, [], true, 1100));
        byte[] delta = Vp8Peer.Payload(1, true, TestCodec.Vp8(2, [], false, 1100));
        byte[] rest = Vp8Peer.Payload(1, false, new byte[1100]);
        long sequence = 0;
        int frame = 0;

        // Thirty frames a second; every thirtieth a keyframe of forty packets, the others of three.
        void Frames(int count)
        {
            for (int end = frame + count; frame < end; frame++)
            {
                bool key = frame % 30 == 0;
                int size = key ? 40 : 3;
                for (int i = 0; i < size; i++)
                {
                    byte[] payload = i > 0 ? rest : key ? keyFrame : delta;

                    // The 15-bit PictureID of the descriptor.
                    BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(2), (ushort)(0x8000 | (frame + 1)));
                    kit.Deliver((frame * Vp8Peer.Interval) + (i * 0.1), sequence++, (uint)frame * 3000, i == size - 1, payload);
                }

                if (timeline && frame == 0)
                {
                    kit.SenderReport(500, 0);
                }
            }
        }

        Frames(900);
        Assert.Equal(900 / share, kit.Sink.Count);

        // The runtime allocates a little of its own now and then, when it compiles a method again. So several windows are
        // measured: one that allocated nothing shows that no packet and no frame does.
        long[] windows = new long[5];
        for (int window = 0; window < windows.Length; window++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            Frames(300);
            windows[window] = GC.GetAllocatedBytesForCurrentThread() - before;
        }

        Assert.Equal(2400 / share, kit.Sink.Count);
        string measured = $"Bytes allocated in windows of 300 frames and 1270 packets: {string.Join(", ", windows)}.";
        Assert.True(windows.Contains(0), measured);
        Assert.True(windows.Sum() < 8 * 1024, measured);
    }

    // Every packet has a descriptor, and every picture may have three sizes. A structure, which comes with a keyframe, is kept as an object:
    // so there is one keyframe here, as in a call where nothing is lost.
    [ReleaseOnlyTheory]
    [InlineData(1, 3)]
    [InlineData(3, 3)]
    public void TheSteadyReceiveHalfAllocatesNothing_ForLayersWithDescriptors(int spatial, int temporal)
    {
        using PipelineKit kit = PipelineKit.Create(roundTrip: 40);
        kit.Sink.Records = false;
        var sender = new LayeredSender(spatial, temporal, keyOnly: false, new Random(1)) { PacketsPerFrame = 2 };
        LayeredPacket[][] pictures = [.. Enumerable.Range(0, 2100).Select(_ => sender.Next().ToArray())];
        int at = 0;

        void Pictures(int count)
        {
            for (int end = at + count; at < end; at++)
            {
                foreach (LayeredPacket packet in pictures[at])
                {
                    kit.Deliver(at * 1000.0 / 30, packet.Sequence, packet.Timestamp, packet.Marker, packet.Payload, descriptor: packet.Descriptor);
                }
            }
        }

        Pictures(600);
        Assert.Equal(600, kit.Sink.Count);
        long[] windows = new long[5];
        for (int window = 0; window < windows.Length; window++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            Pictures(300);
            windows[window] = GC.GetAllocatedBytesForCurrentThread() - before;
        }

        Assert.Equal(2100, kit.Sink.Count);
        string measured = $"Bytes allocated in windows of 300 pictures: {string.Join(", ", windows)}.";
        Assert.True(windows.Contains(0), measured);
        Assert.True(windows.Sum() < 8 * 1024, measured);
    }
}

#nullable enable

using HPD.Video.Codecs;

namespace HPD.Video.Pipeline.Tests;

/// <summary>Hostile input and the steady state.</summary>
public sealed class RobustnessTests
{
    [Theory]
    [InlineData(VideoEncoding.Vp8)]
    [InlineData(VideoEncoding.H264)]
    public void RandomPacketsNeitherThrowNorGrowPastTheBounds(VideoEncoding encoding)
    {
        for (int seed = 0; seed < 40; seed++)
        {
            var random = new Random(seed);
            var assembler = new VideoFrameAssembler(TestSender.Format(new StreamShape { Encoding = encoding }));
            long sequence = 1000;
            uint timestamp = 0;
            byte[] buffer = new byte[VideoFrameAssembler.MaxPayloadBytes + 100];
            long[] missing = new long[32];
            for (int i = 0; i < 4000; i++)
            {
                sequence += random.Next(40) == 0 ? random.Next(-6000, 6000) : random.Next(-3, 5);
                if (random.Next(4) == 0)
                {
                    timestamp = random.Next(20) == 0 ? (uint)random.NextInt64(uint.MaxValue) : timestamp + 3000;
                }

                int length = random.Next(100) == 0 ? random.Next(buffer.Length) : random.Next(60);
                Span<byte> payload = buffer.AsSpan(0, length);
                random.NextBytes(payload);
                if (length > 4 && random.Next(3) > 0)
                {
                    // Something the depacketiser reads, with random content.
                    if (encoding == VideoEncoding.Vp8)
                    {
                        payload[0] = (byte)(random.Next(2) == 0 ? 0x90 : 0x80);
                        payload[1] = (byte)(random.Next(16) << 4);
                    }
                    else
                    {
                        ReadOnlySpan<byte> headers = [0x67, 0x68, 0x65, 0x41, 0x78, 0x7C, 0x06, 0x09];
                        payload[0] = headers[random.Next(headers.Length)];
                        payload[1] = (byte)(random.Next(256) & (random.Next(2) == 0 ? 0xC5 : 0xFF));
                    }
                }

                assembler.Insert(new VideoRtpPacket
                {
                    SequenceNumber = sequence,
                    Timestamp = timestamp,
                    Marker = random.Next(3) == 0,
                    Payload = payload,
                    Arrival = DateTimeOffset.UnixEpoch,
                    Skipped = random.Next(30) == 0,
                });
                while (assembler.TryTakeDecodable(DateTimeOffset.MinValue, out VideoAssembledFrame frame))
                {
                    byte[] data = new byte[frame.DataLength];
                    Assert.True(frame.TryWriteData(data, out _));
                    assembler.Tracker.Decoded(frame);
                    assembler.Recycle(frame);
                }

                assembler.TakeKeyFrameNeeds();
                assembler.CopyBlockingSequenceNumbers(missing);
                Assert.True(assembler.WaitingFrames <= VideoFrameAssembler.MaxWaitingFrames);
                Assert.True(assembler.BufferedBytes is >= 0 and <= VideoFrameAssembler.MaxWaitingBytes);
                Assert.True(assembler.RetainedBytes <= VideoFrameAssembler.MaxWaitingBytes);
                Assert.True(assembler.SlotCount <= VideoFrameAssembler.MaxSlots);
            }
        }
    }

    // A 30-packet keyframe and then deltas of three packets, one of them out of order: nothing is allocated once warm.
    [Theory]
    [InlineData(VideoEncoding.Vp8)]
    [InlineData(VideoEncoding.H264)]
    public void SteadyStateAllocatesNothingPerPacketOrFrame(VideoEncoding encoding)
    {
        var assembler = new VideoFrameAssembler(TestSender.Format(new StreamShape { Encoding = encoding }));
        byte[][] key;
        byte[][] delta;
        if (encoding == VideoEncoding.Vp8)
        {
            byte[] filler = new byte[1100];
            key = [.. Enumerable.Range(0, 30).Select(i => (byte[])[.. Feed.Vp8Payload(key: i == 0, pictureId: 0, tid: 0, tl0: 0, start: i == 0), .. filler])];
            delta = [.. Enumerable.Range(0, 3).Select(i => (byte[])[.. Feed.Vp8Payload(pictureId: 0, tid: 0, tl0: 0, start: i == 0), .. filler])];
        }
        else
        {
            byte[] slice = TestCodec.Slice(1, [], true, 0, 0, 2000);
            key = [Feed.Stap(TestCodec.Sps(0), TestCodec.Pps(0)), .. Enumerable.Range(0, 29).Select(i => Fragment(slice, i == 0, i == 28))];
            byte[] inter = TestCodec.Slice(2, [], false, 0, 0, 2000);
            delta = [.. Enumerable.Range(0, 3).Select(i => Fragment(inter, i == 0, i == 2))];
        }

        long sequence = 0;
        int picture = 0;
        int decoded = 0;

        void Send(byte[][] packets, bool swap)
        {
            picture++;
            for (int i = 0; i < packets.Length; i++)
            {
                int index = swap && i < 2 ? 1 - i : i;
                byte[] payload = packets[index];
                if (encoding == VideoEncoding.Vp8)
                {
                    // The 15-bit PictureID and the TL0PICIDX of this frame.
                    payload[2] = (byte)(0x80 | (picture >> 8));
                    payload[3] = (byte)picture;
                    payload[4] = (byte)picture;
                }

                assembler.Insert(new VideoRtpPacket
                {
                    SequenceNumber = sequence + index,
                    Timestamp = (uint)picture * 3000,
                    Marker = index == packets.Length - 1,
                    Payload = payload,
                    Arrival = DateTimeOffset.UnixEpoch,
                });
                while (assembler.TryTakeDecodable(DateTimeOffset.MinValue, out VideoAssembledFrame frame))
                {
                    assembler.Tracker.Decoded(frame);
                    assembler.Recycle(frame);
                    decoded++;
                }

                assembler.TakeKeyFrameNeeds();
            }

            sequence += packets.Length;
        }

        void Run()
        {
            for (int i = 0; i < 20; i++)
            {
                Send(key, swap: false);
                for (int j = 0; j < 100; j++)
                {
                    Send(delta, swap: j % 10 == 0);
                }
            }
        }

        Run();
        int before = decoded;
        long allocated = GC.GetAllocatedBytesForCurrentThread();
        Run();
        allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;

        Assert.Equal(20 * 101, decoded - before);
        Assert.Equal(0, allocated);
    }

    // A keyframe whose sets are stored: the prefix is written without allocating.
    [Fact]
    public void AddingStoredSetsAllocatesNothing()
    {
        var feed = Feed.H264(descriptionSets: [TestCodec.Sps(0), TestCodec.Pps(0)]);
        byte[] first = Feed.Stap(TestCodec.Sps(0), TestCodec.Pps(0), Feed.Idr());
        byte[] bare = Feed.Idr();
        byte[] destination = new byte[4096];
        long sequence = 0;
        feed.Packet(sequence++, 0, true, first);
        feed.Take();

        void Run()
        {
            for (int i = 0; i < 2000; i++)
            {
                feed.Packet(sequence, (uint)sequence * 3000, true, bare);
                sequence++;
                Assert.True(feed.Assembler.TryTakeDecodable(DateTimeOffset.MinValue, out VideoAssembledFrame frame));
                Assert.True(frame.PrefixLength > 0);
                frame.TryWriteData(destination, out _);
                feed.Assembler.Tracker.Decoded(frame);
                feed.Assembler.Recycle(frame);
            }
        }

        Run();
        long allocated = GC.GetAllocatedBytesForCurrentThread();
        Run();
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - allocated);
    }

    private static byte[] Fragment(byte[] unit, bool start, bool end) =>
        [(byte)((unit[0] & 0xE0) | 28), (byte)((start ? 0x80 : 0) | (end ? 0x40 : 0) | (unit[0] & 0x1F)), .. unit.AsSpan(1, 1000)];
}

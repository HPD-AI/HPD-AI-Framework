#nullable enable

using HPD.Media.Rtp.Video;
using HPD.Video.Codecs;

namespace HPD.Video.Pipeline.Tests;

/// <summary>Pictures in several sizes in one stream, which dependency descriptors describe (design V-S7 section 6).</summary>
public sealed class LayeredTests
{
    private const int Hold = 150;

    [Fact]
    public void TheLayersOfAPicture_AreTakenTogether_TheLowestFirst()
    {
        var sender = new LayeredSender(3, 1, keyOnly: false, new Random(1)) { PacketsPerFrame = 2 };
        Feed feed = Feed.Vp8();
        List<LayeredPacket> key = sender.Next();
        List<LayeredPacket> delta = sender.Next();
        Assert.Equal(6, key.Count);

        foreach (LayeredPacket packet in key)
        {
            Assert.False(feed.Assembler.TryTakeDecodable(At(packet.Time - 1), out _));
            Insert(feed, packet);
        }

        VideoAssembledFrame picture = Take(feed, 0);
        Assert.Equal((true, 3, 6, 1280, 720), (picture.IsKeyFrame, picture.LayerCount, picture.PacketCount, picture.Width, picture.Height));
        Assert.Equal([0, 1, 2], sender.Read(picture));
        Done(feed, picture);

        foreach (LayeredPacket packet in delta)
        {
            Insert(feed, packet);
        }

        picture = Take(feed, 0);
        Assert.False(picture.IsKeyFrame);
        Assert.Equal([3, 4, 5], sender.Read(picture));
        Done(feed, picture);
        Assert.Equal(VideoKeyFrameNeeds.None, feed.Needs());
    }

    [Fact]
    public void AMissingLargerLayer_IsWaitedFor_AndThenTheSmallerPictureGoesOnWithoutIt()
    {
        var sender = new LayeredSender(3, 1, keyOnly: false, new Random(1));
        Feed feed = Feed.Vp8();
        Whole(feed, sender);
        List<LayeredPacket> second = sender.Next();
        Insert(feed, second[0]);
        Insert(feed, second[2]);

        Assert.False(feed.Assembler.TryTakeDecodable(At(second[0].Time - 1), out _));
        Assert.Equal(At(second[0].Time), feed.Assembler.HeldForLayersSince);

        VideoAssembledFrame picture = Take(feed, second[0].Time + Hold);
        Assert.Null(feed.Assembler.HeldForLayersSince);
        Assert.Equal([3], sender.Read(picture));
        Done(feed, picture);

        // The largest builds on the one that is missing: it went, and only a keyframe brings it back.
        Assert.Equal(VideoKeyFrameNeeds.MissingReference, feed.Needs());
        List<LayeredPacket> third = sender.Next();
        third.ForEach(packet => Insert(feed, packet));
        picture = Take(feed, 0);
        Assert.Equal([6], sender.Read(picture));
        Done(feed, picture);
        Assert.Equal(VideoKeyFrameNeeds.None, feed.Needs());

        sender.KeyFrameRequested = true;
        Assert.Equal([9, 10, 11], Whole(feed, sender));
    }

    [Fact]
    public void ALayerThatComesAfterItsPictureWentOn_IsDecodedForWhatRefersToIt_WhileNothingNewerWas()
    {
        var sender = new LayeredSender(2, 1, keyOnly: false, new Random(1));
        Feed feed = Feed.Vp8();
        Whole(feed, sender);
        List<LayeredPacket> second = sender.Next();
        Insert(feed, second[0]);
        VideoAssembledFrame picture = Take(feed, second[0].Time + Hold);
        Assert.Equal([2], sender.Read(picture));
        Done(feed, picture);

        Insert(feed, second[1]);
        picture = Take(feed, 0);
        Assert.Equal([3], sender.Read(picture));
        Done(feed, picture);

        Assert.Equal([4, 5], Whole(feed, sender));
        Assert.Equal(VideoKeyFrameNeeds.None, feed.Needs());
    }

    [Fact]
    public void WhereLayersReferToEachOtherAtKeyFramesOnly_ALostSmallerLayerHoldsNothingUp()
    {
        var sender = new LayeredSender(3, 1, keyOnly: true, new Random(1));
        Feed feed = Feed.Vp8();
        Whole(feed, sender);
        List<LayeredPacket> second = sender.Next();
        Insert(feed, second[0]);
        Insert(feed, second[2]);

        VideoAssembledFrame picture = Take(feed, 0);
        Assert.Equal([3, 5], sender.Read(picture));
        Done(feed, picture);

        // A server on the way may leave the smaller ones out for good.
        List<LayeredPacket> third = sender.Next();
        Insert(feed, third[2] with { Sequence = third[0].Sequence });
        picture = Take(feed, 0);
        Assert.Equal([8], sender.Read(picture));
    }

    [Fact]
    public void PacketsBeforeTheStructure_WaitForIt_AndAStreamWithoutOneAsksForAKeyFrame()
    {
        var sender = new LayeredSender(2, 1, keyOnly: false, new Random(1));
        Feed feed = Feed.Vp8();
        List<LayeredPacket> key = sender.Next();
        List<LayeredPacket> delta = sender.Next();
        Insert(feed, delta[0]);
        Assert.Equal(VideoKeyFrameNeeds.None, feed.Needs());
        Insert(feed, delta[1]);
        Assert.Equal(VideoKeyFrameNeeds.NoKeyFrame, feed.Needs());
        Insert(feed, key[1]);
        Assert.False(feed.Assembler.TryTakeDecodable(DateTimeOffset.MaxValue, out _));

        Insert(feed, key[0]);

        foreach (int[] expected in new int[][] { [0, 1], [2, 3] })
        {
            VideoAssembledFrame picture = Take(feed, 0);
            Assert.Equal(expected, sender.Read(picture));
            Done(feed, picture);
        }
    }

    public static TheoryData<int, int, bool, bool> Shapes()
    {
        var data = new TheoryData<int, int, bool, bool>();
        foreach (int spatial in new[] { 1, 2, 3 })
        {
            foreach (int temporal in new[] { 1, 2, 3 })
            {
                foreach (bool keyOnly in new[] { false, true })
                {
                    data.Add(spatial, temporal, keyOnly, false);
                    data.Add(spatial, temporal, keyOnly, true);
                }
            }
        }

        return data;
    }

    // No picture is ever built on one that was not decoded, whatever is lost, late, repaired or left out on the way; and once the
    // network is clean again, every layer that is sent is seen.
    [Theory]
    [MemberData(nameof(Shapes))]
    public void UnderLossAndReordering_EveryLayerThatIsDecoded_HasItsReferences(int spatial, int temporal, bool keyOnly, bool server)
    {
        for (int seed = 0; seed < 40; seed++)
        {
            Run(spatial, temporal, keyOnly, server, seed);
        }
    }

    private static void Run(int spatial, int temporal, bool keyOnly, bool server, int seed)
    {
        const int Pictures = 400;
        const int CleanFrom = 300;
        var random = new Random(seed);
        var sender = new LayeredSender(spatial, temporal, keyOnly, random) { PacketsPerFrame = 1 + random.Next(3), IsForwarded = server };
        double loss = random.NextDouble() * 0.2;
        double repair = random.NextDouble();
        Feed feed = Feed.Vp8();
        var network = new PriorityQueue<LayeredPacket, (int, long)>();
        var lastOfEach = new Dictionary<int, int>();
        int requestAt = int.MaxValue;
        long order = 0;
        string what = $"{spatial} sizes, {temporal} rates, {(keyOnly ? "at keyframes" : "always")}, seed {seed}";
        for (int now = 0; now < (Pictures * 33) + 1000; now++)
        {
            if (now % 33 == 0 && now / 33 < Pictures)
            {
                bool clean = now / 33 >= CleanFrom;
                sender.Settles = clean;
                if (requestAt <= now)
                {
                    sender.KeyFrameRequested = true;
                    requestAt = int.MaxValue;
                }

                foreach (LayeredPacket packet in sender.Next())
                {
                    bool lost = !clean && random.NextDouble() < loss;
                    if (!lost || random.NextDouble() < repair)
                    {
                        network.Enqueue(packet, (now + 5 + (clean ? 0 : random.Next(12)) + (lost ? 60 + random.Next(120) : 0), order++));
                    }
                }
            }

            while (network.TryPeek(out LayeredPacket? next, out (int Time, long) at) && at.Time <= now)
            {
                network.Dequeue();
                Insert(feed, next with { Time = now });
            }

            while (feed.Assembler.TryTakeDecodable(At(now - Hold), out VideoAssembledFrame picture))
            {
                int[] ids = sender.Read(picture);
                lastOfEach[sender.Frames[ids[0]].Picture] = sender.Frames[ids[^1]].Spatial;
                Done(feed, picture);
            }

            if (feed.Needs() != VideoKeyFrameNeeds.None || (now % 1000 == 999 && now / 33 - lastOfEach.Keys.DefaultIfEmpty(-100).Max() > 20))
            {
                requestAt = Math.Min(requestAt, now + 50);
            }
        }

        // The last two seconds: every picture, and each in the largest size that was sent of it.
        for (int picture = Pictures - 60; picture < Pictures; picture++)
        {
            if (sender.LargestSent.TryGetValue(picture, out int largest))
            {
                Assert.True(lastOfEach.TryGetValue(picture, out int shown), $"{what}: picture {picture} was not decoded");
                Assert.True(shown == largest, $"{what}: picture {picture} was decoded in size {shown} of {largest}");
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WhileTheLargestLayerIsLost_NoPictureIsMissed_AndItIsBackWithTheNextKeyFrame(bool keyOnly)
    {
        var sender = new LayeredSender(3, 3, keyOnly, new Random(3));
        Feed feed = Feed.Vp8();
        int pictures = 0;
        int next = 0;
        for (int i = 0; i < 120; i++)
        {
            bool lost = i is >= 30 and < 90;
            foreach (LayeredPacket packet in sender.Next())
            {
                if (!lost || packet.Spatial < 2)
                {
                    Insert(feed, packet);
                }
            }

            sender.KeyFrameRequested = i == 90;
            while (feed.Assembler.TryTakeDecodable(At((i * 33) + 33 - Hold), out VideoAssembledFrame picture))
            {
                int[] ids = sender.Read(picture);
                int of = sender.Frames[ids[0]].Picture;

                // A keyframe goes before the few pictures that still wait for their largest layer, as it does before any that wait.
                Assert.True(of == next || (of == 91 && picture.IsKeyFrame), $"picture {of} after {next - 1}");
                next = of + 1;
                pictures++;
                Assert.InRange(i - of, 0, 5);
                Assert.Equal(of is < 30 or > 90 ? 2 : 1, sender.Frames[ids[^1]].Spatial);
                Done(feed, picture);
            }
        }

        Assert.InRange(pictures, 110, 120);
    }

    // The whole receive half, behind a transport: a picture is shown once, and the largest layer's repair does not make it wait for ever.
    [Theory]
    [InlineData(1, 3, true)]
    [InlineData(3, 1, false)]
    [InlineData(3, 3, true)]
    public void TheReceiveHalf_ShowsEachPictureOnce_AndRecoversFromLoss(int spatial, int temporal, bool keyOnly)
    {
        for (int seed = 0; seed < 6; seed++)
        {
            var random = new Random(seed);
            var sender = new LayeredSender(spatial, temporal, keyOnly, random) { PacketsPerFrame = 2 };
            using PipelineKit kit = PipelineKit.Create(roundTrip: 40);
            Exception? wrong = null;
            var largest = new Dictionary<int, int>();
            kit.Decoder.OnDecode = (data, isKeyFrame, _) =>
            {
                try
                {
                    int[] ids = sender.Read(data.ToArray(), isKeyFrame);
                    largest[sender.Frames[ids[0]].Picture] = sender.Frames[ids[^1]].Spatial;
                }
                catch (Exception exception)
                {
                    wrong ??= exception;
                    throw;
                }

                return HPD.Video.Codecs.VideoCodecStatus.Success;
            };
            var network = new PriorityQueue<LayeredPacket, (double, long)>();
            long order = 0;
            long asked = 0;
            const int Pictures = 600;
            for (int i = 0; i < Pictures; i++)
            {
                double at = i * 1000.0 / 30;
                if (kit.PictureLossIndications > asked)
                {
                    asked = kit.PictureLossIndications;
                    sender.KeyFrameRequested = true;
                }

                foreach (LayeredPacket packet in sender.Next())
                {
                    bool lost = i < Pictures - 90 && random.NextDouble() < 0.04;
                    if (!lost || random.Next(3) > 0)
                    {
                        network.Enqueue(packet, (at + 20 + random.Next(6) + (lost ? 50 + random.Next(60) : 0), order++));
                    }
                }

                while (network.TryPeek(out LayeredPacket? next, out (double Time, long) head) && head.Time < at + (1000.0 / 30))
                {
                    network.Dequeue();
                    kit.Deliver(head.Time, next.Sequence, next.Timestamp, next.Marker, next.Payload, descriptor: next.Descriptor);
                    if (wrong is not null)
                    {
                        throw new InvalidOperationException($"Seed {seed}, picture {i}: {wrong.Message}", wrong);
                    }
                }
            }

            kit.RunUntil((Pictures * 1000.0 / 30) + 1000);
            uint[] shown = [.. kit.Sink.Frames.Select(static frame => frame.Rtp)];
            Assert.Equal(shown.Distinct().Count(), shown.Length);
            Assert.InRange(shown.Length, Pictures * 85 / 100, Pictures);
            Assert.All(Enumerable.Range(Pictures - 60, 55), picture => Assert.Equal(spatial - 1, largest.GetValueOrDefault(picture, -1)));
        }
    }

    // Whatever a descriptor says, nothing throws and nothing grows past its bounds.
    [Fact]
    public void DamagedDescriptors_NeitherThrowNorGrowPastTheBounds()
    {
        for (int seed = 0; seed < 60; seed++)
        {
            var random = new Random(seed);
            var sender = new LayeredSender(1 + random.Next(3), 1 + random.Next(3), random.Next(2) == 0, random);
            Feed feed = Feed.Vp8();
            for (int i = 0; i < 400; i++)
            {
                sender.KeyFrameRequested |= random.Next(20) == 0;
                foreach (LayeredPacket packet in sender.Next())
                {
                    byte[] descriptor = [.. packet.Descriptor];
                    for (int flips = random.Next(4) == 0 ? 1 + random.Next(4) : 0; flips > 0; flips--)
                    {
                        descriptor[random.Next(descriptor.Length)] ^= (byte)(1 << random.Next(8));
                    }

                    if (random.Next(40) == 0)
                    {
                        descriptor = descriptor[..random.Next(descriptor.Length)];
                    }

                    if (random.Next(10) != 0)
                    {
                        Insert(feed, packet with { Descriptor = descriptor, Sequence = packet.Sequence + (random.Next(20) == 0 ? random.Next(-3, 4) : 0) });
                    }
                }

                while (feed.Assembler.TryTakeDecodable(At((i * 33) - Hold), out VideoAssembledFrame picture))
                {
                    byte[] data = new byte[picture.DataLength];
                    Assert.True(picture.TryWriteData(data, out _));
                    Assert.InRange(picture.LayerCount, 1, VideoAssembledFrame.MaxLayers);
                    Done(feed, picture);
                }

                feed.Needs();
                Assert.True(feed.Assembler.WaitingFrames <= VideoFrameAssembler.MaxWaitingFrames);
                Assert.True(feed.Assembler.BufferedBytes is >= 0 and <= VideoFrameAssembler.MaxWaitingBytes);
                Assert.True(feed.Assembler.SlotCount <= VideoFrameAssembler.MaxSlots);
            }
        }
    }

    private static int[] Whole(Feed feed, LayeredSender sender)
    {
        sender.Next().ForEach(packet => Insert(feed, packet));
        VideoAssembledFrame picture = Take(feed, 0);
        int[] ids = sender.Read(picture);
        Done(feed, picture);
        return ids;
    }

    private static DateTimeOffset At(int milliseconds) => DateTimeOffset.UnixEpoch.AddMilliseconds(milliseconds);

    private static void Insert(Feed feed, LayeredPacket packet) =>
        feed.Packet(packet.Sequence, packet.Timestamp, packet.Marker, packet.Payload, packet.Time, descriptor: packet.Descriptor);

    private static VideoAssembledFrame Take(Feed feed, int now)
    {
        Assert.True(feed.Assembler.TryTakeDecodable(now == 0 ? DateTimeOffset.MinValue : At(now - Hold + 1), out VideoAssembledFrame picture));
        return picture;
    }

    private static void Done(Feed feed, VideoAssembledFrame picture)
    {
        feed.Assembler.Tracker.Decoded(picture);
        feed.Assembler.Recycle(picture);
    }
}

internal sealed record LayeredPacket(long Sequence, uint Timestamp, bool Marker, byte[] Payload, byte[] Descriptor, int Spatial, int Time);

internal sealed record LayeredFrame(int Id, int Picture, int Spatial, int[] References, bool IsKeyFrame, byte[] Data);

/// <summary>
/// A sender of pictures in several sizes and rates, whose frames are numbered from zero, and the check of what comes out. Forwarded, a
/// server on the way leaves layers out, closes the sequence numbers, and takes larger sizes up again at a keyframe only.
/// </summary>
internal sealed class LayeredSender(int spatialLayers, int temporalLayers, bool keyOnly, Random random)
{
    private readonly VideoTemporalPattern pattern = new((VideoScalabilityMode)(temporalLayers - 1));
    private readonly HashSet<int> decoded = [];
    private readonly ushort numberOffset = (ushort)random.Next(0x10000);
    private int pictures;
    private int lastRead = -1;
    private long sequence = random.Next(3) == 0 ? 0 : random.Next(70_000);
    private int templateOffset;
    private int forwardedSpatial = spatialLayers - 1;
    private int targetSpatial = spatialLayers - 1;
    private int forwardedTemporal = temporalLayers - 1;

    public bool KeyFrameRequested { get; set; } = true;

    public int PacketsPerFrame { get; init; } = 1;

    public bool IsForwarded { get; init; }

    /// <summary>
    /// The server keeps to its choice. Where layers refer to each other at keyframes only, a smaller one may long be broken beneath a larger
    /// one that is whole: going down to it then takes a keyframe.
    /// </summary>
    public bool Settles { get; set; }

    public List<LayeredFrame> Frames { get; } = [];

    /// <summary>The largest size of each picture that the receiver is sent.</summary>
    public Dictionary<int, int> LargestSent { get; } = [];

    public List<LayeredPacket> Next()
    {
        int picture = pictures++;
        bool key = KeyFrameRequested;
        KeyFrameRequested = false;
        VideoTemporalStep step = pattern.Next(key);
        pattern.Encoded(key);
        if (key)
        {
            templateOffset = (templateOffset + (spatialLayers * temporalLayers)) % 64;
        }

        Choose(key, step.Layers);
        var packets = new List<LayeredPacket>();
        for (int spatial = 0; spatial < spatialLayers; spatial++)
        {
            int id = Frames.Count;
            var references = new List<int>();
            if (spatial > 0 && (key || !keyOnly))
            {
                references.Add(id - 1);
            }

            for (int i = 0; i < step.Dependencies.ReferenceCount; i++)
            {
                references.Add(id - (step.Dependencies.GetReference(i) * spatialLayers));
            }

            var frame = new LayeredFrame(id, picture, spatial, [.. references], key && spatial == 0,
                TestCodec.Vp8(id, [.. references], key && spatial == 0, 60 + random.Next(200)));
            Frames.Add(frame);
            if (spatial > forwardedSpatial || step.Layers.TemporalId > forwardedTemporal)
            {
                continue;
            }

            LargestSent[picture] = spatial;
            int count = Math.Min(PacketsPerFrame, frame.Data.Length);
            for (int part = 0; part < count; part++)
            {
                byte[] body = frame.Data[(frame.Data.Length * part / count)..(frame.Data.Length * (part + 1) / count)];
                packets.Add(new LayeredPacket(
                    sequence++,
                    (uint)(picture * 3000) + 7,
                    spatial == forwardedSpatial && part == count - 1,
                    [(byte)(part == 0 ? 0x10 : 0), .. body],
                    Describe(frame, step.Layers.TemporalId, part == 0, part == count - 1, key && spatial == 0 && part == 0),
                    spatial,
                    picture * 33));
            }
        }

        return packets;
    }

    /// <summary>Checks a picture that is given to the decoder, and returns the numbers of its layers.</summary>
    public int[] Read(VideoAssembledFrame picture)
    {
        byte[] data = new byte[picture.DataLength];
        Assert.True(picture.TryWriteData(data, out _));
        int[] ids = Read(data, picture.IsKeyFrame);
        Assert.Equal(ids.Length, picture.LayerCount);
        Assert.Equal((320 << Frames[ids[^1]].Spatial, 180 << Frames[ids[^1]].Spatial), (picture.Width, picture.Height));
        return ids;
    }

    /// <summary>The same of the bytes that a decoder is given.</summary>
    public int[] Read(byte[] data, bool isKeyFrame)
    {
        var ids = new List<int>();
        for (int at = 0; at < data.Length;)
        {
            int id = BitConverter.ToInt32(data, at + ((data[at] & 1) == 0 ? 10 : 3));
            LayeredFrame frame = Frames[id];
            Assert.True(data.AsSpan(at, frame.Data.Length).SequenceEqual(frame.Data), $"Frame {id} is not what was encoded.");
            Assert.True(id > lastRead, $"Frame {id} came after {lastRead}.");
            Assert.True(ids.Count == 0 || Frames[ids[0]].Picture == frame.Picture, $"Frame {id} is of another picture than {ids.FirstOrDefault()}.");
            Assert.Equal(frame.IsKeyFrame, ids.Count == 0 && isKeyFrame);
            foreach (int reference in frame.References)
            {
                Assert.True(decoded.Contains(reference), $"Frame {id} refers to {reference}, which was not decoded.");
            }

            decoded.Add(id);
            ids.Add(id);
            lastRead = id;
            at += frame.Data.Length;
        }

        return [.. ids];
    }

    private void Choose(bool key, VideoLayerIds layers)
    {
        if (!IsForwarded)
        {
            return;
        }

        if (!Settles && random.Next(40) == 0)
        {
            targetSpatial = random.Next(spatialLayers);
            KeyFrameRequested |= targetSpatial > forwardedSpatial;
        }

        forwardedSpatial = key ? targetSpatial : Math.Min(forwardedSpatial, targetSpatial);
        if (!Settles && random.Next(40) == 0 && layers.TemporalId == 0)
        {
            forwardedTemporal = random.Next(temporalLayers);
        }
    }

    // A template for each layer that says nothing but the layer; what a frame refers to is always written out.
    private byte[] Describe(LayeredFrame frame, int temporal, bool first, bool last, bool structure)
    {
        var bits = new List<int>();
        Add(first ? 1 : 0, 1);
        Add(last ? 1 : 0, 1);
        Add((templateOffset + (frame.Spatial * temporalLayers) + temporal) % 64, 6);
        Add((ushort)(frame.Id + numberOffset), 16);
        Add(structure ? 0b10010 : 0b00010, 5);
        if (structure)
        {
            int count = spatialLayers * temporalLayers;
            Add(templateOffset, 6);
            Add(0, 5);
            for (int i = 0; i < count; i++)
            {
                Add(i == count - 1 ? 3 : (i + 1) % temporalLayers == 0 ? 2 : 1, 2);
            }

            for (int i = 0; i < count; i++)
            {
                Add(2, 2);
            }

            Add(0, count); // no references in any template
            Add(0, 1); // no chains
            Add(1, 1);
            for (int i = 0; i < spatialLayers; i++)
            {
                Add((320 << i) - 1, 16);
                Add((180 << i) - 1, 16);
            }
        }

        foreach (int reference in frame.References)
        {
            int distance = frame.Id - reference - 1;
            int size = distance < 16 ? 1 : 2;
            Add(size, 2);
            Add(distance, 4 * size);
        }

        Add(0, 2);
        byte[] bytes = new byte[Math.Max(4, (bits.Count + 7) / 8)];
        for (int i = 0; i < bits.Count; i++)
        {
            bytes[i / 8] |= (byte)(bits[i] << (7 - (i % 8)));
        }

        return bytes;

        void Add(int value, int count)
        {
            for (int i = count - 1; i >= 0; i--)
            {
                bits.Add((value >> i) & 1);
            }
        }
    }
}

#nullable enable

using HPD.Buffers;
using HPD.Media.RtpTransport;
using HPD.Video.Codecs;
using HPD.Video.Primitives;

namespace HPD.Video.Pipeline.Tests;

/// <summary>One source sent in several sizes (design V-S6 sections 3.3 to 3.5 and 4.4), over the real sender and pacer on fake time.</summary>
public sealed class SimulcastSendTests
{
    private static uint SsrcOf(SendRig rig, int encoding) => rig.Sender.CurrentEncoding(encoding).Ssrc!.Value;

    private static List<uint> Timestamps(SendRig rig, int encoding, int from = 0)
    {
        uint ssrc = SsrcOf(rig, encoding);
        return [.. rig.Packets.Skip(from).Where(packet => packet.Ssrc == ssrc).Select(static packet => packet.Timestamp).Distinct()];
    }

    private static Task<SendRig> CreateAsync(RigOptions? options = null) => SendRig.CreateAsync((options ?? new RigOptions()) with { Encodings = 3 });

    private static bool[] On(SendRig rig) => [.. rig.Half.Statistics.Encodings.Select(static encoding => encoding.Active)];

    [Fact]
    public async Task EachSizeIsScaledEncodedAndSentInItsOwnStream()
    {
        await using SendRig rig = await CreateAsync();

        // The rate has to hold for 2 s before a larger size is turned on.
        await rig.SourceAsync(1.5, 1280, 720);
        Assert.Equal([true, false, false], On(rig));
        Assert.All(rig.Codecs.Inputs, static input => Assert.Equal((320, 180), (input.Width, input.Height)));

        await rig.SourceAsync(1.5, 1280, 720);
        Assert.Equal([true, true, true], On(rig));
        int from = rig.Packets.Count;
        int inputs = rig.Codecs.Inputs.Count;
        await rig.SourceAsync(1, 1280, 720);

        // Each source frame: one encode a size, the smallest first, all with one timestamp.
        foreach (EncodedInput[] frame in rig.Codecs.Inputs.Skip(inputs).GroupBy(static input => input.RtpTimestamp).Select(static group => group.ToArray()))
        {
            Assert.Equal([(320, 180), (640, 360), (1280, 720)], frame.Select(static input => (input.Width, input.Height)));
        }

        List<uint> small = Timestamps(rig, 0, from);
        Assert.InRange(small.Count, 29, 30);
        Assert.Equal(small, Timestamps(rig, 1, from));
        Assert.Equal(small, Timestamps(rig, 2, from));

        // Every stream decodes by itself: each delta refers to a frame of its own stream that arrived.
        for (int encoding = 0; encoding < 3; encoding++)
        {
            var peer = new SendPeer(rig, VideoEncoding.Vp8, default);
            foreach (WirePacket packet in rig.Packets.Where(packet => packet.Ssrc == SsrcOf(rig, encoding)))
            {
                peer.Receive(packet);
            }

            Assert.Equal(Timestamps(rig, encoding).Count, peer.Count);
        }

        VideoSendStatistics statistics = rig.Half.Statistics;
        Assert.Equal(["r0", "r1", "r2"], statistics.Encodings.Select(static encoding => encoding.Rid));
        Assert.Equal([320, 640, 1280], statistics.Encodings.Select(static encoding => encoding.FrameWidth));
        Assert.All(statistics.Encodings, static encoding => Assert.True(encoding.FramesSent == encoding.FramesEncoded && encoding.TargetBitrate > 0));
    }

    [Fact]
    public async Task AKeyFrameRequest_IsAnsweredForTheSizeItNames()
    {
        await using SendRig rig = await CreateAsync();
        await rig.SourceAsync(3, 1280, 720);
        long[] keys = [.. rig.Half.Statistics.Encodings.Select(static encoding => encoding.KeyFramesEncoded)];

        byte[] pli = [0x81, 206, 0, 2, 0, 0, 0, 0xA1, 0, 0, 0, 0];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(pli.AsSpan(8), SsrcOf(rig, 1));
        byte[] datagram = [0x80, 201, 0, 1, 0, 0, 0, 0xA1, .. pli];
        rig.Transport.ProcessDatagram(datagram, datagram.Length, null);
        long started = Environment.TickCount64;
        while (rig.Half.KeyFrameRequestsReceived == 0)
        {
            Assert.True(Environment.TickCount64 - started < 20_000, "The request did not reach the half.");
            await Task.Yield();
        }

        await rig.SourceAsync(0.5, 1280, 720);

        Assert.Equal([keys[0], keys[1] + 1, keys[2]], rig.Half.Statistics.Encodings.Select(static encoding => encoding.KeyFramesEncoded));
    }

    [Fact]
    public async Task ASizeTurnedOffWhileItsFrameIsSent_IsNoError()
    {
        var logs = new LogRecorder();
        SendRig? made = null;
        bool off = false;
        int packets = 0;
        await using SendRig rig = await CreateAsync(new RigOptions
        {
            Logger = logs,

            // The second packet after the flag is set is inside a frame of a larger size.
            BeforePacket = _ =>
            {
                if (off && ++packets == 2)
                {
                    made!.Sender.SetSuspended(new(1), RtpSuspendReason.NotWatched, true);
                    made.Sender.SetSuspended(new(2), RtpSuspendReason.NotWatched, true);
                }
            },
        });
        made = rig;
        await rig.SourceAsync(3, 1280, 720);
        Assert.Equal([true, true, true], On(rig));
        Assert.Equal(0, logs.Count(7256));

        off = true;
        await rig.SourceAsync(1, 1280, 720);

        Assert.Equal([true, false, false], On(rig));
        Assert.True(logs.Count(7256) > 0, "No frame was cut.");
        Assert.Equal(0, logs.Count(7254));
    }

    [Theory]
    [InlineData(VideoScalabilityMode.L1T3)]
    [InlineData(VideoScalabilityMode.L1T2)]
    [InlineData(VideoScalabilityMode.L1T1)]
    public async Task AScalabilityMode_ReachesTheEncoderOfEachSize_OrTheMostLayersItHas(VideoScalabilityMode most)
    {
        await using SendRig rig = await CreateAsync();
        rig.Codecs.Refuses = configuration => configuration.ScalabilityMode > most;
        rig.Sender.UpdateEncodings(static encoding => encoding with { ScalabilityMode = "L1T3" });

        await rig.SourceAsync(3, 1280, 720);

        Assert.Equal([true, true, true], On(rig));
        Assert.All(rig.Codecs.Configurations, configuration => Assert.Equal(most, configuration.ScalabilityMode));
        Assert.All(rig.Half.Statistics.Encodings, encoding => Assert.Equal(most, encoding.ScalabilityMode));

        // Changed while it is sent: the encoders are configured anew, and start with a keyframe.
        int before = rig.Codecs.Configurations.Count;
        rig.Sender.UpdateEncodings(static encoding => encoding with { ScalabilityMode = null });
        await rig.SourceAsync(1, 1280, 720);
        Assert.Equal(before + 3, rig.Codecs.Configurations.Count);
        Assert.All(rig.Half.Statistics.Encodings, static encoding => Assert.Equal(VideoScalabilityMode.L1T1, encoding.ScalabilityMode));
    }

    [Fact]
    public async Task ASizeTheSourceIsTooSmallFor_IsOffUntilItIsNot()
    {
        await using SendRig rig = await CreateAsync();

        // A quarter of 640 pixels is under 240: no smallest size. The others are on.
        await rig.SourceAsync(3, 640, 360);
        Assert.Equal([false, true, true], On(rig));
        Assert.True(rig.Sender.IsSuspended(new(0)));
        Assert.Equal(VideoQualityLimitationReason.Other, rig.Half.Statistics.Encodings[0].QualityLimitationReason);
        Assert.Empty(Timestamps(rig, 0));
        Assert.DoesNotContain(rig.Codecs.Inputs, static input => input.Width == 160);

        // Grown again, the size starts with a key frame.
        await rig.SourceAsync(1, 1280, 720);
        Assert.Equal([true, true, true], On(rig));
        Assert.False(rig.Sender.IsSuspended(new(0)));
        Assert.True(rig.Codecs.Inputs.First(static input => input.Width == 320 && input.Height == 180 && input.KeyFrame).Id >= 0);
        var peer = new SendPeer(rig, VideoEncoding.Vp8, default);
        foreach (WirePacket packet in rig.Packets.Where(packet => packet.Ssrc == SsrcOf(rig, 0)))
        {
            peer.Receive(packet);
        }

        Assert.True(peer.Count > 0);

        // The largest is all that is left of a source however small.
        await rig.SourceAsync(1, 200, 112);
        Assert.Equal([false, false, true], On(rig));

        // Stopping takes the reasons this half set back.
        rig.Half.Stop();
        rig.Half.Close();
        Assert.False(rig.Sender.IsSuspended(new(0)));
        Assert.False(rig.Sender.IsSuspended(new(1)));
    }

    [Theory]
    [InlineData(2, new[] { 320, 640 })]
    [InlineData(1, new[] { 320, 1280 })]        // the middle one is only what the smallest is scaled from
    public async Task ASizeThatIsOff_IsNotEncoded(int off, int[] widths)
    {
        await using SendRig rig = await CreateAsync();
        RtpSendParameters parameters = rig.Sender.GetParameters();
        rig.Sender.SetParameters(parameters with { Encodings = [.. parameters.Encodings.Select((encoding, i) => i == off ? encoding with { Active = false } : encoding)] });

        await rig.SourceAsync(4, 1280, 720);

        Assert.Equal(widths, rig.Codecs.Inputs.Select(static input => input.Width).Distinct().Order());
        Assert.Empty(Timestamps(rig, off));
        Assert.Equal(2, rig.Codecs.Created);
        Assert.Equal(VideoQualityLimitationReason.None, rig.Half.Statistics.Encodings[off].QualityLimitationReason);
    }

    [Theory]
    [InlineData(100_000, new[] { true, false, false })]
    [InlineData(400_000, new[] { true, true, false })]
    [InlineData(3_000_000, new[] { true, true, true })]
    public async Task TooLittleBitrate_RemovesTheLargestSizes(long rate, bool[] on)
    {
        await using SendRig rig = await CreateAsync(new RigOptions { FixedRate = rate });

        await rig.SourceAsync(5, 1280, 720);

        Assert.Equal(on, On(rig));

        // With several sizes on each keeps its dimensions; the ladder applies to the last one left only.
        if (on[1])
        {
            Assert.Equal([320, 640], rig.Half.Statistics.Encodings.Take(2).Select(static encoding => encoding.FrameWidth));
        }

        for (int i = 0; i < 3; i++)
        {
            Assert.Equal(on[i], Timestamps(rig, i).Count > 0);
            Assert.Equal(on[i] ? rig.Half.Statistics.Encodings[i].QualityLimitationReason : VideoQualityLimitationReason.Bandwidth, rig.Half.Statistics.Encodings[i].QualityLimitationReason);
        }
    }

    [Fact]
    public async Task WithSeveralSizesOn_NoneIsScaledDown_HoweverLittleItsEncoderHas()
    {
        await using SendRig rig = await CreateAsync();
        RtpSendParameters parameters = rig.Sender.GetParameters();

        // Under the ladder's least rate for 640x360.
        rig.Sender.SetParameters(parameters with { Encodings = [.. parameters.Encodings.Select((encoding, i) => i == 1 ? encoding with { MaxBitrate = 100_000 } : encoding)] });

        await rig.SourceAsync(8, 1280, 720);

        Assert.Equal([true, true, true], On(rig));
        Assert.True(rig.Half.Statistics.Encodings[1].TargetBitrate <= 100_000);
        Assert.Equal([320, 640, 1280], rig.Half.Statistics.Encodings.Select(static encoding => encoding.FrameWidth));
    }

    [Fact]
    public async Task AStillSource_GivesEachSizeAtLeast15PicturesASecond_AndTheSmallestAlone4()
    {
        await using SendRig rig = await CreateAsync(new RigOptions { KeepSizesAlive = true });
        await rig.SourceAsync(3, 1280, 720);
        int from = rig.Packets.Count;

        await rig.RunAsync(10_000);

        for (int i = 0; i < 3; i++)
        {
            Assert.InRange(Timestamps(rig, i, from).Count, 150, 170);
        }

        // A source of 5 pictures a second: the rate control is told of the repeats between them, not of 5.
        await rig.SourceAsync(3, 1280, 720, rate: 5);
        Assert.Equal(16, rig.Codecs.Rates[^1].FrameRate);

        RtpSendParameters parameters = rig.Sender.GetParameters();
        rig.Sender.SetParameters(parameters with { Encodings = [.. parameters.Encodings.Select((encoding, i) => i > 0 ? encoding with { Active = false } : encoding)] });
        await rig.RunAsync(1000);
        from = rig.Packets.Count;

        await rig.RunAsync(10_000);

        Assert.InRange(Timestamps(rig, 0, from).Count, 40, 43);
    }

    [Fact]
    public async Task WithoutKeepingThemAlive_AStillSourceRepeatsOnceASecond()
    {
        await using SendRig rig = await CreateAsync();
        await rig.SourceAsync(3, 1280, 720);
        await rig.RunAsync(2000);
        int from = rig.Packets.Count;

        await rig.RunAsync(10_000);

        Assert.InRange(Timestamps(rig, 2, from).Count, 9, 11);
    }

    // Sizes that take 10 ms each are 90 % of a frame's 33: the largest goes. It comes back when the others are cheap enough, after
    // 40 s; and when it has to go again it waits 80.
    [Fact]
    public async Task EncodingThatTakesTooLong_TurnsTheLargestSizeOff_AndItComesBackWithoutSwinging()
    {
        await using SendRig rig = await CreateAsync();
        TimeSpan others = TimeSpan.FromMilliseconds(10);
        rig.Codecs.Costs = width => rig.Time.Advance(width == 960 ? TimeSpan.FromMilliseconds(10) : others);
        var changes = new List<(double At, bool On)>();
        bool suspended = false;

        async Task RunAsync(double seconds)
        {
            TimeSpan end = rig.Now + TimeSpan.FromSeconds(seconds);
            while (rig.Now < end)
            {
                // A source of 30 frames a second, whatever encoding takes.
                TimeSpan due = rig.Now + TimeSpan.FromMilliseconds(1000.0 / 30);
                Assert.True(rig.Write(960, 540, capture: rig.Now));
                await rig.PumpAsync();
                await rig.RunAsync(Math.Max(1, (due - rig.Now).TotalMilliseconds));
                if (rig.Sender.IsSuspended(new(2)) != suspended)
                {
                    suspended = !suspended;
                    changes.Add((rig.Now.TotalSeconds, !suspended));
                }
            }
        }

        await RunAsync(30);
        (double offAt, bool on) = Assert.Single(changes);
        Assert.False(on);
        Assert.InRange(offAt, 10, 20);
        Assert.Equal(VideoQualityLimitationReason.Cpu, rig.Half.Statistics.Encodings[2].QualityLimitationReason);
        Assert.False(rig.Sender.IsSuspended(new(1)));

        // Still costly: with what the large size took, it would be 30 of 33 ms. It stays off.
        await RunAsync(40);
        Assert.Single(changes);

        others = TimeSpan.FromMilliseconds(1);
        await RunAsync(10);
        Assert.Equal(2, changes.Count);
        Assert.True(changes[1].On);

        others = TimeSpan.FromMilliseconds(10);
        await RunAsync(20);
        Assert.Equal(3, changes.Count);

        others = TimeSpan.FromMilliseconds(1);
        await RunAsync(changes[2].At + 75 - rig.Now.TotalSeconds);
        Assert.Equal(3, changes.Count);
        await RunAsync(15);
        Assert.Equal(4, changes.Count);
        Assert.InRange(changes[3].At - changes[2].At, 80, 90);
    }

    [Theory]
    [InlineData(84, false)]
    [InlineData(86, true)]
    public void TheProcessorRule_TurnsOffAfterTwoChecksAtOverload(int percent, bool off)
    {
        var time = new HPD.Media.Tests.Shared.ManualTimeProvider(new DateTimeOffset(2026, 12, 30, 0, 0, 0, TimeSpan.Zero));
        var rule = new VideoCpuRule(time, 2);
        var answers = new List<int>();
        for (int i = 0; i <= 300; i++)
        {
            rule.Note(TimeSpan.FromMilliseconds(percent), TimeSpan.FromMilliseconds(100));
            int changed = rule.Check(time.GetTimestamp(), 1, out bool turnOff);
            if (changed >= 0)
            {
                answers.Add(i);
                Assert.True(turnOff);
                break;
            }

            time.Advance(TimeSpan.FromMilliseconds(100));
        }

        // The first check is at 5 s, the second at 10 s.
        Assert.Equal(off ? [100] : [], answers);
    }

    // Of a frame's 100 ms, what the small and the large size take while the machine is slow, and after that. The large one comes back when
    // all of them would take under 60 % now, whatever they took then and however slow the last frame was.
    [Theory]
    [InlineData(22.5, 67.5, 22.5, 67.5, new double[0])]
    [InlineData(22.5, 67.5, 15.75, 47.25, new double[0])]
    [InlineData(22.5, 67.5, 13.5, 40.5, new[] { 50.0 })]
    [InlineData(22.5, 67.5, 6.75, 20.25, new[] { 50.0 })]

    // Other programs had the processor, and the large size suffered most (as measured): what it took then says nothing.
    [InlineData(60, 720, 15, 25, new[] { 50.0 })]
    [InlineData(60, 720, 36, 50, new double[0])]

    // Free again, but too slow for even a second one like the small size.
    [InlineData(80, 720, 36, 50, new double[0])]

    // Tried, and it does not fit: off again after 10 s. What it took this time was measured at the speed the machine still has, so it stays off.
    [InlineData(60, 720, 15, 90, new[] { 50.0, 60 })]
    public void TheProcessorRule_BringsASizeBack_WhenTheMachineIsFasterAgain(double small, double large, double smallAfter, double largeAfter, double[] changesAfter)
    {
        var time = new HPD.Media.Tests.Shared.ManualTimeProvider(new DateTimeOffset(2026, 12, 30, 0, 0, 0, TimeSpan.Zero));
        var rule = new VideoCpuRule(time, 2);
        TimeSpan frameTime = TimeSpan.FromMilliseconds(100);
        var changes = new List<double>();
        bool on = true;
        for (int i = 0; i <= 2000; i++)
        {
            bool slow = changes.Count == 0;
            TimeSpan first = TimeSpan.FromMilliseconds(slow ? small : smallAfter);

            // The last frame before the size goes is a slow one.
            TimeSpan second = on ? TimeSpan.FromMilliseconds((slow ? large : largeAfter) * (i == 100 ? 4 : 1)) : TimeSpan.Zero;
            rule.NoteSize(0, first);
            if (on)
            {
                rule.NoteSize(1, second);
            }

            rule.Note(first + second, frameTime);
            if (rule.Check(time.GetTimestamp(), on ? 1 : -1, out bool turnOff) >= 0)
            {
                Assert.Equal(on, turnOff);
                on = !turnOff;
                changes.Add(i / 10.0);
            }

            time.Advance(frameTime);
        }

        Assert.Equal([10, .. changesAfter], changes);
    }

    [Fact]
    public void TheProcessorRule_NeverTurnsOffTheLastSize()
    {
        var time = new HPD.Media.Tests.Shared.ManualTimeProvider(new DateTimeOffset(2026, 12, 30, 0, 0, 0, TimeSpan.Zero));
        var rule = new VideoCpuRule(time, 2);
        for (int i = 0; i < 600; i++)
        {
            rule.Note(TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(100));
            Assert.Equal(-1, rule.Check(time.GetTimestamp(), -1, out _));
            time.Advance(TimeSpan.FromMilliseconds(100));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PicturesOfEverySize_GoBackToTheirPool(bool stoppedInsideAFrame)
    {
        var buffers = new CountingBuffers();
        SendRig? made = null;
        bool stop = false;
        int packets = 0;
        await using SendRig rig = await CreateAsync(new RigOptions
        {
            PictureBuffers = buffers,
            Orientation = false,

            // The second packet after the flag is set is inside a frame, after the smallest size.
            BeforePacket = _ =>
            {
                if (stop && ++packets == 2)
                {
                    made!.Half.Stop();
                }
            },
        });
        made = rig;
        await rig.SourceAsync(3, 1280, 720);

        // Scaled, and turned by the sender for a peer that takes no orientation.
        for (int i = 0; i < 10; i++)
        {
            await rig.WriteAsync(1280, 720, rotation: VideoRotation.Clockwise90);
            await rig.RunAsync(33);
        }

        Assert.True(buffers.Outstanding >= 5, $"{buffers.Outstanding} buffers held while sending three sizes.");
        stop = stoppedInsideAFrame;
        await rig.WriteAsync(1280, 720, rotation: VideoRotation.Clockwise90);
        rig.Half.Stop();
        rig.Half.Close();

        Assert.Equal(0, buffers.Outstanding);
    }

    private sealed class CountingBuffers : IByteBufferPool
    {
        private readonly ArrayPoolByteBufferPool inner = new();
        private int outstanding;

        public int Outstanding => Volatile.Read(ref outstanding);

        public IByteBufferLease Rent(int minimumLength)
        {
            Interlocked.Increment(ref outstanding);
            return new Lease(this, inner.Rent(minimumLength));
        }

        private sealed class Lease(CountingBuffers owner, IByteBufferLease held) : IByteBufferLease
        {
            public Memory<byte> Memory => held.Memory;

            public void Dispose()
            {
                Interlocked.Decrement(ref owner.outstanding);
                held.Dispose();
            }
        }
    }
}

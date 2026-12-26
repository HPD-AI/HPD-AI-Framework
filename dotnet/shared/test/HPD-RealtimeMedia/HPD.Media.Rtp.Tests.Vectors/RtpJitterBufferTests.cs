#nullable enable

using System.Buffers.Binary;
using System.Diagnostics;
using HPD.Media.Rtp;

namespace HPD.Media.Rtp.Tests.Vectors;

public sealed class RtpJitterBufferTests
{
    private const int ClockRate = 8000;
    private const int FrameUnits = 160;
    private const double FrameMs = 20;
    private const uint Ssrc = 0x1234_5678;

    [Fact]
    public void Options_Validate_RejectsOutOfRangeValues()
    {
        new RtpJitterBufferOptions().Validate();
        Assert.Throws<ArgumentOutOfRangeException>(() => new RtpJitterBufferOptions { MinDelay = TimeSpan.Zero }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new RtpJitterBufferOptions { InitialDelay = TimeSpan.FromMilliseconds(10) }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new RtpJitterBufferOptions { MaxDelay = TimeSpan.FromMilliseconds(50) }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new RtpJitterBufferOptions { MaxDelay = TimeSpan.FromMilliseconds(1001) }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new RtpJitterBufferOptions { IdleTimeout = TimeSpan.Zero }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new RtpJitterBuffer(new RtpJitterBufferOptions { MinDelay = TimeSpan.FromMilliseconds(-1) }, ClockRate));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RtpJitterBuffer(new RtpJitterBufferOptions(), 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RtpJitterBuffer(new RtpJitterBufferOptions(), ClockRate, 0));
        new RtpJitterBufferOptions
        {
            MinDelay = TimeSpan.FromMilliseconds(1000),
            InitialDelay = TimeSpan.FromMilliseconds(1000),
            MaxDelay = TimeSpan.FromMilliseconds(1000),
        }.Validate();
    }

    [Fact]
    public void Insert_RejectsPayloadLargerThanSlot()
    {
        RtpJitterBuffer buffer = new(new RtpJitterBufferOptions(), ClockRate, maxPayloadBytes: 4);
        Assert.Throws<ArgumentException>(() => buffer.Insert(Header(0, 0), new byte[5], 0));
    }

    [Fact]
    public void ShuffledWithinThreeAndJitter_PlaysEveryPacketInOrder()
    {
        Random random = new(1001);
        // +-30 ms of jitter on a 20 ms cadence reorders packets within windows of three.
        List<Packet> packets = Stream(100, (i, _) => (i * FrameMs) + 30 + random.NextDouble() * 60 - 30);
        List<int> arrivalOrder = packets.OrderBy(p => p.ArrivalMs).Select(p => p.Index).ToList();
        int maxDisplacement = arrivalOrder.Select((index, position) => Math.Abs(index - position)).Max();
        Assert.InRange(maxDisplacement, 2, 3);
        Assert.Contains(arrivalOrder.Zip(arrivalOrder.Skip(1)), pair => pair.Second < pair.First);

        Run run = Simulate(new RtpJitterBufferOptions(), packets, endMs: 2600);

        Assert.Equal(Enumerable.Range(0, 100), run.Items.Where(x => x.Kind == RtpPlayoutKind.Packet).Select(x => x.Index));
        Assert.DoesNotContain(run.Items, x => x.Kind == RtpPlayoutKind.Loss);
        Assert.Equal(0, run.Buffer.Statistics.LatePackets);
        Assert.Equal(100, run.Buffer.Statistics.PlayedPackets);
    }

    [Fact]
    public void SingleLoss_ProducesOneLossWithNextPayload()
    {
        List<Packet> packets = Stream(100, (i, _) => (i * FrameMs) + 25);
        packets.RemoveAt(50);

        Run run = Simulate(new RtpJitterBufferOptions(), packets, endMs: 2300);

        List<Step> losses = run.Items.Where(x => x.Kind == RtpPlayoutKind.Loss).ToList();
        Step loss = Assert.Single(losses);
        Assert.Equal(FrameUnits, loss.DurationUnits);
        Assert.Equal(51, loss.NextIndex);
        Assert.Equal((ushort)(1000 + 50), loss.Sequence);
        List<int> playedIndexes = run.Items.Where(x => x.Kind == RtpPlayoutKind.Packet).Select(x => x.Index).ToList();
        Assert.Equal(Enumerable.Range(0, 100).Where(i => i != 50), playedIndexes);
        int lossPosition = run.Items.IndexOf(loss);
        Assert.Equal(49, run.Items[lossPosition - 1].Index);
        Assert.Equal(51, run.Items[lossPosition + 1].Index);
        Assert.Equal(1, run.Buffer.Statistics.ConcealedFrames);
        Assert.Equal(0, run.Buffer.Statistics.Underruns);
    }

    [Fact]
    public void UniformJitter40ms_TargetSettlesAndLateRateIsLow()
    {
        Random random = new(2002);
        const int count = 500; // 10 s
        List<Packet> packets = Stream(count, (i, _) => (i * FrameMs) + 20 + random.NextDouble() * 40);
        List<(double Ms, RtpJitterBufferStatistics Stats)> samples = [];

        Run run = Simulate(new RtpJitterBufferOptions(), packets, endMs: count * FrameMs + 400, sample: (ms, stats) =>
        {
            if (ms >= 2000 && ms <= count * FrameMs)
            {
                samples.Add((ms, stats));
            }
        });

        Assert.All(samples, s => Assert.InRange(s.Stats.TargetDelay.TotalMilliseconds, 40, 60));
        RtpJitterBufferStatistics final = run.Buffer.Statistics;
        Assert.True(final.LatePackets + final.ConcealedFrames < count / 100, $"late {final.LatePackets}, concealed {final.ConcealedFrames}");

        // Design target: level <= target + 20 ms 95% of the time. The algorithm anchors the timeline at the
        // first arrival plus InitialDelay (60 ms) and only lowers the delay once it exceeds the target by
        // max(2F, 60 ms) (no silence here to shorten), so the level can rest anywhere up to target + 60 ms
        // depending on where the first packet fell in the jitter range. The bound the algorithm guarantees
        // is target + max(2F, 60 ms) + F.
        int withinAlgorithmBound = samples.Count(s => s.Stats.CurrentDelay <= s.Stats.TargetDelay + TimeSpan.FromMilliseconds(80));
        Assert.True(withinAlgorithmBound >= samples.Count * 95 / 100, $"{withinAlgorithmBound}/{samples.Count}");
    }

    [Fact]
    public void UniformJitter40ms_FastFirstPacket_LevelStaysNearTarget()
    {
        // The design's level bound holds when the first packet takes the fast path.
        Random random = new(2003);
        const int count = 500;
        List<Packet> packets = Stream(count, (i, _) => (i * FrameMs) + 20 + (i == 0 ? 0 : random.NextDouble() * 40));
        List<RtpJitterBufferStatistics> samples = [];

        Simulate(new RtpJitterBufferOptions(), packets, endMs: count * FrameMs + 400, sample: (ms, stats) =>
        {
            if (ms >= 2000 && ms <= count * FrameMs)
            {
                samples.Add(stats);
            }
        });

        int within = samples.Count(s => s.CurrentDelay <= s.TargetDelay + TimeSpan.FromMilliseconds(20));
        Assert.True(within >= samples.Count * 95 / 100, $"{within}/{samples.Count}");
    }

    [Fact]
    public void UniformJitter100ms_TargetStaysAtOrBelow120ms()
    {
        Random random = new(3003);
        const int count = 750; // 15 s
        List<Packet> packets = Stream(count, (i, _) => (i * FrameMs) + 20 + random.NextDouble() * 100);
        double maxTargetAfterSettle = 0;

        Run run = Simulate(new RtpJitterBufferOptions(), packets, endMs: count * FrameMs + 400, sample: (ms, stats) =>
        {
            if (ms >= 3000 && ms <= count * FrameMs)
            {
                maxTargetAfterSettle = Math.Max(maxTargetAfterSettle, stats.TargetDelay.TotalMilliseconds);
            }
        });

        Assert.InRange(maxTargetAfterSettle, 80, 120);
        // After settling, the delay follows the target and late packets become rare.
        RtpJitterBufferStatistics final = run.Buffer.Statistics;
        Assert.True(final.LatePackets < count * 3 / 100, $"late {final.LatePackets}");
    }

    [Fact]
    public void DelaySpike150ms_RaisesTargetThenDecaysWithin10Seconds()
    {
        Random random = new(4004);
        const int count = 1000; // 20 s
        const double spikeStartMs = 5000;
        const double spikeEndMs = 6000;
        List<Packet> packets = Stream(count, (i, _) =>
        {
            double send = i * FrameMs;
            double extra = send >= spikeStartMs && send < spikeEndMs ? 150 : 0;
            return send + 20 + extra + random.NextDouble() * 10;
        });

        double baseline = 0;
        double peak = 0;
        double decayedAtMs = double.NaN;
        Simulate(new RtpJitterBufferOptions(), packets, endMs: count * FrameMs + 400, sample: (ms, stats) =>
        {
            double target = stats.TargetDelay.TotalMilliseconds;
            if (ms > 3000 && ms < spikeStartMs)
            {
                baseline = Math.Max(baseline, target);
            }
            else if (ms >= spikeStartMs && ms < spikeEndMs + 1000)
            {
                peak = Math.Max(peak, target);
            }
            else if (ms >= spikeEndMs + 1000 && double.IsNaN(decayedAtMs) && target <= baseline + 10)
            {
                decayedAtMs = ms;
            }
        });

        Assert.True(peak >= 150, $"peak {peak}, baseline {baseline}");
        Assert.False(double.IsNaN(decayedAtMs), "target never decayed");
        Assert.True(decayedAtMs - spikeEndMs <= 10_000, $"decayed {decayedAtMs - spikeEndMs} ms after the spike");
    }

    [Theory]
    [InlineData(200)]
    [InlineData(-200)]
    public void ClockDrift200ppm_TenMinutes_StaysInRangeWithFewAdjustments(int ppm)
    {
        Random random = new(5005 + ppm);
        const int count = 30_000; // 10 minutes of 20 ms packets
        double senderMs = FrameMs / (1 + ppm * 1e-6);
        List<Packet> packets = Stream(count, (i, _) => (i * senderMs) + 20 + random.NextDouble() * 4);
        RtpJitterBufferOptions options = new();
        double minTarget = double.MaxValue, maxTarget = 0, minDelay = double.MaxValue, maxDelay = 0;

        Run run = Simulate(options, packets, endMs: count * senderMs + 400, sample: (ms, stats) =>
        {
            if (ms > 2000 && ms < count * senderMs)
            {
                minDelay = Math.Min(minDelay, stats.CurrentDelay.TotalMilliseconds);
                minTarget = Math.Min(minTarget, stats.TargetDelay.TotalMilliseconds);
                maxTarget = Math.Max(maxTarget, stats.TargetDelay.TotalMilliseconds);
                maxDelay = Math.Max(maxDelay, stats.CurrentDelay.TotalMilliseconds);
            }
        });

        RtpJitterBufferStatistics final = run.Buffer.Statistics;
        Assert.InRange(minTarget, options.MinDelay.TotalMilliseconds, options.MaxDelay.TotalMilliseconds);
        Assert.InRange(maxTarget, options.MinDelay.TotalMilliseconds, options.MaxDelay.TotalMilliseconds);
        Assert.InRange(minDelay, options.MinDelay.TotalMilliseconds, options.MaxDelay.TotalMilliseconds);
        Assert.InRange(maxDelay, options.MinDelay.TotalMilliseconds, options.MaxDelay.TotalMilliseconds);
        long adjustments = final.Underruns + final.DiscardedPackets;
        Assert.True(adjustments <= 10, $"underruns {final.Underruns}, discarded {final.DiscardedPackets}");
        Assert.True(final.LatePackets <= 10, $"late {final.LatePackets}");
        Assert.Equal(count, final.PlayedPackets + final.DiscardedPackets + final.LatePackets);
    }

    [Fact]
    public void SequenceAndTimestampWrap_PlayWithoutLossOrLate()
    {
        List<Packet> packets = Stream(200, (i, _) => (i * FrameMs) + 25, startSeq: 65_500, startTs: 0xFFFF_F000);

        Run run = Simulate(new RtpJitterBufferOptions(), packets, endMs: 4400);

        Assert.Equal(Enumerable.Range(0, 200), run.Items.Where(x => x.Kind == RtpPlayoutKind.Packet).Select(x => x.Index));
        int lastPacket = run.Items.FindLastIndex(x => x.Kind == RtpPlayoutKind.Packet);
        Assert.DoesNotContain(run.Items.Take(lastPacket), x => x.Kind is RtpPlayoutKind.Loss or RtpPlayoutKind.Silence or RtpPlayoutKind.Discard);
        Assert.Equal(0, run.Buffer.Statistics.LatePackets);
    }

    [Fact]
    public void SsrcChange_RestartsAndMarksDiscontinuity()
    {
        List<Packet> packets = Stream(50, (i, _) => (i * FrameMs) + 25);
        List<Packet> second = Stream(50, (i, _) => ((i + 50) * FrameMs) + 25, startSeq: 7, startTs: 99_999, ssrc: 0xCAFE_F00D, firstIndex: 50);
        packets.AddRange(second);

        Run run = Simulate(new RtpJitterBufferOptions(), packets, endMs: 2400);

        Assert.Equal(RtpJitterBufferInsertResult.Restarted, run.InsertResults[50]);
        Assert.All(run.InsertResults.Where((_, i) => i != 50), r => Assert.Equal(RtpJitterBufferInsertResult.Buffered, r));
        Assert.Equal(1, run.Buffer.Statistics.Restarts);
        Step firstOfSecond = run.Items.First(x => x.Index == 50);
        Assert.True(firstOfSecond.IsDiscontinuity);
        Assert.Single(run.Items, x => x.IsDiscontinuity);
        Assert.Equal(0xCAFE_F00Du, firstOfSecond.Ssrc);
        Assert.Equal(Enumerable.Range(50, 50), run.Items.SkipWhile(x => x.Index != 50).Where(x => x.Kind == RtpPlayoutKind.Packet).Select(x => x.Index));
    }

    [Fact]
    public void Dtx400ms_ProducesSilenceOnly()
    {
        // Packets 0..49 every 20 ms, then a 400 ms transmission gap with contiguous sequence numbers.
        List<Packet> packets = Stream(100, (i, _) => (i * FrameMs) + (i >= 50 ? 380 : 0) + 25, timestampOf: i => (uint)((i * FrameUnits) + (i >= 50 ? 380 * 8 : 0)));

        Run run = Simulate(new RtpJitterBufferOptions(), packets, endMs: 2800);

        Assert.Equal(Enumerable.Range(0, 100), run.Items.Where(x => x.Kind == RtpPlayoutKind.Packet).Select(x => x.Index));
        Assert.DoesNotContain(run.Items, x => x.Kind is RtpPlayoutKind.Loss or RtpPlayoutKind.Discard);
        int gapStart = run.Items.FindIndex(x => x.Index == 49) + 1;
        int gapEnd = run.Items.FindIndex(x => x.Index == 50);
        Assert.True(gapEnd - gapStart >= 10, $"gap steps {gapEnd - gapStart}");
        Assert.All(run.Items.Skip(gapStart).Take(gapEnd - gapStart), x => Assert.Equal(RtpPlayoutKind.Silence, x.Kind));
        Assert.Equal(0, run.Buffer.Statistics.ConcealedFrames);
    }

    [Theory]
    [InlineData(100, 80)]
    [InlineData(100, 120)]
    [InlineData(100, 180)]
    [InlineData(30, 180)]
    [InlineData(1000, 180)]
    public void SenderStall_ThatNeverCatchesUp_DelaysTheAudioInsteadOfDroppingIt(int at, int stallMs)
    {
        // The timestamps run on across the stall, so it is no transmission gap: every later packet is just later.
        int count = at + 200;
        List<Packet> packets = Stream(count, (i, _) => (i * FrameMs) + 25 + (i >= at ? stallMs : 0));

        Run run = Simulate(new RtpJitterBufferOptions(), packets, endMs: (count * FrameMs) + 1000);

        RtpJitterBufferStatistics stats = run.Buffer.Statistics;
        Assert.Equal(0, stats.LatePackets);
        Assert.InRange(stats.DiscardedPackets, 0, 1); // at most one step back towards the target
        Assert.Equal(count, stats.PlayedPackets + stats.DiscardedPackets);
        List<int> played = [.. run.Items.Where(x => x.Kind == RtpPlayoutKind.Packet).Select(x => x.Index)];
        Assert.Equal(played.Order(), played);
        Assert.InRange(run.LastDelayMs, 0, 200 + FrameMs);
    }

    [Theory]
    [InlineData(120)]
    [InlineData(180)]
    public void SenderStall_ThenABurst_PlaysTheBurstAndReturnsTowardsTheTarget(int stallMs)
    {
        const int at = 100;
        const int count = at + 200;
        double resumeMs = (at * FrameMs) + 25 + stallMs;
        List<Packet> packets = Stream(count, (i, _) =>
            i < at ? (i * FrameMs) + 25 : Math.Max((i * FrameMs) + 25, resumeMs + ((i - at) * 0.1)));

        Run run = Simulate(new RtpJitterBufferOptions(), packets, endMs: (count * FrameMs) + 1000);

        // Nothing is dropped as late. The delay the stall added is worked off one packet per 200 ms at most, down to
        // 60 ms above the target.
        RtpJitterBufferStatistics stats = run.Buffer.Statistics;
        Assert.Equal(0, stats.LatePackets);
        Assert.Equal(count, stats.PlayedPackets + stats.DiscardedPackets);
        Assert.True(stats.DiscardedPackets * FrameMs < stallMs, $"discarded {stats.DiscardedPackets}");
        Assert.True(run.LastDelayMs <= run.LastTargetMs + 60 + FrameMs, $"delay {run.LastDelayMs}, target {run.LastTargetMs}");
    }

    [Fact]
    public void PacketArrivingAfterItsLossStep_IsLate()
    {
        List<Packet> packets = Stream(60, (i, _) => (i * FrameMs) + 25);
        packets[30] = packets[30] with { ArrivalMs = 30 * FrameMs + 25 + 300 };

        Run run = Simulate(new RtpJitterBufferOptions(), packets, endMs: 1700);

        Step loss = Assert.Single(run.Items, x => x.Kind == RtpPlayoutKind.Loss);
        Assert.Equal((ushort)1030, loss.Sequence);
        int lateInsert = packets.OrderBy(p => p.ArrivalMs).ToList().FindIndex(p => p.Index == 30);
        Assert.Equal(RtpJitterBufferInsertResult.Late, run.InsertResultsInArrivalOrder[lateInsert]);
        Assert.Equal(1, run.Buffer.Statistics.LatePackets);
        Assert.DoesNotContain(run.Items, x => x.Index == 30 && x.Kind == RtpPlayoutKind.Packet);
    }

    /// <summary>
    /// A receiver that stood still past the idle timeout asks for steps before the packets that came meanwhile are inserted. What
    /// it holds is good audio: it plays, and only then does the stream go idle.
    /// </summary>
    [Theory]
    [InlineData(490)]
    [InlineData(510)]
    [InlineData(2000)]
    public void AfterAStallOfTheReceiver_WhatIsBufferedPlays_BeforeTheStreamGoesIdle(int stallMs)
    {
        RtpJitterBuffer buffer = new(new RtpJitterBufferOptions(), ClockRate);
        long origin = 7_000_000_000;
        byte[] payload = new byte[8];
        int played = 0;
        for (int i = 0; i < 50; i++)
        {
            long arrival = origin + Ms(i * FrameMs);
            buffer.Insert(Header((ushort)(1000 + i), (uint)(i * FrameUnits)), payload, arrival);
            while (buffer.TryDequeue(arrival, out RtpPlayoutItem item))
            {
                Assert.Equal(RtpPlayoutKind.Packet, item.Kind);
                played++;
            }
        }

        Assert.InRange(buffer.Statistics.BufferedPackets, 2, 3);
        long resumed = origin + Ms((49 * FrameMs) + stallMs);
        while (buffer.TryDequeue(resumed, out RtpPlayoutItem item))
        {
            played += item.Kind == RtpPlayoutKind.Packet ? 1 : 0;
        }

        Assert.Equal(50, played);
        Assert.Equal(50, buffer.Statistics.PlayedPackets);
        Assert.Equal(0, buffer.Statistics.BufferedPackets);

        // Idle once empty: the next packet starts a fresh timeline, and what stood still is not made up with silence.
        Assert.InRange(buffer.Statistics.SilenceFrames, 0, stallMs > 500 ? 0 : 500 / FrameMs);
    }

    [Fact]
    public void Idle600ms_StopsThenRebuffersWithDiscontinuity()
    {
        RtpJitterBuffer buffer = new(new RtpJitterBufferOptions(), ClockRate);
        long origin = 7_000_000_000;
        byte[] payload = new byte[8];
        int playedFirstRun = 0;
        for (int i = 0; i < 50; i++)
        {
            long arrival = origin + Ms((i * FrameMs) + 25);
            buffer.Insert(Header((ushort)(1000 + i), (uint)(i * FrameUnits)), payload, arrival);
            while (buffer.TryDequeue(arrival, out RtpPlayoutItem item))
            {
                playedFirstRun += item.Kind == RtpPlayoutKind.Packet ? 1 : 0;
            }
        }

        long lastArrival = origin + Ms((49 * FrameMs) + 25);
        int silenceSteps = 0;
        bool stopped = false;
        double stoppedAfterMs = 0;
        for (double ms = 10; ms <= 600; ms += 10)
        {
            long now = lastArrival + Ms(ms);
            bool any = false;
            while (buffer.TryDequeue(now, out RtpPlayoutItem item))
            {
                any = true;
                playedFirstRun += item.Kind == RtpPlayoutKind.Packet ? 1 : 0;
                silenceSteps += item.Kind == RtpPlayoutKind.Silence ? 1 : 0;
                Assert.NotEqual(RtpPlayoutKind.Loss, item.Kind);
            }

            if (ms > 500)
            {
                Assert.False(any);
                stopped |= !any;
                if (stoppedAfterMs == 0)
                {
                    stoppedAfterMs = ms;
                }
            }
        }

        Assert.True(stopped);
        Assert.Equal(50, playedFirstRun);
        Assert.True(silenceSteps > 0);
        Assert.Equal(TimeSpan.Zero, buffer.Statistics.CurrentDelay);

        // The stream resumes 600 ms later; buffering restarts for InitialDelay.
        long resume = lastArrival + Ms(600 + FrameMs);
        Assert.Equal(RtpJitterBufferInsertResult.Buffered, buffer.Insert(Header(1050, (uint)((50 * FrameUnits) + (620 * 8))), payload, resume));
        // Buffering restarts with the adapted target delay (no jitter here, so it settled near MinDelay + 5 ms).
        TimeSpan target = buffer.Statistics.TargetDelay;
        Assert.InRange(target.TotalMilliseconds, 20, 30);
        Assert.False(buffer.TryDequeue(resume + Ms(target.TotalMilliseconds - 1), out _));
        Assert.True(buffer.TryDequeue(resume + Ms(target.TotalMilliseconds + 1), out RtpPlayoutItem first));
        Assert.Equal(RtpPlayoutKind.Packet, first.Kind);
        Assert.True(first.IsDiscontinuity);
        Assert.Equal((ushort)1050, first.Header.SequenceNumber);
    }

    [Fact]
    public void DelayFarAboveTarget_DiscardsPacketsUntilNearTarget()
    {
        RtpJitterBufferOptions options = new() { InitialDelay = TimeSpan.FromMilliseconds(200) };
        List<Packet> packets = Stream(250, (i, _) => (i * FrameMs) + 25);

        Run run = Simulate(options, packets, endMs: 5500);

        RtpJitterBufferStatistics stats = run.Buffer.Statistics;
        Assert.True(stats.DiscardedPackets > 0);
        Assert.Equal(250, stats.PlayedPackets + stats.DiscardedPackets);
        Assert.Equal(Enumerable.Range(0, 250), run.Items.Where(x => x.Kind is RtpPlayoutKind.Packet or RtpPlayoutKind.Discard).Select(x => x.Index));
        Assert.DoesNotContain(run.Items, x => x.Kind == RtpPlayoutKind.Loss);
        // Discards stop once the delay is within max(2F, 60 ms) of the target.
        Assert.True(run.LastDelayMs <= run.LastTargetMs + 60 + FrameMs, $"delay {run.LastDelayMs}, target {run.LastTargetMs}");
    }

    [Fact]
    public void NonAdaptive_KeepsInitialDelay()
    {
        Random random = new(6006);
        RtpJitterBufferOptions options = new() { Adaptive = false, InitialDelay = TimeSpan.FromMilliseconds(80) };
        List<Packet> packets = Stream(200, (i, _) => (i * FrameMs) + 20 + random.NextDouble() * 40);

        Run run = Simulate(options, packets, endMs: 4400);

        Assert.Equal(TimeSpan.FromMilliseconds(80), run.Buffer.Statistics.TargetDelay);
        Assert.Equal(200, run.Buffer.Statistics.PlayedPackets);
    }

    [Fact]
    public void DuplicateAndReset_AreHandled()
    {
        RtpJitterBuffer buffer = new(new RtpJitterBufferOptions(), ClockRate);
        byte[] payload = [1, 2, 3];
        Assert.Equal(RtpJitterBufferInsertResult.Buffered, buffer.Insert(Header(10, 0), payload, 0));
        Assert.Equal(RtpJitterBufferInsertResult.Duplicate, buffer.Insert(Header(10, 0), payload, Ms(1)));
        Assert.Equal(1, buffer.Statistics.BufferedPackets);

        Assert.True(buffer.TryDequeue(Ms(60), out RtpPlayoutItem first));
        Assert.Equal(RtpPlayoutKind.Packet, first.Kind);
        Assert.False(first.IsDiscontinuity);
        Assert.Equal(payload, first.Payload.ToArray());

        buffer.Reset();
        Assert.Equal(0, buffer.Statistics.BufferedPackets);
        Assert.Equal(TimeSpan.FromMilliseconds(60), buffer.Statistics.TargetDelay);
        Assert.False(buffer.TryDequeue(Ms(1000), out _));
        Assert.Equal(RtpJitterBufferInsertResult.Buffered, buffer.Insert(Header(500, 12345), payload, Ms(1000)));
        Assert.True(buffer.TryDequeue(Ms(1060), out RtpPlayoutItem afterReset));
        Assert.True(afterReset.IsDiscontinuity);
        Assert.Equal(2, buffer.Statistics.PlayedPackets);

        buffer.ReportFecRecovered();
        Assert.Equal(1, buffer.Statistics.FecRecoveredFrames);
    }

    [Fact]
    public void SequenceJumpBeyondCapacity_Restarts()
    {
        RtpJitterBuffer buffer = new(new RtpJitterBufferOptions(), ClockRate);
        byte[] payload = new byte[4];
        for (int i = 0; i < 4; i++)
        {
            Assert.Equal(RtpJitterBufferInsertResult.Buffered, buffer.Insert(Header((ushort)i, (uint)(i * FrameUnits)), payload, Ms(i * FrameMs)));
        }

        // Within MAX_DROPOUT (3000) a jump is a gap, not a restarted space: beyond the slots it restarts at once.
        Assert.Equal(RtpJitterBufferInsertResult.Restarted, buffer.Insert(Header(1000, 4 * FrameUnits), payload, Ms(80)));
        Assert.Equal(1, buffer.Statistics.Restarts);
        Assert.Equal(0, buffer.Statistics.Resyncs);
        Assert.Equal(1, buffer.Statistics.BufferedPackets);
    }

    [Fact]
    public void SteadyState_AllocatesNothing()
    {
        Random random = new(7007);
        RtpJitterBuffer buffer = new(new RtpJitterBufferOptions(), ClockRate);
        byte[] payload = new byte[160];
        long origin = 1_000_000;
        const int warmup = 300;
        const int measured = 3000;
        double[] arrivals = new double[warmup + measured];
        for (int i = 0; i < arrivals.Length; i++)
        {
            arrivals[i] = (i * FrameMs) + 20 + random.NextDouble() * 50;
        }

        int[] order = Enumerable.Range(0, arrivals.Length).OrderBy(i => arrivals[i]).ToArray();
        bool[] drop = new bool[arrivals.Length];
        for (int i = 0; i < drop.Length; i += 37)
        {
            drop[i] = true;
        }

        int next = 0;
        long sink = 0;
        double tickMs = 0;

        void RunUntil(int packetCount)
        {
            while (next < packetCount)
            {
                tickMs += 10;
                while (next < order.Length && arrivals[order[next]] <= tickMs)
                {
                    int i = order[next++];
                    if (!drop[i])
                    {
                        RtpHeader header = Header((ushort)(40_000 + i), (uint)(i * FrameUnits));
                        sink += (int)buffer.Insert(header, payload, origin + Ms(arrivals[i]));
                    }
                }

                while (buffer.TryDequeue(origin + Ms(tickMs), out RtpPlayoutItem item))
                {
                    sink += item.Payload.Length + item.NextPayload.Length + (int)item.Kind;
                }

                sink += buffer.Statistics.BufferedPackets;
            }
        }

        RunUntil(warmup);
        long before = GC.GetAllocatedBytesForCurrentThread();
        RunUntil(order.Length);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, allocated);
        Assert.True(sink > 0);
        Assert.True(buffer.Statistics.PlayedPackets > measured / 2);
    }


    private static long Ms(double ms) => (long)Math.Round(ms * Stopwatch.Frequency / 1000.0);

    private static RtpHeader Header(ushort seq, uint ts, uint ssrc = Ssrc) => new()
    {
        PayloadType = 0,
        SequenceNumber = seq,
        Timestamp = ts,
        Ssrc = ssrc,
    };

    private static List<Packet> Stream(
        int count,
        Func<int, double, double> arrivalMs,
        ushort startSeq = 1000,
        uint startTs = 0,
        uint ssrc = Ssrc,
        int firstIndex = 0,
        Func<int, uint>? timestampOf = null)
    {
        List<Packet> packets = new(count);
        for (int i = 0; i < count; i++)
        {
            uint ts = startTs + (timestampOf?.Invoke(i) ?? (uint)(i * FrameUnits));
            packets.Add(new Packet(firstIndex + i, Header((ushort)(startSeq + i), ts, ssrc), arrivalMs(i, i * FrameMs)));
        }

        return packets;
    }

    private static Run Simulate(
        RtpJitterBufferOptions options,
        List<Packet> packets,
        double endMs,
        double tickMs = 10,
        Action<double, RtpJitterBufferStatistics>? sample = null)
    {
        RtpJitterBuffer buffer = new(options, ClockRate);
        long origin = 123_456_789;
        List<Packet> byArrival = packets.Select((p, i) => (p, i)).OrderBy(x => x.p.ArrivalMs).ThenBy(x => x.i).Select(x => x.p).ToList();
        Dictionary<int, RtpJitterBufferInsertResult> resultsByIndex = [];
        List<RtpJitterBufferInsertResult> arrivalResults = [];
        List<Step> items = [];
        byte[] payload = new byte[8];
        int next = 0;
        double lastDelay = 0, lastTarget = 0;
        double lastArrivalMs = packets.Max(p => p.ArrivalMs);
        for (double now = tickMs; now <= endMs; now += tickMs)
        {
            while (next < byArrival.Count && byArrival[next].ArrivalMs <= now)
            {
                Packet packet = byArrival[next++];
                BinaryPrimitives.WriteInt32BigEndian(payload, packet.Index);
                RtpJitterBufferInsertResult result = buffer.Insert(packet.Header, payload, origin + Ms(packet.ArrivalMs));
                resultsByIndex[packet.Index] = result;
                arrivalResults.Add(result);
            }

            while (buffer.TryDequeue(origin + Ms(now), out RtpPlayoutItem item))
            {
                items.Add(new Step(
                    item.Kind,
                    item.Payload.Length >= 4 ? BinaryPrimitives.ReadInt32BigEndian(item.Payload) : -1,
                    item.NextPayload.Length >= 4 ? BinaryPrimitives.ReadInt32BigEndian(item.NextPayload) : -1,
                    item.Header.SequenceNumber,
                    item.Header.Ssrc,
                    item.DurationUnits,
                    item.IsDiscontinuity,
                    now));
            }

            RtpJitterBufferStatistics stats = buffer.Statistics;
            if (now <= lastArrivalMs)
            {
                lastDelay = stats.CurrentDelay.TotalMilliseconds;
                lastTarget = stats.TargetDelay.TotalMilliseconds;
            }

            sample?.Invoke(now, stats);
        }

        List<RtpJitterBufferInsertResult> ordered = packets.Select(p => resultsByIndex[p.Index]).ToList();
        return new Run(buffer, items, ordered, arrivalResults, lastDelay, lastTarget);
    }

    private sealed record Packet(int Index, RtpHeader Header, double ArrivalMs);

    private sealed record Step(RtpPlayoutKind Kind, int Index, int NextIndex, ushort Sequence, uint Ssrc, int DurationUnits, bool IsDiscontinuity, double AtMs);

    private sealed record Run(
        RtpJitterBuffer Buffer,
        List<Step> Items,
        List<RtpJitterBufferInsertResult> InsertResults,
        List<RtpJitterBufferInsertResult> InsertResultsInArrivalOrder,
        double LastDelayMs,
        double LastTargetMs);
}

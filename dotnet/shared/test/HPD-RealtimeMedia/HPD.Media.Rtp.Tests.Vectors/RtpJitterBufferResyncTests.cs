#nullable enable

using System.Buffers.Binary;
using System.Diagnostics;
using HPD.Media.Rtp;

namespace HPD.Media.Rtp.Tests.Vectors;

/// <summary>
/// RFC 3550 appendix A.1 sequence validation in <see cref="RtpJitterBuffer"/>: a sender that restarts its
/// sequence or timestamp space on the same SSRC (an SFU resuming a track, a B2BUA switching media) is
/// resynchronized after two sequential packets, and a stray packet is dropped. Each packet carries 20 ms of a
/// 1 kHz tone at its position in the sender's signal, so the played output is measured for continuity and SNR.
/// </summary>
public sealed class RtpJitterBufferResyncTests
{
    private const int ClockRate = 8000;
    private const int FrameUnits = 160;
    private const double FrameMs = 20;
    private const double ToneHz = 1000;
    private const uint Ssrc = 0x5EED_0001;
    private const byte EventPt = 101;

    [Theory]
    [InlineData(-30_000)]
    [InlineData(-101)]
    [InlineData(-50)]
    [InlineData(-2)]
    [InlineData(20_000)]
    [InlineData(3_000)]
    public void SequenceRestart_ContinuousTimestamps_ResyncsAfterTwoPacketsAndPlaysOn(int jump)
    {
        const int count = 300;
        const int restartAt = 150;
        Random random = new(8100 + jump);
        List<Packet> packets = Tone(count, i => (ushort)(40_000 + i + (i >= restartAt ? jump : 0)), i => (uint)(i * FrameUnits), i => (i * FrameMs) + 25 + (random.NextDouble() * 10));

        Run run = Simulate(new RtpJitterBufferOptions(), packets, endMs: (count * FrameMs) + 400);

        Assert.Equal(RtpJitterBufferInsertResult.OutOfRange, run.Results[restartAt]);
        Assert.Equal(RtpJitterBufferInsertResult.Resynchronized, run.Results[restartAt + 1]);
        Assert.All(run.Results.Where((_, i) => i != restartAt && i != restartAt + 1), r => Assert.Equal(RtpJitterBufferInsertResult.Buffered, r));
        RtpJitterBufferStatistics stats = run.Buffer.Statistics;
        Assert.Equal(1, stats.Resyncs);
        Assert.Equal(0, stats.Restarts);
        Assert.Equal(0, stats.StrayPackets);
        Assert.Equal(0, stats.LatePackets);

        // The held packet plays too: nothing is lost, and the first packet of the new space is a discontinuity.
        Assert.Equal(Enumerable.Range(0, count), run.PlayedIndexes);
        Step first = Assert.Single(run.Steps, s => s.IsDiscontinuity);
        Assert.Equal(restartAt, first.Index);
        Assert.Equal((ushort)(40_000 + restartAt + jump), first.Sequence);
        AssertContinuous(run, maxLostFrames: 2);
    }

    [Fact]
    public void SequenceRestart_InterleavedWithALatePacketOfTheOldSpace_LosesAtMostTwoPackets()
    {
        const int count = 200;
        List<Packet> packets = Tone(count, i => (ushort)(i < 100 ? 5_000 + i : 50_000 + i), i => (uint)(i * FrameUnits), i => (i * FrameMs) + 25);

        // The last packet of the old space arrives between the first two of the new one.
        packets[99] = packets[99] with { ArrivalMs = packets[100].ArrivalMs + 1 };

        Run run = Simulate(new RtpJitterBufferOptions(), packets, endMs: (count * FrameMs) + 400);

        Assert.Equal(RtpJitterBufferInsertResult.OutOfRange, run.Results[100]);
        Assert.Equal(RtpJitterBufferInsertResult.Resynchronized, run.Results[101]);
        Assert.Equal(1, run.Buffer.Statistics.Resyncs);
        Assert.Equal(1, run.Buffer.Statistics.StrayPackets);
        Assert.DoesNotContain(100, run.PlayedIndexes);
        Assert.Equal(Enumerable.Range(0, count).Where(i => i != 100), run.PlayedIndexes);
        AssertContinuous(run, maxLostFrames: 2);
    }

    [Theory]
    [InlineData(30_000)]
    [InlineData(-5_000)]
    [InlineData(-101)]
    public void StrayPacket_OutOfRange_IsDroppedWithoutResync(int offset)
    {
        const int count = 150;
        List<Packet> packets = Tone(count, i => (ushort)(1_000 + i), i => (uint)(i * FrameUnits), i => (i * FrameMs) + 25);
        Packet stray = new(-1, Header((ushort)(1_000 + 70 + offset), 70 * FrameUnits), (70 * FrameMs) + 26, Payload(70), Skip: false);
        packets.Insert(71, stray);

        Run run = Simulate(new RtpJitterBufferOptions(), packets, endMs: (count * FrameMs) + 400);

        Assert.Equal(RtpJitterBufferInsertResult.OutOfRange, run.ResultOf(-1));
        RtpJitterBufferStatistics stats = run.Buffer.Statistics;
        Assert.Equal(0, stats.Resyncs);
        Assert.Equal(0, stats.Restarts);
        Assert.Equal(1, stats.StrayPackets);
        Assert.Equal(0, stats.LatePackets);
        Assert.Equal(Enumerable.Range(0, count), run.PlayedIndexes);
        Assert.DoesNotContain(run.Steps, s => s.Kind is RtpPlayoutKind.Loss or RtpPlayoutKind.Discard);
        Assert.DoesNotContain(run.Steps, s => s.IsDiscontinuity);
    }

    [Fact]
    public void TwoStrayPacketsThatDoNotContinueEachOther_AreBothDropped()
    {
        const int count = 100;
        List<Packet> packets = Tone(count, i => (ushort)(1_000 + i), i => (uint)(i * FrameUnits), i => (i * FrameMs) + 25);
        packets.Insert(41, new Packet(-1, Header(30_000, 0), (40 * FrameMs) + 26, Payload(0), Skip: false));
        packets.Insert(42, new Packet(-2, Header(50_000, 0), (40 * FrameMs) + 27, Payload(0), Skip: false));

        Run run = Simulate(new RtpJitterBufferOptions(), packets, endMs: (count * FrameMs) + 400);

        Assert.Equal(RtpJitterBufferInsertResult.OutOfRange, run.ResultOf(-1));
        Assert.Equal(RtpJitterBufferInsertResult.OutOfRange, run.ResultOf(-2));
        Assert.Equal(0, run.Buffer.Statistics.Resyncs);
        Assert.Equal(2, run.Buffer.Statistics.StrayPackets);
        Assert.Equal(Enumerable.Range(0, count), run.PlayedIndexes);
    }

    [Fact]
    public void ReorderingWithinMaxMisorder_IsLateNotHeld()
    {
        const int count = 200;
        List<Packet> packets = Tone(count, i => (ushort)(1_000 + i), i => (uint)(i * FrameUnits), i => (i * FrameMs) + 25);

        // Packet 50 arrives 60 packets late (within MAX_MISORDER): late, not a restart. Packets 120..122 swap
        // within the delay and play in order.
        packets[50] = packets[50] with { ArrivalMs = packets[110].ArrivalMs + 1 };
        packets[120] = packets[120] with { ArrivalMs = packets[122].ArrivalMs + 1 };

        Run run = Simulate(new RtpJitterBufferOptions(), packets, endMs: (count * FrameMs) + 400);

        Assert.Equal(RtpJitterBufferInsertResult.Late, run.Results[50]);
        Assert.Equal(RtpJitterBufferInsertResult.Buffered, run.Results[120]);
        RtpJitterBufferStatistics stats = run.Buffer.Statistics;
        Assert.Equal(1, stats.LatePackets);
        Assert.Equal(0, stats.Resyncs);
        Assert.Equal(0, stats.StrayPackets);
        Assert.Equal(Enumerable.Range(0, count).Where(i => i != 50), run.PlayedIndexes);
    }

    [Fact]
    public void Wraparound_IsNotARestart_AndAResyncNearTheWrapPlaysAcrossIt()
    {
        const int count = 300;
        const int restartAt = 100;

        // The old space wraps at 65535 without a resync; the new space starts just below the wrap and wraps too.
        List<Packet> packets = Tone(
            count,
            i => (ushort)(i < restartAt ? 65_480 + i : 65_500 + (i - restartAt)),
            i => (uint)(0xFFFF_F000 + (i * FrameUnits)),
            i => (i * FrameMs) + 25);

        Run run = Simulate(new RtpJitterBufferOptions(), packets, endMs: (count * FrameMs) + 400);

        Assert.All(run.Results.Take(restartAt), r => Assert.Equal(RtpJitterBufferInsertResult.Buffered, r));
        Assert.Equal(RtpJitterBufferInsertResult.OutOfRange, run.Results[restartAt]);
        Assert.Equal(RtpJitterBufferInsertResult.Resynchronized, run.Results[restartAt + 1]);
        Assert.All(run.Results.Skip(restartAt + 2), r => Assert.Equal(RtpJitterBufferInsertResult.Buffered, r));
        Assert.Equal(1, run.Buffer.Statistics.Resyncs);
        Assert.Equal(Enumerable.Range(0, count), run.PlayedIndexes);
        AssertContinuous(run, maxLostFrames: 0);
    }

    [Theory]
    [InlineData(0x4000_0000L)]
    [InlineData(-80_000L)]
    [InlineData(16_000L)]
    [InlineData(-4_000L)]
    public void TimestampJump_WithSequentialSequenceNumbers_ResyncsThePlayoutClock(long jumpUnits)
    {
        const int count = 300;
        const int jumpAt = 150;
        Random random = new(8200 + (int)(jumpUnits & 0xFFFF));
        List<Packet> packets = Tone(
            count,
            i => (ushort)(7_000 + i),
            i => (uint)((i * FrameUnits) + (i >= jumpAt ? jumpUnits : 0)),
            i => (i * FrameMs) + 25 + (random.NextDouble() * 10));

        Run run = Simulate(new RtpJitterBufferOptions(), packets, endMs: (count * FrameMs) + 400);

        Assert.Equal(RtpJitterBufferInsertResult.OutOfRange, run.Results[jumpAt]);
        Assert.Equal(RtpJitterBufferInsertResult.Resynchronized, run.Results[jumpAt + 1]);
        RtpJitterBufferStatistics stats = run.Buffer.Statistics;
        Assert.Equal(1, stats.Resyncs);
        Assert.Equal(0, stats.LatePackets);
        Assert.Equal(0, stats.DiscardedPackets);
        Assert.Equal(Enumerable.Range(0, count), run.PlayedIndexes);
        Assert.Equal(jumpAt, Assert.Single(run.Steps, s => s.IsDiscontinuity).Index);
        AssertContinuous(run, maxLostFrames: 2);

        // The delay measurement carries on: the level stays near the target after the jump.
        Assert.True(run.MaxDelayAfterMs(((jumpAt + 10) * FrameMs) + 25) <= stats.TargetDelay.TotalMilliseconds + 40, $"delay {run.MaxDelayAfterMs(((jumpAt + 10) * FrameMs) + 25)} ms");
    }

    [Fact]
    public void SingleWildTimestamp_IsAStrayAndConcealedAsOneLoss()
    {
        const int count = 150;
        List<Packet> packets = Tone(count, i => (ushort)(1_000 + i), i => (uint)((i * FrameUnits) + (i == 80 ? 0x2000_0000 : 0)), i => (i * FrameMs) + 25);

        Run run = Simulate(new RtpJitterBufferOptions(), packets, endMs: (count * FrameMs) + 400);

        Assert.Equal(RtpJitterBufferInsertResult.OutOfRange, run.Results[80]);
        Assert.Equal(RtpJitterBufferInsertResult.Buffered, run.Results[81]);
        RtpJitterBufferStatistics stats = run.Buffer.Statistics;
        Assert.Equal(0, stats.Resyncs);
        Assert.Equal(1, stats.StrayPackets);
        Assert.Equal(Enumerable.Range(0, count).Where(i => i != 80), run.PlayedIndexes);
        Step loss = Assert.Single(run.Steps, s => s.Kind == RtpPlayoutKind.Loss);
        Assert.Equal((ushort)1080, loss.Sequence);
    }

    [Fact]
    public void FrozenTimestampsAcrossAShortPause_ResyncToTheArrivalTime()
    {
        // The sender pauses 300 ms (below the idle timeout) and resumes without advancing its timestamps.
        const int count = 200;
        const int resumeAt = 100;
        List<Packet> packets = Tone(count, i => (ushort)(3_000 + i), i => (uint)(i * FrameUnits), i => (i * FrameMs) + 25 + (i >= resumeAt ? 300 : 0));

        Run run = Simulate(new RtpJitterBufferOptions(), packets, endMs: (count * FrameMs) + 800);

        // Its sequence number and timestamp continue the stream, so the first packet is no stray: it resynchronizes at once.
        Assert.Equal(RtpJitterBufferInsertResult.Resynchronized, run.Results[resumeAt]);
        Assert.All(run.Results.Skip(resumeAt + 1), r => Assert.Equal(RtpJitterBufferInsertResult.Buffered, r));
        RtpJitterBufferStatistics stats = run.Buffer.Statistics;
        Assert.Equal(0, stats.LatePackets);
        Assert.Equal(0, stats.DiscardedPackets);
        Assert.Equal(Enumerable.Range(0, count), run.PlayedIndexes);

        // The pause plays as silence of about its length, not as a loss of the packets after it.
        int gap = run.Steps.FindIndex(s => s.Index == resumeAt) - run.Steps.FindIndex(s => s.Index == resumeAt - 1) - 1;
        Assert.InRange(gap, 13, 17);
    }

    // The path holds everything back and then delivers it in one burst. Whatever can still be played within the buffer's
    // capacity is; the rest is counted.
    [Theory]
    [InlineData(200, 0)]
    [InlineData(250, 0)]
    [InlineData(300, 0)]
    [InlineData(400, 0)]
    [InlineData(480, 0)]
    [InlineData(250, 40)]
    [InlineData(300, 40)]
    [InlineData(480, 40)]
    public void AStallThatEndsInABurst_LosesOnlyWhatTheBufferCannotHold_AndCountsEveryPacket(int stallMs, int jitterMs)
    {
        const int count = 300;
        for (int seed = 0; seed < 50; seed++)
        {
            Random random = new(seed);
            double from = 2_000 + (random.NextDouble() * FrameMs);
            List<Packet> packets = Tone(count, i => (ushort)(65_500 + i), i => (uint)(i * FrameUnits), i =>
            {
                double at = (i * FrameMs) + 25 + (random.NextDouble() * jitterMs);
                return at < from || at >= from + stallMs ? at : from + stallMs + (random.NextDouble() * Math.Min(jitterMs, 5));
            });

            Run run = Simulate(new RtpJitterBufferOptions(), packets, endMs: (count * FrameMs) + 1_000);
            RtpJitterBufferStatistics stats = run.Buffer.Statistics;
            string what = $"Seed {seed}: {stats}.";
            Assert.True(stats.PlayedPackets + stats.DiscardedPackets + stats.LatePackets == count, what);
            Assert.True(stats.StrayPackets == 0, what);

            // 16 slots of 20 ms: only what was held back for longer is out of reach. Reordering may cost a few more.
            int beyond = Math.Max(0, (stallMs / (int)FrameMs) + 1 - 16);
            Assert.True(stats.LatePackets <= beyond + (jitterMs == 0 ? 1 : 16), what);
            if (jitterMs == 0)
            {
                Assert.True(stats.Restarts == 0, what);
            }

            Assert.True(run.PlayedIndexes.SequenceEqual(run.PlayedIndexes.Order()), what);

            // Nothing is lost after it has passed: each packet plays, or is dropped on purpose to give the delay back.
            IEnumerable<int> reached = run.Steps.Where(s => s.Kind is RtpPlayoutKind.Packet or RtpPlayoutKind.Discard).Select(s => s.Index);
            Assert.True(reached.TakeLast(150).SequenceEqual(Enumerable.Range(count - 150, 150)), what);
        }
    }

    [Fact]
    public void DtxGap_WithTimestampsThatFollowTheArrivalTime_IsNotAResync()
    {
        List<Packet> packets = Tone(100, i => (ushort)(1_000 + i), i => (uint)((i * FrameUnits) + (i >= 50 ? 5_000 * 8 : 0)), i => (i * FrameMs) + 25 + (i >= 50 ? 5_000 : 0));

        Run run = Simulate(new RtpJitterBufferOptions { IdleTimeout = TimeSpan.FromSeconds(10) }, packets, endMs: 7_400);

        Assert.All(run.Results, r => Assert.Equal(RtpJitterBufferInsertResult.Buffered, r));
        Assert.Equal(0, run.Buffer.Statistics.Resyncs);
        Assert.Equal(Enumerable.Range(0, 100), run.PlayedIndexes);
        Assert.DoesNotContain(run.Steps, s => s.Kind is RtpPlayoutKind.Loss or RtpPlayoutKind.Discard);
    }

    [Fact]
    public void IdleResume_WithFrozenTimestamps_StartsAFreshTimelineAtTheTarget()
    {
        // A pause longer than the idle timeout with timestamps that did not advance: the fresh timeline
        // measures its fastest arrival afresh, so no packet is discarded to shed a phantom delay.
        List<Packet> packets = Tone(200, i => (ushort)(1_000 + i), i => (uint)(i * FrameUnits), i => (i * FrameMs) + 25 + (i >= 100 ? 2_000 : 0));

        Run run = Simulate(new RtpJitterBufferOptions(), packets, endMs: 6_400);

        Assert.All(run.Results, r => Assert.Equal(RtpJitterBufferInsertResult.Buffered, r));
        RtpJitterBufferStatistics stats = run.Buffer.Statistics;
        Assert.Equal(0, stats.Resyncs);
        Assert.Equal(0, stats.DiscardedPackets);
        Assert.Equal(Enumerable.Range(0, 200), run.PlayedIndexes);
        Assert.True(run.MaxDelayAfterMs((110 * FrameMs) + 2_025) <= stats.TargetDelay.TotalMilliseconds + 25, $"delay {run.MaxDelayAfterMs((110 * FrameMs) + 2_025)} ms");
    }

    [Fact]
    public void SequenceRestart_StartingWithATelephoneEvent_ResyncsOnTheSkippedSequenceNumber()
    {
        const int count = 120;
        const int restartAt = 60;
        List<Packet> packets = Tone(count, i => (ushort)(i < restartAt ? 2_000 + i : 40_000 + i), i => (uint)(i * FrameUnits), i => (i * FrameMs) + 25);

        // The first packet of the new space is an RFC 4733 event that shares the sequence space.
        packets[restartAt] = packets[restartAt] with { Skip = true, Header = packets[restartAt].Header with { PayloadType = EventPt } };

        Run run = Simulate(new RtpJitterBufferOptions(), packets, endMs: (count * FrameMs) + 400);

        Assert.Equal(RtpJitterBufferInsertResult.OutOfRange, run.Results[restartAt]);
        Assert.Equal(RtpJitterBufferInsertResult.Resynchronized, run.Results[restartAt + 1]);
        Assert.Equal(1, run.Buffer.Statistics.Resyncs);
        Assert.Equal(0, run.Buffer.Statistics.StrayPackets);
        Assert.Equal(Enumerable.Range(0, count).Where(i => i != restartAt), run.PlayedIndexes);
        Assert.DoesNotContain(run.Steps, s => s.Kind is RtpPlayoutKind.Loss);
    }

    [Fact]
    public void StrayTelephoneEvent_IsDroppedWithoutCountingAStrayAudioPacket()
    {
        RtpJitterBuffer buffer = new(new RtpJitterBufferOptions(), ClockRate);
        byte[] payload = new byte[4];
        for (int i = 0; i < 4; i++)
        {
            Assert.Equal(RtpJitterBufferInsertResult.Buffered, buffer.Insert(Header((ushort)(100 + i), (uint)(i * FrameUnits)), payload, Ms(i * FrameMs)));
        }

        Assert.True(buffer.TryDequeue(Ms(61), out _));
        Assert.Equal(RtpJitterBufferInsertResult.OutOfRange, buffer.MarkSkipped(Header(20_000, 0) with { PayloadType = EventPt }, Ms(70)));
        Assert.Equal(RtpJitterBufferInsertResult.Buffered, buffer.Insert(Header(104, 4 * FrameUnits), payload, Ms(80)));
        Assert.Equal(0, buffer.Statistics.StrayPackets);
        Assert.Equal(0, buffer.Statistics.Resyncs);
    }

    [Fact]
    public void NewSsrc_StillRestartsImmediately()
    {
        RtpJitterBuffer buffer = new(new RtpJitterBufferOptions(), ClockRate);
        byte[] payload = new byte[4];
        Assert.Equal(RtpJitterBufferInsertResult.Buffered, buffer.Insert(Header(100, 0), payload, 0));
        Assert.Equal(RtpJitterBufferInsertResult.OutOfRange, buffer.Insert(Header(40_000, 0), payload, Ms(20)));
        Assert.Equal(RtpJitterBufferInsertResult.Restarted, buffer.Insert(Header(40_001, 160) with { Ssrc = 0xCAFE_F00D }, payload, Ms(40)));
        Assert.Equal(1, buffer.Statistics.Restarts);
        Assert.Equal(0, buffer.Statistics.Resyncs);
        Assert.Equal(0, buffer.Statistics.StrayPackets);
        Assert.Equal(1, buffer.Statistics.BufferedPackets);
    }

    [Fact]
    public void SteadyStateWithPeriodicResyncs_AllocatesNothing()
    {
        RtpJitterBuffer buffer = new(new RtpJitterBufferOptions(), ClockRate);
        byte[] payload = new byte[160];
        long origin = 1_000_000;
        long sink = 0;
        ushort seq = 0;
        uint ts = 0;

        void RunPackets(int from, int to)
        {
            for (int i = from; i < to; i++)
            {
                if (i % 500 == 250)
                {
                    seq += 30_000;
                    ts += 0x1000_0000;
                }

                long arrival = origin + Ms((i * FrameMs) + 25);
                sink += (int)buffer.Insert(Header(seq++, ts), payload, arrival);
                ts += FrameUnits;
                while (buffer.TryDequeue(arrival, out RtpPlayoutItem item))
                {
                    sink += item.Payload.Length + (int)item.Kind;
                }

                sink += buffer.Statistics.Resyncs;
            }
        }

        RunPackets(0, 300);
        long before = GC.GetAllocatedBytesForCurrentThread();
        RunPackets(300, 3_300);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, allocated);
        Assert.True(sink > 0);
        Assert.Equal(7, buffer.Statistics.Resyncs);
        Assert.Equal(0, buffer.Statistics.LatePackets);
    }

    private static void AssertContinuous(Run run, int maxLostFrames)
    {
        // Between the first and the last packet played, every step that is not a packet is a gap in the tone.
        int first = run.Steps.FindIndex(s => s.Kind == RtpPlayoutKind.Packet);
        int last = run.Steps.FindLastIndex(s => s.Kind == RtpPlayoutKind.Packet);
        List<Step> span = run.Steps.GetRange(first, last - first + 1);
        int gaps = span.Count(s => s.Kind != RtpPlayoutKind.Packet);
        int longestGap = 0;
        int current = 0;
        foreach (Step step in span)
        {
            current = step.Kind == RtpPlayoutKind.Packet ? 0 : current + 1;
            longestGap = Math.Max(longestGap, current);
        }

        Assert.True(gaps <= maxLostFrames, $"{gaps} gap frames ({longestGap} in a row).");

        // The played signal is the sender's tone, frame after frame, with at most the gaps above.
        short[] samples = span.SelectMany(s => s.Samples).ToArray();
        double snr = ToneSnrDb(samples, ClockRate, ToneHz);
        double floor = maxLostFrames == 0 ? 40 : 10 * Math.Log10(span.Count / (double)Math.Max(1, maxLostFrames)) - 1;
        Assert.True(snr >= floor, $"Tone SNR {snr:F1} dB, floor {floor:F1} dB.");
    }

    /// <summary>Fits a sine of the known frequency by least squares and compares its power with the residual's.</summary>
    private static double ToneSnrDb(ReadOnlySpan<short> samples, int sampleRate, double frequency)
    {
        double ss = 0, cc = 0, sc = 0, xs = 0, xc = 0;
        for (int i = 0; i < samples.Length; i++)
        {
            double s = Math.Sin(2 * Math.PI * frequency * i / sampleRate);
            double c = Math.Cos(2 * Math.PI * frequency * i / sampleRate);
            ss += s * s;
            cc += c * c;
            sc += s * c;
            xs += samples[i] * s;
            xc += samples[i] * c;
        }

        double determinant = (ss * cc) - (sc * sc);
        double a = ((xs * cc) - (xc * sc)) / determinant;
        double b = ((xc * ss) - (xs * sc)) / determinant;
        double signal = 0, noise = 0;
        for (int i = 0; i < samples.Length; i++)
        {
            double fit = (a * Math.Sin(2 * Math.PI * frequency * i / sampleRate)) + (b * Math.Cos(2 * Math.PI * frequency * i / sampleRate));
            signal += fit * fit;
            noise += (samples[i] - fit) * (samples[i] - fit);
        }

        return 10 * Math.Log10(signal / Math.Max(noise, 1e-9));
    }

    private static long Ms(double ms) => (long)Math.Round(ms * Stopwatch.Frequency / 1000.0);

    private static RtpHeader Header(ushort seq, uint ts) => new()
    {
        PayloadType = 0,
        SequenceNumber = seq,
        Timestamp = ts,
        Ssrc = Ssrc,
    };

    // A 4-byte index, then 160 PCM16 samples of the tone at the frame's position in the sender's signal.
    private static byte[] Payload(int index)
    {
        byte[] payload = new byte[4 + (FrameUnits * 2)];
        BinaryPrimitives.WriteInt32BigEndian(payload, index);
        for (int k = 0; k < FrameUnits; k++)
        {
            long n = ((long)index * FrameUnits) + k;
            short value = (short)Math.Round(8000 * Math.Sin(2 * Math.PI * ToneHz * n / ClockRate));
            BinaryPrimitives.WriteInt16LittleEndian(payload.AsSpan(4 + (k * 2)), value);
        }

        return payload;
    }

    private static List<Packet> Tone(int count, Func<int, ushort> seqOf, Func<int, uint> tsOf, Func<int, double> arrivalMs)
    {
        List<Packet> packets = new(count);
        for (int i = 0; i < count; i++)
        {
            packets.Add(new Packet(i, Header(seqOf(i), tsOf(i)), arrivalMs(i), Payload(i), Skip: false));
        }

        return packets;
    }

    private static Run Simulate(RtpJitterBufferOptions options, List<Packet> packets, double endMs, double tickMs = 10)
    {
        RtpJitterBuffer buffer = new(options, ClockRate);
        long origin = 987_654_321;
        List<Packet> byArrival = packets.Select((p, i) => (p, i)).OrderBy(x => x.p.ArrivalMs).ThenBy(x => x.i).Select(x => x.p).ToList();
        Dictionary<int, RtpJitterBufferInsertResult> results = [];
        List<Step> steps = [];
        List<(double Ms, double DelayMs)> delays = [];
        int next = 0;
        for (double now = tickMs; now <= endMs; now += tickMs)
        {
            while (next < byArrival.Count && byArrival[next].ArrivalMs <= now)
            {
                Packet packet = byArrival[next++];
                long arrival = origin + Ms(packet.ArrivalMs);
                results[packet.Index] = packet.Skip
                    ? buffer.MarkSkipped(packet.Header, arrival)
                    : buffer.Insert(packet.Header, packet.Payload, arrival);
            }

            while (buffer.TryDequeue(origin + Ms(now), out RtpPlayoutItem item))
            {
                bool hasPayload = item.Kind == RtpPlayoutKind.Packet && item.Payload.Length >= 4;
                short[] samples = new short[item.Kind == RtpPlayoutKind.Discard ? 0 : item.DurationUnits];
                if (hasPayload)
                {
                    for (int k = 0; k < samples.Length; k++)
                    {
                        samples[k] = BinaryPrimitives.ReadInt16LittleEndian(item.Payload[(4 + (k * 2))..]);
                    }
                }

                steps.Add(new Step(
                    item.Kind,
                    item.Payload.Length >= 4 ? BinaryPrimitives.ReadInt32BigEndian(item.Payload) : -1,
                    item.Header.SequenceNumber,
                    item.IsDiscontinuity,
                    samples));
            }

            RtpJitterBufferStatistics stats = buffer.Statistics;
            if (stats.CurrentDelay > TimeSpan.Zero)
            {
                delays.Add((now, stats.CurrentDelay.TotalMilliseconds));
            }
        }

        return new Run(buffer, packets.Select(p => results[p.Index]).ToList(), results, steps, delays);
    }

    private sealed record Packet(int Index, RtpHeader Header, double ArrivalMs, byte[] Payload, bool Skip);

    private sealed record Step(RtpPlayoutKind Kind, int Index, ushort Sequence, bool IsDiscontinuity, short[] Samples);

    private sealed record Run(
        RtpJitterBuffer Buffer,
        List<RtpJitterBufferInsertResult> Results,
        Dictionary<int, RtpJitterBufferInsertResult> ResultsByIndex,
        List<Step> Steps,
        List<(double Ms, double DelayMs)> Delays)
    {
        public List<int> PlayedIndexes => Steps.Where(s => s.Kind == RtpPlayoutKind.Packet).Select(s => s.Index).ToList();

        public RtpJitterBufferInsertResult ResultOf(int index) => ResultsByIndex[index];

        public double MaxDelayAfterMs(double fromMs) => Delays.Where(d => d.Ms >= fromMs).Select(d => d.DelayMs).DefaultIfEmpty(0).Max();
    }
}

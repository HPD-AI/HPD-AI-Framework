#nullable enable

using System.Buffers.Binary;
using System.Diagnostics;
using HPD.Media.Rtp;

namespace HPD.Media.Rtp.Tests.Vectors;

/// <summary>
/// <see cref="RtpJitterBuffer.MarkSkipped"/>: sequence numbers of the stream that carried no audio (RFC 4733
/// telephone events, RFC 3389 comfort noise, unknown payload types) are stepped over without loss or time.
/// </summary>
public sealed class RtpJitterBufferSkipTests
{
    private const int ClockRate = 8000;
    private const int FrameUnits = 160;
    private const double FrameMs = 20;
    private const uint Ssrc = 0x1234_5678;
    private const byte AudioPt = 0;
    private const byte EventPt = 101;
    private const byte ComfortNoisePt = 13;

    private static readonly RtpJitterBufferOptions Fixed = new() { Adaptive = false };

    [Fact]
    public void EventsMidTalkspurt_AudioSuppressed_StepOverWithSilenceAndNoLoss()
    {
        // Slots 0..49 audio, 50..59 telephone events (audio suppressed, same sequence space), 60..119 audio.
        List<Arrival> arrivals = Talkspurt(120, slot => slot is >= 50 and < 60);

        Run run = Simulate(Fixed, arrivals, endMs: 2700);

        Assert.Equal(AudioSlots(120, 50, 60), PlayedIndexes(run));
        Assert.DoesNotContain(run.Steps, x => x.Kind is RtpPlayoutKind.Loss or RtpPlayoutKind.Discard);
        Assert.DoesNotContain(run.Steps, x => x.IsDiscontinuity);
        int before = run.Steps.FindIndex(x => x.Index == 49);
        int after = run.Steps.FindIndex(x => x.Index == 60);
        Assert.Equal(10, after - before - 1);
        Assert.All(run.Steps.Skip(before + 1).Take(10), x => Assert.Equal(RtpPlayoutKind.Silence, x.Kind));
        Assert.All(run.Results, r => Assert.Equal(RtpJitterBufferInsertResult.Buffered, r));
        AssertNoLossCounters(run.Buffer.Statistics, played: 110);
    }

    [Fact]
    public void EventsMidTalkspurt_Adaptive_NoLossNoDiscontinuity()
    {
        Random random = new(8101);
        List<Arrival> arrivals = Talkspurt(400, slot => slot is >= 100 and < 160 or >= 250 and < 262, jitterMs: () => random.NextDouble() * 15);

        Run run = Simulate(new RtpJitterBufferOptions(), arrivals, endMs: 8600);

        IEnumerable<int> audio = Enumerable.Range(0, 400).Where(slot => slot is not (>= 100 and < 160 or >= 250 and < 262));
        Assert.Equal(audio, run.Steps.Where(x => x.Kind is RtpPlayoutKind.Packet or RtpPlayoutKind.Discard).Select(x => x.Index));
        Assert.DoesNotContain(run.Steps, x => x.Kind == RtpPlayoutKind.Loss);
        Assert.DoesNotContain(run.Steps, x => x.IsDiscontinuity);
        RtpJitterBufferStatistics stats = run.Buffer.Statistics;
        Assert.Equal(0, stats.ConcealedFrames);
        Assert.Equal(0, stats.Underruns);
        Assert.Equal(0, stats.LatePackets);
        Assert.Equal(0, stats.Restarts);
    }

    [Fact]
    public void EventsInterleavedWithAudio_ConsumeNoPlayoutTime()
    {
        // A sender that keeps audio flowing while sending events: every other sequence number is an event.
        List<Arrival> arrivals = [];
        for (int k = 0; k < 100; k++)
        {
            arrivals.Add(Audio(k, (ushort)(1000 + (2 * k)), (uint)(k * FrameUnits), (k * FrameMs) + 25));
            arrivals.Add(Skip((ushort)(1000 + (2 * k) + 1), EventPt, 0, (k * FrameMs) + 30));
        }

        Run run = Simulate(Fixed, arrivals, endMs: 2300);

        Assert.Equal(Enumerable.Range(0, 100), PlayedIndexes(run));
        int last = run.Steps.FindLastIndex(x => x.Kind == RtpPlayoutKind.Packet);
        Assert.All(run.Steps.Take(last), x => Assert.Equal(RtpPlayoutKind.Packet, x.Kind));
        AssertNoLossCounters(run.Buffer.Statistics, played: 100);
    }

    [Fact]
    public void ComfortNoiseDuringLongPause_KeepsTheStreamAlive()
    {
        // Audio 0..49, then 1.5 s of discontinuous transmission with a comfort noise packet every 200 ms
        // (each one takes a sequence number), then audio resumes.
        List<Arrival> arrivals = [];
        for (int i = 0; i < 50; i++)
        {
            arrivals.Add(Audio(i, (ushort)(1000 + i), (uint)(i * FrameUnits), (i * FrameMs) + 25));
        }

        int seq = 1050;
        for (double ms = 1000; ms < 2500; ms += 200)
        {
            arrivals.Add(Skip((ushort)seq++, ComfortNoisePt, (uint)(ms * 8), ms + 25));
        }

        for (int i = 0; i < 50; i++)
        {
            double sendMs = 2500 + (i * FrameMs);
            arrivals.Add(Audio(50 + i, (ushort)(seq + i), (uint)(sendMs * 8), sendMs + 25));
        }

        Run run = Simulate(Fixed, arrivals, endMs: 3600);

        Assert.Equal(Enumerable.Range(0, 100), PlayedIndexes(run));
        Assert.DoesNotContain(run.Steps, x => x.Kind is RtpPlayoutKind.Loss or RtpPlayoutKind.Discard);
        Assert.DoesNotContain(run.Steps, x => x.IsDiscontinuity);
        int gapStart = run.Steps.FindIndex(x => x.Index == 49) + 1;
        int gapEnd = run.Steps.FindIndex(x => x.Index == 50);
        Assert.InRange(gapEnd - gapStart, 70, 80);
        Assert.All(run.Steps.Skip(gapStart).Take(gapEnd - gapStart), x =>
        {
            Assert.Equal(RtpPlayoutKind.Silence, x.Kind);
            Assert.Equal(AudioPt, x.PayloadType);
        });
        AssertNoLossCounters(run.Buffer.Statistics, played: 100);
    }

    [Fact]
    public void LongDigit_TwoSeconds_NoIdlePause_ButUnmarkedGapPauses()
    {
        // 100 event packets (2 s) with audio suppressed. Marked, the stream never pauses.
        List<Arrival> arrivals = Talkspurt(200, slot => slot is >= 50 and < 150);
        Run marked = Simulate(Fixed, arrivals, endMs: 4300);

        Assert.Equal(AudioSlots(200, 50, 150), PlayedIndexes(marked));
        Assert.DoesNotContain(marked.Steps, x => x.IsDiscontinuity || x.Kind == RtpPlayoutKind.Loss);
        Assert.Equal(100, marked.Steps.Count(x => x.Kind == RtpPlayoutKind.Silence && x.AtMs < 3100));

        // The same packets without the skip marks: 2 s with no arrival pauses the buffer (idle timeout).
        Run unmarked = Simulate(Fixed, arrivals.Where(a => !a.IsSkip).ToList(), endMs: 4300);
        Assert.Contains(unmarked.Steps, x => x.IsDiscontinuity);
    }

    [Fact]
    public void LostEventInsideRun_IsSteppedOverWithoutLoss()
    {
        List<Arrival> arrivals = Talkspurt(100, slot => slot is >= 40 and < 60);
        arrivals.RemoveAll(a => a.IsSkip && a.Header.SequenceNumber is 1045 or 1046 or 1059);

        Run run = Simulate(Fixed, arrivals, endMs: 2300);

        Assert.Equal(AudioSlots(100, 40, 60), PlayedIndexes(run));
        Assert.DoesNotContain(run.Steps, x => x.Kind is RtpPlayoutKind.Loss or RtpPlayoutKind.Discard);
        AssertNoLossCounters(run.Buffer.Statistics, played: 80);
    }

    [Fact]
    public void LostEndOfRunBeforeAudioResumes_IsSteppedOverWithoutLoss()
    {
        // The last event packet (an RFC 4733 end packet) is lost and audio resumes right after it.
        List<Arrival> arrivals = Talkspurt(100, slot => slot is >= 40 and < 60);
        arrivals.RemoveAll(a => a.IsSkip && a.Header.SequenceNumber is 1057 or 1058 or 1059);

        Run run = Simulate(new RtpJitterBufferOptions(), arrivals, endMs: 2300);

        Assert.Equal(AudioSlots(100, 40, 60), PlayedIndexes(run));
        Assert.DoesNotContain(run.Steps, x => x.Kind == RtpPlayoutKind.Loss);
        Assert.Equal(0, run.Buffer.Statistics.ConcealedFrames);
    }

    [Fact]
    public void LostAudioFollowedByAudio_IsStillOneLoss()
    {
        // Marks do not hide real audio loss: a missing audio packet between two audio packets is concealed.
        List<Arrival> arrivals = Talkspurt(100, slot => slot is >= 40 and < 50);
        arrivals.RemoveAll(a => !a.IsSkip && a.Index == 70);

        Run run = Simulate(Fixed, arrivals, endMs: 2300);

        Step loss = Assert.Single(run.Steps, x => x.Kind == RtpPlayoutKind.Loss);
        Assert.Equal((ushort)1070, loss.Sequence);
        Assert.Equal(71, loss.NextIndex);
        Assert.Equal(1, run.Buffer.Statistics.ConcealedFrames);
    }

    [Fact]
    public void MissingAudioFollowedBySkip_IsSteppedOverAndItsTimePlaysAsSilence()
    {
        RtpJitterBuffer buffer = new(Fixed, ClockRate);
        byte[] payload = [1, 2, 3, 4];
        long t = 0;
        for (int i = 0; i < 10; i++)
        {
            buffer.Insert(Header((ushort)(500 + i), (uint)(i * FrameUnits)), payload, t + Ms(i * FrameMs));
        }

        // 510 is lost audio, 511 is an event, 512 is audio 40 ms later than 510.
        buffer.MarkSkipped(Header(511, 0, EventPt), Ms(220));
        buffer.Insert(Header(512, 12 * FrameUnits), payload, Ms(240));

        List<(RtpPlayoutKind Kind, int NextLength, ushort Seq)> steps = [];
        for (double ms = 10; ms <= 400; ms += 10)
        {
            while (buffer.TryDequeue(Ms(ms), out RtpPlayoutItem item))
            {
                steps.Add((item.Kind, item.NextPayload.Length, item.Header.SequenceNumber));
            }
        }

        Assert.DoesNotContain(steps, x => x.Kind == RtpPlayoutKind.Loss);
        Assert.Equal(11, steps.Count(x => x.Kind == RtpPlayoutKind.Packet));
        int resumed = steps.FindIndex(x => x.Seq == 512 && x.Kind == RtpPlayoutKind.Packet);
        Assert.Equal(
            [RtpPlayoutKind.Packet, RtpPlayoutKind.Silence, RtpPlayoutKind.Silence, RtpPlayoutKind.Packet],
            steps.Skip(resumed - 3).Take(4).Select(x => x.Kind).ToList());
    }

    [Fact]
    public void SequenceWrapAt65535_WithSkipsAcrossTheWrap()
    {
        // Audio from 65520, events on 65534, 65535, 0, 1, audio again from 2; timestamps wrap too.
        List<Arrival> arrivals = [];
        for (int slot = 0; slot < 60; slot++)
        {
            ushort seq = (ushort)(65_520 + slot);
            double arrival = (slot * FrameMs) + 25;
            uint ts = unchecked(0xFFFF_FB00u + (uint)(slot * FrameUnits));
            bool isEvent = seq is 65_534 or 65_535 or 0 or 1;
            arrivals.Add(isEvent ? Skip(seq, EventPt, 0xFFFF_FFF0u, arrival) : Audio(slot, seq, ts, arrival));
        }

        Run run = Simulate(Fixed, arrivals, endMs: 1500);

        Assert.Equal(Enumerable.Range(0, 60).Where(slot => slot is not (14 or 15 or 16 or 17)), PlayedIndexes(run));
        Assert.DoesNotContain(run.Steps, x => x.Kind is RtpPlayoutKind.Loss or RtpPlayoutKind.Discard);
        Assert.Equal(4, run.Steps.TakeWhile(x => x.Index != 18).Count(x => x.Kind == RtpPlayoutKind.Silence));
        AssertNoLossCounters(run.Buffer.Statistics, played: 56);
    }

    [Fact]
    public void ReorderedSkipsAndAudio_PlayWithoutLoss()
    {
        List<Arrival> arrivals = Talkspurt(100, slot => slot is 30 or 31 or 32 or 60 or 61);
        // Event 1031 arrives after audio 1033; audio 1059 arrives after event 1060 and 1061.
        arrivals = arrivals.Select(a => a.Header.SequenceNumber switch
        {
            1031 => a with { ArrivalMs = (33 * FrameMs) + 26 },
            1059 => a with { ArrivalMs = (61 * FrameMs) + 26 },
            _ => a,
        }).ToList();

        Run run = Simulate(Fixed, arrivals, endMs: 2300);

        Assert.Equal(Enumerable.Range(0, 100).Where(slot => slot is not (30 or 31 or 32 or 60 or 61)), PlayedIndexes(run));
        Assert.DoesNotContain(run.Steps, x => x.Kind is RtpPlayoutKind.Loss or RtpPlayoutKind.Discard);
        Assert.All(run.Results, r => Assert.Equal(RtpJitterBufferInsertResult.Buffered, r));
        AssertNoLossCounters(run.Buffer.Statistics, played: 95);
    }

    [Fact]
    public void SkipArrivingAfterItsSlotWasDeclaredLost_IsLateAndCountsNothing()
    {
        // 1030 is an event that arrives 300 ms late; audio 1031 is buffered, so 1030 is declared lost first.
        List<Arrival> arrivals = Talkspurt(60, slot => slot == 30);
        int late = arrivals.FindIndex(a => a.IsSkip);
        arrivals[late] = arrivals[late] with { ArrivalMs = (30 * FrameMs) + 25 + 300 };

        Run run = Simulate(Fixed, arrivals, endMs: 1700);

        Step loss = Assert.Single(run.Steps, x => x.Kind == RtpPlayoutKind.Loss);
        Assert.Equal((ushort)1030, loss.Sequence);
        Assert.Equal(RtpJitterBufferInsertResult.Late, run.SkipResults.Single());
        RtpJitterBufferStatistics stats = run.Buffer.Statistics;
        Assert.Equal(0, stats.LatePackets);
        Assert.Equal(1, stats.ConcealedFrames);
        Assert.Equal(0, stats.Underruns);
        Assert.Equal(59, stats.PlayedPackets);
    }

    [Fact]
    public void LongRunOfSkipsWithNoAudio_StartsNothing_ThenAudioPlaysFromItsFirstPacket()
    {
        RtpJitterBuffer buffer = new(new RtpJitterBufferOptions(), ClockRate);
        for (int i = 0; i < 1000; i++)
        {
            long now = Ms((i * FrameMs) + 25);
            Assert.Equal(RtpJitterBufferInsertResult.Buffered, buffer.MarkSkipped(Header((ushort)(65_000 + i), 4242, EventPt), now));
            Assert.False(buffer.TryDequeue(now, out _));
        }

        Assert.Equal(new RtpJitterBufferStatistics(TimeSpan.FromMilliseconds(60), TimeSpan.Zero, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0), buffer.Statistics);

        // Audio continues the same sequence space (65000 + 1000 wraps to 464).
        byte[] payload = [9, 9];
        long start = Ms((1000 * FrameMs) + 25);
        Assert.Equal(RtpJitterBufferInsertResult.Buffered, buffer.Insert(Header(464, 777), payload, start));
        Assert.False(buffer.TryDequeue(start + Ms(59), out _));
        Assert.True(buffer.TryDequeue(start + Ms(61), out RtpPlayoutItem first));
        Assert.Equal(RtpPlayoutKind.Packet, first.Kind);
        Assert.Equal((ushort)464, first.Header.SequenceNumber);
        Assert.False(first.IsDiscontinuity);
        Assert.Equal(0, buffer.Statistics.Restarts);
    }

    [Fact]
    public void SkipsBeforeTheFirstAudioPacket_AreIgnoredOrKeptByPosition()
    {
        // Events 100..104 precede the first audio packet 105; event 107 arrives before audio 106.
        RtpJitterBuffer buffer = new(Fixed, ClockRate);
        byte[] payload = new byte[4];
        for (ushort seq = 100; seq < 105; seq++)
        {
            Assert.Equal(RtpJitterBufferInsertResult.Buffered, buffer.MarkSkipped(Header(seq, 50, EventPt), Ms(seq - 100)));
        }

        Assert.Equal(RtpJitterBufferInsertResult.Buffered, buffer.MarkSkipped(Header(107, 50, EventPt), Ms(5)));
        Assert.Equal(RtpJitterBufferInsertResult.Duplicate, buffer.MarkSkipped(Header(104, 50, EventPt), Ms(6)));
        BinaryPrimitives.WriteInt32BigEndian(payload, 105);
        Assert.Equal(RtpJitterBufferInsertResult.Buffered, buffer.Insert(Header(105, 1000), payload, Ms(10)));
        BinaryPrimitives.WriteInt32BigEndian(payload, 106);
        Assert.Equal(RtpJitterBufferInsertResult.Buffered, buffer.Insert(Header(106, 1160), payload, Ms(30)));
        BinaryPrimitives.WriteInt32BigEndian(payload, 108);
        Assert.Equal(RtpJitterBufferInsertResult.Buffered, buffer.Insert(Header(108, 1320), payload, Ms(50)));
        // Before playout starts, an earlier skipped sequence number is kept (an earlier audio packet could still
        // move the start back); once playout started, it is late.
        Assert.Equal(RtpJitterBufferInsertResult.Buffered, buffer.MarkSkipped(Header(103, 50, EventPt), Ms(51)));

        List<(RtpPlayoutKind Kind, int Index, bool Discontinuity)> steps = [];
        for (double ms = 60; ms <= 200; ms += 10)
        {
            while (buffer.TryDequeue(Ms(ms), out RtpPlayoutItem item))
            {
                steps.Add((item.Kind, item.Payload.Length >= 4 ? BinaryPrimitives.ReadInt32BigEndian(item.Payload) : -1, item.IsDiscontinuity));
            }
        }

        Assert.Equal(
            [(RtpPlayoutKind.Packet, 105, false), (RtpPlayoutKind.Packet, 106, false), (RtpPlayoutKind.Packet, 108, false)],
            steps.Where(x => x.Kind == RtpPlayoutKind.Packet).ToList());
        Assert.DoesNotContain(steps, x => x.Kind == RtpPlayoutKind.Loss);
        Assert.Equal(3, buffer.Statistics.PlayedPackets);
        Assert.Equal(RtpJitterBufferInsertResult.Late, buffer.MarkSkipped(Header(102, 50, EventPt), Ms(201)));
        Assert.Equal(RtpJitterBufferInsertResult.Late, buffer.MarkSkipped(Header(107, 50, EventPt), Ms(202)));
        Assert.Equal(0, buffer.Statistics.LatePackets);
    }

    [Fact]
    public void SkipBeforeFirstAudioReordered_AudioThatMovesTheStartBackKeepsTheSkip()
    {
        // Audio 102 arrives first, then event 101 (reordered), then audio 100, all before playout starts.
        RtpJitterBuffer buffer = new(Fixed, ClockRate);
        byte[] payload = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(payload, 102);
        buffer.Insert(Header(102, 2 * FrameUnits), payload, Ms(40));
        Assert.Equal(RtpJitterBufferInsertResult.Buffered, buffer.MarkSkipped(Header(101, 0, EventPt), Ms(42)));
        BinaryPrimitives.WriteInt32BigEndian(payload, 100);
        buffer.Insert(Header(100, 0), payload, Ms(45));

        List<(RtpPlayoutKind Kind, int Index)> steps = [];
        for (double ms = 50; ms <= 200; ms += 10)
        {
            while (buffer.TryDequeue(Ms(ms), out RtpPlayoutItem item))
            {
                steps.Add((item.Kind, item.Payload.Length >= 4 ? BinaryPrimitives.ReadInt32BigEndian(item.Payload) : -1));
            }
        }

        Assert.Equal([(RtpPlayoutKind.Packet, 100), (RtpPlayoutKind.Silence, -1), (RtpPlayoutKind.Packet, 102)], steps.Take(3).ToList());
        Assert.DoesNotContain(steps, x => x.Kind == RtpPlayoutKind.Loss);
    }

    [Fact]
    public void DuplicatesBetweenSkipsAndAudio_AreDropped()
    {
        RtpJitterBuffer buffer = new(Fixed, ClockRate);
        byte[] payload = [1];
        Assert.Equal(RtpJitterBufferInsertResult.Buffered, buffer.Insert(Header(10, 0), payload, 0));
        Assert.Equal(RtpJitterBufferInsertResult.Buffered, buffer.MarkSkipped(Header(11, 0, EventPt), Ms(1)));
        Assert.Equal(RtpJitterBufferInsertResult.Duplicate, buffer.MarkSkipped(Header(11, 0, EventPt), Ms(2)));
        Assert.Equal(RtpJitterBufferInsertResult.Duplicate, buffer.Insert(Header(11, FrameUnits), payload, Ms(3)));
        Assert.Equal(RtpJitterBufferInsertResult.Duplicate, buffer.MarkSkipped(Header(10, 0, EventPt), Ms(4)));
        Assert.Equal(1, buffer.Statistics.BufferedPackets);
        Assert.Equal(0, buffer.Statistics.LatePackets);
    }

    [Fact]
    public void SkipWithNewSsrc_OrBeyondCapacity_Restarts()
    {
        RtpJitterBuffer buffer = new(Fixed, ClockRate);
        byte[] payload = new byte[4];
        for (int i = 0; i < 4; i++)
        {
            buffer.Insert(Header((ushort)i, (uint)(i * FrameUnits)), payload, Ms(i * FrameMs));
        }

        Assert.True(buffer.TryDequeue(Ms(61), out RtpPlayoutItem beforeRestart));
        Assert.Equal(RtpPlayoutKind.Packet, beforeRestart.Kind);
        Assert.Equal(RtpJitterBufferInsertResult.Restarted, buffer.MarkSkipped(Header(9, 0, EventPt, ssrc: 0xCAFE_F00D), Ms(80)));
        Assert.Equal(1, buffer.Statistics.Restarts);
        Assert.Equal(0, buffer.Statistics.BufferedPackets);
        Assert.False(buffer.TryDequeue(Ms(90), out _));

        // The new SSRC's audio continues its sequence space without a second restart.
        Assert.Equal(RtpJitterBufferInsertResult.Buffered, buffer.Insert(Header(10, 5000, ssrc: 0xCAFE_F00D), payload, Ms(100)));
        Assert.Equal(1, buffer.Statistics.Restarts);
        Assert.True(buffer.TryDequeue(Ms(161), out RtpPlayoutItem first));
        Assert.Equal(RtpPlayoutKind.Packet, first.Kind);
        Assert.True(first.IsDiscontinuity);

        Assert.Equal(RtpJitterBufferInsertResult.Restarted, buffer.MarkSkipped(Header(1000, 0, EventPt, ssrc: 0xCAFE_F00D), Ms(170)));
        Assert.Equal(2, buffer.Statistics.Restarts);
        Assert.False(buffer.TryDequeue(Ms(300), out _));
    }

    [Fact]
    public void SilenceAndLossHeaders_KeepTheAudioPayloadType()
    {
        List<Arrival> arrivals = Talkspurt(40, slot => slot is >= 10 and < 20);

        Run run = Simulate(Fixed, arrivals, endMs: 1000);

        Assert.Contains(run.Steps, x => x.Kind == RtpPlayoutKind.Silence);
        Assert.All(run.Steps, x => Assert.Equal(AudioPt, x.PayloadType));
    }

    [Fact]
    public void BelowTargetInsideSkipRun_StretchesWithSilenceNotLoss()
    {
        // Odd packets of the first talkspurt arrive 120 ms late, so after the 50-packet warm-up the target jumps
        // well above the current delay. The digit starts there: the stretch steps must be silence, not loss.
        List<Arrival> Build(bool mark)
        {
            List<Arrival> list = [];
            for (int slot = 0; slot < 150; slot++)
            {
                ushort seq = (ushort)(1000 + slot);
                bool isEvent = slot is >= 52 and < 100;
                double arrival = (slot * FrameMs) + 25 + (slot < 52 && slot % 2 == 1 ? 120 : 0);
                if (isEvent)
                {
                    if (mark)
                    {
                        list.Add(Skip(seq, EventPt, 52 * FrameUnits, arrival));
                    }
                }
                else
                {
                    list.Add(Audio(slot, seq, (uint)(slot * FrameUnits), arrival));
                }
            }

            return list;
        }

        Run marked = Simulate(new RtpJitterBufferOptions(), Build(mark: true), endMs: 3400);
        Assert.DoesNotContain(marked.Steps, x => x.Kind == RtpPlayoutKind.Loss && x.Sequence is >= 1052 and < 1100);
        Assert.Contains(marked.Steps, x => x.Kind == RtpPlayoutKind.Silence && x.Below && x.Sequence is >= 1052 and < 1100);
        Assert.DoesNotContain(marked.Steps, x => x.IsDiscontinuity);

        // Control: the same timeline with the events lost instead of marked stretches with loss steps.
        Run unmarked = Simulate(new RtpJitterBufferOptions(), Build(mark: false), endMs: 3400);
        Assert.Contains(unmarked.Steps, x => x.Kind == RtpPlayoutKind.Loss && x.Sequence is >= 1052 and < 1100);
    }

    [Fact]
    public void SteadyStateWithEventBursts_AllocatesNothing()
    {
        Random random = new(9009);
        RtpJitterBuffer buffer = new(new RtpJitterBufferOptions(), ClockRate);
        byte[] payload = new byte[160];
        long origin = 1_000_000;
        const int warmup = 300;
        const int total = 3300;
        double[] arrivals = new double[total];
        for (int i = 0; i < total; i++)
        {
            arrivals[i] = (i * FrameMs) + 20 + random.NextDouble() * 30;
        }

        int[] order = Enumerable.Range(0, total).OrderBy(i => arrivals[i]).ToArray();
        int next = 0;
        long sink = 0;
        double tickMs = 0;

        // Every 50th slot starts a 6-packet event burst (audio suppressed); every 97th is comfort noise.
        static bool IsSkip(int slot) => slot % 50 < 6 || slot % 97 == 0;

        void RunUntil(int packetCount)
        {
            while (next < packetCount)
            {
                tickMs += 10;
                while (next < order.Length && arrivals[order[next]] <= tickMs)
                {
                    int i = order[next++];
                    long arrival = origin + Ms(arrivals[i]);
                    sink += IsSkip(i)
                        ? (int)buffer.MarkSkipped(Header((ushort)(30_000 + i), 7, EventPt), arrival)
                        : (int)buffer.Insert(Header((ushort)(30_000 + i), (uint)(i * FrameUnits)), payload, arrival);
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
        Assert.Equal(0, buffer.Statistics.Restarts);
        Assert.True(buffer.Statistics.PlayedPackets > total / 2);
    }

    private static void AssertNoLossCounters(RtpJitterBufferStatistics stats, long played)
    {
        Assert.Equal(played, stats.PlayedPackets);
        Assert.Equal(0, stats.ConcealedFrames);
        Assert.Equal(0, stats.Underruns);
        Assert.Equal(0, stats.LatePackets);
        Assert.Equal(0, stats.DiscardedPackets);
        Assert.Equal(0, stats.Restarts);
        Assert.Equal(0, stats.FecRecoveredFrames);
    }

    private static IEnumerable<int> AudioSlots(int count, int skipFrom, int skipTo) =>
        Enumerable.Range(0, count).Where(slot => slot < skipFrom || slot >= skipTo);

    private static List<int> PlayedIndexes(Run run) =>
        run.Steps.Where(x => x.Kind == RtpPlayoutKind.Packet).Select(x => x.Index).ToList();

    // One packet per 20 ms slot, sequence 1000 + slot; audio timestamps follow the slot (time keeps running while
    // audio is suppressed). Event packets carry the event start timestamp, which the buffer must ignore.
    private static List<Arrival> Talkspurt(int slots, Func<int, bool> isEvent, Func<double>? jitterMs = null)
    {
        List<Arrival> list = new(slots);
        int eventStart = -1;
        for (int slot = 0; slot < slots; slot++)
        {
            ushort seq = (ushort)(1000 + slot);
            double arrival = (slot * FrameMs) + 25 + (jitterMs?.Invoke() ?? 0);
            if (isEvent(slot))
            {
                eventStart = eventStart < 0 ? slot : eventStart;
                list.Add(Skip(seq, EventPt, (uint)(eventStart * FrameUnits), arrival));
            }
            else
            {
                eventStart = -1;
                list.Add(Audio(slot, seq, (uint)(slot * FrameUnits), arrival));
            }
        }

        return list;
    }

    private static Arrival Audio(int index, ushort seq, uint ts, double arrivalMs) => new(index, Header(seq, ts), arrivalMs, IsSkip: false);

    private static Arrival Skip(ushort seq, byte payloadType, uint ts, double arrivalMs) => new(-1, Header(seq, ts, payloadType), arrivalMs, IsSkip: true);

    private static long Ms(double ms) => (long)Math.Round(ms * Stopwatch.Frequency / 1000.0);

    private static RtpHeader Header(ushort seq, uint ts, byte payloadType = AudioPt, uint ssrc = Ssrc) => new()
    {
        PayloadType = payloadType,
        SequenceNumber = seq,
        Timestamp = ts,
        Ssrc = ssrc,
    };

    private static Run Simulate(RtpJitterBufferOptions options, List<Arrival> arrivals, double endMs, double tickMs = 10)
    {
        RtpJitterBuffer buffer = new(options, ClockRate);
        long origin = 987_654_321;
        List<Arrival> byArrival = arrivals.Select((a, i) => (a, i)).OrderBy(x => x.a.ArrivalMs).ThenBy(x => x.i).Select(x => x.a).ToList();
        List<RtpJitterBufferInsertResult> results = [];
        List<RtpJitterBufferInsertResult> skipResults = [];
        List<Step> steps = [];
        byte[] payload = new byte[8];
        int next = 0;
        for (double now = tickMs; now <= endMs; now += tickMs)
        {
            while (next < byArrival.Count && byArrival[next].ArrivalMs <= now)
            {
                Arrival arrival = byArrival[next++];
                long at = origin + Ms(arrival.ArrivalMs);
                RtpJitterBufferInsertResult result;
                if (arrival.IsSkip)
                {
                    result = buffer.MarkSkipped(arrival.Header, at);
                    skipResults.Add(result);
                }
                else
                {
                    BinaryPrimitives.WriteInt32BigEndian(payload, arrival.Index);
                    result = buffer.Insert(arrival.Header, payload, at);
                }

                results.Add(result);
            }

            RtpJitterBufferStatistics before = buffer.Statistics;
            bool below = before.CurrentDelay < before.TargetDelay;
            while (buffer.TryDequeue(origin + Ms(now), out RtpPlayoutItem item))
            {
                steps.Add(new Step(
                    item.Kind,
                    item.Payload.Length >= 4 ? BinaryPrimitives.ReadInt32BigEndian(item.Payload) : -1,
                    item.NextPayload.Length >= 4 ? BinaryPrimitives.ReadInt32BigEndian(item.NextPayload) : -1,
                    item.Header.SequenceNumber,
                    item.Header.PayloadType,
                    item.IsDiscontinuity,
                    below,
                    now));
            }
        }

        return new Run(buffer, steps, results, skipResults);
    }

    private sealed record Arrival(int Index, RtpHeader Header, double ArrivalMs, bool IsSkip);

    private sealed record Step(RtpPlayoutKind Kind, int Index, int NextIndex, ushort Sequence, byte PayloadType, bool IsDiscontinuity, bool Below, double AtMs);

    private sealed record Run(RtpJitterBuffer Buffer, List<Step> Steps, List<RtpJitterBufferInsertResult> Results, List<RtpJitterBufferInsertResult> SkipResults);
}

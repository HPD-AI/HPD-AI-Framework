#nullable enable

using System.Buffers;
using HPD.Media.Congestion;

namespace HPD.Media.RtpTransport.Tests;

/// <summary>
/// The pacer on the controller's rates (design section 5), on fake time: rate following, audio counted and never waiting, audio retransmissions before
/// video ones, round-robin service per SSRC, the queue-time limit, padding only when nothing waits, and probe clusters one after another.
/// </summary>
public sealed class PacerRatesTests
{
    private const long Frequency = TimeSpan.TicksPerSecond;

    private static RtpPacer Create(long bitsPerSecond = 800_000, int maxQueueSeconds = 3600, int burstMilliseconds = 40) =>
        new(
            new RtpPacerOptions { MaxBurst = TimeSpan.FromMilliseconds(burstMilliseconds), MaxQueueTime = TimeSpan.FromSeconds(maxQueueSeconds), VideoQueueBytes = 4_000_000, RetransmissionQueueBytes = 4_000_000 },
            Frequency,
            bitsPerSecond,
            probePacketLimit: 1200);

    private static PacerItem Item(RtpPacketPriority priority, uint ssrc, int length = 1000, RtpMediaKind kind = RtpMediaKind.Video) => new()
    {
        Buffer = ArrayPool<byte>.Shared.Rent(length),
        Length = length,
        Ssrc = ssrc,
        Priority = priority,
        Kind = kind,
        Retransmission = priority == RtpPacketPriority.Retransmission
    };

    private static void Enqueue(RtpPacer pacer, RtpPacketPriority priority, uint ssrc, long now = 0, int length = 1000, RtpMediaKind kind = RtpMediaKind.Video) =>
        pacer.Enqueue(Item(priority, ssrc, length, kind), now, out _, out _);

    private static ProbeClusterConfig Cluster(int id, long bitsPerSecond, int minPackets = 5, int minBytes = 3000) => new()
    {
        Id = id,
        TargetBitrate = bitsPerSecond,
        TargetDuration = TimeSpan.FromMilliseconds(15),
        MinPacketDelta = TimeSpan.FromMilliseconds(2),
        MinPacketCount = minPackets,
        MinBytes = minBytes
    };

    /// <summary>Releases what the pacer lets out until it waits, and returns the bytes.</summary>
    private static long Drain(RtpPacer pacer, long now, List<PacerItem>? released = null)
    {
        long bytes = 0;
        while (pacer.TryDequeue(now, out PacerItem item, out _) == PacerOutcome.Released)
        {
            bytes += item.Length;
            released?.Add(item);
            ArrayPool<byte>.Shared.Return(item.Buffer);
        }

        return bytes;
    }

    [Fact]
    public void TheRelease_FollowsTheRateTheControllerSets()
    {
        // 800 kbit/s is 100,000 bytes/s; the 40 ms burst is 4,000 bytes.
        RtpPacer pacer = Create(800_000);
        for (int i = 0; i < 400; i++)
        {
            Enqueue(pacer, RtpPacketPriority.Video, 7);
        }

        long released = Drain(pacer, 0);
        Assert.InRange(released, 4000, 5000);

        // One second at that rate, then the controller halves the rate and the next second releases half as much.
        long now = 0;
        long total = 0;
        for (int step = 0; step < 100; step++)
        {
            now += Frequency / 100;
            total += Drain(pacer, now);
        }

        Assert.InRange(total, 96_000, 106_000);

        pacer.SetTargetRate(400_000);
        total = 0;
        for (int step = 0; step < 100; step++)
        {
            now += Frequency / 100;
            total += Drain(pacer, now);
        }

        Assert.InRange(total, 48_000, 56_000);
    }

    [Fact]
    public void AnAudioPacket_NeverWaits_EvenWhenTheBudgetIsInDebt_AndTheDebtIsCappedAt500Milliseconds()
    {
        RtpPacer pacer = Create(800_000);
        for (int i = 0; i < 200; i++)
        {
            Enqueue(pacer, RtpPacketPriority.Audio, 1, length: 1000, kind: RtpMediaKind.Audio);
        }

        Assert.Equal(200_000, Drain(pacer, 0));
        Enqueue(pacer, RtpPacketPriority.Video, 7);

        // 100,000 bytes/s: a debt of 500 ms is 50,000 bytes, whatever audio took (200,000), and the video waits it out.
        Assert.Equal(PacerOutcome.Wait, pacer.TryDequeue(0, out _, out long wait));
        Assert.InRange(wait / (double)Frequency, 0.5, 0.51);
        Enqueue(pacer, RtpPacketPriority.Audio, 1, length: 100, kind: RtpMediaKind.Audio);
        Assert.Equal(PacerOutcome.Released, pacer.TryDequeue(0, out PacerItem audio, out _));
        Assert.Equal(1u, audio.Ssrc);
        ArrayPool<byte>.Shared.Return(audio.Buffer);
    }

    [Fact]
    public void AudioRetransmissions_GoBeforeVideoRetransmissions()
    {
        RtpPacer pacer = Create(80_000_000);
        Enqueue(pacer, RtpPacketPriority.Retransmission, 20, length: 500, kind: RtpMediaKind.Video);
        Enqueue(pacer, RtpPacketPriority.Retransmission, 21, length: 500, kind: RtpMediaKind.Video);
        Enqueue(pacer, RtpPacketPriority.Retransmission, 10, length: 200, kind: RtpMediaKind.Audio);

        var released = new List<PacerItem>();
        Drain(pacer, 0, released);

        Assert.Equal([10u, 20u, 21u], released.Select(item => item.Ssrc));
    }

    [Fact]
    public void TwoVideoSenders_AreServedInTurn_OneEachWhileBothHaveQueued()
    {
        RtpPacer pacer = Create(80_000_000);
        for (int i = 0; i < 6; i++)
        {
            Enqueue(pacer, RtpPacketPriority.Video, 30);
        }

        for (int i = 0; i < 3; i++)
        {
            Enqueue(pacer, RtpPacketPriority.Video, 31);
        }

        var released = new List<PacerItem>();
        Drain(pacer, 0, released);

        // The deep queue of 30 does not starve 31: they alternate while both have packets, then 30 finishes.
        Assert.Equal([30u, 31u, 30u, 31u, 30u, 31u, 30u, 30u, 30u], released.Select(item => item.Ssrc));
    }

    [Fact]
    public void ASenderWithPacketsQueued_KeepsItsOrder_WithinItsOwnQueue()
    {
        RtpPacer pacer = Create(80_000_000);
        for (int i = 0; i < 4; i++)
        {
            PacerItem item = Item(RtpPacketPriority.Video, 40, 100 + i);
            pacer.Enqueue(item, 0, out _, out _);
        }

        var released = new List<PacerItem>();
        Drain(pacer, 0, released);

        Assert.Equal([100, 101, 102, 103], released.Select(item => item.Length));
    }

    [Fact]
    public void WhenTheQueueCouldNotDrainInTime_TheRateRisesToDrainItWithinTheLimit()
    {
        // 80 kbit/s is 10,000 bytes/s; 100,000 bytes queued would take 10 s, with a limit of 2 s the rate rises to about 50,000 bytes/s.
        RtpPacer pacer = Create(80_000, maxQueueSeconds: 2);
        for (int i = 0; i < 100; i++)
        {
            Enqueue(pacer, RtpPacketPriority.Video, 7, now: 0);
        }

        long now = 0;
        long released = 0;
        while (now < 2 * Frequency + (Frequency / 10))
        {
            PacerOutcome outcome = pacer.TryDequeue(now, out PacerItem item, out long wait);
            if (outcome == PacerOutcome.Released)
            {
                released += item.Length;
                ArrayPool<byte>.Shared.Return(item.Buffer);
                continue;
            }

            if (outcome == PacerOutcome.Empty)
            {
                break;
            }

            Assert.Equal(PacerOutcome.Wait, outcome);
            now += wait;
        }

        // At the plain rate 2.1 s would release 21,000 bytes; with the drain the queue is empty by the limit.
        Assert.True(released >= 99_000, $"{released} bytes were released.");
        Assert.Equal(0, pacer.QueuedPackets(RtpPacketPriority.Video));
    }

    [Fact]
    public void QueuedDuration_IsTheTimeTheSendersPacketsNeedAtTheRate()
    {
        RtpPacer pacer = Create(800_000);
        for (int i = 0; i < 10; i++)
        {
            Enqueue(pacer, RtpPacketPriority.Video, 7);
        }

        Enqueue(pacer, RtpPacketPriority.Video, 8, length: 500);

        // 10,000 bytes at 100,000 bytes/s: 100 ms for sender 7; sender 8 has 500 bytes: 5 ms.
        Assert.InRange(pacer.QueuedDuration(7, 0, 0).TotalMilliseconds, 99, 101);
        Assert.InRange(pacer.QueuedDuration(8, 0, 0).TotalMilliseconds, 4.9, 5.1);
        Assert.InRange(pacer.QueuedDuration(7, 8, 0).TotalMilliseconds, 104, 106);
        Assert.Equal(TimeSpan.Zero, pacer.QueuedDuration(9, 0, 0));
    }

    [Fact]
    public void Padding_IsAskedForOnlyWhenNothingWaits_AndInFiveMillisecondsOfThePaddingRate()
    {
        RtpPacer pacer = Create(8_000_000);
        pacer.SetPaddingRate(1_600_000);          // 200,000 bytes/s: 1,000 bytes every 5 ms
        Enqueue(pacer, RtpPacketPriority.Video, 7);

        // Media waits: it goes first, and no padding is asked for while it is queued.
        Assert.Equal(PacerOutcome.Released, pacer.TryDequeue(0, out PacerItem media, out _));
        ArrayPool<byte>.Shared.Return(media.Buffer);

        // Nothing waits now: the first request comes at once, and its credit is a full five milliseconds only after that time.
        Assert.Equal(PacerOutcome.Wait, pacer.TryDequeue(0, out _, out long wait));
        Assert.InRange(wait, 1, Frequency / 100);
        long now = wait;
        PacerOutcome outcome = pacer.TryDequeue(now, out PacerItem request, out _);
        Assert.Equal(PacerOutcome.Padding, outcome);
        Assert.Equal(RtpPacketPriority.Padding, request.Priority);
        Assert.InRange(request.Length, 50, 1200);

        // A packet queued meanwhile is served before any more padding.
        pacer.PaddingSent(request.Length);
        Enqueue(pacer, RtpPacketPriority.Video, 7, now: now);
        Assert.Equal(PacerOutcome.Released, pacer.TryDequeue(now, out PacerItem again, out _));
        ArrayPool<byte>.Shared.Return(again.Buffer);
    }

    [Fact]
    public void WithNoPaddingRate_NothingIsAskedFor()
    {
        RtpPacer pacer = Create(8_000_000);
        Assert.Equal(PacerOutcome.Empty, pacer.TryDequeue(0, out _, out _));
        Assert.Equal(PacerOutcome.Empty, pacer.TryDequeue(10 * Frequency, out _, out _));
    }

    [Fact]
    public void PaddingNobodyCanBuild_IsAskedForAgainAfterAWhile_NotAtOnce()
    {
        RtpPacer pacer = Create(8_000_000);
        pacer.SetPaddingRate(1_600_000);
        Assert.Equal(PacerOutcome.Wait, pacer.TryDequeue(0, out _, out long first));
        long now = first;
        Assert.Equal(PacerOutcome.Padding, pacer.TryDequeue(now, out _, out _));

        pacer.PaddingUnavailable(now);

        Assert.Equal(PacerOutcome.Wait, pacer.TryDequeue(now, out _, out long wait));
        Assert.InRange(wait / (double)Frequency, 0.099, 0.101);
    }

    [Fact]
    public void ProbeClusters_RunOneAfterTheOther_TheFirstPacketIsOneByteOfPadding_AndMediaWaitsBehindThem()
    {
        RtpPacer pacer = Create(8_000_000);
        Assert.True(pacer.AddProbeCluster(Cluster(1, 2_000_000)));
        Assert.True(pacer.AddProbeCluster(Cluster(2, 4_000_000)));
        Enqueue(pacer, RtpPacketPriority.Video, 7);

        var sequence = new List<(int Cluster, int Bytes)>();
        long now = 0;
        long firstStart = -1;
        long secondStart = -1;
        for (int guard = 0; guard < 200 && pacer.PendingClusters > 0; guard++)
        {
            PacerOutcome outcome = pacer.TryDequeue(now, out PacerItem item, out long wait);
            if (outcome == PacerOutcome.Probe)
            {
                sequence.Add((item.ProbeClusterId, item.Length));
                if (item.ProbeClusterId == 1 && firstStart < 0)
                {
                    firstStart = now;
                }

                if (item.ProbeClusterId == 2 && secondStart < 0)
                {
                    secondStart = now;
                }

                pacer.ProbeSent(item.ProbeClusterId, item.Length);
                continue;
            }

            // While a cluster runs the media waits: the queued video is not released between probe packets.
            Assert.Equal(PacerOutcome.Wait, outcome);
            now += wait;
        }

        Assert.Equal(0, pacer.PendingClusters);
        Assert.Equal((1, 1), sequence[0]);
        int firstCount = sequence.Count(entry => entry.Cluster == 1);
        Assert.True(firstCount >= 5, $"{firstCount} packets in the first cluster");
        Assert.True(sequence.Take(firstCount).All(entry => entry.Cluster == 1), "The second cluster started before the first ended.");
        Assert.Equal((2, 1), sequence[firstCount]);
        Assert.True(secondStart > firstStart);
        Assert.Equal(1, pacer.QueuedPackets(RtpPacketPriority.Video));

        // With the clusters done the media goes.
        Assert.Equal(PacerOutcome.Released, pacer.TryDequeue(now, out PacerItem media, out _));
        ArrayPool<byte>.Shared.Return(media.Buffer);
    }

    [Fact]
    public void AProbePacket_IsScheduledAtSentBytesOverTheClusterRate_AndMayGoOneMillisecondEarly()
    {
        RtpPacer pacer = Create(8_000_000);
        pacer.AddProbeCluster(Cluster(1, 800_000, minPackets: 5, minBytes: 2_000));      // 100,000 bytes/s

        Assert.Equal(PacerOutcome.Probe, pacer.TryDequeue(0, out PacerItem first, out _));
        Assert.Equal(1, first.Length);
        pacer.ProbeSent(1, 1);

        // The second packet is due 1 byte / 100,000 bytes/s = 10 microseconds after the start: it goes at once.
        Assert.Equal(PacerOutcome.Probe, pacer.TryDequeue(0, out PacerItem second, out _));
        Assert.Equal(200, second.Length);              // 800 kbit/s x 2 ms
        pacer.ProbeSent(1, 200);

        // The third is due 201 bytes / 100,000 bytes/s = 2.01 ms after the start, and may go 1 ms early.
        Assert.Equal(PacerOutcome.Wait, pacer.TryDequeue(0, out _, out long wait));
        Assert.InRange(wait / (double)Frequency * 1000, 1.0, 1.02);
        Assert.Equal(PacerOutcome.Probe, pacer.TryDequeue(wait, out _, out _));
    }

    [Fact]
    public void AClusterThatStartsMoreThan10MillisecondsLate_IsDiscardedAndTheNextOneRuns()
    {
        RtpPacer pacer = Create(8_000_000);
        pacer.AddProbeCluster(Cluster(1, 800_000));
        pacer.AddProbeCluster(Cluster(2, 800_000));
        Assert.Equal(PacerOutcome.Probe, pacer.TryDequeue(0, out PacerItem first, out _));
        pacer.ProbeSent(1, first.Length);

        // The egress loop was held up: the next packet of cluster 1 is 50 ms past its schedule, so the cluster measures nothing and goes.
        Assert.Equal(PacerOutcome.Probe, pacer.TryDequeue(Frequency / 20, out PacerItem next, out _));
        Assert.Equal(2, next.ProbeClusterId);
        Assert.Equal(1, pacer.ClustersDiscarded);
    }

    [Fact]
    public void AClusterTheEgressLoopCannotBuild_IsDiscarded()
    {
        RtpPacer pacer = Create(8_000_000);
        pacer.AddProbeCluster(Cluster(1, 800_000));
        Assert.Equal(PacerOutcome.Probe, pacer.TryDequeue(0, out _, out _));

        pacer.ProbeFailed(1);

        Assert.Equal(0, pacer.PendingClusters);
        Assert.Equal(1, pacer.ClustersDiscarded);
        Assert.Equal(PacerOutcome.Empty, pacer.TryDequeue(0, out _, out _));
    }

    [Fact]
    public void NoMoreThanFiveClustersWait()
    {
        RtpPacer pacer = Create(8_000_000);
        for (int id = 1; id <= 5; id++)
        {
            Assert.True(pacer.AddProbeCluster(Cluster(id, 800_000)));
        }

        Assert.False(pacer.AddProbeCluster(Cluster(6, 800_000)));
        Assert.Equal(5, pacer.PendingClusters);
        pacer.ClearClusters();
        Assert.Equal(0, pacer.PendingClusters);
    }

    [Fact]
    public void TheQueueOfAClass_DropsTheOldestAcrossTheSsrcsWhenItIsFull()
    {
        var pacer = new RtpPacer(new RtpPacerOptions { VideoQueueBytes = 4096 }, Frequency, 800_000, 1200);
        Enqueue(pacer, RtpPacketPriority.Video, 1, now: 1, length: 1500);
        Enqueue(pacer, RtpPacketPriority.Video, 2, now: 2, length: 1500);
        Enqueue(pacer, RtpPacketPriority.Video, 2, now: 3, length: 1500);

        Assert.Equal(1, pacer.Dropped(RtpPacketPriority.Video));
        Assert.Equal(0, pacer.QueuedBytesOf(1));
        Assert.Equal(3000, pacer.QueuedBytesOf(2));
    }
}

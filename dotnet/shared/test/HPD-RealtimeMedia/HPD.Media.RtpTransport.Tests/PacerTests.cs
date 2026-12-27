#nullable enable

using System.Buffers;

namespace HPD.Media.RtpTransport.Tests;

/// <summary>The pacer (design section 3.4): priority queues, the leaky bucket, overflow, on fake time.</summary>
public sealed class PacerTests
{
    private const long Frequency = TimeSpan.TicksPerSecond;

    private static RtpPacer Create(long rateBitsPerSecond = 800_000, int burstMilliseconds = 40, int queueBytes = 1_000_000, int maxQueueSeconds = 3600) =>
        new(
            new RtpPacerOptions
            {
                MaxBurst = TimeSpan.FromMilliseconds(burstMilliseconds),
                MaxQueueTime = TimeSpan.FromSeconds(maxQueueSeconds),
                AudioQueueBytes = queueBytes,
                RetransmissionQueueBytes = queueBytes,
                VideoQueueBytes = queueBytes,
                PaddingQueueBytes = queueBytes
            },
            Frequency,
            rateBitsPerSecond,
            probePacketLimit: 1200);

    private static PacerItem Item(RtpPacketPriority priority, int length = 1000, uint ssrc = 1) => new()
    {
        Buffer = ArrayPool<byte>.Shared.Rent(length),
        Length = length,
        Ssrc = ssrc,
        Priority = priority
    };

    private static void Enqueue(RtpPacer pacer, RtpPacketPriority priority, int length = 1000, uint ssrc = 1) =>
        pacer.Enqueue(Item(priority, length, ssrc), 0, out _, out _);

    [Fact]
    public void ReleaseOrder_IsAudioThenRetransmissionThenVideoThenPadding()
    {
        RtpPacer pacer = Create(rateBitsPerSecond: 80_000_000);
        Enqueue(pacer, RtpPacketPriority.Padding, ssrc: 4);
        Enqueue(pacer, RtpPacketPriority.Video, ssrc: 3);
        Enqueue(pacer, RtpPacketPriority.Retransmission, ssrc: 2);
        Enqueue(pacer, RtpPacketPriority.Audio, ssrc: 1);

        var order = new List<uint>();
        while (pacer.TryDequeue(0, out PacerItem item, out _) == PacerOutcome.Released)
        {
            order.Add(item.Ssrc);
        }

        Assert.Equal([1u, 2u, 3u, 4u], order);
    }

    [Fact]
    public void WithinAClass_PacketsGoOutInTheOrderTheyWereQueued()
    {
        RtpPacer pacer = Create(rateBitsPerSecond: 80_000_000);
        for (uint i = 1; i <= 5; i++)
        {
            Enqueue(pacer, RtpPacketPriority.Retransmission, 100, ssrc: i);
        }

        var order = new List<uint>();
        while (pacer.TryDequeue(0, out PacerItem item, out _) == PacerOutcome.Released)
        {
            order.Add(item.Ssrc);
        }

        Assert.Equal([1u, 2u, 3u, 4u, 5u], order);
    }

    [Fact]
    public void Audio_IsNeverBudgetLimited_ButItsBytesAreCounted()
    {
        // Design section 5.2: audio is released at once and counted, so the budget and the estimate agree. 10 kB/s, 100 B burst.
        RtpPacer pacer = Create(rateBitsPerSecond: 80_000, burstMilliseconds: 10);
        for (int i = 0; i < 100; i++)
        {
            Enqueue(pacer, RtpPacketPriority.Audio, 1000);
        }

        int released = 0;
        while (pacer.TryDequeue(0, out PacerItem _, out _) == PacerOutcome.Released)
        {
            released++;
        }

        Assert.Equal(100, released);

        // The 100 kB the audio took is a debt, capped at 500 ms of the rate (5,000 bytes), which the other classes pay out first.
        Enqueue(pacer, RtpPacketPriority.Retransmission, 50);
        Assert.Equal(PacerOutcome.Wait, pacer.TryDequeue(0, out _, out long wait));
        double seconds = wait / (double)Frequency;
        Assert.InRange(seconds, 0.5, 0.51);
        Assert.Equal(PacerOutcome.Released, pacer.TryDequeue(wait, out _, out _));
    }

    [Fact]
    public void AudioQueuedBehindASpentBudget_StillGoesBeforeTheWaitingClasses()
    {
        RtpPacer pacer = Create(rateBitsPerSecond: 80_000, burstMilliseconds: 100);
        Enqueue(pacer, RtpPacketPriority.Padding, 2000, ssrc: 9);
        Assert.Equal(PacerOutcome.Released, pacer.TryDequeue(0, out PacerItem padding, out _));     // takes the burst into debt
        Enqueue(pacer, RtpPacketPriority.Padding, 100, ssrc: 9);
        Assert.Equal(PacerOutcome.Wait, pacer.TryDequeue(0, out _, out long wait));
        Assert.True(wait > 0);

        Enqueue(pacer, RtpPacketPriority.Audio, 100, ssrc: 1);
        Assert.Equal(PacerOutcome.Released, pacer.TryDequeue(0, out PacerItem audio, out _));
        Assert.Equal(1u, audio.Ssrc);
        Assert.Equal(PacerOutcome.Wait, pacer.TryDequeue(0, out _, out _));
        ArrayPool<byte>.Shared.Return(padding.Buffer);
        ArrayPool<byte>.Shared.Return(audio.Buffer);
    }

    [Fact]
    public void LeakyBucket_ReleasesTheBurstAtOnce_ThenTheTargetRate()
    {
        // 800 kbit/s is 100,000 bytes/s; a 40 ms burst is 4,000 bytes.
        RtpPacer pacer = Create(rateBitsPerSecond: 800_000, burstMilliseconds: 40);
        for (int i = 0; i < 400; i++)
        {
            Enqueue(pacer, RtpPacketPriority.Padding, 1000);
        }

        long releasedBytes = 0;
        long now = 0;
        var timeline = new List<(long Now, long Bytes)>();
        while (now <= 2 * Frequency)
        {
            PacerOutcome outcome = pacer.TryDequeue(now, out PacerItem item, out long wait);
            if (outcome == PacerOutcome.Released)
            {
                releasedBytes += item.Length;
                ArrayPool<byte>.Shared.Return(item.Buffer);
                continue;
            }

            timeline.Add((now, releasedBytes));
            Assert.Equal(PacerOutcome.Wait, outcome);
            now += wait;
        }

        // The burst: the bucket starts full at 4,000 bytes and a packet leaves while it is positive, so the first moment sees 4,000 bytes.
        Assert.Equal(4000, timeline[0].Bytes);
        // Afterwards the bytes released by time t never exceed burst + rate * t plus one packet of debt.
        foreach ((long at, long bytes) in timeline)
        {
            double allowed = 4000 + (100_000.0 * at / Frequency) + 1000;
            Assert.True(bytes <= allowed, $"At {at / (double)Frequency:F3} s, {bytes} bytes were released; the budget allows {allowed}.");
        }

        // ...and the stream keeps up with the rate: after 2 s about 4,000 + 200,000 bytes went out.
        Assert.InRange(releasedBytes, 200_000, 206_000);
    }

    [Fact]
    public void LeakyBucket_WaitIsTheTimeTheDebtTakesToClear()
    {
        RtpPacer pacer = Create(rateBitsPerSecond: 800_000, burstMilliseconds: 10);   // 1,000-byte burst
        Enqueue(pacer, RtpPacketPriority.Video, 3000);
        Enqueue(pacer, RtpPacketPriority.Video, 100);
        Assert.Equal(PacerOutcome.Released, pacer.TryDequeue(0, out PacerItem big, out _));        // 1,000 - 3,000 = -2,000 bytes of debt

        Assert.Equal(PacerOutcome.Wait, pacer.TryDequeue(0, out _, out long wait));

        double seconds = wait / (double)Frequency;
        Assert.InRange(seconds, 0.02, 0.0201);           // 2,000 bytes at 100,000 bytes/s
        Assert.Equal(PacerOutcome.Released, pacer.TryDequeue(wait, out PacerItem next, out _));
        ArrayPool<byte>.Shared.Return(big.Buffer);
        ArrayPool<byte>.Shared.Return(next.Buffer);
    }

    [Fact]
    public void TheBucketNeverFillsBeyondTheBurst_AfterAnIdleTime()
    {
        RtpPacer pacer = Create(rateBitsPerSecond: 800_000, burstMilliseconds: 40);
        Enqueue(pacer, RtpPacketPriority.Padding, 100);
        Assert.Equal(PacerOutcome.Released, pacer.TryDequeue(0, out PacerItem _, out _));

        for (int i = 0; i < 20; i++)
        {
            Enqueue(pacer, RtpPacketPriority.Padding, 1000);
        }

        int released = 0;
        while (pacer.TryDequeue(60 * Frequency, out PacerItem _, out _) == PacerOutcome.Released)
        {
            released++;
        }

        Assert.Equal(4, released);       // an hour of idling buys the burst, not more
    }

    [Fact]
    public void SetTargetRate_ChangesTheRateAndBurst()
    {
        RtpPacer pacer = Create(rateBitsPerSecond: 800_000, burstMilliseconds: 40);
        pacer.SetTargetRate(8_000_000);
        Assert.Equal(8_000_000, pacer.Rate);
        for (int i = 0; i < 100; i++)
        {
            Enqueue(pacer, RtpPacketPriority.Padding, 1000);
        }

        int released = 0;
        while (pacer.TryDequeue(0, out PacerItem _, out _) == PacerOutcome.Released)
        {
            released++;
        }

        Assert.Equal(4, released);       // the bucket was full at the old burst (4,000 bytes) and is capped there
        Assert.Throws<ArgumentOutOfRangeException>(() => pacer.SetTargetRate(100));
        PacerOutcome outcome = pacer.TryDequeue(10_000_000, out _, out _);
        Assert.Equal(PacerOutcome.Released, outcome);
    }

    [Fact]
    public void Overflow_DropsTheOldestPacketsOfThatClassAndCountsThem()
    {
        RtpPacer pacer = Create(queueBytes: 4000);
        for (uint i = 1; i <= 6; i++)
        {
            int dropped = pacer.Enqueue(Item(RtpPacketPriority.Retransmission, 1000, i), 0, out long droppedBytes, out bool accepted);
            Assert.True(accepted);
            Assert.Equal(i <= 4 ? 0 : 1, dropped);
            Assert.Equal(i <= 4 ? 0 : 1000, droppedBytes);
        }

        Assert.Equal(2, pacer.Dropped(RtpPacketPriority.Retransmission));
        Assert.Equal(4000, pacer.QueuedBytes(RtpPacketPriority.Retransmission));
        Assert.Equal(0, pacer.Dropped(RtpPacketPriority.Audio));
        Assert.Equal(PacerOutcome.Released, pacer.TryDequeue(0, out PacerItem oldest, out _));
        Assert.Equal(3u, oldest.Ssrc);
    }

    [Fact]
    public void Overflow_APacketLargerThanTheWholeQueueIsDroppedItself()
    {
        RtpPacer pacer = Create(queueBytes: 4096);

        int dropped = pacer.Enqueue(Item(RtpPacketPriority.Audio, 5000), 0, out long droppedBytes, out bool accepted);

        Assert.Equal(1, dropped);
        Assert.False(accepted);
        Assert.Equal(5000, droppedBytes);
        Assert.Equal(0, pacer.QueuedBytes(RtpPacketPriority.Audio));
    }

    [Fact]
    public void Clear_DropsEverything_AndClearNonAudioKeepsAudio()
    {
        RtpPacer pacer = Create();
        Enqueue(pacer, RtpPacketPriority.Audio);
        Enqueue(pacer, RtpPacketPriority.Retransmission);
        Enqueue(pacer, RtpPacketPriority.Padding);

        Assert.Equal(2, pacer.ClearNonAudio());
        Assert.Equal(1, pacer.QueuedPackets(RtpPacketPriority.Audio));
        pacer.Clear();
        Assert.Equal(0, pacer.QueuedPackets(RtpPacketPriority.Audio));
        Assert.Equal(PacerOutcome.Empty, pacer.TryDequeue(0, out _, out _));
    }

    [Fact]
    public void Options_AreValidated()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new RtpTransportOptions { Path = new FakePath(), Pacer = new RtpPacerOptions { MaxQueueTime = TimeSpan.Zero } }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new RtpTransportOptions { Path = new FakePath(), Pacer = new RtpPacerOptions { MaxBurst = TimeSpan.Zero } }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new RtpTransportOptions { Path = new FakePath(), Pacer = new RtpPacerOptions { AudioQueueBytes = 10 } }.Validate());
        Assert.Equal(TimeSpan.FromSeconds(2), new RtpPacerOptions().MaxQueueTime);
        Assert.Equal(TimeSpan.FromMilliseconds(40), new RtpPacerOptions().MaxBurst);
    }

    [Fact]
    public async Task Transport_PacesPaddingByTheBudget_AndAudioGoesAtOnceAheadOfIt()
    {
        var path = new FakePath();
        await using TransportKit kit = TransportKit.Create(
            path: path,
            configure: o => o with { Pacer = new RtpPacerOptions { MaxBurst = TimeSpan.FromMilliseconds(40) }, Congestion = new RtpCongestionOptions { FixedRate = 800_000 } });

        // 20 padding packets of 972 bytes each (header and payload): the 4,000-byte bucket is positive for four packets and the
        // fifth leaves it in debt, so five go out at once and the rest wait for the budget.
        for (uint i = 0; i < 20; i++)
        {
            await kit.SendAsync(i, length: 960, priority: RtpPacketPriority.Padding);
        }

        await path.WaitForSentAsync(5);
        await FakePath.SettleAsync();
        Assert.Equal(5, path.SentCount);

        // Audio goes at once, ahead of the waiting padding: 12 header bytes, 8 of extension block (mid only), 20 payload bytes.
        await kit.SendAsync(1000, length: 20);
        await path.WaitForSentAsync(6);
        Assert.Equal(40, path.Sent[5].Length);

        // The budget refills at 100,000 bytes/s. Time moves in 10 ms steps, and the egress loop catches up after each: by 100 ms the
        // bucket has paid out its 4,000-byte burst and 10,000 bytes of rate, within one packet of debt.
        for (int step = 0; step < 10; step++)
        {
            kit.Time.Advance(TimeSpan.FromMilliseconds(10));
            await Task.Delay(40);
        }

        int padding = path.SentCount - 1;
        Assert.InRange(padding, 14, 15);
        Assert.Equal(20 - padding, kit.Transport.Pacer.QueuedPackets(RtpPacketPriority.Padding));
    }

    // Frames and skips (design V-S4 section 3.2) -----------------------------------------------------------------

    private static PacerItem Video(uint timestamp, bool marker, int length = 1000, bool retransmission = false)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(length);
        buffer[1] = (byte)(96 | (marker ? 0x80 : 0));
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(4, 4), timestamp);
        return new PacerItem
        {
            Buffer = buffer,
            Length = length,
            Ssrc = 7,
            Kind = RtpMediaKind.Video,
            Priority = retransmission ? RtpPacketPriority.Retransmission : RtpPacketPriority.Video,
            Retransmission = retransmission
        };
    }

    private static void Put(RtpPacer pacer, PacerItem item) => pacer.Enqueue(item, 0, out _, out _);

    private static PacerItem Take(RtpPacer pacer)
    {
        Assert.Equal(PacerOutcome.Released, pacer.TryDequeue(0, out PacerItem item, out _));
        return item;
    }

    [Theory]
    [InlineData("refused, nothing queued")]
    [InlineData("refused, after what is queued")]
    [InlineData("dropped as the oldest, then the next frame")]
    public void AFrameCutShortAtItsMarker_IsOverOnceWhatWasQueuedBeforeItHasLeft(string how)
    {
        RtpPacer pacer = Create(rateBitsPerSecond: 80_000_000, queueBytes: 2500);
        Put(pacer, Video(1, marker: false));
        Take(pacer);
        Assert.True(pacer.IsMidFrame(7));

        if (how == "refused, nothing queued")
        {
            Put(pacer, Video(1, marker: true, length: 3000));
        }
        else if (how == "refused, after what is queued")
        {
            Put(pacer, Video(1, marker: false));
            Put(pacer, Video(1, marker: true, length: 3000));
            Put(pacer, Video(2, marker: false));
            Assert.True(pacer.IsMidFrame(7));                      // the frame's middle is still queued
            Take(pacer);
        }
        else
        {
            Put(pacer, Video(1, marker: true));
            Put(pacer, Video(2, marker: false));
            Put(pacer, Video(2, marker: false));                   // drops the marker of frame 1
        }

        Assert.False(pacer.IsMidFrame(7));
        if (how != "refused, nothing queued")
        {
            Take(pacer);
            Assert.True(pacer.IsMidFrame(7));                      // the next frame is a frame again
        }
    }

    [Fact]
    public void ADroppedResend_LeavesNothingForTheNextOneToSkip()
    {
        RtpPacer pacer = Create(rateBitsPerSecond: 80_000_000, queueBytes: 2500);
        for (uint i = 1; i <= 4; i++)
        {
            Put(pacer, Video(i, marker: true, retransmission: true));
        }

        Put(pacer, Video(5, marker: true, length: 3000, retransmission: true));

        Assert.True(pacer.Dropped(RtpPacketPriority.Retransmission) >= 3);
        Assert.Equal(0, Take(pacer).Skip);
        Assert.Equal(0, Take(pacer).Skip);
    }
}

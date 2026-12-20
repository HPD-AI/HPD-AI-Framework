#nullable enable

using HPD.Media.Rtp.Repair;

namespace HPD.Media.RtpTransport.Tests;

/// <summary>The NACK tracker of one remote media SSRC (design section 3.4, RFC 4585 section 6.2.1, decision R6).</summary>
public sealed class NackTrackerTests : IAsyncLifetime
{
    private const long Second = TimeSpan.TicksPerSecond;
    private const long Millisecond = TimeSpan.TicksPerMillisecond;
    private TransportKit kit = null!;
    private RtpNackTracker tracker = null!;

    public Task InitializeAsync()
    {
        kit = TransportKit.Create();
        tracker = new RtpNackTracker(Wire.PeerSsrc, kit.Receiver);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await kit.DisposeAsync();

    private readonly RtpRepairRequest[] requests = new RtpRepairRequest[RtpNackTracker.MaximumListSize];
    private readonly int[] slots = new int[RtpNackTracker.MaximumListSize];

    private ushort[] Due(long now, long retry = 100 * Millisecond, long horizon = Second, bool mark = true)
    {
        int count = tracker.CollectDue(now, retry, horizon, requests, slots, out _, out _);
        ushort[] numbers = [.. requests.Take(count).Select(static r => r.SequenceNumber)];
        if (mark)
        {
            tracker.MarkRequested(slots.AsSpan(0, count), now);
        }

        return numbers;
    }

    [Fact]
    public void AGap_IsDueAtOnce_OnThePacketThatRevealsIt_InAscendingOrder()
    {
        Assert.Equal(NackArrivalKind.First, tracker.OnPacket(10, 0).Kind);
        Assert.Equal(NackArrivalKind.Advanced, tracker.OnPacket(11, 0).Kind);
        Assert.Empty(Due(0));

        Assert.Equal(NackArrivalKind.Advanced, tracker.OnPacket(14, 5 * Millisecond).Kind);

        Assert.Equal(2, tracker.MissingCount);
        Assert.Equal(new ushort[] { 12, 13 }, Due(5 * Millisecond));
    }

    [Fact]
    public void ANumber_IsRequestedAgainEveryRetryInterval_NotBefore()
    {
        tracker.OnPacket(10, 0);
        tracker.OnPacket(12, 0);
        Assert.Equal(new ushort[] { 11 }, Due(0));

        Assert.Empty(Due(100 * Millisecond - 1));
        Assert.Equal(new ushort[] { 11 }, Due(100 * Millisecond));
        Assert.Empty(Due(150 * Millisecond));
        int count = tracker.CollectDue(200 * Millisecond, 100 * Millisecond, Second, requests, slots, out bool retried, out _);
        Assert.Equal(1, count);
        Assert.True(retried);
    }

    [Fact]
    public void RequestsEndAtTheHorizon_AndTheNumberIsForgotten()
    {
        tracker.OnPacket(10, 0);
        tracker.OnPacket(12, 0);
        Assert.Single(Due(0, horizon: 300 * Millisecond));
        Assert.Single(Due(100 * Millisecond, horizon: 300 * Millisecond));
        Assert.Single(Due(200 * Millisecond, horizon: 300 * Millisecond));

        int count = tracker.CollectDue(300 * Millisecond, 100 * Millisecond, 300 * Millisecond, requests, slots, out _, out int expired);

        Assert.Equal(0, count);
        Assert.Equal(1, expired);
        Assert.Equal(0, tracker.MissingCount);
    }

    [Fact]
    public void ANumber_IsRequestedAtMost25Times_WhateverTheHorizon()
    {
        tracker.OnPacket(10, 0);
        tracker.OnPacket(12, 0);
        int total = 0;
        for (int i = 0; i < 100; i++)
        {
            total += Due(i * 40 * Millisecond, retry: 40 * Millisecond, horizon: 60 * Second).Length;
        }

        Assert.Equal(RtpNackTracker.MaximumRequests, total);
        Assert.Equal(25, total);
        Assert.Equal(0, tracker.MissingCount);
    }

    [Fact]
    public void TheSequenceSpaceWraps_AndTheListStaysSortedAcrossIt()
    {
        tracker.OnPacket(65533, 0);
        tracker.OnPacket(2, 0);

        Assert.Equal(new ushort[] { 65534, 65535, 0, 1 }, Due(0));
    }

    [Fact]
    public void AnArrivalCrossesTheNumberOff_AndSaysWhetherItWasRequested()
    {
        tracker.OnPacket(10, 0);
        tracker.OnPacket(14, 0);
        _ = Due(0);

        NackArrival requested = tracker.OnPacket(12, 20 * Millisecond);
        Assert.Equal(NackArrivalKind.Recovered, requested.Kind);
        Assert.True(requested.WasRequested);
        Assert.Equal(new ushort[] { 11, 13 }, Due(100 * Millisecond));
    }

    [Fact]
    public void AnArrivalOfANumberNeverRequested_IsRecoveredButNotRequested()
    {
        tracker.OnPacket(10, 0);
        tracker.OnPacket(14, 0);

        NackArrival early = tracker.OnPacket(12, 0);

        Assert.Equal(NackArrivalKind.Recovered, early.Kind);
        Assert.False(early.WasRequested);
    }

    [Fact]
    public void ADuplicate_IsRecognized_AndSoIsASecondRecovery()
    {
        tracker.OnPacket(5, 0);
        tracker.OnPacket(6, 0);
        tracker.OnPacket(9, 0);

        Assert.Equal(NackArrivalKind.Duplicate, tracker.OnPacket(6, 0).Kind);
        Assert.Equal(NackArrivalKind.Duplicate, tracker.OnPacket(5, 0).Kind);
        Assert.Equal(NackArrivalKind.Duplicate, tracker.OnPacket(9, 0).Kind);
        Assert.Equal(NackArrivalKind.Recovered, tracker.OnPacket(7, 0).Kind);
        Assert.Equal(NackArrivalKind.Duplicate, tracker.OnPacket(7, 0).Kind);
    }

    [Fact]
    public void ANumberFarBehindTheNewest_IsTooOldToJudge()
    {
        tracker.OnPacket(0, 0);
        for (int i = 1; i <= RtpNackTracker.WindowSize + 10; i++)
        {
            tracker.OnPacket((ushort)i, 0);
        }

        Assert.Equal(NackArrivalKind.TooOld, tracker.OnPacket(5, 0).Kind);
    }

    [Fact]
    public void AThousandMissingFit_AThousandAndOneOverflowAndClearTheList()
    {
        tracker.OnPacket(0, 0);
        NackArrival fits = tracker.OnPacket(1001, 0);
        Assert.False(fits.Overflow);
        Assert.Equal(1000, tracker.MissingCount);

        tracker.OnPacket(1002, 0);
        NackArrival over = tracker.OnPacket(2004, 0);

        Assert.True(over.Overflow);
        Assert.Equal(0, tracker.MissingCount);
    }

    [Fact]
    public void ANumber_MoreThan10000BehindTheNewest_IsForgotten()
    {
        tracker.OnPacket(0, 0);
        tracker.OnPacket(2, 0);
        Assert.Equal(1, tracker.MissingCount);

        // nack_requester.cc:34 and 210: the list keeps numbers up to 10000 behind the newest; the arrival of 10001 is exactly 10000 ahead of 1.
        for (int i = 3; i <= 10001; i++)
        {
            tracker.OnPacket((ushort)i, 0);
        }

        Assert.Equal(1, tracker.MissingCount);
        tracker.OnPacket(10002, 0);

        Assert.Equal(0, tracker.MissingCount);
    }

    [Fact]
    public void NextDue_IsTheEarliestRetry_AndNothingWhenNothingIsMissing()
    {
        Assert.Equal(long.MaxValue, tracker.NextDue(100 * Millisecond, 0));
        tracker.OnPacket(10, 0);
        tracker.OnPacket(12, 0);
        Assert.Equal(7 * Millisecond, tracker.NextDue(100 * Millisecond, 7 * Millisecond));
        _ = Due(7 * Millisecond);
        Assert.Equal(107 * Millisecond, tracker.NextDue(100 * Millisecond, 50 * Millisecond));
    }

    [Fact]
    public void HasOutstandingRequest_IsTrueOnlyForANumberRequestedAndStillMissing()
    {
        tracker.OnPacket(10, 0);
        tracker.OnPacket(14, 0);
        Assert.False(tracker.HasOutstandingRequest(12));
        _ = Due(0);
        Assert.True(tracker.HasOutstandingRequest(12));
        tracker.OnPacket(12, 0);
        Assert.False(tracker.HasOutstandingRequest(12));
        Assert.False(tracker.HasOutstandingRequest(500));
    }

    [Fact]
    public void CollectDue_AndMarkRequested_AllocateNothing()
    {
        for (int round = 0; round < 3; round++)
        {
            tracker.OnPacket((ushort)(round * 100), 0);
            tracker.OnPacket((ushort)((round * 100) + 50), 0);
            _ = Due(round * Second);
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
        {
            int count = tracker.CollectDue(i * 100 * Millisecond, 40 * Millisecond, 60 * Second, requests, slots, out _, out _);
            tracker.MarkRequested(slots.AsSpan(0, count), i * 100 * Millisecond);
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }
}

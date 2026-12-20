#nullable enable

namespace HPD.Calls.Tests;

/// <summary>Merging in-band digits with out-of-band digits of the same call.</summary>
public sealed class DtmfDeduplicatorTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Defaults_Window200ms_AndDetectionOff()
    {
        var dedup = new DtmfDeduplicator();

        Assert.Equal(TimeSpan.FromMilliseconds(200), DtmfDeduplicator.DefaultWindow);
        Assert.Equal(TimeSpan.FromMilliseconds(200), dedup.Window);
        Assert.Equal(0, dedup.HeldCount);
        Assert.False(dedup.TryGetNextRelease(out _));
        Assert.False(new TestOptions().Audio.DetectInBandDtmf);
        Assert.True(new TestOptions { Audio = new CallAudioOptions { DetectInBandDtmf = true } }.Audio.DetectInBandDtmf);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(2001)]
    public void Window_OutOfRange_Throws(int milliseconds)
    {
        ArgumentOutOfRangeException error = Assert.Throws<ArgumentOutOfRangeException>(() => new DtmfDeduplicator(TimeSpan.FromMilliseconds(milliseconds)));
        Assert.Equal("window", error.ParamName);
    }

    [Fact]
    public void OutOfBand_IsDeliveredAtOnce()
    {
        var dedup = new DtmfDeduplicator();
        var delivered = new List<DtmfEvent>();

        dedup.Add(Rfc(DtmfDigit.Five, 0, 100), At(100), delivered.Add);
        dedup.Add(Carrier(DtmfDigit.Six, 300), At(300), delivered.Add);

        Assert.Equal([DtmfDigit.Five, DtmfDigit.Six], delivered.Select(d => d.Digit));
        Assert.Equal([DtmfSource.Rfc4733, DtmfSource.Carrier], delivered.Select(d => d.Source));
    }

    [Fact]
    public void InBand_Alone_IsHeldForTheWindow_ThenDelivered()
    {
        var dedup = new DtmfDeduplicator();
        var delivered = new List<DtmfEvent>();

        dedup.Add(InBand(DtmfDigit.One, 0, 100), At(100), delivered.Add);

        Assert.Empty(delivered);
        Assert.Equal(1, dedup.HeldCount);
        Assert.True(dedup.TryGetNextRelease(out DateTimeOffset due));
        Assert.Equal(At(300), due);

        dedup.Release(At(299), delivered.Add);
        Assert.Empty(delivered);

        dedup.Release(At(300), delivered.Add);
        DtmfEvent digit = Assert.Single(delivered);
        Assert.Equal(DtmfDigit.One, digit.Digit);
        Assert.Equal(DtmfSource.InBand, digit.Source);
        Assert.Equal(TimeSpan.FromMilliseconds(100), digit.Duration);
        Assert.Equal(0, dedup.HeldCount);
        Assert.Equal(0, dedup.SuppressedCount);
    }

    [Fact]
    public void InBand_ThenMatchingOutOfBand_DeliversTheOutOfBandOnly()
    {
        var dedup = new DtmfDeduplicator();
        var delivered = new List<DtmfEvent>();

        dedup.Add(InBand(DtmfDigit.Two, 0, 100), At(100), delivered.Add);
        dedup.Add(Rfc(DtmfDigit.Two, 10, 90), At(160), delivered.Add);
        dedup.Release(At(1000), delivered.Add);

        DtmfEvent digit = Assert.Single(delivered);
        Assert.Equal(DtmfSource.Rfc4733, digit.Source);
        Assert.Equal(1, dedup.SuppressedCount);
    }

    [Fact]
    public void OutOfBand_ThenMatchingInBand_SuppressesTheInBand()
    {
        var dedup = new DtmfDeduplicator();
        var delivered = new List<DtmfEvent>();

        // A carrier event stamped at arrival, with no duration, just after the tone started.
        dedup.Add(Carrier(DtmfDigit.Three, 20), At(20), delivered.Add);
        dedup.Add(InBand(DtmfDigit.Three, 0, 100), At(110), delivered.Add);
        dedup.Release(At(1000), delivered.Add);

        DtmfEvent digit = Assert.Single(delivered);
        Assert.Equal(DtmfSource.Carrier, digit.Source);
        Assert.Equal(1, dedup.SuppressedCount);
    }

    [Theory]
    [InlineData(200, true)]
    [InlineData(201, false)]
    public void Spans_MatchUpToTheWindowApart(int gapMilliseconds, bool suppressed)
    {
        var dedup = new DtmfDeduplicator();
        var delivered = new List<DtmfEvent>();

        // The in-band tone spans 0-100 ms; the carrier event is a point gapMilliseconds after it.
        dedup.Add(InBand(DtmfDigit.Four, 0, 100), At(100), delivered.Add);
        dedup.Add(Carrier(DtmfDigit.Four, 100 + gapMilliseconds), At(100 + gapMilliseconds), delivered.Add);
        dedup.Flush(delivered.Add);

        Assert.Equal(suppressed ? 1 : 2, delivered.Count);
        Assert.Equal(suppressed ? 1 : 0, dedup.SuppressedCount);
    }

    [Fact]
    public void Spans_BeforeTheOtherSpan_MatchToo()
    {
        var dedup = new DtmfDeduplicator();
        var delivered = new List<DtmfEvent>();

        // The out-of-band span (500-600 ms) is 200 ms after the in-band one ended (300 ms).
        dedup.Add(Rfc(DtmfDigit.Nine, 500, 100), At(600), delivered.Add);
        dedup.Add(InBand(DtmfDigit.Nine, 200, 100), At(610), delivered.Add);
        dedup.Flush(delivered.Add);

        Assert.Single(delivered);
    }

    [Fact]
    public void DifferentDigits_NeverMatch()
    {
        var dedup = new DtmfDeduplicator();
        var delivered = new List<DtmfEvent>();

        dedup.Add(InBand(DtmfDigit.One, 0, 100), At(100), delivered.Add);
        dedup.Add(Rfc(DtmfDigit.Seven, 0, 100), At(110), delivered.Add);
        dedup.Flush(delivered.Add);

        Assert.Equal([DtmfDigit.Seven, DtmfDigit.One], delivered.Select(d => d.Digit));
        Assert.Equal(0, dedup.SuppressedCount);
    }

    [Fact]
    public void SameKeyTwice_SentBothWays_IsDeliveredTwice()
    {
        var dedup = new DtmfDeduplicator();
        var delivered = new List<DtmfEvent>();

        // "11" at 70 ms on, 80 ms off: each tone matches its own event, though both are within 200 ms.
        dedup.Add(InBand(DtmfDigit.One, 0, 70), At(70), delivered.Add);
        dedup.Add(Rfc(DtmfDigit.One, 0, 70), At(75), delivered.Add);
        dedup.Add(InBand(DtmfDigit.One, 150, 70), At(220), delivered.Add);
        dedup.Add(Rfc(DtmfDigit.One, 150, 70), At(225), delivered.Add);
        dedup.Flush(delivered.Add);

        Assert.Equal(2, delivered.Count);
        Assert.All(delivered, d => Assert.Equal(DtmfSource.Rfc4733, d.Source));
        Assert.Equal(2, dedup.SuppressedCount);
    }

    [Fact]
    public void SameKeyTwice_OutOfBandFirst_EachSuppressesOne()
    {
        var dedup = new DtmfDeduplicator();
        var delivered = new List<DtmfEvent>();

        dedup.Add(Carrier(DtmfDigit.Pound, 10), At(10), delivered.Add);
        dedup.Add(Carrier(DtmfDigit.Pound, 160), At(160), delivered.Add);
        dedup.Add(InBand(DtmfDigit.Pound, 0, 70), At(170), delivered.Add);
        dedup.Add(InBand(DtmfDigit.Pound, 150, 70), At(230), delivered.Add);
        dedup.Flush(delivered.Add);

        Assert.Equal(2, delivered.Count);
        Assert.All(delivered, d => Assert.Equal(DtmfSource.Carrier, d.Source));
    }

    [Fact]
    public void InBandOnlyDigit_GoesOutAheadOfALaterOutOfBandDigit()
    {
        var dedup = new DtmfDeduplicator();
        var delivered = new List<DtmfEvent>();

        // '1' was sent only in-band (0-100 ms); '2' arrives out-of-band at 350 ms, more than a window
        // after '1' ended, so '1' cannot still be waiting for its twin.
        dedup.Add(InBand(DtmfDigit.One, 0, 100), At(100), delivered.Add);
        dedup.Add(Rfc(DtmfDigit.Two, 350, 80), At(299), delivered.Add);

        Assert.Equal([DtmfDigit.One, DtmfDigit.Two], delivered.Select(d => d.Digit));
        Assert.Equal(0, dedup.HeldCount);
    }

    [Fact]
    public void InBandDigit_StillWithinTheWindow_KeepsWaitingForItsTwin()
    {
        var dedup = new DtmfDeduplicator();
        var delivered = new List<DtmfEvent>();

        // '2' was detected in-band; the out-of-band '1' of the earlier key arrives late, after it.
        dedup.Add(InBand(DtmfDigit.Two, 150, 70), At(220), delivered.Add);
        dedup.Add(Carrier(DtmfDigit.One, 230), At(230), delivered.Add);
        dedup.Add(Carrier(DtmfDigit.Two, 300), At(300), delivered.Add);
        dedup.Flush(delivered.Add);

        Assert.Equal([DtmfDigit.One, DtmfDigit.Two], delivered.Select(d => d.Digit));
        Assert.All(delivered, d => Assert.Equal(DtmfSource.Carrier, d.Source));
    }

    [Fact]
    public void HeldDigits_AreReleasedInOrder_AndAddReleasesDueOnesFirst()
    {
        var dedup = new DtmfDeduplicator();
        var delivered = new List<DtmfEvent>();

        dedup.Add(InBand(DtmfDigit.One, 0, 100), At(100), delivered.Add);
        dedup.Add(InBand(DtmfDigit.Two, 200, 100), At(300), delivered.Add);
        Assert.Equal([DtmfDigit.One], delivered.Select(d => d.Digit));
        Assert.True(dedup.TryGetNextRelease(out DateTimeOffset due));
        Assert.Equal(At(500), due);

        dedup.Add(InBand(DtmfDigit.Three, 400, 100), At(500), delivered.Add);
        Assert.Equal([DtmfDigit.One, DtmfDigit.Two], delivered.Select(d => d.Digit));
        dedup.Flush(delivered.Add);
        Assert.Equal([DtmfDigit.One, DtmfDigit.Two, DtmfDigit.Three], delivered.Select(d => d.Digit));
    }

    [Fact]
    public void ZeroWindow_DeliversInBandAtOnce_AndMatchesOnlyOverlappingSpans()
    {
        var dedup = new DtmfDeduplicator(TimeSpan.Zero);
        var delivered = new List<DtmfEvent>();

        dedup.Add(Rfc(DtmfDigit.Eight, 0, 100), At(100), delivered.Add);
        dedup.Add(InBand(DtmfDigit.Eight, 50, 100), At(150), delivered.Add);
        dedup.Add(InBand(DtmfDigit.Eight, 400, 100), At(500), delivered.Add);

        Assert.Equal([DtmfSource.Rfc4733, DtmfSource.InBand], delivered.Select(d => d.Source));
        Assert.Equal(0, dedup.HeldCount);
    }

    [Fact]
    public void HeldRingFull_DeliversTheOldestEarly()
    {
        var dedup = new DtmfDeduplicator(TimeSpan.FromSeconds(2));
        var delivered = new List<DtmfEvent>();

        for (int i = 0; i < 17; i++)
        {
            dedup.Add(InBand((DtmfDigit)(i % 16), i * 10, 5), At(i * 10), delivered.Add);
        }

        Assert.Equal([DtmfDigit.Zero], delivered.Select(d => d.Digit));
        Assert.Equal(16, dedup.HeldCount);
    }

    [Fact]
    public void Reset_ForgetsHeldAndRemembered()
    {
        var dedup = new DtmfDeduplicator();
        var delivered = new List<DtmfEvent>();

        dedup.Add(InBand(DtmfDigit.One, 0, 100), At(100), delivered.Add);
        dedup.Add(Carrier(DtmfDigit.Two, 100), At(100), delivered.Add);
        dedup.Reset();
        dedup.Add(InBand(DtmfDigit.Two, 50, 100), At(150), delivered.Add);
        dedup.Flush(delivered.Add);

        Assert.Equal([(DtmfDigit.Two, DtmfSource.Carrier), (DtmfDigit.Two, DtmfSource.InBand)], delivered.Select(d => (d.Digit, d.Source)));
    }

    [Fact]
    public void NullCallback_Throws()
    {
        var dedup = new DtmfDeduplicator();

        Assert.Throws<ArgumentNullException>(() => dedup.Add(InBand(DtmfDigit.One, 0, 100), At(0), null!));
        Assert.Throws<ArgumentNullException>(() => dedup.Release(At(0), null!));
        Assert.Throws<ArgumentNullException>(() => dedup.Flush(null!));
    }

    [Fact]
    public void ConcurrentAdds_DeliverEachUnmatchedDigitOnce()
    {
        var dedup = new DtmfDeduplicator();
        int delivered = 0;
        void Count(DtmfEvent _) => Interlocked.Increment(ref delivered);

        Parallel.For(0, 4000, i =>
        {
            DtmfEvent dtmf = i % 2 == 0
                ? InBand(DtmfDigit.One, i * 1000, 100)
                : Carrier(DtmfDigit.Two, i * 1000);
            dedup.Add(dtmf, At(i * 1000), Count);
        });
        dedup.Flush(Count);

        Assert.Equal(4000, delivered);
    }

    [Fact]
    public void SteadyState_DoesNotAllocate()
    {
        var dedup = new DtmfDeduplicator();
        Action<DtmfEvent> deliver = static _ => { };
        for (int i = 0; i < 100; i++)
        {
            Cycle(dedup, deliver, i);
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 100; i < 1100; i++)
        {
            Cycle(dedup, deliver, i);
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);

        static void Cycle(DtmfDeduplicator dedup, Action<DtmfEvent> deliver, int i)
        {
            int start = i * 1000;
            dedup.Add(InBand(DtmfDigit.Five, start, 100), At(start + 100), deliver);
            dedup.Add(Rfc(DtmfDigit.Five, start, 100), At(start + 110), deliver);
            dedup.Add(InBand(DtmfDigit.Six, start + 300, 100), At(start + 400), deliver);
            dedup.Release(At(start + 700), deliver);
        }
    }

    private static DateTimeOffset At(int milliseconds) => T0.AddMilliseconds(milliseconds);

    private static DtmfEvent InBand(DtmfDigit digit, int startMs, int durationMs) =>
        new(digit, DtmfSource.InBand, At(startMs), TimeSpan.FromMilliseconds(durationMs));

    private static DtmfEvent Rfc(DtmfDigit digit, int startMs, int durationMs) =>
        new(digit, DtmfSource.Rfc4733, At(startMs), TimeSpan.FromMilliseconds(durationMs));

    private static DtmfEvent Carrier(DtmfDigit digit, int atMs) => new(digit, DtmfSource.Carrier, At(atMs), null);

    private sealed record TestOptions : CallOptions;
}

#nullable enable

using HPD.Calls;

namespace HPD.Calls.Sip.Tests.Trunks;

public sealed class SipCallLimiterTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task NoLimits_NeverWaitsOrRefuses()
    {
        var limiter = new SipCallLimiter(null, null, TimeSpan.FromSeconds(10), new TrunkFakeClock());
        var leases = new List<SipCallLease>();
        for (int i = 0; i < 100; i++)
        {
            ValueTask<SipCallLease> pending = limiter.AcquireAsync();
            Assert.True(pending.IsCompletedSuccessfully);
            leases.Add(await pending);
        }

        Assert.Equal(100, limiter.ActiveCalls);
        leases.ForEach(lease => lease.Dispose());
        Assert.Equal(0, limiter.ActiveCalls);
        Assert.Equal(0, limiter.RefusedCalls);
    }

    [Fact]
    public async Task Concurrency_RefusesAtTheLimitAndFreesOnRelease()
    {
        var limiter = new SipCallLimiter(2, null, TimeSpan.FromSeconds(10), new TrunkFakeClock());
        SipCallLease first = await limiter.AcquireAsync();
        SipCallLease second = await limiter.AcquireAsync();

        CallException error = await Assert.ThrowsAsync<CallException>(async () => await limiter.AcquireAsync());
        Assert.Equal(CallFailure.Busy, error.Reason);
        Assert.Contains("2 concurrent calls", error.Message);
        Assert.Equal(2, limiter.ActiveCalls);
        Assert.Equal(1, limiter.RefusedCalls);

        first.Dispose();
        Assert.True(first.IsReleased);
        Assert.Equal(1, limiter.ActiveCalls);
        SipCallLease third = await limiter.AcquireAsync();
        Assert.Equal(2, limiter.ActiveCalls);

        second.Dispose();
        third.Dispose();
        Assert.Equal(0, limiter.ActiveCalls);
    }

    [Fact]
    public async Task Release_IsIdempotent()
    {
        var limiter = new SipCallLimiter(1, null, TimeSpan.Zero, new TrunkFakeClock());
        SipCallLease lease = await limiter.AcquireAsync();

        lease.Dispose();
        lease.Dispose();

        Assert.Equal(0, limiter.ActiveCalls);
        SipCallLease again = await limiter.AcquireAsync();
        Assert.Equal(1, limiter.ActiveCalls);
        again.Dispose();
    }

    [Fact]
    public void TryAcquire_CountsAgainstConcurrencyWithoutPacing()
    {
        var limiter = new SipCallLimiter(2, 1, TimeSpan.Zero, new TrunkFakeClock());

        Assert.True(limiter.TryAcquire(out SipCallLease? a));
        Assert.True(limiter.TryAcquire(out SipCallLease? b));
        Assert.False(limiter.TryAcquire(out SipCallLease? c));
        Assert.Null(c);
        Assert.Equal(1, limiter.RefusedCalls);

        a.Dispose();
        Assert.True(limiter.TryAcquire(out c));
        b.Dispose();
        c.Dispose();
        Assert.Equal(0, limiter.ActiveCalls);
    }

    // Twilio's default is 1 call per second: calls start a second apart.
    [Fact]
    public async Task CallsPerSecond_PacesCallsEvenly()
    {
        var clock = new TrunkFakeClock();
        var limiter = new SipCallLimiter(null, 1, TimeSpan.FromSeconds(10), clock);

        ValueTask<SipCallLease> first = limiter.AcquireAsync();
        Assert.True(first.IsCompletedSuccessfully);

        Task<SipCallLease> second = limiter.AcquireAsync().AsTask();
        Task<SipCallLease> third = limiter.AcquireAsync().AsTask();
        Assert.False(second.IsCompleted);
        Assert.False(third.IsCompleted);
        Assert.Equal(3, limiter.ActiveCalls);
        Assert.Equal(2, limiter.WaitingCalls);

        clock.Advance(TimeSpan.FromMilliseconds(999));
        Assert.False(second.IsCompleted);

        clock.Advance(TimeSpan.FromMilliseconds(1));
        (await second.WaitAsync(Timeout)).Dispose();
        Assert.False(third.IsCompleted);
        Assert.Equal(1, limiter.WaitingCalls);

        clock.Advance(TimeSpan.FromSeconds(1));
        (await third.WaitAsync(Timeout)).Dispose();
        Assert.Equal(0, limiter.WaitingCalls);
        (await first).Dispose();
        Assert.Equal(0, limiter.ActiveCalls);
    }

    [Fact]
    public async Task CallsPerSecond_FreeSlotAfterAQuietPeriodIsImmediate()
    {
        var clock = new TrunkFakeClock();
        var limiter = new SipCallLimiter(null, 3, TimeSpan.FromSeconds(10), clock);

        (await limiter.AcquireAsync()).Dispose();
        clock.Advance(TimeSpan.FromSeconds(5));

        Assert.True(limiter.AcquireAsync().IsCompletedSuccessfully);
        Task<SipCallLease> next = limiter.AcquireAsync().AsTask();
        Assert.False(next.IsCompleted);

        // 3 per second: the interval is 1/3 s. Timers count whole milliseconds, so the wait is rounded up, never down: one
        // tick short of 1/3 s the timer is still pending, and it has fired by the next millisecond. The pending timer is
        // what shows it has not fired; the task completes on another thread, so it may lag behind a fired one.
        clock.Advance(TimeSpan.FromTicks(TimeSpan.TicksPerSecond / 3));
        Assert.Equal(1, clock.PendingTimers);
        Assert.False(next.IsCompleted);
        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(0, clock.PendingTimers);
        await next.WaitAsync(Timeout);
    }

    [Fact]
    public async Task CallsPerSecond_FractionalRates()
    {
        var clock = new TrunkFakeClock();
        var limiter = new SipCallLimiter(null, 0.5, TimeSpan.FromSeconds(10), clock);

        await limiter.AcquireAsync();
        Task<SipCallLease> next = limiter.AcquireAsync().AsTask();
        clock.Advance(TimeSpan.FromMilliseconds(1999));
        Assert.False(next.IsCompleted);
        clock.Advance(TimeSpan.FromMilliseconds(1));
        await next.WaitAsync(Timeout);
    }

    // Design 6.2: calls-per-second waits up to CallsPerSecondWait, then throws CallException(Busy).
    [Fact]
    public async Task CallsPerSecond_RefusesBeyondTheWait()
    {
        var clock = new TrunkFakeClock();
        var limiter = new SipCallLimiter(null, 1, TimeSpan.FromSeconds(2), clock);

        await limiter.AcquireAsync();
        Task<SipCallLease> at1 = limiter.AcquireAsync().AsTask();
        Task<SipCallLease> at2 = limiter.AcquireAsync().AsTask();

        CallException error = await Assert.ThrowsAsync<CallException>(async () => await limiter.AcquireAsync());
        Assert.Equal(CallFailure.Busy, error.Reason);
        Assert.Contains("calls per second", error.Message);
        Assert.Equal(1, limiter.RefusedCalls);
        Assert.Equal(3, limiter.ActiveCalls);

        clock.Advance(TimeSpan.FromSeconds(2));
        await at1.WaitAsync(Timeout);
        await at2.WaitAsync(Timeout);

        // The refused call reserved nothing: the next slot is at 3 s, one second after the last.
        Task<SipCallLease> at3 = limiter.AcquireAsync().AsTask();
        clock.Advance(TimeSpan.FromMilliseconds(999));
        Assert.False(at3.IsCompleted);
        clock.Advance(TimeSpan.FromMilliseconds(1));
        await at3.WaitAsync(Timeout);
    }

    [Fact]
    public async Task CallsPerSecond_ZeroWaitFailsFast()
    {
        var limiter = new SipCallLimiter(null, 1, TimeSpan.Zero, new TrunkFakeClock());

        await limiter.AcquireAsync();

        CallException error = await Assert.ThrowsAsync<CallException>(async () => await limiter.AcquireAsync());
        Assert.Equal(CallFailure.Busy, error.Reason);
    }

    [Fact]
    public async Task Concurrency_WaitingCallsHoldASlot()
    {
        var clock = new TrunkFakeClock();
        var limiter = new SipCallLimiter(2, 1, TimeSpan.FromSeconds(10), clock);

        SipCallLease first = await limiter.AcquireAsync();
        Task<SipCallLease> waiting = limiter.AcquireAsync().AsTask();

        CallException error = await Assert.ThrowsAsync<CallException>(async () => await limiter.AcquireAsync());
        Assert.Contains("concurrent", error.Message);

        clock.Advance(TimeSpan.FromSeconds(1));
        (await waiting.WaitAsync(Timeout)).Dispose();
        first.Dispose();
        Assert.Equal(0, limiter.ActiveCalls);
    }

    [Fact]
    public async Task Cancellation_GivesTheSlotAndStartTimeBack()
    {
        var clock = new TrunkFakeClock();
        var limiter = new SipCallLimiter(5, 1, TimeSpan.FromSeconds(10), clock);
        await limiter.AcquireAsync();

        using var cancel = new CancellationTokenSource();
        Task<SipCallLease> waiting = limiter.AcquireAsync(cancel.Token).AsTask();
        Assert.Equal(2, limiter.ActiveCalls);
        Assert.Equal(1, limiter.WaitingCalls);

        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(Timeout));
        Assert.Equal(1, limiter.ActiveCalls);
        Assert.Equal(0, limiter.WaitingCalls);
        Assert.Equal(0, clock.PendingTimers);

        // The cancelled call was the last reservation, so the next call takes its 1 s start, not 2 s.
        Task<SipCallLease> next = limiter.AcquireAsync().AsTask();
        clock.Advance(TimeSpan.FromSeconds(1));
        await next.WaitAsync(Timeout);
    }

    [Fact]
    public async Task Cancellation_OfAnEarlierWaiterKeepsLaterStarts()
    {
        var clock = new TrunkFakeClock();
        var limiter = new SipCallLimiter(null, 1, TimeSpan.FromSeconds(10), clock);
        await limiter.AcquireAsync();

        using var cancel = new CancellationTokenSource();
        Task<SipCallLease> at1 = limiter.AcquireAsync(cancel.Token).AsTask();
        Task<SipCallLease> at2 = limiter.AcquireAsync().AsTask();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => at1.WaitAsync(Timeout));

        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.False(at2.IsCompleted);
        clock.Advance(TimeSpan.FromSeconds(1));
        await at2.WaitAsync(Timeout);
    }

    [Fact]
    public async Task Cancellation_BeforeAcquiringThrowsWithoutTakingASlot()
    {
        var limiter = new SipCallLimiter(1, null, TimeSpan.Zero, new TrunkFakeClock());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await limiter.AcquireAsync(new CancellationToken(true)));
        Assert.Equal(0, limiter.ActiveCalls);
    }

    [Fact]
    public async Task Concurrent_AcquireAndReleaseStayConsistent()
    {
        var limiter = new SipCallLimiter(8, null, TimeSpan.Zero);
        int refused = 0;
        await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(async () =>
        {
            for (int i = 0; i < 500; i++)
            {
                try
                {
                    using SipCallLease lease = await limiter.AcquireAsync();
                    Assert.InRange(limiter.ActiveCalls, 1, 8);
                }
                catch (CallException)
                {
                    Interlocked.Increment(ref refused);
                }
            }
        })));

        Assert.Equal(0, limiter.ActiveCalls);
        Assert.Equal(refused, limiter.RefusedCalls);
    }

    [Fact]
    public void Constructor_FromTrunkAndValidation()
    {
        var limiter = new SipCallLimiter(new SipOutboundTrunk
        {
            Address = "acme.pstn.twilio.com",
            MaxConcurrentCalls = 10,
            MaxCallsPerSecond = 1,
            CallsPerSecondWait = TimeSpan.FromSeconds(3)
        });

        Assert.Equal(10, limiter.MaxConcurrentCalls);
        Assert.Equal(1, limiter.MaxCallsPerSecond);
        Assert.Equal(TimeSpan.FromSeconds(3), limiter.CallsPerSecondWait);

        Assert.Throws<ArgumentNullException>(() => new SipCallLimiter(null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SipCallLimiter(0, null, TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SipCallLimiter(null, 0, TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SipCallLimiter(null, double.NaN, TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SipCallLimiter(null, null, TimeSpan.FromSeconds(-1)));
    }

    [Fact]
    public async Task Status_ReportsTheLimiterCounts()
    {
        var clock = new TrunkFakeClock();
        var trunk = new SipTrunk
        {
            Name = "twilio",
            Outbound = new SipOutboundTrunk { Address = "acme.pstn.twilio.com", MaxConcurrentCalls = 3, MaxCallsPerSecond = 1 }
        };
        var limiter = new SipCallLimiter(trunk.Outbound, clock);
        await limiter.AcquireAsync();
        _ = limiter.AcquireAsync().AsTask();

        SipTrunkStatus status = SipTrunkStatus.Create(trunk, limiter, HPD.Media.Sip.SipRegistrationState.Registered);

        Assert.Equal("twilio", status.Name);
        Assert.Equal(2, status.ActiveCalls);
        Assert.Equal(1, status.WaitingCalls);
        Assert.Equal(3, status.MaxConcurrentCalls);
        Assert.Equal(1, status.MaxCallsPerSecond);
        Assert.Equal(HPD.Media.Sip.SipRegistrationState.Registered, status.RegistrationState);
        Assert.Equal(0, SipTrunkStatus.Create(trunk, null).ActiveCalls);
        Assert.Equal(3, SipTrunkStatus.Create(trunk, null).MaxConcurrentCalls);
    }
}

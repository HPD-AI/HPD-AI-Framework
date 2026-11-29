#nullable enable

using System.Net;
using HPD.Media.Sip.Tests.Transport;

namespace HPD.Media.Sip.Tests.Ua;

/// <summary>Per-source rate limits and flood protection (design 11.2, 12.1).</summary>
public sealed class SipLimiterTests
{
    private static readonly IPAddress A = IPAddress.Parse("198.51.100.1");
    private static readonly IPAddress B = IPAddress.Parse("198.51.100.2");

    [Fact]
    public void BurstThenRefillAtTheConfiguredRate()
    {
        var clock = new ConcurrentManualTime();
        var limiter = new SipLimiter(new SipLimits { NewRequestsPerSecondPerSource = 10, NewRequestBurstPerSource = 5 }, clock);
        for (int i = 0; i < 5; i++)
        {
            Assert.True(limiter.TryTake(SipLimitKind.NewRequests, A));
        }

        Assert.False(limiter.TryTake(SipLimitKind.NewRequests, A));
        clock.Advance(TimeSpan.FromMilliseconds(100));   // one token at 10/s
        Assert.True(limiter.TryTake(SipLimitKind.NewRequests, A));
        Assert.False(limiter.TryTake(SipLimitKind.NewRequests, A));
        clock.Advance(TimeSpan.FromSeconds(10));          // refills to the burst, not beyond
        for (int i = 0; i < 5; i++)
        {
            Assert.True(limiter.TryTake(SipLimitKind.NewRequests, A));
        }

        Assert.False(limiter.TryTake(SipLimitKind.NewRequests, A));
        Assert.Equal(3, limiter.Hits);
    }

    [Fact]
    public void SourcesAndKindsAreIndependent()
    {
        var clock = new ConcurrentManualTime();
        var limiter = new SipLimiter(new SipLimits { NewRequestsPerSecondPerSource = 1, NewRequestBurstPerSource = 1, StatelessErrorsPerSecondPerSource = 1 }, clock);
        Assert.True(limiter.TryTake(SipLimitKind.NewRequests, A));
        Assert.False(limiter.TryTake(SipLimitKind.NewRequests, A));
        Assert.True(limiter.TryTake(SipLimitKind.NewRequests, B));
        Assert.True(limiter.TryTake(SipLimitKind.StatelessErrors, A));
        Assert.True(limiter.TryTake(SipLimitKind.StatelessErrors, A));   // burst 2x the rate
        Assert.False(limiter.TryTake(SipLimitKind.StatelessErrors, A));
        Assert.True(limiter.TryTake(SipLimitKind.AuthenticationRejections, A));

        // IPv4-mapped IPv6 is the same source as IPv4.
        Assert.False(limiter.TryTake(SipLimitKind.NewRequests, A.MapToIPv6()));
    }

    [Fact]
    public void FloodThresholdIsFourTimesTheRequestLimits()
    {
        var clock = new ConcurrentManualTime();
        var limiter = new SipLimiter(new SipLimits { NewRequestsPerSecondPerSource = 10, NewRequestBurstPerSource = 20 }, clock);
        int taken = 0;
        while (limiter.TryTake(SipLimitKind.Messages, A))
        {
            taken++;
        }

        Assert.Equal(80, taken);
    }

    [Fact]
    public void IdleSourcesAreSweptAndFullShardsShareAnOverflowBucket()
    {
        var clock = new ConcurrentManualTime();
        var limiter = new SipLimiter(new SipLimits { NewRequestsPerSecondPerSource = 1, NewRequestBurstPerSource = 1 }, clock);
        int total = SipLimiter.MaxSourcesPerShard * 16 + 5000;
        for (int i = 0; i < total; i++)
        {
            var address = new IPAddress(BitConverter.GetBytes(0x0A000000 + i));
            limiter.TryTake(SipLimitKind.NewRequests, address);
        }

        Assert.Equal(SipLimiter.MaxSourcesPerShard * 16, limiter.TrackedSources);
        clock.Advance(TimeSpan.FromMinutes(3));
        limiter.Sweep();
        Assert.Equal(0, limiter.TrackedSources);
    }

    // The stack-level tests run on a manual clock that never advances, so no bucket refills while they run.
    [Fact]
    public async Task StackAnswers503OverTheRequestRateThenStaysSilent()
    {
        await using StackHarness harness = StackHarness.Create(
            o => o with { Limits = new SipLimits { NewRequestsPerSecondPerSource = 1, NewRequestBurstPerSource = 2, StatelessErrorsPerSecondPerSource = 1 } },
            new ConcurrentManualTime());
        for (int i = 0; i < 6; i++)
        {
            harness.SendToStack(StackHarness.Request("OPTIONS", callId: "rl" + i));
        }

        await harness.PumpUntilAsync(() => harness.Stack.Statistics.RateLimited == 4 && harness.Peer.Responses.Count() == 4);
        PeerMessage[] responses = harness.Peer.Responses.ToArray();
        Assert.Equal(2, responses.Count(m => m.Status == 200));
        Assert.Equal(2, responses.Count(m => m.Status == 503));   // error burst 2, then silence
        Assert.All(responses.Where(m => m.Status == 503), m => Assert.NotNull(m.Response.Headers.Get("Retry-After")));
        Assert.Equal(4, harness.Stack.Statistics.RateLimited);
        Assert.Equal(4, responses.Length);
    }

    [Fact]
    public async Task StackDropsFloodsBeforeParsing()
    {
        await using StackHarness harness = StackHarness.Create(
            o => o with { Limits = new SipLimits { NewRequestsPerSecondPerSource = 1, NewRequestBurstPerSource = 1 } },
            new ConcurrentManualTime());
        for (int i = 0; i < 10; i++)
        {
            harness.SendToStack("garbage that is not SIP " + i);
        }

        await harness.PumpUntilAsync(() => harness.Stack.Statistics.FloodDropped == 6 && harness.Stack.Statistics.ParseFailures == 4);
    }

    [Fact]
    public async Task StatelessErrorsAreRateLimitedPerSource()
    {
        await using StackHarness harness = StackHarness.Create(o => o with { Limits = new SipLimits { StatelessErrorsPerSecondPerSource = 1 } }, new ConcurrentManualTime());
        for (int i = 0; i < 5; i++)
        {
            // CANCEL for no transaction: a stateless 481 each.
            harness.SendToStack(StackHarness.Request("CANCEL", callId: "sl" + i));
        }

        await harness.PumpUntilAsync(() => harness.Stack.Statistics.StatelessResponsesSuppressed == 3 && harness.Peer.Responses.Count() == 2);
        Assert.Equal(2, harness.Stack.Statistics.GetStatelessResponses(481));
        Assert.Equal(2, harness.Peer.Responses.Count(m => m.Status == 481));
    }
}

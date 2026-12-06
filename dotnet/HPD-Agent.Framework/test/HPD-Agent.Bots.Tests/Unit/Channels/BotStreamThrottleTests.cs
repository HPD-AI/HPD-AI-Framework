using FluentAssertions;
using HPD.Agent.Bots.Streaming;

namespace HPD.Agent.Bots.Tests.Unit.Channels;

/// <summary><see cref="BotStreamThrottle"/>: at most one edit per interval, on the leading edge.</summary>
public sealed class BotStreamThrottleTests
{
    private sealed class ManualTime : TimeProvider
    {
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _ticks;

        public void Advance(TimeSpan by) => _ticks += by.Ticks;
    }

    [Fact]
    public void FirstEdit_GoesAtOnce_AndTheNextWaitsForTheInterval()
    {
        var time = new ManualTime();
        var throttle = new BotStreamThrottle(TimeSpan.FromMilliseconds(500), time);

        throttle.TryEnter().Should().BeTrue();
        throttle.TryEnter().Should().BeFalse();
        time.Advance(TimeSpan.FromMilliseconds(499));
        throttle.TryEnter().Should().BeFalse();
        time.Advance(TimeSpan.FromMilliseconds(1));
        throttle.TryEnter().Should().BeTrue();
    }

    [Fact]
    public void SteadyStream_IsEditedOncePerInterval_NotOnlyWhenItStops()
    {
        // A debounce would wait for a pause; a throttle edits every interval while text keeps coming.
        var time = new ManualTime();
        var throttle = new BotStreamThrottle(TimeSpan.FromMilliseconds(1000), time);
        var edits = 0;

        for (var tick = 0; tick < 50; tick++)
        {
            if (throttle.TryEnter())
                edits++;
            time.Advance(TimeSpan.FromMilliseconds(100));
        }

        edits.Should().Be(5);
    }

    [Fact]
    public void NoInterval_NeverEdits()
    {
        var throttle = new BotStreamThrottle(null);

        throttle.TryEnter().Should().BeFalse();
        throttle.Interval.Should().BeNull();
    }

    [Fact]
    public void NegativeInterval_Throws()
    {
        var act = () => new BotStreamThrottle(TimeSpan.FromMilliseconds(-1));

        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void DefaultOptions_EditEvery500Milliseconds()
    {
        new BotStreamingOptions().EditInterval.Should().Be(TimeSpan.FromMilliseconds(500));
    }
}

#nullable enable

using HPD.Media.Congestion;
using Microsoft.Extensions.Logging;

namespace HPD.Media.Congestion.Tests;

/// <summary>Log events of the package (design section 10: state changes only, ids 7000-7049, never under a lock).</summary>
public sealed class LoggingTests
{
    private sealed class ListLogger : ILogger
    {
        public List<(int Id, LogLevel Level, string Message)> Events { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Events)
            {
                Events.Add((eventId.Id, logLevel, formatter(state, exception)));
            }
        }
    }

    [Fact]
    public void Controller_LogsRouteChangesFeedbackLossAndStateChangesWithIdsInTheOwnedRange()
    {
        var logger = new ListLogger();
        var rig = new ControllerRig(new CongestionControllerOptions { Logger = logger });
        rig.SteadyRound();
        for (int i = 0; i < 200; i++)
        {
            rig.Send(100, 2, CongestionPacketClass.Audio);
            rig.Advance(TimeSpan.FromMilliseconds(20));
            rig.Controller.Process(rig.Now);
        }

        rig.SteadyRound();
        rig.Controller.OnNetworkRouteChanged();

        int[] ids = [.. logger.Events.Select(entry => entry.Id).Distinct().Order()];
        Assert.Contains(7000, ids);
        Assert.Contains(7001, ids);
        Assert.Contains(7002, ids);
        Assert.Contains(7003, ids);
        Assert.Contains(7004, ids);
        Assert.All(ids, id => Assert.InRange(id, 7000, 7049));
        Assert.All(logger.Events, entry => Assert.Equal(LogLevel.Debug, entry.Level));
    }

    [Fact]
    public void Controller_DoesNotLogPerPacket()
    {
        var logger = new ListLogger();
        var rig = new ControllerRig(new CongestionControllerOptions { Logger = logger });
        for (int round = 0; round < 50; round++)
        {
            rig.SteadyRound(10, 1000);
            rig.Controller.Process(rig.Now);
        }

        // 500 packets, 50 reports, 50 Process calls: a handful of state changes at most.
        Assert.True(logger.Events.Count < 20, $"{logger.Events.Count} events");
    }

    [Fact]
    public void Breaker_LogsArmingAndTrips()
    {
        var logger = new ListLogger();
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 20, 0, 0, 0, TimeSpan.Zero), timersFire: false);
        clock.Advance(TimeSpan.FromSeconds(1));
        var breaker = new RtcpCircuitBreaker(new RtcpCircuitBreakerOptions { TimeProvider = clock, Logger = logger });
        for (int i = 0; i < 800; i++)
        {
            breaker.OnPacketSent(clock.GetTimestamp(), 1, 100, true);
            clock.Advance(TimeSpan.FromMilliseconds(20));
        }

        Assert.Equal(CircuitBreakerAction.Stop, breaker.Process(clock.GetTimestamp()).Action);
        Assert.Contains(logger.Events, entry => entry.Id == 7022 && entry.Level == LogLevel.Debug);
        (int Id, LogLevel Level, string Message) trip = Assert.Single(logger.Events, entry => entry.Id == 7020);
        Assert.Equal(LogLevel.Warning, trip.Level);
        Assert.Contains("RtcpTimeout", trip.Message);
    }

    [Fact]
    public void Allocator_LogsAChangeInThePausedSenders()
    {
        var logger = new ListLogger();
        var allocator = new BitrateAllocator(TimeProvider.System, logger);
        allocator.Register(new AllocationConfig { Kind = AllocationKind.Video, Encodings = new[] { new EncodingRange(150_000, 2_000_000, 2_000_000) } });
        var result = new EncodingAllocation[1];
        allocator.Allocate(1_000_000, result);
        allocator.Allocate(1_100_000, result);
        allocator.Allocate(0, result);
        allocator.Allocate(0, result);
        Assert.Equal([7010, 7010], logger.Events.Select(entry => entry.Id));
    }

    [Fact]
    public void NoLogger_NothingIsLogged()
    {
        var rig = new ControllerRig();
        rig.SteadyRound();
        rig.Controller.OnNetworkRouteChanged();
        Assert.True(rig.Controller.State.TargetBitrate > 0);
    }
}

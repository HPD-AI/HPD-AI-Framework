#nullable enable

using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.Logging;

namespace HPD.Media.Sctp.Tests;

/// <summary>The association's instruments and log events: batched counters, summaries in place of per-packet lines, no payloads.</summary>
public sealed class SctpTelemetryTests
{
    [Fact]
    public async Task RetransmissionsAndDrops_AreCountedByReason_AndLoggedAsSummaries()
    {
        using var meterFactory = new TestMeterFactory();
        var measurements = new ConcurrentBag<(string Name, long Value, string? Reason)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == "HPD.RealtimeMedia" && instrument.Name.StartsWith("hpd.sctp.", StringComparison.Ordinal) &&
                meterFactory.Owns(instrument.Meter))
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            string? reason = null;
            foreach (KeyValuePair<string, object?> tag in tags)
            {
                reason = tag.Key == "reason" ? tag.Value as string : reason;
            }

            measurements.Add((instrument.Name, value, reason));
        });
        listener.Start();

        var logs = new ListLoggerFactory();
        var sim = new SctpSimulator(5, new NetworkConditions { Loss = 0.2 }, o => o with
        {
            RtoMin = TimeSpan.FromMilliseconds(400),
            MeterFactory = meterFactory,
            LoggerFactory = logs
        });
        sim.Start();
        DataChannel reliable = SctpAssociationStateTests.Open(sim.A.Association, 1);
        DataChannel lossyReceive = SctpAssociationStateTests.Open(sim.B.Association, 1);
        DataChannel lossy = SctpAssociationStateTests.Open(sim.A.Association, 2, o => o with { MaxRetransmits = 0 });
        _ = SctpAssociationStateTests.Open(sim.B.Association, 2, o => o with { MaxRetransmits = 0 });
        sim.Establish();
        byte[] secret = "do-not-log-this-payload"u8.ToArray();
        for (int i = 0; i < 100; i++)
        {
            _ = reliable.SendAsync(secret);
            _ = lossy.SendAsync(secret);
        }

        sim.Run(TimeSpan.FromSeconds(30));
        await sim.A.Association.DisposeAsync();
        await sim.B.Association.DisposeAsync();

        long retransmitted = measurements.Where(m => m.Name == "hpd.sctp.retransmissions").Sum(m => m.Value);
        Assert.Equal(sim.A.Association.RetransmittedChunks + sim.B.Association.RetransmittedChunks, retransmitted);
        Assert.True(retransmitted > 0);
        Assert.Contains(measurements, m => m.Name == "hpd.sctp.data.dropped" && m.Reason == "abandoned" && m.Value > 0);

        // Counters are added in batches, not per chunk.
        Assert.True(measurements.Count(m => m.Name == "hpd.sctp.retransmissions") < retransmitted);
        Assert.Contains(logs.Entries, e => e.EventId == 5600);
        Assert.Contains(logs.Entries, e => e.EventId == 5610);
        Assert.Contains(logs.Entries, e => e.EventId == 5630);
        Assert.Contains(logs.Entries, e => e.EventId == 5603);
        Assert.All(logs.Entries, e => Assert.InRange(e.EventId, 5600, 5699));
        Assert.DoesNotContain(logs.Entries, e => e.Message.Contains("do-not-log", StringComparison.Ordinal));
        Assert.True(logs.Entries.Count(e => e.EventId == 5610) <= 8, "Retransmission summaries are rate-limited.");
        _ = lossyReceive;
    }

    [Fact]
    public void Options_AreValidated()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new SctpAssociation(new SctpAssociationOptions { RtoMin = TimeSpan.FromMilliseconds(100) }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SctpAssociation(new SctpAssociationOptions { ReceiveBufferSize = 100 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SctpAssociation(new SctpAssociationOptions { DelayedAckTime = TimeSpan.FromSeconds(1) }));
        Assert.Throws<ArgumentException>(() => new DataChannelOptions { Id = 1, Label = "x", MaxRetransmits = 1, MaxPacketLifeTime = TimeSpan.FromSeconds(1) }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new DataChannelOptions { Id = 65535, Label = "x" }.Validate());
    }

    [Fact]
    public async Task OpeningAnIdInUse_Fails_UntilItIsClosed()
    {
        var sim = new SctpSimulator(6);
        sim.Start();
        DataChannel first = SctpAssociationStateTests.Open(sim.A.Association, 9);
        _ = SctpAssociationStateTests.Open(sim.B.Association, 9);
        sim.Establish();
        await Assert.ThrowsAsync<InvalidOperationException>(() => sim.A.Association.OpenNegotiatedAsync(new DataChannelOptions { Id = 9, Label = "again" }).AsTask());
        _ = first.CloseAsync();
        Assert.True(sim.RunUntil(() => first.State == DataChannelState.Closed, TimeSpan.FromSeconds(10)));
        DataChannel again = await sim.A.Association.OpenNegotiatedAsync(new DataChannelOptions { Id = 9, Label = "again" });
        Assert.Equal(DataChannelState.Open, again.State);
    }

    private sealed class TestMeterFactory : IMeterFactory
    {
        private readonly List<Meter> meters = [];

        public Meter Create(MeterOptions options)
        {
            var meter = new Meter(options.Name, options.Version, options.Tags, this);
            lock (meters)
            {
                meters.Add(meter);
            }

            return meter;
        }

        public bool Owns(Meter meter)
        {
            lock (meters)
            {
                return meters.Contains(meter);
            }
        }

        public void Dispose()
        {
            lock (meters)
            {
                foreach (Meter meter in meters)
                {
                    meter.Dispose();
                }
            }
        }
    }

    internal sealed record LogEntry(int EventId, LogLevel Level, string Message);

    internal sealed class ListLoggerFactory : ILoggerFactory, ILogger
    {
        public ConcurrentQueue<LogEntry> Queue { get; } = new();

        public IReadOnlyList<LogEntry> Entries => [.. Queue];

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public ILogger CreateLogger(string categoryName) => this;

        public void Dispose()
        {
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Queue.Enqueue(new LogEntry(eventId.Id, logLevel, formatter(state, exception)));
    }
}

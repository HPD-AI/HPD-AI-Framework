#nullable enable

using System.Diagnostics.Metrics;
using HPD.Events;
using HPD.Events.Struct;
using HPD.Media.Diagnostics;
using HPD.Media.Transport;
using Microsoft.Extensions.Logging;

namespace HPD.Media.RtpTransport.Tests;

/// <summary>The receiver's queue, the statistics, the log events, and the metrics (design sections 3.5 and 10).</summary>
public sealed class ReceiverAndObservabilityTests
{
    [Fact]
    public async Task ReadAsync_WaitsForAPacket_AndReturnsItWithTheHeaderPayloadAndArrivalTime()
    {
        await using TransportKit kit = TransportKit.Create();
        using var timeout = new CancellationTokenSource(10000);
        ValueTask<RtpIncomingPacket?> pending = kit.Receiver.ReadAsync(timeout.Token);
        Assert.False(pending.IsCompleted);

        kit.Process(Wire.Rtp(Wire.PeerSsrc, 77, 4242, payloadType: 111, payloadLength: 33, marker: true, fill: 0x31));
        using RtpIncomingPacket packet = (await pending)!.Value;

        Assert.Equal(77, packet.Header.SequenceNumber);
        Assert.Equal(4242u, packet.Header.Timestamp);
        Assert.Equal(111, packet.Header.PayloadType);
        Assert.True(packet.Header.Marker);
        Assert.Equal(Wire.PeerSsrc, packet.Header.Ssrc);
        Assert.Equal(33, packet.Payload.Length);
        Assert.All(packet.Payload.ToArray(), static b => Assert.Equal(0x31, b));
        Assert.Equal(kit.Time.GetUtcNow(), packet.ArrivalTime);
        Assert.False(packet.Extensions.AudioLevel.HasValue);
    }

    [Fact]
    public async Task ReadAsync_DeliversTheAudioLevelAndTheRawExtensionBlock()
    {
        await using TransportKit kit = TransportKit.Create();
        kit.Process(Wire.Rtp(Wire.PeerSsrc, 1, 1, extension: Wire.OneByteExtension((1, [0xA5]), (4, Wire.Ascii("0")))));

        using RtpIncomingPacket packet = (await kit.Receiver.ReadAsync(new CancellationTokenSource(5000).Token))!.Value;

        Assert.Equal(0x25, packet.Extensions.AudioLevel.Level);
        Assert.True(packet.Extensions.AudioLevel.Voice);
        Assert.Equal(4, packet.ExtensionData.Length);
        Assert.Equal(0xBEDE, packet.Header.ExtensionProfile);
    }

    [Fact]
    public async Task ReadAsync_Cancellation_ThrowsAndLeavesTheReceiverUsable()
    {
        await using TransportKit kit = TransportKit.Create();
        using var cancel = new CancellationTokenSource();

        ValueTask<RtpIncomingPacket?> pending = kit.Receiver.ReadAsync(cancel.Token);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await pending);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await kit.Receiver.ReadAsync(cancel.Token));

        kit.Process(Wire.Rtp(Wire.PeerSsrc, 1, 1));
        using RtpIncomingPacket packet = (await kit.Receiver.ReadAsync(new CancellationTokenSource(5000).Token))!.Value;
        Assert.Equal(1, packet.Header.SequenceNumber);
    }

    [Fact]
    public async Task TheReceiveQueue_IsBounded_ByTheReceiveCapacity_AndDropsTheOldestFirst()
    {
        await using TransportKit kit = TransportKit.Create(configure: o => o with { AudioReceiveCapacity = 4 });

        for (ushort seq = 1; seq <= 9; seq++)
        {
            kit.Process(Wire.Rtp(Wire.PeerSsrc, seq, seq * 960u));
        }

        Assert.Equal(5, kit.Receiver.Statistics.PacketsDropped);
        var read = new List<ushort>();
        for (int i = 0; i < 4; i++)
        {
            using RtpIncomingPacket packet = (await kit.Receiver.ReadAsync(new CancellationTokenSource(5000).Token))!.Value;
            read.Add(packet.Header.SequenceNumber);
        }

        Assert.Equal([6, 7, 8, 9], read);
        Assert.Equal(9, kit.Receiver.Statistics.PacketsReceived);
        Assert.Equal(256, new RtpTransportOptions { Path = new FakePath() }.AudioReceiveCapacity);
    }

    [Fact]
    public async Task DisposingALeaseTwice_OrACopyOfIt_IsHarmless_AndTheMemoryIsStableUntilThen()
    {
        await using TransportKit kit = TransportKit.Create();
        kit.Process(Wire.Rtp(Wire.PeerSsrc, 1, 1, fill: 0x11));
        kit.Process(Wire.Rtp(Wire.PeerSsrc, 2, 2, fill: 0x22));

        RtpIncomingPacket first = (await kit.Receiver.ReadAsync(new CancellationTokenSource(5000).Token))!.Value;
        RtpIncomingPacket copy = first;
        using RtpIncomingPacket second = (await kit.Receiver.ReadAsync(new CancellationTokenSource(5000).Token))!.Value;
        Assert.All(first.Payload.ToArray(), static b => Assert.Equal(0x11, b));
        first.Dispose();
        copy.Dispose();
        first.Dispose();

        kit.Process(Wire.Rtp(Wire.PeerSsrc, 3, 3, fill: 0x33));
        using RtpIncomingPacket third = (await kit.Receiver.ReadAsync(new CancellationTokenSource(5000).Token))!.Value;
        Assert.All(second.Payload.ToArray(), static b => Assert.Equal(0x22, b));
        Assert.All(third.Payload.ToArray(), static b => Assert.Equal(0x33, b));
    }

    [Fact]
    public async Task CompletingTheReceiver_DiscardsQueuedPackets_AndReadsReturnNull()
    {
        await using TransportKit kit = TransportKit.Create();
        kit.Process(Wire.Rtp(Wire.PeerSsrc, 1, 1));

        kit.Transport.RemoveReceiver(kit.Receiver);

        Assert.Null(await kit.Receiver.ReadAsync(new CancellationTokenSource(5000).Token));
        await kit.Transport.DisposeAsync();
        Assert.True(kit.Receiver.IsCompleted);
    }

    [Fact]
    public async Task DisposingTheTransport_CompletesWaitingReaders_AndStopsTheLoops()
    {
        TransportKit kit = TransportKit.Create();
        ValueTask<RtpIncomingPacket?> pending = kit.Receiver.ReadAsync(new CancellationTokenSource(10000).Token);

        await kit.Transport.DisposeAsync();
        await kit.Transport.DisposeAsync();

        Assert.Null(await pending);
        Assert.Throws<ObjectDisposedException>(() => kit.Transport.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Audio }));
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await kit.Transport.UpdateKeyingAsync(RtpKeying.None));
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await kit.SendAsync(0));
        kit.Process(Wire.Rtp(Wire.PeerSsrc, 1, 1));      // ignored once disposed
    }

    [Fact]
    public async Task LogEvents_AreInTheTransportRange_AndNeverCarryKeysOrPayloads()
    {
        (RtpKeying left, RtpKeying right) = Keys.Pair();
        await using TransportKit kit = TransportKit.Create(left, logs: true, configure: o => o with { Latching = null });
        kit.Transport.Apply(TransportKit.Parameters(kit.Sender, kit.Receiver));
        await kit.SendAsync(0);
        await kit.Path.WaitForSentAsync(1);
        kit.Process(KeyingTestsAccess.Protect(right, 0x99, 1, payloadType: 100));      // an unknown SSRC and payload type: held, logged
        await kit.Transport.UpdateKeyingAsync(Keys.SecondPair().Left);
        await kit.Transport.DisposeAsync();

        CapturedLog[] logs = [.. kit.Logs!.Logs];
        Assert.NotEmpty(logs);
        // The transport's own range, and the congestion package's (7000-7049) for the controller, the allocator and the breaker the transport runs.
        Assert.All(logs, static log => Assert.True(log.Id.Id is >= 5800 and <= 5899 or >= 7000 and <= 7049, $"event {log.Id.Id}"));
        Assert.Contains(logs, static log => log.Id.Id == 5800);
        Assert.Contains(logs, static log => log.Id.Id == 5805);
        Assert.Contains(logs, static log => log.Id.Id == 5801);
        Assert.Contains(logs, static log => log.Id.Id == 5810);
        Assert.Contains(logs, static log => log.Id.Id == 5820);
        string all = string.Join("\n", logs.Select(static log => log.Message));
        Assert.DoesNotContain("E1F97A0D", all, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("5A5A5A", all, StringComparison.OrdinalIgnoreCase);
        Assert.All(logs.Where(static log => log.Level >= LogLevel.Warning), static log => Assert.Contains(log.Id.Id, new[] { 5806, 5807, 5851 }));
    }

    [Fact]
    public async Task NothingIsLoggedPerPacket()
    {
        await using TransportKit kit = TransportKit.Create(logs: true);
        for (uint i = 0; i < 100; i++)
        {
            await kit.SendAsync(i * 960);
            kit.Process(Wire.Rtp(Wire.PeerSsrc, (ushort)(1 + i), i * 960));
        }

        await kit.Path.WaitForSentAsync(100);

        Assert.True(kit.Logs!.Logs.Count < 10, $"{kit.Logs.Logs.Count} log events for 200 packets.");
    }

    [Fact]
    public async Task TheDemultiplexerLogsItsEvents_InTheTransportRange()
    {
        await using TransportKit kit = TransportKit.Create(logs: true, configure: o => o with { UnknownSsrc = new RtpUnknownSsrcOptions { HoldTime = TimeSpan.FromSeconds(1) } });
        kit.Process(Wire.Rtp(0x99, 1, 1, payloadType: 100));
        kit.Time.Advance(TimeSpan.FromSeconds(2));

        Assert.Contains(kit.Logs!.Logs, static log => log.Id.Id == 5820);
        Assert.Contains(kit.Logs.Logs, static log => log.Id.Id == 5821);
    }

    [Fact]
    public async Task Metrics_CountPacerDrops_Retransmissions_AndUnknownSsrcDrops()
    {
        var counts = new Dictionary<string, long>();
        using var meters = new IsolatedMeterFactory();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (ReferenceEquals(instrument.Meter.Scope, meters) && instrument.Meter.Name == "HPD.RealtimeMedia" && instrument.Name.StartsWith("hpd.", StringComparison.Ordinal))
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, measurement, _, _) =>
        {
            lock (counts)
            {
                counts[instrument.Name] = counts.GetValueOrDefault(instrument.Name) + measurement;
            }
        });
        listener.Start();

        (RtpKeying left, RtpKeying right) = Keys.Pair();
        await using TransportKit kit = TransportKit.Create(left, configure: o => o with
        {
            MeterFactory = meters,
            Pacer = new RtpPacerOptions { MaxBurst = TimeSpan.FromMilliseconds(40), PaddingQueueBytes = 4096 },
            Congestion = new RtpCongestionOptions { FixedRate = 8_000 },
            UnknownSsrc = new RtpUnknownSsrcOptions { HoldTime = TimeSpan.FromSeconds(1) }
        });
        await kit.SendAsync(0);
        ushort first = Wire.Sequence((await kit.Path.WaitForSentAsync(1))[0]);
        kit.Process(RetransmissionTests.NackFromPeer(right, first));
        await kit.Path.WaitForSentAsync(2);
        for (uint i = 0; i < 12; i++)
        {
            await kit.SendAsync(i, length: 900, priority: RtpPacketPriority.Padding);
        }

        kit.Process(KeyingTestsAccess.Protect(right, 0x99, 1, payloadType: 100));
        kit.Time.Advance(TimeSpan.FromSeconds(2));
        await SendPathTests.WaitUntilAsync(() => kit.Transport.Statistics.PacerDroppedPackets > 0);
        await SendPathTests.WaitUntilAsync(() =>
        {
            lock (counts)
            {
                return counts.ContainsKey("hpd.rtp.retransmitted") && counts.ContainsKey("hpd.rtp.pacer.dropped") && counts.ContainsKey("hpd.rtp.unknown_ssrc.dropped");
            }
        });

        lock (counts)
        {
            Assert.Equal(1, counts["hpd.rtp.retransmitted"]);
            Assert.True(counts["hpd.rtp.pacer.dropped"] >= 1);
            Assert.Equal(1, counts["hpd.rtp.unknown_ssrc.dropped"]);
            Assert.True(counts.ContainsKey("hpd.rtp.pacer.queue_bytes"));
        }
    }

    [Fact]
    public async Task Statistics_SummarizeThePacketsAndTheDrops()
    {
        await using TransportKit kit = TransportKit.Create();
        await kit.SendAsync(0);
        await kit.Path.WaitForSentAsync(1);
        await SendPathTests.WaitUntilAsync(() => kit.Transport.Statistics.SentRtpPackets == 1);
        kit.Process(Wire.Rtp(Wire.PeerSsrc, 1, 1));
        kit.Process(new byte[4]);                                    // too short for anything
        kit.Process(Wire.Rtp(Wire.PeerSsrc, 2, 2, payloadType: 99));  // a payload type its section does not take

        RtpTransportStatistics statistics = kit.Transport.Statistics;
        Assert.Equal(1, statistics.SentRtpPackets);
        Assert.Equal(2, statistics.ReceivedRtpPackets);          // both authenticated (plain RTP, no keys), the second then discarded by the demultiplexer
        Assert.Equal(2, statistics.DroppedRtpPackets);           // the 4-byte datagram, and the payload type its section does not take
        Assert.Equal(1, kit.Receiver.Statistics.PacketsReceived);
        Assert.Equal(0, statistics.PacerDroppedPackets);
    }

    [Fact]
    public async Task Telemetry_EmittersAreUsedForTheReceptionReports()
    {
        using var hub = new StructEventHub();
        using StructEventInbox<RtcpJitterSample> inbox = hub.Route<RtcpJitterSample>(RealtimeMediaTelemetry.RouteOptions).CreateInbox(new StructEventInboxOptions
        {
            Capacity = 8,
            OverflowMode = StructEventOverflowMode.DropOldest
        });
        await using TransportKit kit = TransportKit.Create(configure: o => o with { Telemetry = RealtimeMediaTelemetry.CreateEmitters(hub) });
        for (ushort seq = 1; seq <= 5; seq++)
        {
            kit.Process(Wire.Rtp(Wire.PeerSsrc, seq, seq * 960u));
        }

        kit.Time.Advance(TimeSpan.FromSeconds(2.2));
        await SendPathTests.WaitUntilAsync(() => kit.Path.Sent.Any(Wire.IsRtcp));

        Assert.True(inbox.TryRead(out RtcpJitterSample sample));
        Assert.Equal(Wire.PeerSsrc, sample.RemoteSsrc);
    }

    private sealed class IsolatedMeterFactory : IMeterFactory
    {
        private readonly List<Meter> created = [];

        public Meter Create(MeterOptions options)
        {
            var meter = new Meter(new MeterOptions(options.Name) { Version = options.Version, Scope = this });
            created.Add(meter);
            return meter;
        }

        public void Dispose() => created.ForEach(static meter => meter.Dispose());
    }
}

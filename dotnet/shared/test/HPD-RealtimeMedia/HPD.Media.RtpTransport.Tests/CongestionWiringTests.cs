#nullable enable

using System.Buffers.Binary;
using HPD.Media.Congestion;
using HPD.Media.Congestion.Simulation;
using Xunit.Abstractions;

namespace HPD.Media.RtpTransport.Tests;

/// <summary>
/// The controller, the allocator and the circuit breaker wired into the transport, end to end on two real transports and the simulated path (design sections 4,
/// 5 and 12.2): the bandwidth estimate and its event, the allocations and their delivery, the breaker's actions, padding and probes, and the audio-only
/// guarantees. Every run is in fake time with a fixed seed.
/// </summary>
public sealed class CongestionWiringTests(ITestOutputHelper output)
{
    private static void WaitFor(Func<bool> condition, string what)
    {
        if (!SpinWait.SpinUntil(condition, 10_000))
        {
            throw new TimeoutException($"Timed out waiting for {what}.");
        }
    }

    private static SimulationOptions Audio(SimulatedFeedback feedback = SimulatedFeedback.TransportCc) => new()
    {
        Video = false,
        Feedback = feedback,
        QueueLimit = TimeSpan.FromMilliseconds(150)
    };

    [Fact]
    public void Bandwidth_StartsAtTheStartBitrate_WithNoFeedback_AndMeasuresOnceFeedbackArrives()
    {
        using var sim = new CongestionSimulation(new SimulationOptions { QueueLimit = TimeSpan.FromMilliseconds(150) });

        RtpBandwidthEstimate start = sim.Sender.Bandwidth;
        Assert.Equal(300_000, start.TargetBitrate);
        Assert.Equal(BandwidthState.NoFeedback, start.State);
        Assert.Equal(BandwidthLimit.Start, start.Limit);
        Assert.Equal(RtpFeedbackMechanism.None, start.FeedbackMechanism);

        sim.RunUntil(TimeSpan.FromSeconds(3));

        RtpBandwidthEstimate measured = sim.Sender.Bandwidth;
        Assert.NotEqual(BandwidthState.NoFeedback, measured.State);
        Assert.Equal(RtpFeedbackMechanism.TransportCc, measured.FeedbackMechanism);
        Assert.True(measured.TargetBitrate > 1_000_000, $"{measured.TargetBitrate}");
        Assert.True(measured.PacingBitrate > measured.TargetBitrate);
        output.WriteLine($"{start.State} {start.TargetBitrate} -> {measured.State} {measured.TargetBitrate}, pacing {measured.PacingBitrate}, round trip {measured.RoundTripTime}");
    }

    [Fact]
    public void Bandwidth_WithNoCongestionFeedback_StaysNoFeedback_AndPacesAtTwoAndAHalfTimesTheTarget()
    {
        using var sim = new CongestionSimulation(Audio(SimulatedFeedback.None));

        sim.RunUntil(TimeSpan.FromSeconds(10));

        RtpBandwidthEstimate estimate = sim.Sender.Bandwidth;
        Assert.Equal(BandwidthState.NoFeedback, estimate.State);
        Assert.Equal(RtpFeedbackMechanism.None, estimate.FeedbackMechanism);

        // max(minimum allocatable, target) x 2.5 without feedback (design section 5.1).
        Assert.Equal((long)(estimate.TargetBitrate * 2.5), estimate.PacingBitrate);
    }

    [Fact]
    public void Bandwidth_WithFeedbackForTheVideoOnly_IsAsGoodAsWithFeedbackForBoth()
    {
        double Mean(bool audioFeedback)
        {
            using var sim = new CongestionSimulation(new SimulationOptions { CapacityBitsPerSecond = 500_000, QueueLimit = TimeSpan.FromMilliseconds(300), AudioFeedback = audioFeedback });
            sim.RunUntil(TimeSpan.FromSeconds(40));
            SimulationSample[] late = [.. sim.Samples.Where(static s => s.At > TimeSpan.FromSeconds(15))];
            double target = late.Average(static s => (double)s.Target);
            output.WriteLine($"audio feedback {audioFeedback}: target {target:F0}, queue {late.Average(static s => s.QueueDelay.TotalMilliseconds):F0} ms (at most {late.Max(static s => s.QueueDelay.TotalMilliseconds):F0})");
            return target;
        }

        // The voice is a tenth of what the path carries, so an estimate that left it out would be a tenth lower or fill the queue.
        double both = Mean(audioFeedback: true);
        Assert.InRange(Mean(audioFeedback: false), both * 0.93, both * 1.07);
    }

    [Fact]
    public void Bandwidth_FollowsTheFeedbackMechanismTheTransportNegotiated()
    {
        using var rfc8888 = new CongestionSimulation(Audio(SimulatedFeedback.CongestionControlFeedback));
        rfc8888.RunUntil(TimeSpan.FromSeconds(3));
        Assert.Equal(RtpFeedbackMechanism.CongestionControlFeedback, rfc8888.Sender.Bandwidth.FeedbackMechanism);
        Assert.NotEqual(BandwidthState.NoFeedback, rfc8888.Sender.Bandwidth.State);
    }

    [Fact]
    public void BandwidthChanged_IsRaisedOffTheCallersThread_Coalesced_AndNeverAfterDispose()
    {
        var sim = new CongestionSimulation(new SimulationOptions { QueueLimit = TimeSpan.FromMilliseconds(150) });
        int raised = 0;
        int onDriverThread = 0;
        int driver = Environment.CurrentManagedThreadId;
        RtpBandwidthEstimate last = default;
        sim.Sender.BandwidthChanged += estimate =>
        {
            Interlocked.Increment(ref raised);
            if (Environment.CurrentManagedThreadId == driver)
            {
                Interlocked.Increment(ref onDriverThread);
            }

            last = estimate;
        };

        sim.RunUntil(TimeSpan.FromSeconds(10));

        // 400 process ticks ran in 10 s; the event is raised only for a change worth hearing, and several before it runs are one.
        WaitFor(() => Volatile.Read(ref raised) > 0, "BandwidthChanged");
        Thread.Sleep(50);
        int count = Volatile.Read(ref raised);
        output.WriteLine($"BandwidthChanged raised {count} times over 400 process ticks; the last: {last.State} {last.TargetBitrate}");
        Assert.InRange(count, 1, 300);
        Assert.Equal(0, Volatile.Read(ref onDriverThread));

        sim.Dispose();
        int afterDispose = Volatile.Read(ref raised);
        Thread.Sleep(100);
        Assert.Equal(afterDispose, Volatile.Read(ref raised));
    }

    [Fact]
    public void BitrateAllocated_ReachesTheObserver_FromAPoolThread_AndTheSenderHoldsTheLatest()
    {
        using var sim = new CongestionSimulation(new SimulationOptions { QueueLimit = TimeSpan.FromMilliseconds(150) });
        sim.RunUntil(TimeSpan.FromSeconds(5));

        WaitFor(() => sim.AudioAllocationCallbacks > 0 && sim.VideoAllocationCallbacks > 0, "BitrateAllocated");
        RtpSenderAllocation audio = sim.AudioSender!.Allocation!.Value;
        RtpSenderAllocation video = sim.VideoSender!.Allocation!.Value;

        Assert.Equal(1, audio.EncodingCount);
        Assert.False(audio.Paused);
        Assert.Equal(32_000, audio.Bitrate);          // the encoding's maximum: the target is far above the sum of the maximums for audio
        Assert.False(video.Paused);
        Assert.InRange(video.Bitrate, 150_000, 8_000_000);
        Assert.Equal(video.Bitrate, video.GetLayer(new(0)).Bitrate);
        Assert.InRange(sim.VideoAllocationCallbacks, 1, 200);       // 5 s of 25 ms ticks is 200: a change under 5% is not delivered, and the rest coalesce
        output.WriteLine($"audio {audio.Bitrate}, video {video.Bitrate}; callbacks audio {sim.AudioAllocationCallbacks}, video {sim.VideoAllocationCallbacks}");
    }

    [Fact]
    public void AnObserverThatBlocks_HoldsNoLockOfTheTransport()
    {
        var sim = new CongestionSimulation(new SimulationOptions { QueueLimit = TimeSpan.FromMilliseconds(150) });
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var blocker = new BlockingObserver(entered, release);
        sim.VideoSender!.SetObserver(blocker);
        sim.RunUntil(TimeSpan.FromSeconds(2));
        WaitFor(() => entered.IsSet, "the allocation callback");

        // The callback is stuck. The transport goes on: its timers, its senders, its statistics and its bandwidth do not wait for it, so none of their
        // locks is held while it runs (design section 10: never under a lock).
        sim.RunUntil(TimeSpan.FromSeconds(4));
        _ = sim.Sender.Statistics;
        _ = sim.Sender.Bandwidth;
        _ = sim.VideoSender.Allocation;
        Assert.True(sim.Sender.RemoveSender(sim.AudioSender!));

        release.Set();
        sim.Dispose();
    }

    [Fact]
    public void AfterTheSenderWasRemoved_NoAllocationIsDeliveredToItsObserver()
    {
        using var sim = new CongestionSimulation(new SimulationOptions { QueueLimit = TimeSpan.FromMilliseconds(150) });
        sim.RunUntil(TimeSpan.FromSeconds(2));
        WaitFor(() => sim.VideoAllocationCallbacks > 0, "the first allocation");

        Assert.True(sim.Sender.RemoveSender(sim.VideoSender!));
        Thread.Sleep(100);
        long before = sim.VideoAllocationCallbacks;
        sim.RunUntil(TimeSpan.FromSeconds(4));
        Thread.Sleep(100);

        Assert.Equal(before, sim.VideoAllocationCallbacks);
    }

    [Fact]
    public void ANewObserver_HearsTheAllocationTheSenderHasAtOnce()
    {
        using var sim = new CongestionSimulation(new SimulationOptions { QueueLimit = TimeSpan.FromMilliseconds(150) });
        sim.RunUntil(TimeSpan.FromSeconds(2));
        using var heard = new ManualResetEventSlim(false);

        sim.AudioSender!.SetObserver(new BlockingObserver(heard, new ManualResetEventSlim(true)));

        WaitFor(() => heard.IsSet, "the current allocation");
    }

    [Fact]
    public void AnAudioOnlyTransport_SendsNoPaddingAndNoProbe_EvenWhenTheEstimateRisesAndFalls()
    {
        using var sim = new CongestionSimulation(Audio() with { CapacitySteps = [new CapacityStep(TimeSpan.FromSeconds(15), 25_000), new CapacityStep(TimeSpan.FromSeconds(30), 2_500_000)] });

        sim.RunUntil(TimeSpan.FromSeconds(60));

        RtpTransportStatistics statistics = sim.Sender.Statistics;
        Assert.Equal(0, statistics.PaddingPacketsSent);
        Assert.Equal(0, statistics.PaddingBytesSent);
        Assert.Equal(0, statistics.ProbeClustersSent);
        Assert.Equal(0, sim.Controller.State.ProbeClustersIssued);
        Assert.Equal(0, sim.Sender.Bandwidth.PaddingBitrate);
    }

    [Fact]
    public void TheAudioOfAnAudioOnlyTransport_IsV1BytesForByte_ApartFromTheTransportSequenceElement_AndLeavesAtTheSameTimes()
    {
        // V-S1 negotiated no congestion feedback: the audio packet is the RFC 3550 header, the RFC 8285 block with the MID element, and the payload.
        using var v1 = new CongestionSimulation(Audio(SimulatedFeedback.None) with { CaptureSent = true });
        using var v2 = new CongestionSimulation(Audio() with { CaptureSent = true });
        v1.RunUntil(TimeSpan.FromSeconds(5));
        v2.RunUntil(TimeSpan.FromSeconds(5));
        List<(TimeSpan At, byte[] Datagram)> before = [.. v1.SentDatagrams.Where(static sent => !IsRtcp(sent.Datagram))];
        List<(TimeSpan At, byte[] Datagram)> after = [.. v2.SentDatagrams.Where(static sent => !IsRtcp(sent.Datagram))];

        Assert.True(before.Count >= 240);
        Assert.Equal(before.Count, after.Count);
        for (int i = 0; i < before.Count; i++)
        {
            // The first packet, by hand from the layouts: V=2 and X=1 (0x90); payload type 111, no marker; sequence number 1000; timestamp 960 (20 ms at 48 kHz);
            // SSRC; the one-byte profile 0xBEDE with one 32-bit word; the MID element: id 4, length 1 (0x40), "0" (0x30), two bytes of padding; 80 bytes of payload
            // (32 kbit/s over 50 packets a second, 400 bits a byte of payload).
            if (i == 0)
            {
                byte[] expected = new byte[12 + 8 + 80];
                expected[0] = 0x90;
                expected[1] = 111;
                BinaryPrimitives.WriteUInt16BigEndian(expected.AsSpan(2), 1000);
                BinaryPrimitives.WriteUInt32BigEndian(expected.AsSpan(4), 960);
                BinaryPrimitives.WriteUInt32BigEndian(expected.AsSpan(8), CongestionSimulation.AudioSsrc);
                BinaryPrimitives.WriteUInt16BigEndian(expected.AsSpan(12), 0xBEDE);
                BinaryPrimitives.WriteUInt16BigEndian(expected.AsSpan(14), 1);
                expected[16] = 0x40;
                expected[17] = 0x30;
                Assert.Equal(expected, before[0].Datagram);
            }

            Assert.Equal(before[i].At, after[i].At);                // audio leaves at the moment it is sent: the pacer never holds it
            Assert.Equal(StripTransportSequence(before[i].Datagram), StripTransportSequence(after[i].Datagram));
            Assert.True(after[i].Datagram.Length > before[i].Datagram.Length, "the transport sequence element is the only difference");
        }
    }

    [Fact]
    public async Task WhenTheBreakerStopsTheTransport_RtpEnds_TheAlertIsRaised_AndTheSendersDropWhatTheyAreGiven()
    {
        using var sim = new CongestionSimulation(Audio() with { RtcpBlackouts = [new Blackout(TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(5))] });

        sim.RunUntil(TimeSpan.FromSeconds(40));

        Assert.True(sim.Stopped);
        WaitFor(() => sim.Alerts.Contains(RtpTransportAlert.CircuitBreaker), "the circuit breaker alert");
        Assert.Single(sim.Alerts, RtpTransportAlert.CircuitBreaker);
        RtpCircuitBreakerTrip trip = sim.Sender.CircuitBreakerTrip!.Value;
        Assert.Equal(CircuitBreakerReason.RtcpTimeout, trip.Reason);
        Assert.Equal(CircuitBreakerAction.Stop, trip.Action);
        Assert.Equal(TimeSpan.FromSeconds(15), trip.TriggeringInterval);

        long sent = sim.Sender.Statistics.SentRtpPackets;
        long suppressed = sim.AudioSender!.GetStatistics(0).PacketsSuppressed;

        // The simulation's source stops with the transport; a sender given a payload anyway drops it, counted, without taking a sequence number.
        sim.AudioSender.Send(0, new RtpOutgoingPayload { Payload = new byte[80], Timestamp = 1 });
        sim.RunUntil(TimeSpan.FromSeconds(50));
        Assert.Equal(sent, sim.Sender.Statistics.SentRtpPackets);
        Assert.Equal(suppressed + 1, sim.AudioSender.GetStatistics(0).PacketsSuppressed);
        Assert.Equal(sent, sim.MediaPacketsSent);
    }

    [Fact]
    public void WithFirstReportArming_AFarEndThatNeverSendsRtcp_NeverTripsTheBreaker()
    {
        // The SIP route's arming (design section 4.5, R11): many SIP endpoints send no RTCP at all, which RFC 8083 section 4 lets a breaker stand aside from.
        using var sim = new CongestionSimulation(Audio(SimulatedFeedback.None) with
        {
            Arming = CircuitBreakerArming.FirstReport,
            RtcpBlackouts = [new Blackout(TimeSpan.Zero, TimeSpan.FromMinutes(10))]
        });

        sim.RunUntil(TimeSpan.FromSeconds(120));

        Assert.False(sim.Stopped);
        Assert.Empty(sim.Alerts);
        Assert.Null(sim.Sender.CircuitBreakerTrip);
        Assert.True(sim.MediaPacketsSent > 5_000, $"{sim.MediaPacketsSent} packets were sent in two minutes");
    }

    [Fact]
    public void WithFirstMediaPacketArming_TheSameSilentFarEnd_TripsTheRtcpTimeout()
    {
        // The WebRTC and LiveKit arming: RTCP is signaled there, so silence from the first media packet on is a breaker trip (15 s: three intervals of 5 s).
        using var sim = new CongestionSimulation(Audio(SimulatedFeedback.None) with
        {
            Arming = CircuitBreakerArming.FirstMediaPacket,
            RtcpBlackouts = [new Blackout(TimeSpan.Zero, TimeSpan.FromMinutes(10))]
        });

        sim.RunUntil(TimeSpan.FromSeconds(40));

        Assert.True(sim.Stopped);
        WaitFor(() => sim.Alerts.Contains(RtpTransportAlert.CircuitBreaker), "the circuit breaker alert");
        Assert.Equal(CircuitBreakerReason.RtcpTimeout, sim.Sender.CircuitBreakerTrip!.Value.Reason);
    }

    [Fact]
    public void WithFirstReportArming_TheFirstReportArmsTheBreaker_AndLaterSilenceTripsIt()
    {
        using var sim = new CongestionSimulation(Audio(SimulatedFeedback.None) with
        {
            Arming = CircuitBreakerArming.FirstReport,
            RtcpBlackouts = [new Blackout(TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(5))]
        });

        sim.RunUntil(TimeSpan.FromSeconds(40));

        // Reports about our stream arrived for ten seconds, so the breaker was armed and the silence after them trips it.
        Assert.True(sim.Stopped);
        WaitFor(() => sim.Alerts.Contains(RtpTransportAlert.CircuitBreaker), "the circuit breaker alert");
        Assert.Equal(CircuitBreakerReason.RtcpTimeout, sim.Sender.CircuitBreakerTrip!.Value.Reason);
    }

    [Fact]
    public void TheBreakersCut_PausesTheNonAudioSender_AndAQuietIntervalLiftsIt()
    {
        // 150 kbit/s carries the audio but not 1.2 Mbit/s of video: the congestion breaker cuts the rate to a tenth and pauses the video; with the video
        // paused the path is no longer congested for a whole interval, and the cut is lifted.
        using var sim = new CongestionSimulation(new SimulationOptions
        {
            CapacityBitsPerSecond = 150_000,
            QueueLimit = TimeSpan.FromMilliseconds(800),
            OneWayDelay = TimeSpan.FromMilliseconds(25),
            ClosedLoop = false,
            FixedSendRate = 2_000_000,
            RtcpBypassesQueue = true,
            OpenLoopVideoBitrate = 1_200_000,
            Seed = 3
        });

        sim.RunUntil(TimeSpan.FromSeconds(150));

        output.WriteLine(string.Join("; ", sim.BreakerEvents.Select(e => $"{e.At.TotalSeconds:F1} s {e.Verdict.Action} ({e.Verdict.Reason}) {e.Verdict.ReducedBitrate / 1000} kbit/s")));
        Assert.True(sim.BreakerEvents.Count >= 2);
        Assert.Equal(CircuitBreakerAction.ReduceRate, sim.BreakerEvents[0].Verdict.Action);
        Assert.Equal(CircuitBreakerAction.Resume, sim.BreakerEvents[1].Verdict.Action);
        Assert.InRange(sim.BreakerEvents[0].Verdict.ReducedBitrate, 100_000, 140_000);
        Assert.False(sim.Stopped);
        Assert.True(sim.VideoSender!.GetStatistics(0).PacketsSuppressed > 0, "the paused video sender was given packets and dropped them");
    }

    [Fact]
    public void ABreakerStopThatNeedsNoCut_G711AtItsFloor_StopsAtOnce_AndAlertsOnce()
    {
        using var sim = new CongestionSimulation(new SimulationOptions
        {
            CapacityBitsPerSecond = 20_000,
            QueueLimit = TimeSpan.FromMilliseconds(800),
            OneWayDelay = TimeSpan.FromMilliseconds(250),
            ClosedLoop = false,
            FixedSendRate = 2_000_000,
            RtcpBypassesQueue = true,
            Audio = SimulatedAudio.G711,
            Video = false,
            Seed = 9
        });

        sim.RunUntil(TimeSpan.FromSeconds(60));

        BreakerEvent only = Assert.Single(sim.BreakerEvents);
        Assert.Equal(CircuitBreakerAction.Stop, only.Verdict.Action);
        WaitFor(() => sim.Alerts.Count == 1, "the alert");
        Assert.Equal(RtpTransportAlert.CircuitBreaker, sim.Alerts[0]);
    }

    [Fact]
    public void ARouteChange_RestartsTheEstimateFromTheStartBitrate()
    {
        using var sim = new CongestionSimulation(new SimulationOptions { QueueLimit = TimeSpan.FromMilliseconds(150) });
        sim.RunUntil(TimeSpan.FromSeconds(5));
        Assert.True(sim.Sender.Bandwidth.TargetBitrate > 1_000_000);

        sim.Controller.OnNetworkRouteChanged();
        sim.RunUntil(TimeSpan.FromSeconds(5.05));

        Assert.True(sim.Sender.Bandwidth.TargetBitrate < 1_000_000, $"{sim.Sender.Bandwidth.TargetBitrate}");
    }

    [Fact]
    public void WithRepairNegotiated_ThePaddingIsOnTheRtxSsrc_AndThePeerRecordsItWithoutDeliveringIt()
    {
        using var sim = new CongestionSimulation(new SimulationOptions { Repair = true, QueueLimit = TimeSpan.FromMilliseconds(150) });

        sim.RunUntil(TimeSpan.FromSeconds(8));

        RtpTransportStatistics sender = sim.Sender.Statistics;
        RtpTransportStatistics receiver = sim.Receiver.Statistics;
        output.WriteLine($"sender padding {sender.PaddingPacketsSent} packets, {sender.PaddingBytesSent} bytes, {sender.ProbeClustersSent} clusters; receiver RTX {receiver.RtxPacketsReceived}, padding-only {receiver.PaddingPacketsReceived}, dropped {receiver.RtxPacketsDropped}");
        Assert.True(sender.PaddingPacketsSent > 0);
        Assert.True(sender.ProbeClustersSent > 0);
        Assert.True(receiver.RtxPacketsReceived > 0);
        Assert.True(receiver.PaddingPacketsReceived > 0);

        // The padding is no media: the video receiver was delivered the video the sender sent, and no padding.
        long videoSent = sim.VideoSender!.GetStatistics(0).PacketCount;
        Assert.True(sim.Receiver.Receivers[1].Statistics.PacketsReceived <= videoSent);
    }

    [Fact]
    public void WithoutRepair_TheProbesAndThePaddingStillGo_OnTheVideoSsrc_AndTheTransportCarriesOn()
    {
        using var sim = new CongestionSimulation(new SimulationOptions { Repair = false, QueueLimit = TimeSpan.FromMilliseconds(150) });

        sim.RunUntil(TimeSpan.FromSeconds(8));

        Assert.True(sim.ProbePacketsSent > 5);
        Assert.True(sim.Sender.Bandwidth.TargetBitrate > 1_000_000);
        Assert.Equal(0, sim.Receiver.Statistics.DroppedRtpPackets);
    }

    [Fact]
    public void TheFixedRateTestMode_PinsTheTargetAndThePacing_AndNothingIsProbedOrPadded()
    {
        using var sim = new CongestionSimulation(new SimulationOptions { FixedSendRate = 1_000_000, QueueLimit = TimeSpan.FromMilliseconds(150) });

        sim.RunUntil(TimeSpan.FromSeconds(10));

        RtpBandwidthEstimate estimate = sim.Sender.Bandwidth;
        Assert.Equal(1_000_000, estimate.TargetBitrate);
        Assert.Equal(1_000_000, estimate.PacingBitrate);
        Assert.Equal(0, estimate.PaddingBitrate);
        Assert.Equal(0, sim.Sender.Statistics.PaddingPacketsSent);
    }

    private static bool IsRtcp(byte[] datagram) => datagram[1] is >= 192 and <= 223;

    /// <summary>
    /// A packet without its transport-wide sequence number element (RFC 8285 one-byte header: id 3 here): the header, the other elements, and the
    /// payload, so that two packets that differ in nothing else are equal. The block is rebuilt at its padded length without the element.
    /// </summary>
    private static byte[] StripTransportSequence(byte[] packet)
    {
        int words = BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(14));
        var kept = new List<byte>();
        int cursor = 16;
        int end = 16 + (words * 4);
        while (cursor < end)
        {
            byte header = packet[cursor];
            if (header == 0)
            {
                cursor++;
                continue;
            }

            int id = header >> 4;
            int length = (header & 0xF) + 1;
            if (id != 3)
            {
                kept.AddRange(packet.AsSpan(cursor, 1 + length).ToArray());
            }

            cursor += 1 + length;
        }

        while (kept.Count % 4 != 0)
        {
            kept.Add(0);
        }

        byte[] result = new byte[12 + 4 + kept.Count + (packet.Length - end)];
        packet.AsSpan(0, 12).CopyTo(result);
        BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(12), 0xBEDE);
        BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(14), (ushort)(kept.Count / 4));
        kept.CopyTo(result, 16);
        packet.AsSpan(end).CopyTo(result.AsSpan(16 + kept.Count));
        return result;
    }

    private sealed class BlockingObserver(ManualResetEventSlim entered, ManualResetEventSlim release) : IRtpSenderObserver
    {
        public void SendingStopping()
        {
        }

        public void BitrateAllocated(in RtpSenderAllocation allocation)
        {
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(20));
        }
    }
}

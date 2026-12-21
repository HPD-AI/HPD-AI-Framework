#nullable enable

using HPD.Media.Congestion;
using HPD.Media.Tests.Shared;
using Microsoft.Extensions.Logging;

namespace HPD.Media.RtpTransport.Tests;

/// <summary>The process timer and the allocator's registrations over the life of a transport (design sections 4.0 and 10).</summary>
public sealed class CongestionLifecycleTests
{
    private static ManualTimeProvider NewTime() => new(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));

    [Fact]
    public async Task TheProcessTimer_RunsOnlyWhileThereIsASender_EveryTwentyFiveMilliseconds()
    {
        ManualTimeProvider time = NewTime();
        await using RtpTransport transport = RtpTransport.Create(TransportKit.Options(new FakePath(), time));
        int idle = time.ArmedTimers;

        RtpSender sender = transport.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Audio, Ssrc = Wire.LocalSsrc });

        Assert.Equal(idle + 1, time.ArmedTimers);
        transport.Apply(new RtpTransportParameters { HeaderExtensions = Codecs.Standard(), Senders = [new RtpSenderParameters { Sender = sender, Codec = Codecs.Opus(), Mid = "0" }] });
        long before = transport.Controller!.State.FeedbackReports;

        // Before the first run the pacer has the start rate times 2.5 (no feedback is known); the run at 25 ms replaces it with the controller's: the
        // target is capped at twice the sum of the maximums the allocator knows (2 x 64 kbit/s for one audio sender), and the factor is 2.5 without feedback.
        time.Advance(TimeSpan.FromMilliseconds(24));
        Assert.Equal(750_000, transport.Pacer.Rate);
        time.Advance(TimeSpan.FromMilliseconds(2));
        Assert.Equal(320_000, transport.Pacer.Rate);
        Assert.Equal(128_000, transport.Bandwidth.TargetBitrate);

        transport.RemoveSender(sender);
        time.Advance(TimeSpan.FromMilliseconds(30));
        Assert.Equal(idle, time.ArmedTimers);          // it ran once more, found no sender, and rested

        RtpSender again = transport.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Audio, Ssrc = Wire.LocalSsrc + 1 });
        Assert.Equal(idle + 1, time.ArmedTimers);
        Assert.NotNull(again);
        Assert.Equal(before, transport.Controller.State.FeedbackReports);
    }

    [Fact]
    public async Task ASender_IsRegisteredWithTheAllocator_AndLeavesItWhenRemoved()
    {
        ManualTimeProvider time = NewTime();
        await using RtpTransport transport = RtpTransport.Create(TransportKit.Options(new FakePath(), time));
        RtpSender audio = transport.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Audio, Ssrc = Wire.LocalSsrc });
        RtpSender video = transport.AddSenderForTesting(new RtpSenderInit { Kind = RtpMediaKind.Video, Ssrc = Wire.LocalSsrc + 1 });
        Assert.Equal(2, transport.Allocator.SenderCount);

        // Nothing is negotiated yet: nothing is active, so nothing is asked for.
        Assert.Equal(0, transport.Allocator.Limits.MaxAllocatableBitrate);

        transport.Apply(new RtpTransportParameters
        {
            HeaderExtensions = Codecs.Standard(),
            Senders =
            [
                new RtpSenderParameters { Sender = audio, Codec = Codecs.Opus(), Mid = "0" },
                new RtpSenderParameters { Sender = video, Codec = new RtpCodecParameters { PayloadType = 96, MimeType = "video/VP8", ClockRate = 90_000 }, Mid = "1" }
            ]
        });

        AllocationLimits limits = transport.Allocator.Limits;
        Assert.Equal(6_000, limits.MinAllocatableBitrate);          // the audio's enforced minimum
        Assert.Equal(64_000 + 2_500_000, limits.MaxAllocatableBitrate);

        Assert.True(transport.RemoveSender(video));
        Assert.Equal(1, transport.Allocator.SenderCount);
        Assert.Equal(64_000, transport.Allocator.Limits.MaxAllocatableBitrate);
    }

    [Fact]
    public async Task ASendersMaxBitrateAndActiveFlag_ReachTheAllocator_WhenSetParametersChangesThem()
    {
        ManualTimeProvider time = NewTime();
        await using RtpTransport transport = RtpTransport.Create(TransportKit.Options(new FakePath(), time));
        RtpSender audio = transport.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Audio, Ssrc = Wire.LocalSsrc });
        transport.Apply(new RtpTransportParameters { HeaderExtensions = Codecs.Standard(), Senders = [new RtpSenderParameters { Sender = audio, Codec = Codecs.Opus(), Mid = "0" }] });
        Assert.Equal(64_000, transport.Allocator.Limits.MaxAllocatableBitrate);

        RtpSendParameters parameters = audio.GetParameters();
        audio.SetParameters(parameters with { Encodings = [parameters.Encodings[0] with { MaxBitrate = 24_000 }] });
        Assert.Equal(24_000, transport.Allocator.Limits.MaxAllocatableBitrate);

        parameters = audio.GetParameters();
        audio.SetParameters(parameters with { Encodings = [parameters.Encodings[0] with { Active = false }] });
        Assert.Equal(0, transport.Allocator.Limits.MaxAllocatableBitrate);
    }

    [Fact]
    public async Task TheEncodingsPriority_ReachesTheAllocator()
    {
        ManualTimeProvider time = NewTime();
        await using RtpTransport transport = RtpTransport.Create(TransportKit.Options(new FakePath(), time));
        RtpSender audio = transport.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Audio, Ssrc = Wire.LocalSsrc, Encodings = [new RtpEncodingParameters { Priority = RtpPriority.High }] });

        Assert.Equal(RtpPriority.High, audio.GetParameters().Encodings[0].Priority);
        AllocationConfig config = audio.BuildAllocationConfig();
        Assert.Equal(AllocationPriority.High, config.Priority);
        Assert.Equal(AllocationKind.Audio, config.Kind);
        Assert.True(config.EnforceMinimum);
        Assert.False(config.Elastic);
    }

    [Fact]
    public async Task AllocationParameters_AreValidatedUpFront()
    {
        ManualTimeProvider time = NewTime();
        await using RtpTransport transport = RtpTransport.Create(TransportKit.Options(new FakePath(), time));

        Assert.Throws<ArgumentOutOfRangeException>(() => transport.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Audio, Allocation = new RtpAllocationParameters { MinBitrate = -1 } }));
        Assert.Equal(0, transport.Allocator.SenderCount);
        Assert.Throws<ArgumentException>(() => RtpTransport.Create(TransportKit.Options(new FakePath(), time, configure: o => o with { Congestion = new RtpCongestionOptions { MinBitrate = 50_000, MaxBitrate = 10_000 } })));
        Assert.Throws<ArgumentOutOfRangeException>(() => RtpTransport.Create(TransportKit.Options(new FakePath(), time, configure: o => o with { Congestion = new RtpCongestionOptions { StartBitrate = 1_000, MinBitrate = 5_000 } })));
    }

    [Fact]
    public async Task AfterDispose_NoAllocationOrBandwidthCallbackRuns_AndTheProcessTimerDoesNotRunAgain()
    {
        var logs = new CapturingLoggerFactory();
        var path = new FakePath();
        RtpTransport transport = RtpTransport.Create(TransportKit.Options(path, TimeProvider.System, configure: o => o with { LoggerFactory = logs }));
        RtpSender sender = transport.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Audio, Ssrc = Wire.LocalSsrc });
        transport.Apply(new RtpTransportParameters { HeaderExtensions = Codecs.Standard(), Senders = [new RtpSenderParameters { Sender = sender, Codec = Codecs.Opus(), Mid = "0" }] });
        int bandwidth = 0;
        int allocations = 0;
        transport.BandwidthChanged += _ => Interlocked.Increment(ref bandwidth);
        sender.SetObserver(new CountingObserver(() => Interlocked.Increment(ref allocations)));

        // Real time: the timer runs on its own thread, every 25 ms, for a while.
        await Task.Delay(300);
        await transport.DisposeAsync();
        RtpBandwidthEstimate atDispose = transport.Bandwidth;
        int heardBandwidth = Volatile.Read(ref bandwidth);
        int heardAllocations = Volatile.Read(ref allocations);
        await Task.Delay(200);

        Assert.True(heardAllocations >= 1);
        Assert.Equal(heardBandwidth, Volatile.Read(ref bandwidth));
        Assert.Equal(heardAllocations, Volatile.Read(ref allocations));
        Assert.Equal(atDispose, transport.Bandwidth);
        Assert.DoesNotContain(logs.Logs, static log => log.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task TheBreakerStopAlert_IsInvokedOncePerStop_NotInsideTheStop_AndHoldsNoTransportLock()
    {
        int alerts = 0;
        int callerThread = Environment.CurrentManagedThreadId;
        int stopping = 0;
        bool inline = false;
        var heard = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        RtpTransport? transport = null;
        transport = RtpTransport.Create(TransportKit.Options(new FakePath(), TimeProvider.System, configure: o => o with
        {
            Alert = alert =>
            {
                Assert.Equal(RtpTransportAlert.CircuitBreaker, alert);
                inline = Volatile.Read(ref stopping) != 0 && Environment.CurrentManagedThreadId == callerThread;
                Interlocked.Increment(ref alerts);

                // Another thread takes the locks the stop was made under (the bandwidth gate through Bandwidth and CircuitBreakerTrip, the sender registry
                // through AddSender): were one still held by this callback's thread, it would wait for it.
                bool free = Task.Run(() =>
                {
                    _ = transport!.Bandwidth;
                    _ = transport.CircuitBreakerTrip;
                    transport.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Audio, Ssrc = Wire.LocalSsrc });
                }).Wait(TimeSpan.FromSeconds(5));
                heard.TrySetResult(free);
            }
        }));
        await using RtpTransport owned = transport;

        Volatile.Write(ref stopping, 1);
        transport.StopForTesting(CircuitBreakerReason.MediaTimeout, TimeSpan.FromSeconds(15));
        transport.StopForTesting(CircuitBreakerReason.RtcpTimeout, TimeSpan.FromSeconds(30));
        Volatile.Write(ref stopping, 0);

        Assert.True(await heard.Task.WaitAsync(TimeSpan.FromSeconds(10)), "the alert ran with a transport lock held");
        await Task.Delay(200);
        Assert.Equal(1, Volatile.Read(ref alerts));
        Assert.False(inline, "the alert ran inside the stop, on the thread that made it");
        RtpCircuitBreakerTrip trip = Assert.NotNull(transport.CircuitBreakerTrip);
        Assert.Equal(CircuitBreakerReason.MediaTimeout, trip.Reason);
        Assert.Equal(TimeSpan.FromSeconds(15), trip.TriggeringInterval);
        Assert.True(transport.RtpStopped);
    }

    private sealed class CountingObserver(Action heard) : IRtpSenderObserver
    {
        public void SendingStopping()
        {
        }

        public void BitrateAllocated(in RtpSenderAllocation allocation) => heard();
    }
}

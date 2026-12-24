#nullable enable

using System.Diagnostics;
using System.Net.WebSockets;
using HPD.Calls;
using HPD.Audio.Codecs;
using HPD.Audio.Primitives;
using HPD.Media.TestSupport;
using Xunit.Abstractions;

namespace HPD.Calls.Carriers.Tests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class TimingCollection
{
    public const string Name = "Wall-clock timing";
}

/// <summary>Full calls over a loopback socket against a fake carrier.</summary>
[Collection(TimingCollection.Name)]
public sealed class CarrierCallTests(ITestOutputHelper output)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [Theory]
    [InlineData(CallDirection.Inbound)]
    [InlineData(CallDirection.Outbound)]
    public async Task Direction_IsTheDirectionTheCarrierReported(CallDirection direction)
    {
        (WebSocket server, WebSocket client) = LoopbackStream.CreateSocketPair();
        await using var peer = new FakeCarrierPeer(client, 0);
        peer.SendConnected();
        peer.SendStart("CA9");
        var protocol = new FakeJsonProtocol();
        CarrierCallInfo read = await CarrierCall.ReadStartAsync(server, protocol, Timeout);
        var info = new CarrierCallInfo
        {
            Carrier = read.Carrier,
            CallId = read.CallId,
            StreamId = read.StreamId,
            MediaFormat = read.MediaFormat,
            Direction = direction
        };

        await using CarrierCall call = CarrierCall.Start(server, protocol, info, new CarrierCallOptions { Audio = new CallAudioOptions { InboundAudioSink = new CollectingSink() } }, control: null);
        Assert.Equal(direction, call.Direction);
        Assert.Equal(direction, call.Info.Direction);
    }

    [Theory]
    [InlineData("PCMU")]
    [InlineData("PCMA")]
    public async Task InboundTone_ArrivesAtLevel_WithG711Snr(string encoding)
    {
        await using CallHarness harness = await CallHarness.StartAsync(encoding: encoding);
        Assert.Equal(CallState.Connected, harness.Call.State);
        await harness.Call.WaitForConnectedAsync().WaitAsync(Timeout);

        await harness.SendToneAsync(50);
        await TestAudio.WaitUntilAsync(() => harness.Inbound.Frames == 50);

        short[] received = harness.Inbound.Samples();
        Assert.Equal(50 * 160, received.Length);
        double expected = TestAudio.LevelDb(TestAudio.Tone(8000));
        double level = TestAudio.LevelDb(received);
        double snr = TestAudio.SnrDb(received, 1000, 8000);
        output.WriteLine($"{encoding}: level {level:F2} dBFS (sent {expected:F2}), SNR {snr:F1} dB.");
        Assert.InRange(level, expected - 0.5, expected + 0.5);
        Assert.True(snr >= 30, $"SNR {snr:F1} dB.");
        Assert.Equal(50, harness.Call.Audio.Statistics.ReceivedPackets);
        Assert.Equal(0, harness.Call.Audio.Statistics.LostPackets);
        Assert.Null(harness.Call.Audio.Statistics.AvailableBitrate);   // a carrier has no RTP transport: no bandwidth estimate
        Assert.Null(harness.Call.Audio.Statistics.TargetBitrate);
        Assert.Null(harness.Call.Statistics.RoundTripTime);
        Assert.Equal(CallMediaKinds.Audio, harness.Call.Media);
        Assert.All(harness.Inbound.FrameList(), frame => Assert.Equal(AudioRecoveryKind.None, frame.Recovery));
    }

    [Fact]
    public async Task InboundAt16kHz_Gives20msPer20ms()
    {
        await using CallHarness harness = await CallHarness.StartAsync(new CarrierCallOptions { SampleRate = 16000 });

        await harness.SendToneAsync(50);
        await TestAudio.WaitUntilAsync(() => harness.Inbound.Frames == 50);

        Assert.All(harness.Inbound.FrameList(), frame =>
        {
            Assert.Equal(320, frame.Samples);
            Assert.Equal(16000, frame.Rate);
        });
        short[] steady = harness.Inbound.Samples()[(320 * 5)..];
        double snr = TestAudio.SnrDb(steady, 1000, 16000);
        output.WriteLine($"16 kHz SNR {snr:F1} dB.");
        Assert.True(snr >= 30, $"SNR {snr:F1} dB.");
        Assert.Equal(16000, harness.Call.Audio.Outbound!.PreferredFormat!.Value.SampleRate);
    }

    [Fact]
    public async Task StallThenBurst_OnArrival_DeliversEveryFrameWithoutConcealment()
    {
        await using CallHarness harness = await CallHarness.StartAsync();

        await harness.SendToneAsync(10, interval: TimeSpan.FromMilliseconds(20));
        await Task.Delay(300);
        await harness.SendToneAsync(15, firstFrame: 10);
        await harness.SendToneAsync(10, firstFrame: 25, interval: TimeSpan.FromMilliseconds(20));
        await TestAudio.WaitUntilAsync(() => harness.Inbound.Frames == 35);

        Assert.All(harness.Inbound.FrameList(), frame => Assert.Equal(AudioRecoveryKind.None, frame.Recovery));
        Assert.Equal(TimeSpan.Zero, harness.Call.CarrierStatistics.ConcealedAudio);
    }

    [Fact]
    public async Task StallThenBurst_Paced_ConcealsAtMost320ms_ThenPlaysOn()
    {
        await using CallHarness harness = await CallHarness.StartAsync(new CarrierCallOptions { InboundPlayout = new CarrierPlayoutOptions() });

        await harness.SendToneAsync(20, interval: TimeSpan.FromMilliseconds(20));
        await Task.Delay(300);
        await harness.SendToneAsync(15, firstFrame: 20);
        await harness.SendToneAsync(50, firstFrame: 35, interval: TimeSpan.FromMilliseconds(20));

        // Read before the buffer drains after the last frame, which would be a second underrun.
        CarrierCallStatistics statistics = harness.Call.CarrierStatistics;
        output.WriteLine($"Concealed {statistics.ConcealedAudio.TotalMilliseconds} ms, {statistics.Underruns} underruns, {statistics.DroppedForLatency} dropped for latency.");
        Assert.InRange(statistics.ConcealedAudio, TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(320));
        Assert.Equal(1, statistics.Underruns);
        Assert.All(harness.Inbound.FrameList(), frame => Assert.Equal(160, frame.Samples));
        Assert.Contains(harness.Inbound.FrameList(), frame => frame.Recovery == AudioRecoveryKind.PacketLossConcealment);
    }

    [Fact]
    public async Task TimestampGapOf40ms_IsConcealedToTheSample_AndDuplicatesAreDropped()
    {
        await using CallHarness harness = await CallHarness.StartAsync();

        await harness.SendToneAsync(10);
        await harness.SendToneAsync(10, firstFrame: 12);
        harness.Peer.SendMedia(TestAudio.Tone(160), 100, 5);
        harness.Peer.SendMedia(TestAudio.Tone(160), 120, 30);
        await TestAudio.WaitUntilAsync(() => harness.Inbound.Frames >= 22 && harness.Call.Audio.Statistics.DroppedPackets == 2);

        var frames = harness.Inbound.FrameList();
        int concealedSamples = frames.Where(frame => frame.Recovery == AudioRecoveryKind.PacketLossConcealment).Sum(frame => frame.Samples);
        Assert.InRange(concealedSamples, 319, 321);
        Assert.Equal(20 * 160 + concealedSamples, harness.Inbound.SampleCount);
        Assert.Equal(TimeSpan.FromMilliseconds(40), harness.Call.CarrierStatistics.ConcealedAudio);

        // The concealment continues the tone: no run of zeros longer than 2 samples in its first 10 ms.
        int start = frames.First(frame => frame.Recovery == AudioRecoveryKind.PacketLossConcealment).Offset;
        short[] samples = harness.Inbound.Samples();
        int run = 0;
        int longest = 0;
        for (int i = start; i < start + 80; i++)
        {
            run = samples[i] == 0 ? run + 1 : 0;
            longest = Math.Max(longest, run);
        }

        Assert.True(longest <= 2, $"A run of {longest} zeros.");
        Assert.Equal(2, harness.Call.Audio.Statistics.DroppedPackets);
    }

    [Fact]
    public async Task GapBeyondMaxConcealedGap_ConcealsTheMaximum_AndFlagsADiscontinuity()
    {
        await using CallHarness harness = await CallHarness.StartAsync(new CarrierCallOptions { MaxConcealedGap = TimeSpan.FromMilliseconds(100) });

        await harness.SendToneAsync(5);
        await harness.SendToneAsync(5, firstFrame: 30);
        await TestAudio.WaitUntilAsync(() => harness.Inbound.Frames >= 15);

        var frames = harness.Inbound.FrameList();
        Assert.Equal(800, frames.Where(frame => frame.Recovery == AudioRecoveryKind.PacketLossConcealment).Sum(frame => frame.Samples));
        var afterGap = frames.First(frame => frame.Recovery == AudioRecoveryKind.None && frame.Offset > 5 * 160);
        Assert.True(afterGap.Flags.HasFlag(AudioFrameFlags.Discontinuity));
    }

    [Fact]
    public async Task MalformedAndOversizedMessages_AreCountedAndSkipped()
    {
        await using CallHarness harness = await CallHarness.StartAsync(new CarrierCallOptions { MaxMessageBytes = 1024 });

        harness.Peer.SendJson("""{"event":"media","payload":"not base64!"}""");
        harness.Peer.SendMedia(TestAudio.Tone(1000), 0, 1);
        harness.Peer.SendJson("""{"event":"unknown"}""");
        harness.Peer.SendMedia(TestAudio.Tone(160), 125, 2);
        await TestAudio.WaitUntilAsync(() => harness.Inbound.Frames == 1);

        Assert.Equal(2, harness.Call.Audio.Statistics.DroppedPackets);
        Assert.Equal(CallState.Connected, harness.Call.State);
    }

    [Fact]
    public async Task HundredFramesWrittenAtOnce_LeaveOneFrameDurationApart()
    {
        await using CallHarness harness = await CallHarness.StartAsync();
        await using var machine = new StallMonitor();
        IAudioSink sink = harness.Call.Audio.Outbound!;
        short[] tone = TestAudio.Tone(160 * 100);
        for (int i = 0; i < 100; i++)
        {
            Assert.True(sink.TryWrite(TestAudio.Frame(tone[(i * 160)..((i + 1) * 160)])));
        }

        await TestAudio.WaitUntilAsync(() => harness.Peer.MediaCount == 100, TimeSpan.FromSeconds(5));

        // The first frames fill the carrier's lead at once; after that one frame per 20 ms.
        int lead = 5;
        var intervals = new List<double>();
        for (int i = lead + 1; i < 100; i++)
        {
            intervals.Add(TestAudio.Milliseconds(harness.Peer.Arrival(i) - harness.Peer.Arrival(i - 1)));
        }

        double mean = intervals.Average();
        double within = intervals.Count(interval => Math.Abs(interval - 20) <= 6) / (double)intervals.Count;
        output.WriteLine($"Mean interval {mean:F2} ms, {within:P1} within 20 +- 6 ms, max {intervals.Max():F1} ms, min {intervals.Min():F1} ms; {machine}.");
        output.WriteLine(string.Join(" ", intervals.Select(interval => interval.ToString("F1"))));

        // While the machine stands still nothing is sent; afterwards the sink makes up at most the carrier's lead.
        Assert.InRange(mean, 19, 21 + (machine.Total.TotalMilliseconds / intervals.Count));

        // How far each frame lands from its slot is the OS timer's wake-up lateness (under 1 ms to a few ms on Linux, up to
        // 10 ms on a coalescing macOS VM), so the share of intervals within +-6 ms depends on the machine. The sink guarantees the
        // rate (the mean), no frames sent back to back to make up a late wake-up, and no slot missed.
        int backToBack = intervals.Count(interval => interval < 5);
        Assert.True(backToBack <= 2 + (machine.Count * lead), $"{backToBack} frames left back to back; {machine}.");

        // A frame may be late by as long as the machine stood still, and by no more.
        double latest = 60 + machine.Longest.TotalMilliseconds;
        Assert.True(intervals.Max() < latest, $"An interval of {intervals.Max():F1} ms; {machine}.");
        for (int i = 0; i < 100; i++)
        {
            Assert.Equal(160, harness.Peer.Length(i));
        }

        short[] received = harness.Peer.ReceivedAudio();
        Assert.True(TestAudio.SnrDb(received, 1000, 8000) >= 30);
        Assert.InRange(TestAudio.LevelDb(received), TestAudio.LevelDb(tone) - 0.5, TestAudio.LevelDb(tone) + 0.5);
        Assert.Equal(100, harness.Call.CarrierStatistics.MediaMessagesSent);
    }

    [Fact]
    public async Task QueueOf200ms_PushesBack()
    {
        var options = new CarrierCallOptions { MaxQueuedDuration = TimeSpan.FromMilliseconds(200) };
        await using CallHarness harness = await CallHarness.StartAsync(options);
        IAudioSink sink = harness.Call.Audio.Outbound!;
        AudioFrame frame = TestAudio.Frame(TestAudio.Tone(160));

        int accepted = 0;
        while (sink.TryWrite(frame))
        {
            accepted++;
            Assert.True(accepted < 100, "The queue never filled.");
        }

        // 200 ms queue (10 frames) plus at most the 100 ms lead already sent to the carrier.
        output.WriteLine($"{accepted} frames accepted before backpressure.");
        Assert.InRange(accepted, 10, 16);

        // Once the lead is at the carrier, the local queue holds 200 ms and a write waits for the pacer.
        await Task.Delay(60);
        ValueTask write = default;
        for (int attempt = 0; attempt < 5; attempt++)
        {
            while (sink.TryWrite(frame))
            {
            }

            // The pacer may take a frame between the refused write and this one; then try again.
            write = sink.WriteAsync(frame);
            if (!write.IsCompleted)
            {
                break;
            }
        }

        Assert.False(write.IsCompleted, "Every write completed at once.");
        TimeSpan queued = ((IClearableAudioSink)sink).QueuedDuration;
        output.WriteLine($"Queued {queued.TotalMilliseconds:F1} ms with the queue full.");
        Assert.InRange(queued, TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(340));
        var clock = Stopwatch.StartNew();
        await write.AsTask().WaitAsync(Timeout);
        output.WriteLine($"WriteAsync waited {clock.Elapsed.TotalMilliseconds:F1} ms.");
        Assert.True(clock.Elapsed < TimeSpan.FromMilliseconds(100));
    }

    [Fact]
    public async Task Clear_ReachesTheCarrierWithin30ms_AndNothingFollows()
    {
        await using CallHarness harness = await CallHarness.StartAsync();
        IAudioSink sink = harness.Call.Audio.Outbound!;
        AudioFrame frame = TestAudio.Frame(TestAudio.Tone(160));
        for (int i = 0; i < 100; i++)
        {
            Assert.True(sink.TryWrite(frame));
        }

        await Task.Delay(300);
        long before = Stopwatch.GetTimestamp();
        await harness.Call.Audio.ClearAsync();
        await TestAudio.WaitUntilAsync(() => harness.Peer.Clears.Length == 1);

        (long clearedAt, int mediaAtClear) = harness.Peer.Clears[0];
        double latency = TestAudio.Milliseconds(clearedAt - before);
        output.WriteLine($"Clear arrived after {latency:F2} ms, after {mediaAtClear} media messages.");
        Assert.True(latency <= 30, $"{latency:F1} ms.");
        await Task.Delay(300);
        Assert.Equal(mediaAtClear, harness.Peer.MediaCount);
        Assert.True(((IClearableAudioSink)sink).QueuedDuration < TimeSpan.FromMilliseconds(1));

        // Audio written after the clear starts a new talkspurt.
        Assert.True(sink.TryWrite(frame));
        await TestAudio.WaitUntilAsync(() => harness.Peer.MediaCount == mediaAtClear + 1);
    }

    [Fact]
    public async Task Flush_CompletesWhenTheCarrierEchoesItsMark()
    {
        await using CallHarness harness = await CallHarness.StartAsync();
        IAudioSink sink = harness.Call.Audio.Outbound!;
        short[] tone = TestAudio.Tone(160 * 25 + 80);
        var clock = Stopwatch.StartNew();
        await sink.WriteAsync(TestAudio.Frame(tone));

        await sink.FlushAsync().AsTask().WaitAsync(Timeout);

        output.WriteLine($"Flush completed after {clock.Elapsed.TotalMilliseconds:F1} ms; {harness.Peer.MarksEchoed} marks echoed.");
        Assert.InRange(clock.Elapsed, TimeSpan.FromMilliseconds(480), TimeSpan.FromMilliseconds(900));
        Assert.True(harness.Peer.MarksEchoed >= 1);
        Assert.Equal(26, harness.Peer.MediaCount);
        Assert.Equal(80, harness.Peer.Length(25));
        Assert.True(harness.Call.CarrierStatistics.MarksAcknowledged >= 1);
    }

    [Theory]
    [InlineData(500, 20)]
    [InlineData(5000, 10)]
    public async Task ClockDrift_KeepsTheCarrierBufferNearTheLead(double ppm, int seconds)
    {
        var options = new CarrierCallOptions { MaxQueuedDuration = TimeSpan.FromMilliseconds(200) };
        await using CallHarness harness = await CallHarness.StartAsync(options, driftPpm: ppm);
        IAudioSink sink = harness.Call.Audio.Outbound!;
        AudioFrame frame = TestAudio.Frame(TestAudio.Tone(160));
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        Task producer = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                await sink.WriteAsync(frame);
            }
        });

        await Task.Delay(2000);
        var actual = new List<double>();
        var estimated = new List<double>();
        while (!stop.IsCancellationRequested)
        {
            actual.Add(harness.Peer.Buffered.TotalMilliseconds);
            estimated.Add(harness.Call.CarrierStatistics.CarrierBuffered!.Value.TotalMilliseconds);
            await Task.Delay(50);
        }

        await producer;
        CarrierCallStatistics statistics = harness.Call.CarrierStatistics;
        double Within(List<double> values) => values.Count(value => value is >= 60 and <= 140) / (double)values.Count;
        double Median(List<double> values) => values.Order().ElementAt(values.Count / 2);
        output.WriteLine(
            $"{ppm} ppm over {seconds} s: carrier buffer {actual.Min():F1}-{actual.Max():F1} ms (median {Median(actual):F1}), " +
            $"{Within(actual):P1} within 100 +- 40 ms; estimate {estimated.Min():F1}-{estimated.Max():F1} ms, {Within(estimated):P1} within; " +
            $"{statistics.MarksSent} marks sent, {statistics.MarksAcknowledged} echoed.");

        // Without the marks the buffer would grow by the drift: 10 ms over 20 s at 500 ppm, 50 ms over 10 s at 5000 ppm.
        // A sample outside the band is a scheduling stall on a loaded machine, not drift; allow 2%.
        Assert.InRange(Median(actual), 80, 120);
        Assert.True(Within(actual) >= 0.98, $"{Within(actual):P1} of carrier-buffer samples within lead +- 40 ms.");
        Assert.True(Within(estimated) >= 0.98, $"{Within(estimated):P1} of estimates within lead +- 40 ms.");
        Assert.True(statistics.MarksAcknowledged >= seconds - 3);
    }

    [Fact]
    public async Task Dtmf_ArrivesAsCarrierDigits()
    {
        await using CallHarness harness = await CallHarness.StartAsync();
        const string keys = "0123456789*#ABCD";
        var received = new List<(DtmfEvent Event, long At)>();
        using var reading = new CancellationTokenSource();
        Task reader = Task.Run(async () =>
        {
            await foreach (DtmfEvent dtmf in harness.Call.Dtmf.ReadAsync(reading.Token))
            {
                lock (received)
                {
                    received.Add((dtmf, Stopwatch.GetTimestamp()));
                }
            }
        });
        await Task.Delay(100);

        var sentAt = new long[keys.Length];
        for (int i = 0; i < keys.Length; i++)
        {
            sentAt[i] = Stopwatch.GetTimestamp();
            harness.Peer.SendDtmf(keys[i]);
            await Task.Delay(20);
        }

        await TestAudio.WaitUntilAsync(() => { lock (received) { return received.Count == keys.Length; } });
        for (int i = 0; i < keys.Length; i++)
        {
            Assert.Equal(keys[i], DtmfDigits.ToChar(received[i].Event.Digit));
            Assert.Equal(DtmfSource.Carrier, received[i].Event.Source);
            Assert.True(TestAudio.Milliseconds(received[i].At - sentAt[i]) <= 100);
        }

        reading.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader);
    }

    [Fact]
    public async Task CarrierStop_EndsTheCallAsRemoteHungUp_WithoutRest()
    {
        await using CallHarness harness = await CallHarness.StartAsync();

        harness.Peer.SendStop();
        await harness.Call.WaitForEndAsync().WaitAsync(TimeSpan.FromSeconds(1));

        Assert.Equal(CallEnd.RemoteHungUp, harness.Call.End);
        Assert.Equal(CallState.Closed, harness.Call.State);
        Assert.Equal(0, harness.Control.Count);
        await harness.Peer.Closed.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(WebSocketCloseStatus.NormalClosure, harness.Peer.CloseStatus);
    }

    [Fact]
    public async Task SocketAbortedWithoutStop_EndsTheCall_WithOneRestHangUp()
    {
        await using CallHarness harness = await CallHarness.StartAsync();

        harness.Peer.Abort();
        await harness.Call.WaitForEndAsync().WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(CallEnd.RemoteHungUp, harness.Call.End);
        Assert.Equal(1, harness.Control.Count);
        Assert.Equal("CA1", harness.Control.HangUps.Single().CallId);
    }

    [Fact]
    public async Task LocalHangUp_EndsThroughRest_ThenClosesNormally()
    {
        await using CallHarness harness = await CallHarness.StartAsync();

        var clock = Stopwatch.StartNew();
        await harness.Call.HangUpAsync();
        await harness.Peer.Closed.WaitAsync(TimeSpan.FromSeconds(1));

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(1));
        Assert.Equal(CallEnd.HungUp, harness.Call.End);
        Assert.Equal(1, harness.Control.Count);
        Assert.Equal(WebSocketCloseStatus.NormalClosure, harness.Peer.CloseStatus);
        Assert.True(harness.Control.HangUps.Single().Timestamp < harness.Peer.CloseTimestamp);
        Assert.Equal(0, harness.Peer.HangUps);
    }

    [Fact]
    public async Task LocalHangUp_WithoutCallControl_SendsTheInBandHangUp()
    {
        await using CallHarness harness = await CallHarness.StartAsync(withControl: false, protocol: new FakeJsonProtocol(inBandHangUp: true));

        await harness.Call.HangUpAsync();
        await harness.Peer.Closed.WaitAsync(TimeSpan.FromSeconds(1));

        Assert.Equal(1, harness.Peer.HangUps);
        Assert.Equal(WebSocketCloseStatus.NormalClosure, harness.Peer.CloseStatus);
    }

    [Fact]
    public async Task Start_ValidatesTheFormatAndOptions()
    {
        (WebSocket server, WebSocket client) = LoopbackStream.CreateSocketPair();
        using (server)
        using (client)
        {
            CarrierCallInfo info = Info(AudioEncoding.Pcmu);
            var protocol = new FakeJsonProtocol();
            Assert.Throws<ArgumentOutOfRangeException>(() => CarrierCall.Start(server, protocol, info, new CarrierCallOptions { SampleRate = 11025 }));
            Assert.Throws<ArgumentOutOfRangeException>(() => CarrierCall.Start(server, protocol, info, new CarrierCallOptions { FrameDuration = TimeSpan.FromMilliseconds(5) }));
            Assert.Throws<ArgumentOutOfRangeException>(() => CarrierCall.Start(server, protocol, info, new CarrierCallOptions { MaxMessageBytes = 100 }));
            Assert.Throws<ArgumentOutOfRangeException>(() => CarrierCall.Start(server, protocol, info, new CarrierCallOptions { InboundPlayout = new CarrierPlayoutOptions { MinDelay = TimeSpan.FromMilliseconds(200) } }));
            Assert.Throws<ArgumentException>(() => CarrierCall.Start(server, protocol, Info(AudioEncoding.L16), new CarrierCallOptions()));
        }
    }

    [Fact]
    public async Task ReadStart_TimesOut_AndRefusesAStopBeforeTheStart()
    {
        (WebSocket server, WebSocket client) = LoopbackStream.CreateSocketPair();
        await using var peer = new FakeCarrierPeer(client);
        await Assert.ThrowsAsync<TimeoutException>(() => CarrierCall.ReadStartAsync(server, new FakeJsonProtocol(), TimeSpan.FromMilliseconds(100)).AsTask());

        (WebSocket server2, WebSocket client2) = LoopbackStream.CreateSocketPair();
        await using var peer2 = new FakeCarrierPeer(client2);
        peer2.SendConnected();
        peer2.SendStop();
        await Assert.ThrowsAsync<CarrierProtocolException>(() => CarrierCall.ReadStartAsync(server2, new FakeJsonProtocol(), Timeout).AsTask());
        server.Dispose();
        server2.Dispose();
    }

    private static CarrierCallInfo Info(AudioEncoding encoding) => new()
    {
        Carrier = FakeJsonProtocol.Name,
        CallId = "CA1",
        StreamId = "MZ1",
        MediaFormat = new EncodedAudioFormat { Encoding = encoding, SampleRate = 8000, ChannelCount = 1 }
    };
}

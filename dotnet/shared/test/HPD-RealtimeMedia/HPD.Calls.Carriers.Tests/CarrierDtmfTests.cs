#nullable enable

using System.Diagnostics;
using HPD.Calls;
using HPD.Audio.Primitives;
using Xunit.Abstractions;

namespace HPD.Calls.Carriers.Tests;

/// <summary>
/// DTMF on carrier calls: digits sent as tones in the outbound audio, and in-band digits found in
/// the inbound audio, deduplicated against the carrier's own events.
/// </summary>
[Collection(TimingCollection.Name)]
public sealed class CarrierDtmfTests(ITestOutputHelper output)
{
    private const int Rate = 8000;
    private const int FrameSamples = 160;
    private static readonly DateTimeOffset Epoch = new(2026, 11, 28, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task CanSendDtmf_IsTrueByDefault_AndFalseWithTonesOff()
    {
        await using (CallHarness harness = await CallHarness.StartAsync())
        {
            Assert.True(harness.Call.Dtmf.CanSend);
        }

        await using (CallHarness harness = await CallHarness.StartAsync(new CarrierCallOptions { SendDtmfAsTones = false }))
        {
            Assert.False(harness.Call.Dtmf.CanSend);
            await Assert.ThrowsAsync<NotSupportedException>(() => harness.Call.Dtmf.SendAsync("1").AsTask());
            await Task.Delay(100);
            Assert.Equal(0, harness.Peer.MediaCount);
        }
    }

    [Theory]
    [InlineData("PCMU", null)]
    [InlineData("PCMA", null)]
    [InlineData("PCMU", 16000)]
    public async Task SendDtmf_123_ReachesTheCarrier_AsTonesInOrder_WithDurationsAndGaps(string encoding, int? appRate)
    {
        await using CallHarness harness = await CallHarness.StartAsync(new CarrierCallOptions { SampleRate = appRate }, encoding: encoding);

        await harness.Call.Dtmf.SendAsync("123").AsTask().WaitAsync(Timeout);

        // Three 100 ms tones, each followed by 50 ms of silence: 3600 samples, 22 whole frames. The last
        // 80 samples of silence wait in the partial frame for the next audio.
        await TestAudio.WaitUntilAsync(() => harness.Peer.MediaCount == 22);
        short[] received = harness.Peer.ReceivedAudio();
        List<DtmfEvent> digits = Detect(received);
        Log(digits);

        Assert.Equal("123", Keys(digits));
        Assert.All(digits, digit => Assert.Equal(DtmfSource.InBand, digit.Source));
        for (int i = 0; i < 3; i++)
        {
            AssertDigit(digits[i], i * 150, 100, $"digit {i}");
        }

        // The gaps are silent: no sample louder than mu-law/A-law quantization of zero.
        for (int i = 0; i < 3; i++)
        {
            int gapStart = (i * 1200) + 800 + 16;
            int gapLength = Math.Min(400 - 32, received.Length - gapStart);
            Assert.True(MaxAbs(received.AsSpan(gapStart, gapLength)) <= 8, $"gap {i} is not silent.");
        }

        // Levels: -9 and -7 dBm0 make a tone at about -11.3 dBFS RMS.
        double level = TestAudio.LevelDb(received.AsSpan(100, 600));
        output.WriteLine($"Tone level {level:F2} dBFS.");
        Assert.InRange(level, -12.3, -10.3);
        await Task.Delay(100);
        Assert.Equal(22, harness.Peer.MediaCount);
    }

    [Fact]
    public async Task SendDtmf_IsQueuedBehindAudioAlreadyWritten_AndAheadOfAudioWrittenAfter()
    {
        await using CallHarness harness = await CallHarness.StartAsync();
        IAudioSink sink = harness.Call.Audio.Outbound!;
        short[] before = TestAudio.Tone(10 * FrameSamples);
        short[] after = TestAudio.Tone(10 * FrameSamples);

        await sink.WriteAsync(TestAudio.Frame(before));
        await harness.Call.Dtmf.SendAsync("123").AsTask().WaitAsync(Timeout);
        await sink.WriteAsync(TestAudio.Frame(after));

        // 1600 + 3600 + 1600 samples: 42.5 frames.
        await TestAudio.WaitUntilAsync(() => harness.Peer.MediaCount == 42);
        short[] received = harness.Peer.ReceivedAudio();
        List<DtmfEvent> digits = Detect(received);
        Log(digits);

        Assert.Equal("123", Keys(digits));
        for (int i = 0; i < 3; i++)
        {
            AssertDigit(digits[i], 200 + (i * 150), 100, $"digit {i}");
        }

        Assert.True(TestAudio.SnrDb(received.AsSpan(0, 1600), 1000, Rate) >= 30, "The audio before the digits was changed.");
        Assert.True(TestAudio.SnrDb(received.AsSpan(1600 + 3600, 1520), 1000, Rate) >= 30, "The audio after the digits was changed.");
    }

    [Fact]
    public async Task SendDtmf_WhileAudioIsWrittenConcurrently_KeepsEveryDigitWhole()
    {
        await using CallHarness harness = await CallHarness.StartAsync(new CarrierCallOptions { MaxQueuedDuration = TimeSpan.FromMilliseconds(200) });
        IAudioSink sink = harness.Call.Audio.Outbound!;
        AudioFrame frame = TestAudio.Frame(TestAudio.Tone(FrameSamples));
        using var stop = new CancellationTokenSource();
        Task writer = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                await sink.WriteAsync(frame);
            }
        });

        await Task.Delay(100);
        await harness.Call.Dtmf.SendAsync("123").AsTask().WaitAsync(Timeout);
        await Task.Delay(300);
        stop.Cancel();
        await writer.WaitAsync(Timeout);
        int sent = -1;
        while (sent != harness.Peer.MediaCount)
        {
            sent = harness.Peer.MediaCount;
            await Task.Delay(300);
        }

        // The speech-like audio goes before or after each digit, never inside: every tone is whole.
        List<DtmfEvent> digits = Detect(harness.Peer.ReceivedAudio());
        Log(digits);
        Assert.Equal("123", Keys(digits));
        Assert.All(digits, digit => Assert.InRange(digit.Duration!.Value.TotalMilliseconds, 80, 100));
    }

    [Fact]
    public async Task SendDtmf_AfterClear_GoesOutAtOnce()
    {
        await using CallHarness harness = await CallHarness.StartAsync();
        IAudioSink sink = harness.Call.Audio.Outbound!;
        for (int i = 0; i < 50; i++)
        {
            Assert.True(sink.TryWrite(TestAudio.Frame(TestAudio.Tone(FrameSamples))));
        }

        await Task.Delay(100);
        await harness.Call.Audio.ClearAsync();
        var clock = Stopwatch.StartNew();
        await harness.Call.Dtmf.SendAsync("5").AsTask().WaitAsync(Timeout);
        await TestAudio.WaitUntilAsync(() => harness.Peer.Clears.Length == 1);
        int mediaAtClear = harness.Peer.Clears[0].MediaIndex;
        await TestAudio.WaitUntilAsync(() => harness.Peer.MediaCount >= mediaAtClear + 7);
        output.WriteLine($"Digit frames sent {clock.Elapsed.TotalMilliseconds:F1} ms after the clear.");

        short[] received = harness.Peer.ReceivedAudio();
        List<DtmfEvent> digits = Detect(received[(mediaAtClear * FrameSamples)..]);
        DtmfEvent digit = Assert.Single(digits);
        Assert.Equal(DtmfDigit.Five, digit.Digit);
        AssertDigit(digit, 0, 100, "digit after the clear");
        Assert.Equal(mediaAtClear + 7, harness.Peer.MediaCount);
    }

    [Fact]
    public async Task SendDtmf_FrameLongerThanTheGap_SendsTheWholeTone()
    {
        // 60 ms frames (480 samples): a 65 ms tone and the 50 ms gap end 40 samples into a second
        // frame, which is padded with silence and sent rather than left waiting for more audio.
        var options = new CarrierCallOptions { FrameDuration = TimeSpan.FromMilliseconds(60) };
        await using CallHarness harness = await CallHarness.StartAsync(options);

        await harness.Call.Dtmf.SendAsync("7", TimeSpan.FromMilliseconds(65)).AsTask().WaitAsync(Timeout);

        await TestAudio.WaitUntilAsync(() => harness.Peer.MediaCount == 2);
        short[] received = harness.Peer.ReceivedAudio();
        Assert.Equal(960, received.Length);
        Assert.True(MaxAbs(received.AsSpan(480, 40)) > 1000, "The tone's tail was not sent.");
        Assert.True(MaxAbs(received.AsSpan(530, 430)) <= 8, "The padding is not silent.");
        DtmfEvent digit = Assert.Single(Detect(received));
        Assert.Equal(DtmfDigit.Seven, digit.Digit);
        AssertDigit(digit, 0, 65, "digit");
    }

    [Fact]
    public async Task SendDtmf_WaitsOnBackpressure_AndKeepsEveryDigit()
    {
        // A 200 ms queue holds less than two digits: the rest wait for the pacer.
        var options = new CarrierCallOptions { MaxQueuedDuration = TimeSpan.FromMilliseconds(200) };
        await using CallHarness harness = await CallHarness.StartAsync(options);
        var clock = Stopwatch.StartNew();

        await harness.Call.Dtmf.SendAsync("0123456789*#ABCD").AsTask().WaitAsync(Timeout);

        // 16 x 150 ms = 2.4 s of audio; the call returns once the last digit is queued, about 300 ms
        // (queue plus lead) before it has been sent.
        output.WriteLine($"Queued after {clock.Elapsed.TotalMilliseconds:F0} ms.");
        Assert.InRange(clock.Elapsed, TimeSpan.FromMilliseconds(1800), TimeSpan.FromMilliseconds(2600));
        await TestAudio.WaitUntilAsync(() => harness.Peer.MediaCount == 120);
        List<DtmfEvent> digits = Detect(harness.Peer.ReceivedAudio());
        Assert.Equal("0123456789*#ABCD", Keys(digits));
        for (int i = 0; i < digits.Count; i++)
        {
            AssertDigit(digits[i], i * 150, 100, $"digit {i}");
        }
    }

    [Fact]
    public async Task SendDtmf_Canceled_StopsAfterTheCurrentDigit_WithoutCuttingIt()
    {
        var options = new CarrierCallOptions { MaxQueuedDuration = TimeSpan.FromMilliseconds(200) };
        await using CallHarness harness = await CallHarness.StartAsync(options);
        using var cancel = new CancellationTokenSource();

        Task send = harness.Call.Dtmf.SendAsync("12345", TimeSpan.FromMilliseconds(500), cancel.Token).AsTask();
        await TestAudio.WaitUntilAsync(() => harness.Peer.MediaCount >= 5);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => send.WaitAsync(Timeout));

        // Let everything queued go out, then check nothing more follows.
        int sent = -1;
        while (sent != harness.Peer.MediaCount)
        {
            sent = harness.Peer.MediaCount;
            await Task.Delay(400);
        }

        List<DtmfEvent> digits = Detect(harness.Peer.ReceivedAudio());
        Log(digits);
        string keys = Keys(digits);
        Assert.InRange(keys.Length, 1, 4);
        Assert.StartsWith(keys, "12345", StringComparison.Ordinal);
        for (int i = 0; i < digits.Count; i++)
        {
            AssertDigit(digits[i], i * 550, 500, $"digit {i}");
        }

        // Each queued digit is whole: tone and gap, 550 ms, 27.5 frames.
        Assert.Equal((keys.Length * 4400) / FrameSamples, harness.Peer.MediaCount);

        // The call still sends digits afterwards.
        await harness.Call.Dtmf.SendAsync("9").AsTask().WaitAsync(Timeout);
    }

    [Fact]
    public async Task SendDtmf_CanceledBeforeTheFirstDigit_SendsNothing()
    {
        await using CallHarness harness = await CallHarness.StartAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => harness.Call.Dtmf.SendAsync("1", null, new CancellationToken(true)).AsTask());

        await Task.Delay(100);
        Assert.Equal(0, harness.Peer.MediaCount);
    }

    [Fact]
    public async Task SendDtmf_CallEndsMidway_FailsWithInvalidState_Promptly()
    {
        var options = new CarrierCallOptions { MaxQueuedDuration = TimeSpan.FromMilliseconds(200) };
        await using CallHarness harness = await CallHarness.StartAsync(options);

        Task send = harness.Call.Dtmf.SendAsync("1234567890", TimeSpan.FromSeconds(1)).AsTask();
        await TestAudio.WaitUntilAsync(() => harness.Peer.MediaCount >= 5);
        var clock = Stopwatch.StartNew();
        await harness.Call.HangUpAsync();

        CallException error = await Assert.ThrowsAsync<CallException>(() => send.WaitAsync(Timeout));
        output.WriteLine($"The send ended {clock.Elapsed.TotalMilliseconds:F1} ms after the hang-up.");
        Assert.Equal(CallFailure.InvalidState, error.Reason);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(1));
        await Assert.ThrowsAsync<CallException>(() => harness.Call.Dtmf.SendAsync("1").AsTask());
    }

    [Fact]
    public async Task SendDtmf_ConcurrentSenders_DoNotInterleave()
    {
        await using CallHarness harness = await CallHarness.StartAsync();

        Task first = harness.Call.Dtmf.SendAsync("123").AsTask();
        Task second = harness.Call.Dtmf.SendAsync("ABC").AsTask();
        await Task.WhenAll(first, second).WaitAsync(Timeout);

        await TestAudio.WaitUntilAsync(() => harness.Peer.MediaCount == 45);
        string keys = Keys(Detect(harness.Peer.ReceivedAudio()));
        Assert.Contains(keys, new[] { "123ABC", "ABC123" });
    }

    [Fact]
    public async Task InBandDetection_IsOffByDefault()
    {
        await using CallHarness harness = await CallHarness.StartAsync();
        List<DtmfEvent> received = Read(harness.Call, out CancellationTokenSource reading);

        await SendInboundAsync(harness, Inbound(), _ => { });
        await Task.Delay(400);

        lock (received)
        {
            Assert.Empty(received);
        }

        reading.Cancel();
    }

    [Fact]
    public async Task InBandDetection_DeliversInBandDigits_WithDurations()
    {
        await using CallHarness harness = await CallHarness.StartAsync(new CarrierCallOptions { Audio = new CallAudioOptions { DetectInBandDtmf = true } });
        List<DtmfEvent> received = Read(harness.Call, out CancellationTokenSource reading);

        await SendInboundAsync(harness, Inbound(), _ => { });
        await TestAudio.WaitUntilAsync(() => { lock (received) { return received.Count == 2; } });

        lock (received)
        {
            Log(received);
            Assert.Equal("45", Keys(received));
            Assert.All(received, digit => Assert.Equal(DtmfSource.InBand, digit.Source));
            Assert.All(received, digit => AssertNear(100, digit.Duration!.Value.TotalMilliseconds, 25, "duration"));
            AssertNear(400, (received[1].StartedAt - received[0].StartedAt).TotalMilliseconds, 40, "spacing");
        }

        // The audio still reaches the call, every frame of it.
        await TestAudio.WaitUntilAsync(() => harness.Inbound.SampleCount == 60 * FrameSamples);
        reading.Cancel();
    }

    [Fact]
    public async Task InBandDetection_IsSuppressed_WhenTheCarrierSendsTheSameDigit()
    {
        await using CallHarness harness = await CallHarness.StartAsync(new CarrierCallOptions { Audio = new CallAudioOptions { DetectInBandDtmf = true } });
        List<DtmfEvent> received = Read(harness.Call, out CancellationTokenSource reading);

        // The carrier reports '4' as its tone ends and '5' as its tone starts.
        await SendInboundAsync(harness, Inbound(), frame =>
        {
            if (frame == 15)
            {
                harness.Peer.SendDtmf('4');
            }
            else if (frame == 30)
            {
                harness.Peer.SendDtmf('5');
            }
        });
        await Task.Delay(500);

        lock (received)
        {
            Log(received);
            Assert.Equal("45", Keys(received));
            Assert.All(received, digit => Assert.Equal(DtmfSource.Carrier, digit.Source));
        }

        reading.Cancel();
    }

    [Fact]
    public async Task InBandDetection_DigitStillHeld_IsDeliveredBeforeTheCallEnds()
    {
        await using CallHarness harness = await CallHarness.StartAsync(new CarrierCallOptions { Audio = new CallAudioOptions { DetectInBandDtmf = true } });
        var received = new List<DtmfEvent>();
        Task reader = Task.Run(async () =>
        {
            await foreach (DtmfEvent dtmf in harness.Call.Dtmf.ReadAsync())
            {
                received.Add(dtmf);
            }
        });
        await Task.Delay(50);

        // The tone runs to the end of the media: the detector holds it in progress and the
        // deduplicator has not released it when the call hangs up.
        short[] audio = new short[20 * FrameSamples];
        Tone(DtmfDigit.Six, 160).CopyTo(audio, 12 * FrameSamples);
        await SendInboundAsync(harness, audio, _ => { });
        await TestAudio.WaitUntilAsync(() => harness.Inbound.Frames == 20);
        await harness.Call.HangUpAsync();
        await reader.WaitAsync(Timeout);

        DtmfEvent digit = Assert.Single(received);
        Assert.Equal(DtmfDigit.Six, digit.Digit);
        Assert.Equal(DtmfSource.InBand, digit.Source);
    }

    /// <summary>200 ms of silence, '4' for 100 ms, 300 ms of silence, '5' for 100 ms, 500 ms of silence: 60 frames.</summary>
    private static short[] Inbound()
    {
        short[] audio = new short[60 * FrameSamples];
        Tone(DtmfDigit.Four, 100).CopyTo(audio, 10 * FrameSamples);
        Tone(DtmfDigit.Five, 100).CopyTo(audio, 30 * FrameSamples);
        return audio;
    }

    private static short[] Tone(DtmfDigit digit, int milliseconds)
    {
        var generator = new DtmfToneGenerator(Rate, options: new DtmfToneOptions { Gap = TimeSpan.Zero });
        generator.Enqueue(digit, TimeSpan.FromMilliseconds(milliseconds));
        short[] tone = new short[milliseconds * Rate / 1000];
        Assert.Equal(tone.Length, generator.Render(tone));
        return tone;
    }

    /// <summary>Sends 20 ms frames paced 20 ms apart, calling <paramref name="beforeFrame"/> before each.</summary>
    private static async Task SendInboundAsync(CallHarness harness, short[] audio, Action<int> beforeFrame)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
        for (int i = 0; i < audio.Length / FrameSamples; i++)
        {
            await timer.WaitForNextTickAsync();
            beforeFrame(i);
            harness.Peer.SendMedia(audio.AsSpan(i * FrameSamples, FrameSamples), i * 20L, i + 1);
        }
    }

    private static List<DtmfEvent> Read(Call call, out CancellationTokenSource reading)
    {
        var received = new List<DtmfEvent>();
        var cancel = new CancellationTokenSource();
        reading = cancel;
        _ = Task.Run(async () =>
        {
            try
            {
                await foreach (DtmfEvent dtmf in call.Dtmf.ReadAsync(cancel.Token))
                {
                    lock (received)
                    {
                        received.Add(dtmf);
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
        });

        // Let the reader subscribe before digits can arrive.
        Thread.Sleep(50);
        return received;
    }

    private static List<DtmfEvent> Detect(short[] audio)
    {
        var digits = new List<DtmfEvent>();
        var detector = new DtmfToneDetector(Rate);
        detector.Process(audio, Epoch, digits.Add);
        detector.Flush(digits.Add);
        return digits;
    }

    private static string Keys(IEnumerable<DtmfEvent> digits) => string.Concat(digits.Select(digit => DtmfDigits.ToChar(digit.Digit)));

    private static double Ms(DtmfEvent digit) => (digit.StartedAt - Epoch).TotalMilliseconds;

    private static int MaxAbs(ReadOnlySpan<short> samples)
    {
        int max = 0;
        foreach (short sample in samples)
        {
            max = Math.Max(max, Math.Abs((int)sample));
        }

        return max;
    }

    /// <summary>
    /// Checks a digit the detector measured: it works in 10 ms blocks and leaves out the blocks the
    /// tone covers only partly or on a ramp, so a start reads up to 20 ms late and a duration up to
    /// 20 ms short (one 20 ms frame either way).
    /// </summary>
    private static void AssertDigit(DtmfEvent digit, double startMs, double durationMs, string what)
    {
        double start = Ms(digit);
        double duration = digit.Duration!.Value.TotalMilliseconds;
        Assert.True(start >= startMs && start <= startMs + 20, $"{what}: starts at {start:F1} ms, expected {startMs} to {startMs + 20} ms.");
        Assert.True(duration >= durationMs - 20 && duration <= durationMs, $"{what}: lasts {duration:F1} ms, expected {durationMs - 20} to {durationMs} ms.");
    }

    private static void AssertNear(double expected, double actual, double tolerance, string what) =>
        Assert.True(Math.Abs(actual - expected) <= tolerance, $"{what}: {actual:F1}, expected {expected:F1} +- {tolerance}.");

    private void Log(IEnumerable<DtmfEvent> digits)
    {
        foreach (DtmfEvent digit in digits)
        {
            output.WriteLine($"{DtmfDigits.ToChar(digit.Digit)} {digit.Source} at {digit.StartedAt:HH:mm:ss.fff} for {digit.Duration?.TotalMilliseconds:F0} ms");
        }
    }
}

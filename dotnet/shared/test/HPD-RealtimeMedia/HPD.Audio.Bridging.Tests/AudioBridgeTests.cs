#nullable enable

using System.Diagnostics;
using HPD.Calls;
using HPD.Audio.Primitives;
using Xunit.Abstractions;

namespace HPD.Audio.Bridging.Tests;

public sealed class AudioBridgeTests(ITestOutputHelper log)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    private const double Amplitude = 0.5 * 32767;

    [Fact]
    public async Task Tone_48kStereoTo8kMono_KeepsItsLevelWithin1dB()
    {
        var browser = new FakeCall("browser", Formats.Pcm(48000, 2));
        var phone = new FakeCall("phone", Formats.Pcm(8000, 1));
        await using AudioBridge bridge = await StartConnectedAsync(browser, phone);

        const int frames = 50;
        FeedTone(browser, frames, 1000);
        await WaitUntilAsync(() => bridge.Statistics.FirstToSecondFrames == frames);

        short[] output = phone.Sent.Samples();
        Assert.All(phone.Sent.FrameFormats, format => Assert.Equal(Formats.Pcm(8000, 1), format));
        Assert.InRange(output.Length, 8000 - 160, 8000);
        double level = LevelDb(output, channels: 1, channel: 0, skip: 160);
        log.WriteLine($"48 kHz stereo -> 8 kHz mono: {level - ExpectedDb:+0.000;-0.000} dB, {output.Length} samples");
        Assert.InRange(level, ExpectedDb - 1, ExpectedDb + 1);
    }

    [Fact]
    public async Task Tone_8kMonoTo48kStereo_KeepsItsLevelWithin1dBOnBothChannels()
    {
        var browser = new FakeCall("browser", Formats.Pcm(48000, 2));
        var phone = new FakeCall("phone", Formats.Pcm(8000, 1));
        await using AudioBridge bridge = await StartConnectedAsync(browser, phone);

        const int frames = 50;
        FeedTone(phone, frames, 1000);
        await WaitUntilAsync(() => bridge.Statistics.SecondToFirstFrames == frames);

        short[] output = browser.Sent.Samples();
        Assert.All(browser.Sent.FrameFormats, format => Assert.Equal(Formats.Pcm(48000, 2), format));
        Assert.InRange(output.Length, 2 * (48000 - 960), 2 * 48000);
        for (int i = 0; i < output.Length; i += 2)
        {
            Assert.Equal(output[i], output[i + 1]);
        }

        double left = LevelDb(output, channels: 2, channel: 0, skip: 960);
        double right = LevelDb(output, channels: 2, channel: 1, skip: 960);
        log.WriteLine($"8 kHz mono -> 48 kHz stereo: L {left - ExpectedDb:+0.000;-0.000} dB, R {right - ExpectedDb:+0.000;-0.000} dB, {output.Length / 2} samples per channel");
        Assert.InRange(left, ExpectedDb - 1, ExpectedDb + 1);
        Assert.InRange(right, ExpectedDb - 1, ExpectedDb + 1);
    }

    [Fact]
    public async Task Output_IsRegroupedInto20msFrames()
    {
        var browser = new FakeCall("browser", Formats.Pcm(48000, 2));
        var phone = new FakeCall("phone", Formats.Pcm(8000, 1));
        await using AudioBridge bridge = await StartConnectedAsync(browser, phone);

        FeedTone(browser, 10, 1000);
        FeedTone(phone, 10, 1000);
        await WaitUntilAsync(() => bridge.Statistics is { FirstToSecondFrames: 10, SecondToFirstFrames: 10 });

        Assert.Equal(0, phone.Sent.Samples().Length % 160);
        Assert.Equal(0, browser.Sent.Samples().Length % (960 * 2));
    }

    [Fact]
    public async Task Mixing_StereoToMonoAveragesTheChannels_AtTheSameRate()
    {
        var stereo = new FakeCall("stereo", Formats.Pcm(16000, 2));
        var mono = new FakeCall("mono", Formats.Pcm(16000, 1));
        await using AudioBridge bridge = await StartConnectedAsync(stereo, mono);

        short[] frame = new short[320 * 2];
        for (int i = 0; i < 320; i++)
        {
            frame[2 * i] = (short)(i * 50);
            frame[(2 * i) + 1] = (short)(-i * 10);
        }

        stereo.Receive(frame, 320);
        await WaitUntilAsync(() => bridge.Statistics.FirstToSecondFrames == 1);

        short[] output = mono.Sent.Samples();
        Assert.Equal(320, output.Length);
        for (int i = 0; i < 320; i++)
        {
            Assert.Equal((short)((i * 50 + (-i * 10)) >> 1), output[i]);
        }
    }

    [Fact]
    public async Task Mixing_MonoToStereoDuplicatesTheChannel_AtTheSameRate()
    {
        var stereo = new FakeCall("stereo", Formats.Pcm(16000, 2));
        var mono = new FakeCall("mono", Formats.Pcm(16000, 1));
        await using AudioBridge bridge = await StartConnectedAsync(stereo, mono);

        short[] frame = Enumerable.Range(0, 320).Select(i => (short)(i * 97 - 15000)).ToArray();
        mono.Receive(frame, 320);
        await WaitUntilAsync(() => bridge.Statistics.SecondToFirstFrames == 1);

        short[] output = stereo.Sent.Samples();
        Assert.Equal(640, output.Length);
        for (int i = 0; i < 320; i++)
        {
            Assert.Equal(frame[i], output[2 * i]);
            Assert.Equal(frame[i], output[(2 * i) + 1]);
        }
    }

    [Fact]
    public async Task SameFormat_PassesSamplesThroughUnchanged()
    {
        var a = new FakeCall("a", Formats.Pcm(8000, 1));
        var b = new FakeCall("b", Formats.Pcm(8000, 1));
        await using AudioBridge bridge = await StartConnectedAsync(a, b);

        short[] frame = Enumerable.Range(0, 160).Select(i => (short)(i * 200 - 16000)).ToArray();
        a.Receive(frame, 160);
        await WaitUntilAsync(() => bridge.Statistics.FirstToSecondFrames == 1);

        Assert.Equal(frame, b.Sent.Samples());
    }

    [Fact]
    public async Task LatencyGuard_DropsWhileTheTargetQueueExceedsTheLimit()
    {
        var browser = new FakeCall("browser", Formats.Pcm(48000, 2));
        var phone = new FakeCall("phone", Formats.Pcm(8000, 1));
        phone.Sent.QueuedDuration = TimeSpan.FromMilliseconds(250);
        await using AudioBridge bridge = await StartConnectedAsync(browser, phone);

        FeedTone(browser, 10, 1000);
        await WaitUntilAsync(() => bridge.Statistics.DroppedForLatency == 10);
        Assert.Equal(0, bridge.Statistics.FirstToSecondFrames);
        Assert.Equal(0, phone.Sent.Frames);

        // A carrier leg's steady queue: its 100 ms playout lead plus a frame in flight.
        phone.Sent.QueuedDuration = TimeSpan.FromMilliseconds(120);
        FeedTone(browser, 10, 1000);
        await WaitUntilAsync(() => bridge.Statistics.FirstToSecondFrames == 10);
        Assert.Equal(10, bridge.Statistics.DroppedForLatency);
        Assert.True(phone.Sent.Frames > 0);
    }

    [Fact]
    public async Task LatencyGuard_UsesMaxQueuedLatency()
    {
        var a = new FakeCall("a", Formats.Pcm(8000, 1));
        var b = new FakeCall("b", Formats.Pcm(8000, 1));
        b.Sent.QueuedDuration = TimeSpan.FromMilliseconds(100);
        await using AudioBridge bridge = await StartConnectedAsync(a, b, new AudioBridgeOptions { MaxQueuedLatency = TimeSpan.FromMilliseconds(60) });

        FeedTone(a, 5, 1000);
        await WaitUntilAsync(() => bridge.Statistics.DroppedForLatency == 5, () => $"{bridge.Statistics} sent {b.Sent.Frames} a {a.State} b {b.State} completion {bridge.Completion.Status} {bridge.Completion.Exception}");
        Assert.Equal(0, b.Sent.Frames);
    }

    [Fact]
    public async Task Start_ClearsBothOutboundQueues()
    {
        var a = new FakeCall("a", Formats.Pcm(8000, 1));
        var b = new FakeCall("b", Formats.Pcm(48000, 2));
        await using AudioBridge bridge = await StartConnectedAsync(a, b);

        await WaitUntilAsync(() => a.Sent.Clears == 1 && b.Sent.Clears == 1);
    }

    [Fact]
    public async Task Dtmf_IsForwardedWhenTheOtherLegCanSend()
    {
        var a = new FakeCall("a", Formats.Pcm(8000, 1));
        var b = new FakeCall("b", Formats.Pcm(8000, 1), canSendDtmf: true);
        var callbacks = new List<DtmfEvent>();
        await using AudioBridge bridge = await StartConnectedAsync(a, b, new AudioBridgeOptions { DtmfReceived = (_, e) => callbacks.Add(e) });

        a.ReceiveDtmf(DtmfDigit.Five, TimeSpan.FromMilliseconds(160));
        a.ReceiveDtmf(DtmfDigit.Pound, TimeSpan.FromMilliseconds(10));
        a.ReceiveDtmf(DtmfDigit.Star);
        await WaitUntilAsync(() => bridge.Statistics.DtmfForwarded == 3);

        Assert.Equal(
            [("5", (TimeSpan?)TimeSpan.FromMilliseconds(160)), ("#", TimeSpan.FromMilliseconds(40)), ("*", TimeSpan.FromMilliseconds(100))],
            b.SentDtmf);
        Assert.Empty(callbacks);
        Assert.Equal(0, bridge.Statistics.DtmfNotForwarded);
    }

    [Fact]
    public async Task Dtmf_GoesToTheCallbackWhenTheOtherLegCannotSend()
    {
        var phone = new FakeCall("phone", Formats.Pcm(8000, 1), canSendDtmf: true);
        var browser = new FakeCall("browser", Formats.Pcm(48000, 2), canSendDtmf: false);
        var callbacks = new List<(Call Call, DtmfDigit Digit)>();
        await using AudioBridge bridge = await StartConnectedAsync(phone, browser, new AudioBridgeOptions
        {
            DtmfReceived = (call, e) => { lock (callbacks) { callbacks.Add((call, e.Digit)); } }
        });

        phone.ReceiveDtmf(DtmfDigit.One);
        phone.ReceiveDtmf(DtmfDigit.Two);

        // The bridge counts each digit, then calls back: wait for the callbacks.
        await WaitUntilAsync(() => { lock (callbacks) { return callbacks.Count == 2; } });

        lock (callbacks)
        {
            Assert.Equal([((Call)phone, DtmfDigit.One), (phone, DtmfDigit.Two)], callbacks);
        }

        Assert.Equal(2, bridge.Statistics.DtmfNotForwarded);
        Assert.Empty(browser.SentDtmf);
        Assert.Equal(0, bridge.Statistics.DtmfForwarded);

        // The other direction forwards, because the phone leg can send.
        browser.ReceiveDtmf(DtmfDigit.Nine);
        await WaitUntilAsync(() => bridge.Statistics.DtmfForwarded == 1);
        Assert.Equal("9", Assert.Single(phone.SentDtmf).Digits);
    }

    [Fact]
    public async Task Dtmf_Drop_NeverForwards()
    {
        var a = new FakeCall("a", Formats.Pcm(8000, 1));
        var b = new FakeCall("b", Formats.Pcm(8000, 1), canSendDtmf: true);
        int callbacks = 0;
        await using AudioBridge bridge = await StartConnectedAsync(a, b, new AudioBridgeOptions
        {
            Dtmf = AudioBridgeDtmf.Drop,
            DtmfReceived = (_, _) => Interlocked.Increment(ref callbacks)
        });

        a.ReceiveDtmf(DtmfDigit.Three);

        // The bridge counts the digit, then calls back: wait for the callback.
        await WaitUntilAsync(() => Volatile.Read(ref callbacks) == 1);

        Assert.Empty(b.SentDtmf);
        Assert.Equal(1, bridge.Statistics.DtmfNotForwarded);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EitherLegEnding_HangsUpTheOther(bool firstEnds)
    {
        var a = new FakeCall("a", Formats.Pcm(8000, 1));
        var b = new FakeCall("b", Formats.Pcm(48000, 2));
        AudioBridge bridge = await StartConnectedAsync(a, b);
        FakeCall ending = firstEnds ? a : b;
        FakeCall other = firstEnds ? b : a;

        await ending.HangUpAsync(CallEnd.RemoteHungUp);
        await bridge.Completion.WaitAsync(Timeout);

        Assert.Same(ending, bridge.EndedBy);
        Assert.Equal(CallEnd.RemoteHungUp, ending.End);
        Assert.Equal(CallEnd.HungUp, other.End);
        await other.WaitForEndAsync().WaitAsync(Timeout);
        Assert.Equal(CallState.Closed, other.State);
    }

    [Fact]
    public async Task LegFailing_AfterConnect_HangsUpTheOther()
    {
        var a = new FakeCall("a", Formats.Pcm(8000, 1));
        var b = new FakeCall("b", Formats.Pcm(8000, 1));
        AudioBridge bridge = await StartConnectedAsync(a, b);

        a.FailToConnect();
        await bridge.Completion.WaitAsync(Timeout);

        Assert.Same(a, bridge.EndedBy);
        Assert.Equal(CallEnd.HungUp, b.End);
    }

    [Fact]
    public async Task HangUpTogetherFalse_LeavesTheOtherLegRunning()
    {
        var a = new FakeCall("a", Formats.Pcm(8000, 1));
        var b = new FakeCall("b", Formats.Pcm(8000, 1));
        AudioBridge bridge = await StartConnectedAsync(a, b, new AudioBridgeOptions { HangUpTogether = false });

        await a.HangUpAsync(CallEnd.RemoteHungUp);
        await bridge.Completion.WaitAsync(Timeout);

        Assert.Same(a, bridge.EndedBy);
        Assert.Null(b.End);
        Assert.Equal(CallState.Connected, b.State);
        await b.HangUpAsync();
    }

    [Fact]
    public async Task StopAsync_HangsUpNobody_AndLeavesTheLegsUsable()
    {
        var a = new FakeCall("a", Formats.Pcm(8000, 1));
        var b = new FakeCall("b", Formats.Pcm(48000, 2));
        AudioBridge bridge = await StartConnectedAsync(a, b);
        FeedTone(a, 2, 1000);
        await WaitUntilAsync(() => bridge.Statistics.FirstToSecondFrames == 2);

        await bridge.StopAsync().AsTask().WaitAsync(Timeout);

        Assert.True(bridge.Completion.IsCompletedSuccessfully);
        Assert.Null(bridge.EndedBy);
        Assert.Null(a.End);
        Assert.Null(b.End);
        Assert.Equal(CallState.Connected, a.State);
        Assert.Equal(CallState.Connected, b.State);

        // No longer bridged: a's audio stays in a's InboundAudio for the caller.
        a.Receive(new short[160], 160);
        Assert.True(a.Audio.Inbound!.TryRead(out AudioFrame frame));
        Assert.Equal(160, frame.SamplesPerChannel);
        Assert.Equal(2, bridge.Statistics.FirstToSecondFrames);

        // The legs still work and a second bridge can take over.
        await using AudioBridge again = AudioBridge.Start(a, b);
        a.Receive(new short[160], 160);
        await WaitUntilAsync(() => again.Statistics.FirstToSecondFrames == 1);
        await a.HangUpAsync();
        await b.HangUpAsync();
    }

    [Fact]
    public async Task DisposeAsync_StopsWithoutHangingUp()
    {
        var a = new FakeCall("a", Formats.Pcm(8000, 1));
        var b = new FakeCall("b", Formats.Pcm(8000, 1));
        AudioBridge bridge = await StartConnectedAsync(a, b);

        await bridge.DisposeAsync();

        Assert.Null(a.End);
        Assert.Null(b.End);
        Assert.True(bridge.Completion.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task RunAsync_WaitsForBothLegsToConnect_ThenReturnsWhenOneEnds()
    {
        var a = new FakeCall("a", Formats.Pcm(8000, 1));
        var b = new FakeCall("b", Formats.Pcm(48000, 2));
        Task run = AudioBridge.RunAsync(a, b);

        a.Connect();
        await Task.Delay(100);
        Assert.False(run.IsCompleted);
        Assert.Equal(0, a.Sent.Clears);

        b.Connect();
        await WaitUntilAsync(() => a.Sent.Clears == 1 && b.Sent.Clears == 1);
        FeedTone(a, 3, 1000);
        await WaitUntilAsync(() => b.Sent.Frames > 0);
        Assert.False(run.IsCompleted);

        await b.HangUpAsync(CallEnd.RemoteHungUp);
        await run.WaitAsync(Timeout);
        Assert.Equal(CallEnd.HungUp, a.End);
    }

    [Fact]
    public async Task ConnectFailure_EndsTheBridge_AndHangsUpTheOther()
    {
        var a = new FakeCall("a", Formats.Pcm(8000, 1));
        var b = new FakeCall("b", Formats.Pcm(8000, 1));
        AudioBridge bridge = AudioBridge.Start(a, b);

        b.Connect();
        a.FailToConnect();
        await bridge.Completion.WaitAsync(Timeout);

        Assert.Same(a, bridge.EndedBy);
        Assert.Equal(CallEnd.Failed, a.End);
        Assert.Equal(CallEnd.HungUp, b.End);
    }

    [Fact]
    public async Task RunAsync_Canceled_StopsWithoutHangingUp_AndThrows()
    {
        var a = new FakeCall("a", Formats.Pcm(8000, 1));
        var b = new FakeCall("b", Formats.Pcm(8000, 1));
        a.Connect();
        b.Connect();
        using var cancel = new CancellationTokenSource();
        Task run = AudioBridge.RunAsync(a, b, cancellationToken: cancel.Token);
        await WaitUntilAsync(() => a.Sent.Clears == 1);

        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(Timeout));
        Assert.Null(a.End);
        Assert.Null(b.End);
        await a.HangUpAsync();
        await b.HangUpAsync();
    }

    [Fact]
    public async Task RunAsync_CanceledAfterALegEnded_EndsAsForThatLeg()
    {
        // A host cancels a handler's token when its call ends; the bridge must still hang up the other leg.
        var a = new FakeCall("a", Formats.Pcm(8000, 1));
        var b = new FakeCall("b", Formats.Pcm(8000, 1));
        a.Connect();
        b.Connect();
        using var cancel = new CancellationTokenSource();
        Task run = AudioBridge.RunAsync(a, b, cancellationToken: cancel.Token);
        await WaitUntilAsync(() => a.Sent.Clears == 1);

        ValueTask hangingUp = a.HangUpAsync(CallEnd.RemoteHungUp);
        await cancel.CancelAsync();
        await hangingUp;

        await run.WaitAsync(Timeout);
        Assert.Equal(CallEnd.HungUp, b.End);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task ALegThatStopsSendingOrReceiving_IsWaitedFor_AndTheBridgeGoesOn(bool canReceive, bool canSend)
    {
        var browser = new FakeCall("browser", Formats.Pcm(8000, 1));
        var phone = new FakeCall("phone", Formats.Pcm(8000, 1));
        await using AudioBridge bridge = await StartConnectedAsync(browser, phone);
        FeedTone(browser, 5, 1000);
        FeedTone(phone, 5, 1000);
        await WaitUntilAsync(() => browser.Sent.Frames == 5 && phone.Sent.Frames == 5);

        browser.SetDirections(canReceive, canSend);
        FeedTone(browser, 5, 1000);
        FeedTone(phone, 5, 1000);
        // The direction that still works goes on; the other one carries nothing.
        await WaitUntilAsync(() => bridge.Statistics.SecondToFirstFrames == 10 && bridge.Statistics.FirstToSecondFrames == (canReceive ? 10 : 5));
        Assert.False(bridge.Completion.IsCompleted);
        Assert.Equal(canSend ? 10 : 5, browser.Sent.Frames);
        Assert.Equal(canReceive ? 10 : 5, phone.Sent.Frames);

        browser.SetDirections(canReceive: true, canSend: true);
        FeedTone(browser, 5, 1000);
        FeedTone(phone, 5, 1000);
        await WaitUntilAsync(() => browser.Sent.Frames == (canSend ? 15 : 10) && phone.Sent.Frames == (canReceive ? 15 : 10));
        Assert.False(bridge.Completion.IsCompleted);
        Assert.Null(browser.End);
    }

    [Fact]
    public async Task Preconditions_ThrowArgumentException()
    {
        var a = new FakeCall("a", Formats.Pcm(8000, 1));
        var b = new FakeCall("b", Formats.Pcm(8000, 1));

        Assert.Throws<ArgumentNullException>(() => AudioBridge.Start(null!, b));
        Assert.Throws<ArgumentNullException>(() => AudioBridge.Start(a, null!));
        Assert.Throws<ArgumentException>(() => AudioBridge.Start(a, a));

        var noInbound = new FakeCall("sink", Formats.Pcm(8000, 1), inboundSink: new NullViewSink());
        Assert.Equal("first", Assert.Throws<ArgumentException>(() => AudioBridge.Start(noInbound, b)).ParamName);

        var notReceiving = new FakeCall("send-only", Formats.Pcm(8000, 1), canReceive: false);
        Assert.Equal("second", Assert.Throws<ArgumentException>(() => AudioBridge.Start(a, notReceiving)).ParamName);

        var notSending = new FakeCall("receive-only", Formats.Pcm(8000, 1), canSend: false);
        Assert.Equal("second", Assert.Throws<ArgumentException>(() => AudioBridge.Start(a, notSending)).ParamName);

        var oddRate = new FakeCall("odd", Formats.Pcm(11025, 1));
        Assert.Throws<ArgumentException>(() => AudioBridge.Start(a, oddRate));

        var sixChannels = new FakeCall("surround", Formats.Pcm(48000, 6));
        Assert.Throws<ArgumentException>(() => AudioBridge.Start(a, sixChannels));

        Assert.Throws<ArgumentOutOfRangeException>(() => AudioBridge.Start(a, b, new AudioBridgeOptions { MaxQueuedLatency = TimeSpan.Zero }));
        await Assert.ThrowsAsync<ArgumentException>(() => AudioBridge.RunAsync(a, notSending));
    }

    [Fact]
    public void Options_HaveTheDocumentedDefaults()
    {
        var options = new AudioBridgeOptions();

        Assert.Equal(HPD.Audio.Resampling.AudioResamplerQuality.LowLatency, options.Quality);
        Assert.Equal(TimeSpan.FromMilliseconds(200), options.MaxQueuedLatency);
        Assert.Equal(AudioBridgeDtmf.ForwardWhenSupported, options.Dtmf);
        Assert.Null(options.DtmfReceived);
        Assert.True(options.HangUpTogether);
    }

    private static double ExpectedDb => 20 * Math.Log10(Amplitude / Math.Sqrt(2));

    private static async Task<AudioBridge> StartConnectedAsync(FakeCall first, FakeCall second, AudioBridgeOptions? options = null)
    {
        first.Connect();
        second.Connect();
        AudioBridge bridge = AudioBridge.Start(first, second, options);
        await WaitUntilAsync(() => first.Sent.Clears == 1 && second.Sent.Clears == 1);
        return bridge;
    }

    /// <summary>Feeds 20 ms frames of a sine tone, the same on every channel, continuing the phase across calls.</summary>
    private static void FeedTone(FakeCall call, int frames, double frequency)
    {
        int rate = call.Pcm.SampleRate;
        int channels = call.Pcm.ChannelCount;
        int samples = rate / 50;
        for (int f = 0; f < frames; f++)
        {
            short[] frame = new short[samples * channels];
            for (int i = 0; i < samples; i++)
            {
                long n = call.TonePosition++;
                short value = (short)Math.Round(Amplitude * Math.Sin(2 * Math.PI * frequency * n / rate));
                for (int c = 0; c < channels; c++)
                {
                    frame[(i * channels) + c] = value;
                }
            }

            call.Receive(frame, samples);
        }
    }

    private static double LevelDb(short[] interleaved, int channels, int channel, int skip)
    {
        int count = (interleaved.Length / channels) - (2 * skip);
        double sum = 0;
        for (int i = skip; i < skip + count; i++)
        {
            double sample = interleaved[(i * channels) + channel];
            sum += sample * sample;
        }

        return 20 * Math.Log10(Math.Sqrt(sum / count));
    }

    private static async Task WaitUntilAsync(Func<bool> condition, Func<string>? describe = null)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.Elapsed > Timeout)
            {
                Assert.Fail("The condition did not become true in time. " + describe?.Invoke());
            }

            await Task.Delay(5);
        }
    }
}

#nullable enable

using System.Diagnostics;
using System.Net.WebSockets;
using HPD.Audio.Calls;
using HPD.Audio.Primitives;
using Xunit.Abstractions;

namespace HPD.Audio.Carriers.Twilio.Tests;

/// <summary>
/// Full calls through <see cref="TwilioProtocol"/> and <see cref="TwilioCarrier"/>'s call control,
/// against <see cref="FakeTwilio"/> over a loopback WebSocket and <see cref="FakeTwilioApi"/> for REST.
/// </summary>
public sealed class TwilioCallTests(ITestOutputHelper output)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task Start_DescribesTheCall_FromTwilioStart()
    {
        await using Harness harness = await Harness.StartAsync();

        CarrierCallInfo info = harness.Call.Info;
        Assert.Equal(TwilioTestValues.CallSid, harness.Call.Id);
        Assert.Equal(TwilioTestValues.StreamSid, info.StreamId);
        Assert.Equal(TwilioTestValues.AccountSid, info.AccountId);
        Assert.Equal("+14158675309", info.From);
        Assert.Equal("+18005551212", info.To);
        Assert.Equal(CarrierCallDirection.Inbound, info.Direction);
        Assert.Empty(info.CustomParameters);
        Assert.Equal(AudioCallState.Connected, harness.Call.State);
    }

    [Fact]
    public async Task InboundTone_ArrivesAtLevel()
    {
        await using Harness harness = await Harness.StartAsync();

        for (int i = 0; i < 50; i++)
        {
            harness.Twilio.SendMedia(TestAudio.Tone(160, offset: i * 160), i * 20L, i + 1);
        }

        await TestAudio.WaitUntilAsync(() => harness.Inbound.Frames == 50);
        short[] received = harness.Inbound.Samples();
        double expected = TestAudio.LevelDb(TestAudio.Tone(8000));
        double level = TestAudio.LevelDb(received);
        double snr = TestAudio.SnrDb(received, 1000, 8000);
        output.WriteLine($"Inbound 1 kHz: level {level:F2} dBFS (sent {expected:F2}), SNR {snr:F1} dB.");
        Assert.Equal(50 * 160, received.Length);
        Assert.InRange(level, expected - 0.5, expected + 0.5);
        Assert.True(snr >= 30, $"SNR {snr:F1} dB.");
        Assert.Equal(TimeSpan.Zero, harness.Call.CarrierStatistics.ConcealedAudio);
    }

    [Fact]
    public async Task OutboundTone_ReachesTwilio_As160ByteMuLawFrames_NamingTheStream()
    {
        await using Harness harness = await Harness.StartAsync();
        IAudioSink sink = harness.Call.OutboundAudio!;
        short[] tone = TestAudio.Tone(160 * 50);

        await sink.WriteAsync(TestAudio.Frame(tone));
        await TestAudio.WaitUntilAsync(() => harness.Twilio.MediaCount == 50, TimeSpan.FromSeconds(3));

        short[] received = harness.Twilio.ReceivedAudio();
        double level = TestAudio.LevelDb(received);
        double snr = TestAudio.SnrDb(received, 1000, 8000);
        double spacing = TestAudio.Milliseconds(harness.Twilio.Arrival(49) - harness.Twilio.Arrival(10)) / 39;
        output.WriteLine($"Outbound 1 kHz at Twilio: level {level:F2} dBFS, SNR {snr:F1} dB, mean spacing {spacing:F2} ms.");
        Assert.Equal(50 * 160, received.Length);
        Assert.InRange(level, TestAudio.LevelDb(tone) - 0.5, TestAudio.LevelDb(tone) + 0.5);
        Assert.True(snr >= 30, $"SNR {snr:F1} dB.");
        Assert.InRange(spacing, 18, 22);
        Assert.Equal(0, harness.Twilio.WrongStream);
        Assert.Equal(0, harness.Twilio.UnknownMessages);
    }

    [Fact]
    public async Task Dtmf_EveryKeyArrivesAsCarrierDigits()
    {
        await using Harness harness = await Harness.StartAsync();
        const string keys = "0123456789*#ABCD";
        var received = new List<DtmfEvent>();
        using var reading = new CancellationTokenSource();
        Task reader = Task.Run(async () =>
        {
            await foreach (DtmfEvent dtmf in harness.Call.ReadDtmfAsync(reading.Token))
            {
                lock (received)
                {
                    received.Add(dtmf);
                }
            }
        });
        await Task.Delay(50);

        foreach (char key in keys)
        {
            harness.Twilio.SendDtmf(key);
        }

        await TestAudio.WaitUntilAsync(() => { lock (received) { return received.Count == keys.Length; } });
        Assert.Equal(keys, string.Concat(received.Select(dtmf => DtmfDigits.ToChar(dtmf.Digit))));
        Assert.All(received, dtmf => Assert.Equal(DtmfSource.Carrier, dtmf.Source));
        Assert.False(harness.Call.CanSendDtmf);
        reading.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader);
    }

    [Fact]
    public async Task Clear_ReachesTwilioFirst_AndNoMediaFollows()
    {
        await using Harness harness = await Harness.StartAsync();
        IAudioSink sink = harness.Call.OutboundAudio!;
        AudioFrame frame = TestAudio.Frame(TestAudio.Tone(160));
        for (int i = 0; i < 100; i++)
        {
            Assert.True(sink.TryWrite(frame));
        }

        await Task.Delay(300);
        long before = Stopwatch.GetTimestamp();
        await harness.Call.ClearOutboundAudioAsync();
        await TestAudio.WaitUntilAsync(() => harness.Twilio.Clears.Length == 1);

        (long clearedAt, int mediaAtClear) = harness.Twilio.Clears[0];
        double latency = TestAudio.Milliseconds(clearedAt - before);
        output.WriteLine($"Clear arrived after {latency:F2} ms, after {mediaAtClear} media messages.");
        Assert.True(latency <= 30, $"{latency:F1} ms.");
        await Task.Delay(300);
        Assert.Equal(mediaAtClear, harness.Twilio.MediaCount);
        Assert.Equal(0, harness.Twilio.WrongStream);
    }

    [Fact]
    public async Task Flush_CompletesOnTwilioMarkEcho()
    {
        await using Harness harness = await Harness.StartAsync();
        IAudioSink sink = harness.Call.OutboundAudio!;
        var clock = Stopwatch.StartNew();
        await sink.WriteAsync(TestAudio.Frame(TestAudio.Tone(160 * 25)));

        await sink.FlushAsync().AsTask().WaitAsync(Timeout);

        output.WriteLine($"Flush completed after {clock.Elapsed.TotalMilliseconds:F1} ms; {harness.Twilio.MarksReceived} marks sent, {harness.Twilio.MarksEchoed} echoed.");
        Assert.InRange(clock.Elapsed, TimeSpan.FromMilliseconds(450), TimeSpan.FromMilliseconds(900));
        Assert.True(harness.Twilio.MarksEchoed >= 1);
        Assert.Equal(25, harness.Twilio.MediaCount);
        Assert.True(harness.Call.CarrierStatistics.MarksAcknowledged >= 1);
        Assert.Equal(0, harness.Twilio.WrongStream);
    }

    [Fact]
    public async Task TwilioStop_EndsTheCallAsRemoteHungUp_WithoutRest()
    {
        await using Harness harness = await Harness.StartAsync();

        harness.Twilio.SendStop();
        await harness.Call.WaitForEndAsync().WaitAsync(TimeSpan.FromSeconds(1));

        Assert.Equal(AudioCallEnd.RemoteHungUp, harness.Call.End);
        Assert.Equal(AudioCallState.Closed, harness.Call.State);
        await harness.Twilio.Closed.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(WebSocketCloseStatus.NormalClosure, harness.Twilio.CloseStatus);
        Assert.Equal(0, harness.Api.Count);
    }

    [Fact]
    public async Task SocketAbortedWithoutStop_EndsTheCall_WithOneRestHangUp()
    {
        await using Harness harness = await Harness.StartAsync();

        harness.Twilio.Abort();
        await harness.Call.WaitForEndAsync().WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(AudioCallEnd.RemoteHungUp, harness.Call.End);
        RecordedRequest request = Assert.Single(harness.Api.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal($"https://api.twilio.com/2010-04-01/Accounts/{TwilioTestValues.AccountSid}/Calls/{TwilioTestValues.CallSid}.json", request.Url);
        Assert.Equal([new KeyValuePair<string, string>("Status", "completed")], request.Form);
    }

    [Fact]
    public async Task LocalHangUp_EndsThroughRest_ThenClosesNormally()
    {
        await using Harness harness = await Harness.StartAsync();

        await harness.Call.HangUpAsync();
        await harness.Twilio.Closed.WaitAsync(TimeSpan.FromSeconds(1));

        Assert.Equal(AudioCallEnd.HungUp, harness.Call.End);
        RecordedRequest request = Assert.Single(harness.Api.Requests);
        Assert.True(request.Timestamp < harness.Twilio.CloseTimestamp);
        Assert.Equal(WebSocketCloseStatus.NormalClosure, harness.Twilio.CloseStatus);
        Assert.Equal(0, harness.Twilio.UnknownMessages);
    }

    private sealed class Harness : IAsyncDisposable
    {
        private Harness(CarrierAudioCall call, FakeTwilio twilio, FakeTwilioApi api, TwilioCarrier carrier, CollectingSink inbound)
        {
            Call = call;
            Twilio = twilio;
            Api = api;
            Carrier = carrier;
            Inbound = inbound;
        }

        public CarrierAudioCall Call { get; }

        public FakeTwilio Twilio { get; }

        public FakeTwilioApi Api { get; }

        public TwilioCarrier Carrier { get; }

        public CollectingSink Inbound { get; }

        public static async Task<Harness> StartAsync()
        {
            var api = new FakeTwilioApi();
            var carrier = new TwilioCarrier(TwilioTestValues.Options(api));
            (WebSocket server, WebSocket client) = LoopbackStream.CreateSocketPair();
            var twilio = new FakeTwilio(client);
            twilio.SendConnected();
            twilio.SendStart();
            ICarrierProtocol protocol = carrier.CreateProtocol();
            CarrierCallInfo info = await CarrierAudioCall.ReadStartAsync(server, protocol, Timeout);
            var inbound = new CollectingSink();
            CarrierAudioCall call = CarrierAudioCall.Start(server, protocol, info, new CarrierAudioCallOptions { InboundAudioSink = inbound }, carrier.CallControl);
            return new Harness(call, twilio, api, carrier, inbound);
        }

        public async ValueTask DisposeAsync()
        {
            await Call.DisposeAsync();
            await Twilio.DisposeAsync();
            Carrier.Dispose();
        }
    }
}

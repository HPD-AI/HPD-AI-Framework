#nullable enable

using System.Diagnostics;
using System.Net.WebSockets;
using HPD.Audio.Calls;
using HPD.Audio.Carriers;
using HPD.Audio.Carriers.Tests;
using HPD.Audio.Primitives;
using Xunit.Abstractions;

namespace HPD.Audio.Bridging.Tests;

/// <summary>
/// Bridges with carrier legs: digits from either leg reach a phone as tones in its outbound audio,
/// because a carrier call sends DTMF as tones.
/// </summary>
public sealed class CarrierDtmfBridgeTests(ITestOutputHelper log)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private static readonly DateTimeOffset Epoch = DateTimeOffset.UnixEpoch;

    [Fact]
    public async Task RtpToCarrier_Rfc4733Digits_ReachThePhoneAsTones_WithTheirDurations()
    {
        var rtp = new FakeCall("rtp", Formats.Pcm(8000, 1));
        await using CarrierLeg phone = await CarrierLeg.StartAsync("CA1");
        rtp.Connect();
        await using AudioBridge bridge = AudioBridge.Start(rtp, phone.Call);
        await WaitUntilAsync(() => rtp.Sent.Clears == 1 && phone.Peer.Clears.Length == 1);

        rtp.ReceiveDtmf(DtmfDigit.One, TimeSpan.FromMilliseconds(120));
        rtp.ReceiveDtmf(DtmfDigit.Five, TimeSpan.FromMilliseconds(200));
        rtp.ReceiveDtmf(DtmfDigit.Nine);
        rtp.ReceiveDtmf(DtmfDigit.Pound, TimeSpan.FromMilliseconds(10));
        await WaitUntilAsync(() => bridge.Statistics.DtmfForwarded == 4);

        // Tones of 120, 200, 100 (no duration: the default), and 40 ms (the shortest), each with a 50 ms
        // gap: 5280 samples, 33 whole frames.
        await WaitUntilAsync(() => phone.Peer.MediaCount == 33);
        List<DtmfEvent> digits = Detect(phone.Peer.ReceivedAudio());
        Log(digits);

        Assert.Equal("159#", Keys(digits));
        double[] durations = [120, 200, 100, 40];
        double start = 0;
        for (int i = 0; i < digits.Count; i++)
        {
            AssertDigit(digits[i], start, durations[i]);
            start += durations[i] + 50;
        }

        Assert.Equal(0, bridge.Statistics.DtmfNotForwarded);
    }

    [Fact]
    public async Task PhoneToPhone_CarrierDigits_AreRelayedBothWays_AsTones()
    {
        await using CarrierLeg a = await CarrierLeg.StartAsync("CA1");
        await using CarrierLeg b = await CarrierLeg.StartAsync("CA2");
        await using AudioBridge bridge = AudioBridge.Start(a.Call, b.Call);
        await WaitUntilAsync(() => a.Peer.Clears.Length == 1 && b.Peer.Clears.Length == 1);

        a.Peer.SendDtmf('4');
        a.Peer.SendDtmf('2');
        b.Peer.SendDtmf('*');
        await WaitUntilAsync(() => bridge.Statistics.DtmfForwarded == 3);

        // Carrier digits carry no duration: 100 ms tones with 50 ms gaps.
        await WaitUntilAsync(() => b.Peer.MediaCount == 15 && a.Peer.MediaCount == 7);
        List<DtmfEvent> atB = Detect(b.Peer.ReceivedAudio());
        List<DtmfEvent> atA = Detect(a.Peer.ReceivedAudio());
        Log(atB);
        Log(atA);

        Assert.Equal("42", Keys(atB));
        Assert.Equal("*", Keys(atA));
        AssertDigit(atB[0], 0, 100);
        AssertDigit(atB[1], 150, 100);
        AssertDigit(atA[0], 0, 100);
        Assert.Equal(0, bridge.Statistics.DtmfNotForwarded);
    }

    [Fact]
    public async Task CarrierWithTonesOff_DigitsGoToTheCallback()
    {
        var rtp = new FakeCall("rtp", Formats.Pcm(8000, 1));
        await using CarrierLeg phone = await CarrierLeg.StartAsync("CA1", new CarrierAudioCallOptions { SendDtmfAsTones = false });
        var callbacks = new List<DtmfDigit>();
        rtp.Connect();
        await using AudioBridge bridge = AudioBridge.Start(rtp, phone.Call, new AudioBridgeOptions
        {
            DtmfReceived = (_, dtmf) => { lock (callbacks) { callbacks.Add(dtmf.Digit); } }
        });
        await WaitUntilAsync(() => rtp.Sent.Clears == 1 && phone.Peer.Clears.Length == 1);

        rtp.ReceiveDtmf(DtmfDigit.Three, TimeSpan.FromMilliseconds(100));
        // The bridge counts the digit, then calls back.
        await WaitUntilAsync(() => { lock (callbacks) { return callbacks.Count == 1; } });

        lock (callbacks)
        {
            Assert.Equal([DtmfDigit.Three], callbacks);
        }

        Assert.Equal(1, bridge.Statistics.DtmfNotForwarded);
        Assert.Equal(0, bridge.Statistics.DtmfForwarded);
        Assert.Equal(0, phone.Peer.MediaCount);
    }

    private static List<DtmfEvent> Detect(short[] audio)
    {
        var digits = new List<DtmfEvent>();
        var detector = new DtmfToneDetector(8000);
        detector.Process(audio, Epoch, digits.Add);
        detector.Flush(digits.Add);
        return digits;
    }

    private static string Keys(IEnumerable<DtmfEvent> digits) => string.Concat(digits.Select(digit => DtmfDigits.ToChar(digit.Digit)));

    /// <summary>The detector works in 10 ms blocks and leaves out partly covered ones: a start reads up to 20 ms late, a duration up to 20 ms short.</summary>
    private static void AssertDigit(DtmfEvent digit, double startMs, double durationMs)
    {
        double start = (digit.StartedAt - Epoch).TotalMilliseconds;
        double duration = digit.Duration!.Value.TotalMilliseconds;
        Assert.True(start >= startMs && start <= startMs + 20, $"{DtmfDigits.ToChar(digit.Digit)} starts at {start:F1} ms, expected {startMs} to {startMs + 20}.");
        Assert.True(duration >= durationMs - 20 && duration <= durationMs, $"{DtmfDigits.ToChar(digit.Digit)} lasts {duration:F1} ms, expected {durationMs - 20} to {durationMs}.");
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(watch.Elapsed < Timeout, "The condition did not become true in time.");
            await Task.Delay(5);
        }
    }

    private void Log(IEnumerable<DtmfEvent> digits)
    {
        foreach (DtmfEvent digit in digits)
        {
            log.WriteLine($"{DtmfDigits.ToChar(digit.Digit)} at {(digit.StartedAt - Epoch).TotalMilliseconds:F0} ms for {digit.Duration?.TotalMilliseconds:F0} ms");
        }
    }

    /// <summary>A carrier call on one end of a loopback socket and the fake carrier on the other.</summary>
    private sealed class CarrierLeg : IAsyncDisposable
    {
        private CarrierLeg(CarrierAudioCall call, FakeCarrierPeer peer)
        {
            Call = call;
            Peer = peer;
        }

        public CarrierAudioCall Call { get; }

        public FakeCarrierPeer Peer { get; }

        public static async Task<CarrierLeg> StartAsync(string callId, CarrierAudioCallOptions? options = null)
        {
            (WebSocket server, WebSocket client) = LoopbackStream.CreateSocketPair();
            var peer = new FakeCarrierPeer(client);
            peer.SendConnected();
            peer.SendStart(callId);
            var protocol = new FakeJsonProtocol();
            CarrierCallInfo info = await CarrierAudioCall.ReadStartAsync(server, protocol, TimeSpan.FromSeconds(5));
            CarrierAudioCall call = CarrierAudioCall.Start(server, protocol, info, options ?? new CarrierAudioCallOptions());
            return new CarrierLeg(call, peer);
        }

        public async ValueTask DisposeAsync()
        {
            await Call.DisposeAsync();
            await Peer.DisposeAsync();
        }
    }
}

#nullable enable

namespace HPD.Audio.Carriers.Tests;

/// <summary>A started <see cref="CarrierAudioCall"/> on one end of a loopback socket and a <see cref="FakeCarrierPeer"/> on the other.</summary>
internal sealed class CallHarness : IAsyncDisposable
{
    private CallHarness(CarrierAudioCall call, FakeCarrierPeer peer, CollectingSink inbound, RecordingCallControl control)
    {
        Call = call;
        Peer = peer;
        Inbound = inbound;
        Control = control;
    }

    public CarrierAudioCall Call { get; }

    public FakeCarrierPeer Peer { get; }

    public CollectingSink Inbound { get; }

    public RecordingCallControl Control { get; }

    public static async Task<CallHarness> StartAsync(
        CarrierAudioCallOptions? options = null,
        string encoding = "PCMU",
        double driftPpm = 0,
        bool withControl = true,
        FakeJsonProtocol? protocol = null)
    {
        (System.Net.WebSockets.WebSocket server, System.Net.WebSockets.WebSocket client) = LoopbackStream.CreateSocketPair();
        var peer = new FakeCarrierPeer(client, driftPpm);
        peer.SendConnected();
        peer.SendStart("CA1", encoding);
        protocol ??= new FakeJsonProtocol();
        CarrierCallInfo info = await CarrierAudioCall.ReadStartAsync(server, protocol, TimeSpan.FromSeconds(5));
        var inbound = new CollectingSink();
        var control = new RecordingCallControl();
        options ??= new CarrierAudioCallOptions();
        if (options.InboundAudioSink is null)
        {
            options = options with { InboundAudioSink = inbound };
        }

        CarrierAudioCall call = CarrierAudioCall.Start(server, protocol, info, options, withControl ? control : null);
        return new CallHarness(call, peer, inbound, control);
    }

    /// <summary>Sends <paramref name="frames"/> 20 ms frames of a continuous 1 kHz tone, one per <paramref name="interval"/> (none: all at once).</summary>
    public async Task SendToneAsync(int frames, int firstFrame = 0, TimeSpan? interval = null, long timestampGapMs = 0)
    {
        using PeriodicTimer? timer = interval is { } period ? new PeriodicTimer(period) : null;
        for (int i = firstFrame; i < firstFrame + frames; i++)
        {
            if (timer is not null)
            {
                await timer.WaitForNextTickAsync();
            }

            long timestamp = (i * 20L) + timestampGapMs;
            Peer.SendMedia(TestAudio.Tone(160, offset: (int)(timestamp * 8)), timestamp, i + 1);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await Call.DisposeAsync();
        await Peer.DisposeAsync();
    }
}

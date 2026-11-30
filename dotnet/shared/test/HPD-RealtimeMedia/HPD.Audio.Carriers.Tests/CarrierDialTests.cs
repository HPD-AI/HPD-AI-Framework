#nullable enable

using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using HPD.Audio.Calls;

namespace HPD.Audio.Carriers.Tests;

/// <summary>
/// Calls placed through a carrier (T-S8 design 4.4): admitted before the answer, attached to their stream, ended by the
/// carrier's outcome or the ringing timeout, refused before anything is sent when the host is full, and the registry's
/// edge cases (early outcomes, second streams, streams for unknown calls, disposal).
/// </summary>
[Collection(TimingCollection.Name)]
public sealed class CarrierDialTests
{
    private const string PublicBase = "https://public.example";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    private readonly ConcurrentQueue<AudioCall> handled = new();
    private readonly ConcurrentQueue<AudioCall> ended = new();
    private readonly ConcurrentQueue<CarrierRejection> rejections = new();

    [Fact]
    public async Task Dial_AdmitsAConnectingCall_WithTheDialsIdentity_AndTheStreamConnectsTheSameCall()
    {
        await using AudioCallHost host = Host();
        var carrier = new FakeCarrier();
        await using CarrierCallEndpoint endpoint = Endpoint(host, carrier);

        CarrierAudioCall call = await carrier.DialAsync(parameters: new Dictionary<string, string> { ["lobby"] = "7" });

        Assert.Equal("https://public.example/phone/fake", Assert.Single(carrier.PlacedWith));
        Assert.Equal("CA9", call.Id);
        Assert.Equal(AudioCallState.Connecting, call.State);
        Assert.Equal(AudioCallDirection.Outbound, call.Direction);
        Assert.Equal("fake", call.Route);
        Assert.Equal("+15551234567", call.From!.Number);
        Assert.Equal("+15557654321", call.To!.Number);
        Assert.Null(call.Info.StreamId);
        Assert.Equal("7", call.Info.CustomParameters["lobby"]);
        Assert.Equal(8000, call.OutboundAudio.PreferredFormat!.Value.SampleRate);
        Assert.NotNull(call.InboundAudio);
        Assert.Equal(1, host.ActiveCalls);
        Assert.Empty(handled);

        // Answered: the webhook and the stream arrive for the CallSid; the stream attaches to the dialed call.
        await using Media media = await StreamAsync(endpoint, "CA9", direction: "outbound");
        await call.WaitForConnectedAsync().WaitAsync(Timeout);
        await TestAudio.WaitUntilAsync(() => handled.Count == 1);
        Assert.Same(call, Assert.Single(handled));
        Assert.Equal("MZ1", call.Info.StreamId);
        Assert.Equal(1, host.ActiveCalls);

        media.Peer.SendStop();
        await media.Run.WaitAsync(Timeout);
        Assert.Equal(AudioCallEnd.RemoteHungUp, call.End);
        Assert.Equal(0, carrier.Control.Count);
    }

    [Theory]
    [InlineData(AudioCallFailure.RemoteBusy)]
    [InlineData(AudioCallFailure.NoAnswer)]
    [InlineData(AudioCallFailure.Unreachable)]
    [InlineData(AudioCallFailure.Declined)]
    public async Task Outcome_FailsTheDialedCall_WithoutEndingItAtTheCarrierAgain(AudioCallFailure failure)
    {
        await using AudioCallHost host = Host();
        var carrier = new FakeCarrier();
        await using CarrierCallEndpoint endpoint = Endpoint(host, carrier);
        CarrierAudioCall call = await carrier.DialAsync();

        Assert.True(carrier.Report("CA9", failure));

        AudioCallException exception = await Assert.ThrowsAsync<AudioCallException>(() => call.WaitForConnectedAsync().WaitAsync(Timeout));
        Assert.Equal(failure, exception.Reason);
        await TestAudio.WaitUntilAsync(() => ended.Count == 1);
        Assert.Equal(failure, call.Failure);
        Assert.Equal(AudioCallEnd.Failed, call.End);
        Assert.Equal(0, host.ActiveCalls);
        Assert.Empty(handled);
        Assert.Equal(0, carrier.Control.Count);
        Assert.False(carrier.Report("CA9", failure));
    }

    [Fact]
    public async Task Outcome_CompletedWithoutAStream_EndsAsRemoteHungUp()
    {
        await using AudioCallHost host = Host();
        var carrier = new FakeCarrier();
        await using CarrierCallEndpoint endpoint = Endpoint(host, carrier);
        CarrierAudioCall call = await carrier.DialAsync();

        Assert.True(carrier.Report("CA9", failure: null));

        await call.WaitForEndAsync().WaitAsync(Timeout);
        await TestAudio.WaitUntilAsync(() => ended.Count == 1);
        Assert.Equal(AudioCallEnd.RemoteHungUp, call.End);
        Assert.Null(call.Failure);
        Assert.Equal(0, carrier.Control.Count);
    }

    [Fact]
    public async Task Timeout_FailsWithNoAnswer_AfterRingingPlus30Seconds_AndCancelsAtTheCarrier()
    {
        var clock = new ConcurrentManualTime();
        await using AudioCallHost host = Host();
        var carrier = new FakeCarrier();
        await using CarrierCallEndpoint endpoint = Endpoint(host, carrier, clock);
        CarrierAudioCall call = await carrier.DialAsync(ringing: TimeSpan.FromSeconds(20));

        clock.Advance(TimeSpan.FromSeconds(50) - TimeSpan.FromMilliseconds(1));
        Assert.Equal(AudioCallState.Connecting, call.State);

        clock.Advance(TimeSpan.FromMilliseconds(1));
        AudioCallException exception = await Assert.ThrowsAsync<AudioCallException>(() => call.WaitForConnectedAsync().WaitAsync(Timeout));
        Assert.Equal(AudioCallFailure.NoAnswer, exception.Reason);
        await TestAudio.WaitUntilAsync(() => carrier.Control.Count == 1);
        Assert.Equal("CA9", carrier.Control.HangUps.Single().CallId);
        await TestAudio.WaitUntilAsync(() => host.ActiveCalls == 0);

        // The outcome Twilio reports for the cancel finds nothing to end.
        Assert.False(carrier.Report("CA9", AudioCallFailure.Declined));
    }

    [Fact]
    public async Task Answered_StreamCancelsTheRingingTimeout()
    {
        var clock = new ConcurrentManualTime();
        await using AudioCallHost host = Host();
        var carrier = new FakeCarrier();
        await using CarrierCallEndpoint endpoint = Endpoint(host, carrier, clock);
        CarrierAudioCall call = await carrier.DialAsync(ringing: TimeSpan.FromSeconds(20));
        await using Media media = await StreamAsync(endpoint, "CA9", direction: "outbound");
        await call.WaitForConnectedAsync().WaitAsync(Timeout);

        clock.Advance(TimeSpan.FromMinutes(5));

        Assert.Equal(AudioCallState.Connected, call.State);
        Assert.Equal(0, carrier.Control.Count);
    }

    [Fact]
    public async Task ApplicationHangUp_BeforeTheAnswer_CancelsAtTheCarrier()
    {
        await using AudioCallHost host = Host();
        var carrier = new FakeCarrier();
        await using CarrierCallEndpoint endpoint = Endpoint(host, carrier);
        CarrierAudioCall call = await carrier.DialAsync();

        await call.HangUpAsync();

        Assert.Equal(AudioCallEnd.HungUp, call.End);
        Assert.Equal("CA9", carrier.Control.HangUps.Single().CallId);
        Assert.False(carrier.Report("CA9", AudioCallFailure.Declined));
        await TestAudio.WaitUntilAsync(() => host.ActiveCalls == 0);
    }

    [Fact]
    public async Task UnknownCallId_AtTheStream_IsAdmittedAsANewCall()
    {
        await using AudioCallHost host = Host();
        var carrier = new FakeCarrier();
        await using CarrierCallEndpoint endpoint = Endpoint(host, carrier);
        CarrierAudioCall dialed = await carrier.DialAsync();

        // Another instance dialed CA5, or none did: its stream is admitted the way it would be without a dial.
        await using Media media = await StreamAsync(endpoint, "CA5", direction: "outbound");
        await TestAudio.WaitUntilAsync(() => handled.Count == 1);

        AudioCall fresh = Assert.Single(handled);
        Assert.NotSame(dialed, fresh);
        Assert.Equal("CA5", fresh.Id);
        Assert.Equal(AudioCallDirection.Inbound, fresh.Direction); // the fake's start carries no direction
        Assert.Equal(AudioCallState.Connecting, dialed.State);
        Assert.Equal(2, host.ActiveCalls);
    }

    [Fact]
    public async Task SecondStream_ForOneDialedCall_IsRefusedWith1008()
    {
        await using AudioCallHost host = Host();
        var carrier = new FakeCarrier();
        await using CarrierCallEndpoint endpoint = Endpoint(host, carrier);
        CarrierAudioCall call = await carrier.DialAsync();
        string firstToken = await TokenAsync(endpoint, "CA9");
        string secondToken = await TokenAsync(endpoint, "CA9");

        await using Media first = await StreamWithTokenAsync(endpoint, firstToken, "CA9");
        await call.WaitForConnectedAsync().WaitAsync(Timeout);
        await using Media second = await StreamWithTokenAsync(endpoint, secondToken, "CA9");
        await second.Run.WaitAsync(Timeout);
        await second.Peer.Closed.WaitAsync(Timeout);

        Assert.Equal(WebSocketCloseStatus.PolicyViolation, second.Peer.CloseStatus);
        Assert.Equal(AudioCallState.Connected, call.State);
        Assert.Equal(1, host.ActiveCalls);
        Assert.Contains(rejections, rejection => rejection.Reason == CarrierRejectionReason.CallMismatch && rejection.CallId == "CA9");
    }

    [Fact]
    public async Task StreamWithAnotherRate_FailsTheDialedCall_AsNotAcceptable()
    {
        await using AudioCallHost host = Host();
        var carrier = new FakeCarrier();
        await using CarrierCallEndpoint endpoint = Endpoint(host, carrier);
        CarrierAudioCall call = await carrier.DialAsync();
        string token = await TokenAsync(endpoint, "CA9");
        Assert.Null(endpoint.AuthorizeMediaSocket("fake", token, Upgrade(token), out CarrierMediaGrant? grant));
        (WebSocket server, WebSocket client) = LoopbackStream.CreateSocketPair();
        await using var peer = new FakeCarrierPeer(client);
        peer.SendJson("""{"event":"start","start":{"callId":"CA9","streamId":"MZ1","accountId":"AC1","encoding":"PCMU","sampleRate":16000,"parameters":{}}}""");

        await endpoint.RunMediaSocketAsync(grant!, server).WaitAsync(Timeout);
        await peer.Closed.WaitAsync(Timeout);

        Assert.Equal(WebSocketCloseStatus.PolicyViolation, peer.CloseStatus);
        Assert.Equal(AudioCallFailure.NotAcceptable, call.Failure);
        await TestAudio.WaitUntilAsync(() => carrier.Control.Count == 1);
    }

    [Fact]
    public async Task Webhook_ForADialedCall_IsAnsweredEvenWhenTheDialFilledTheHost()
    {
        await using AudioCallHost host = Host(maxCalls: 1);
        var carrier = new FakeCarrier();
        await using CarrierCallEndpoint endpoint = Endpoint(host, carrier);
        await carrier.DialAsync();

        CarrierHttpResponse dialed = await endpoint.HandleWebhookAsync("fake", Webhook("CallId=CA9&Direction=outbound"));
        CarrierHttpResponse other = await endpoint.HandleWebhookAsync("fake", Webhook("CallId=CA2"));

        Assert.StartsWith("connect ", dialed.Body);
        Assert.Equal("reject busy", other.Body);
    }

    [Fact]
    public async Task Dial_WhenTheHostIsFull_IsRefusedBeforeAnythingIsPlaced()
    {
        await using AudioCallHost host = Host(maxCalls: 1);
        var carrier = new FakeCarrier();
        await using CarrierCallEndpoint endpoint = Endpoint(host, carrier);
        await carrier.DialAsync(place: _ => Task.FromResult("CA1"));

        AudioCallException exception = await Assert.ThrowsAsync<AudioCallException>(() => carrier.DialAsync().AsTask());

        Assert.Equal(AudioCallFailure.Busy, exception.Reason);
        Assert.Single(carrier.PlacedWith);
        Assert.Equal(0, carrier.Control.Count);
    }

    [Fact]
    public async Task Dial_WhenTheHostFillsWhilePlacing_EndsThePlacedCallAtTheCarrier()
    {
        await using AudioCallHost host = Host(maxCalls: 1);
        var carrier = new FakeCarrier();
        await using CarrierCallEndpoint endpoint = Endpoint(host, carrier);

        Media? other = null;

        AudioCallException exception = await Assert.ThrowsAsync<AudioCallException>(() => carrier.DialAsync(place: async _ =>
        {
            // Another call takes the last slot while the carrier is placing this one.
            other = await StreamAsync(endpoint, "CA1");
            await TestAudio.WaitUntilAsync(() => host.ActiveCalls == 1);
            return "CA9";
        }).AsTask());

        Assert.Equal(AudioCallFailure.Busy, exception.Reason);
        Assert.Equal("CA9", carrier.Control.HangUps.Single().CallId);
        await other!.DisposeAsync();
    }

    [Fact]
    public async Task Outcome_ThatArrivesBeforeTheDialFinishes_IsAppliedOnceTheCallIsAdmitted()
    {
        await using AudioCallHost host = Host();
        var carrier = new FakeCarrier();
        await using CarrierCallEndpoint endpoint = Endpoint(host, carrier);
        bool keptEarly = true;

        CarrierAudioCall call = await carrier.DialAsync(place: _ =>
        {
            keptEarly = carrier.Report("CA9", AudioCallFailure.RemoteBusy);
            return Task.FromResult("CA9");
        });

        Assert.False(keptEarly);
        AudioCallException exception = await Assert.ThrowsAsync<AudioCallException>(() => call.WaitForConnectedAsync().WaitAsync(Timeout));
        Assert.Equal(AudioCallFailure.RemoteBusy, exception.Reason);
        Assert.Equal(0, carrier.Control.Count);
    }

    [Fact]
    public async Task Outcome_ForAnUnknownCall_WithNoDialInFlight_IsIgnored()
    {
        await using AudioCallHost host = Host();
        var carrier = new FakeCarrier();
        await using CarrierCallEndpoint endpoint = Endpoint(host, carrier);

        Assert.False(carrier.Report("CA7", AudioCallFailure.RemoteBusy));

        // A later dial of the same id is not failed by the stale outcome.
        CarrierAudioCall call = await carrier.DialAsync(place: _ => Task.FromResult("CA7"));
        Assert.Equal(AudioCallState.Connecting, call.State);
    }

    [Fact]
    public async Task Dispose_EndsRingingCalls_AsHostStopped_AndCancelsThemAtTheCarrier()
    {
        await using AudioCallHost host = Host();
        var carrier = new FakeCarrier();
        CarrierCallEndpoint endpoint = Endpoint(host, carrier);
        CarrierAudioCall call = await carrier.DialAsync();

        await endpoint.DisposeAsync();

        Assert.Equal(AudioCallEnd.HostStopped, call.End);
        Assert.Equal("CA9", carrier.Control.HangUps.Single().CallId);
    }

    [Fact]
    public async Task Dial_NeedsAnEndpoint_AndAPublicBaseUrl()
    {
        var unserved = new FakeCarrier();
        await Assert.ThrowsAsync<InvalidOperationException>(() => unserved.DialAsync().AsTask());

        await using AudioCallHost host = Host();
        var carrier = new FakeCarrier();
        await using var endpoint = new CarrierCallEndpoint(host, new CarrierCallEndpointOptions { Carriers = [carrier] });
        await Assert.ThrowsAsync<InvalidOperationException>(() => carrier.DialAsync().AsTask());
        Assert.Empty(carrier.PlacedWith);
        Assert.Same(endpoint, carrier.Endpoint);
    }

    [Fact]
    public async Task Path_BuildsTheDialsWebhookUrl_AndIsValidated()
    {
        await using AudioCallHost host = Host();
        var carrier = new FakeCarrier();
        await using var endpoint = new CarrierCallEndpoint(host, new CarrierCallEndpointOptions
        {
            Carriers = [carrier],
            PublicBaseUrl = PublicBase + "/",
            Path = "/base/calls/"
        });

        await carrier.DialAsync();

        Assert.Equal("https://public.example/base/calls/fake", Assert.Single(carrier.PlacedWith));
        Assert.Equal("/base/calls", endpoint.Path);
        foreach (string path in new[] { "calls", "/calls?x=1", "/calls#x", "//calls" })
        {
            Assert.Throws<ArgumentException>(() => new CarrierCallEndpoint(host, new CarrierCallEndpointOptions { Carriers = [new FakeCarrier()], Path = path }));
        }
    }

    [Fact]
    public async Task Carrier_IsServedByOneEndpoint()
    {
        await using AudioCallHost host = Host();
        var carrier = new FakeCarrier();
        await using CarrierCallEndpoint first = Endpoint(host, carrier);

        Assert.Throws<ArgumentException>(() => Endpoint(host, carrier));
        Assert.Same(first, carrier.Endpoint);
    }

    [Fact]
    public async Task Dial_WithHandlerStartAdmitted_RunsTheHandlerBeforeTheAnswer()
    {
        await using var host = new AudioCallHost(
            async (call, ct) =>
            {
                handled.Enqueue(call);
                try
                {
                    await Task.Delay(System.Threading.Timeout.Infinite, ct);
                }
                catch (OperationCanceledException)
                {
                }
            },
            new AudioCallHostOptions { HandlerStart = AudioCallHandlerStart.Admitted });
        var carrier = new FakeCarrier();
        await using CarrierCallEndpoint endpoint = Endpoint(host, carrier);

        CarrierAudioCall call = await carrier.DialAsync();

        await TestAudio.WaitUntilAsync(() => handled.Count == 1);
        Assert.Equal(AudioCallState.Connecting, call.State);
        Assert.True(carrier.Report("CA9", AudioCallFailure.NoAnswer));
        await TestAudio.WaitUntilAsync(() => host.ActiveCalls == 0);
    }

    private AudioCallHost Host(int? maxCalls = null) => new(
        async (call, ct) =>
        {
            handled.Enqueue(call);
            try
            {
                await Task.Delay(System.Threading.Timeout.Infinite, ct);
            }
            catch (OperationCanceledException)
            {
            }
        },
        new AudioCallHostOptions { MaxCalls = maxCalls, CallEnded = ended.Enqueue });

    private CarrierCallEndpoint Endpoint(AudioCallHost host, FakeCarrier carrier, TimeProvider? time = null) => new(host, new CarrierCallEndpointOptions
    {
        Carriers = [carrier],
        PublicBaseUrl = PublicBase,
        Rejected = rejections.Enqueue,
        TimeProvider = time ?? TimeProvider.System,
        Call = new CarrierAudioCallOptions { TimeProvider = TimeProvider.System }
    });

    private static CarrierHttpRequest Webhook(string form) => new()
    {
        Url = "http://localhost:5211/phone/fake",
        Method = "POST",
        Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["X-Fake-Signature"] = FakeCarrier.Sign(PublicBase + "/phone/fake") },
        ContentType = "application/x-www-form-urlencoded",
        Body = Encoding.UTF8.GetBytes(form)
    };

    private static CarrierHttpRequest Upgrade(string token) => new()
    {
        Url = $"http://localhost:5211/phone/fake/media/{token}",
        Method = "GET",
        Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["X-Fake-Signature"] = FakeCarrier.Sign($"wss://public.example/phone/fake/media/{token}") }
    };

    private static async Task<string> TokenAsync(CarrierCallEndpoint endpoint, string callId, string direction = "outbound")
    {
        CarrierHttpResponse answer = await endpoint.HandleWebhookAsync("fake", Webhook($"CallId={callId}&AccountId={FakeCarrier.Account}&Direction={direction}"));
        string url = answer.Body!.Split(' ')[1];
        return url[(url.LastIndexOf('/') + 1)..];
    }

    private static async Task<Media> StreamAsync(CarrierCallEndpoint endpoint, string callId, string direction = "inbound") =>
        await StreamWithTokenAsync(endpoint, await TokenAsync(endpoint, callId, direction), callId);

    private static Task<Media> StreamWithTokenAsync(CarrierCallEndpoint endpoint, string token, string callId)
    {
        Assert.Null(endpoint.AuthorizeMediaSocket("fake", token, Upgrade(token), out CarrierMediaGrant? grant));
        (WebSocket server, WebSocket client) = LoopbackStream.CreateSocketPair();
        var peer = new FakeCarrierPeer(client);
        peer.SendConnected();
        peer.SendStart(callId);
        return Task.FromResult(new Media(peer, endpoint.RunMediaSocketAsync(grant!, server)));
    }

    private sealed record Media(FakeCarrierPeer Peer, Task Run) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await Peer.DisposeAsync();
            await Run.WaitAsync(Timeout);
        }
    }
}

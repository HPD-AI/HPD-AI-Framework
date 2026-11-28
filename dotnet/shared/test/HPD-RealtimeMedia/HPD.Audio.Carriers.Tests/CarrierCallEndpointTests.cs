#nullable enable

using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using HPD.Audio.Calls;

namespace HPD.Audio.Carriers.Tests;

[Collection(TimingCollection.Name)]
public sealed class CarrierCallEndpointTests
{
    private const string LocalWebhook = "http://localhost:5211/phone/fake";
    private const string PublicBase = "https://public.example";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    private readonly ConcurrentQueue<CarrierRejection> rejections = new();

    [Fact]
    public async Task Webhook_FromAnUnknownCarrier_Is404()
    {
        await using var host = Host();
        await using var endpoint = Endpoint(host, new FakeCarrier());

        CarrierHttpResponse response = await endpoint.HandleWebhookAsync("nope", Webhook("CallId=CA1", signedUrl: null));

        Assert.Equal(404, response.Status);
    }

    [Fact]
    public async Task Webhook_WithABadSignature_Is403Empty_AndReported()
    {
        await using var host = Host();
        await using var endpoint = Endpoint(host, new FakeCarrier());

        CarrierHttpResponse unsigned = await endpoint.HandleWebhookAsync("fake", Webhook("CallId=CA1", signedUrl: null));
        CarrierHttpResponse signedForTheLocalUrl = await endpoint.HandleWebhookAsync("fake", Webhook("CallId=CA1", signedUrl: LocalWebhook));

        Assert.Equal(new CarrierHttpResponse(403, null, null), unsigned);
        Assert.Equal(new CarrierHttpResponse(403, null, null), signedForTheLocalUrl);
        Assert.Equal(2, rejections.Count(rejection => rejection.Reason == CarrierRejectionReason.InvalidSignature));
    }

    [Fact]
    public async Task Webhook_ThatIsNotAValidForm_Is400()
    {
        await using var host = Host();
        await using var endpoint = Endpoint(host, new FakeCarrier());

        CarrierHttpResponse repeated = await endpoint.HandleWebhookAsync("fake", Webhook("CallId=CA1&CallId=CA2", signedUrl: PublicBase + "/phone/fake"));
        CarrierHttpResponse json = await endpoint.HandleWebhookAsync("fake", Webhook("CallId=CA1", signedUrl: PublicBase + "/phone/fake", contentType: "application/json"));
        CarrierHttpResponse noCall = await endpoint.HandleWebhookAsync("fake", Webhook("From=x", signedUrl: PublicBase + "/phone/fake"));

        Assert.Equal(400, repeated.Status);
        Assert.Equal(400, json.Status);
        Assert.Equal(400, noCall.Status);
    }

    [Fact]
    public async Task Webhook_Connects_WithAWssStreamUrlOnThePublicHost_AndTheQueryAsParameters()
    {
        await using var host = Host();
        await using var endpoint = Endpoint(host, new FakeCarrier());

        CarrierHttpResponse response = await endpoint.HandleWebhookAsync(
            "fake",
            Webhook("CallId=CA1&AccountId=AC1", signedUrl: PublicBase + "/phone/fake?agent=sales", query: "?agent=sales"));

        Assert.Equal(200, response.Status);
        Assert.StartsWith("connect wss://public.example/phone/fake/media/", response.Body);
        Assert.EndsWith(" agent=sales", response.Body);
        Assert.Matches("^[A-Za-z0-9_-]+$", Token(response));
    }

    [Fact]
    public async Task Webhook_WithoutAPublicBase_UsesTheRequestUrl_WithWs()
    {
        await using var host = Host();
        await using var endpoint = new CarrierCallEndpoint(host, new CarrierCallEndpointOptions { Carriers = [new FakeCarrier()] });

        CarrierHttpResponse response = await endpoint.HandleWebhookAsync("fake", Webhook("CallId=CA1", signedUrl: LocalWebhook));

        Assert.StartsWith("connect ws://localhost:5211/phone/fake/media/", response.Body);
    }

    [Fact]
    public async Task Webhook_WhenTheHostIsFull_AnswersBusy()
    {
        await using var host = Host(maxCalls: 1);
        await using var endpoint = Endpoint(host, new FakeCarrier());
        await using MediaCall first = await ConnectAsync(endpoint, "CA1");
        await TestAudio.WaitUntilAsync(() => host.ActiveCalls == 1);

        CarrierHttpResponse response = await endpoint.HandleWebhookAsync("fake", Webhook("CallId=CA2", signedUrl: PublicBase + "/phone/fake"));

        Assert.Equal("reject busy", response.Body);
        Assert.Contains(rejections, rejection => rejection.Reason == CarrierRejectionReason.Busy && rejection.CallId == "CA2");
    }

    [Fact]
    public async Task Webhook_AnswerCanReject()
    {
        await using var host = Host();
        await using var endpoint = new CarrierCallEndpoint(host, new CarrierCallEndpointOptions
        {
            Carriers = [new FakeCarrier()],
            PublicBaseUrl = PublicBase,
            Answer = (call, _) => ValueTask.FromResult(call.From == "+15550100" ? CarrierAnswer.Reject(CarrierRejectReason.Rejected) : CarrierAnswer.Connect()),
            Rejected = rejections.Enqueue
        });

        CarrierHttpResponse refused = await endpoint.HandleWebhookAsync("fake", Webhook("CallId=CA1&From=%2B15550100", signedUrl: PublicBase + "/phone/fake"));
        CarrierHttpResponse accepted = await endpoint.HandleWebhookAsync("fake", Webhook("CallId=CA2&From=%2B15550111", signedUrl: PublicBase + "/phone/fake"));

        Assert.Equal("reject rejected", refused.Body);
        Assert.StartsWith("connect ", accepted.Body);
        Assert.Contains(rejections, rejection => rejection.Reason == CarrierRejectionReason.Rejected && rejection.CallId == "CA1");
    }

    [Fact]
    public async Task MediaSocket_RunsTheCallInTheHost_UntilTheCarrierStops()
    {
        await using var host = Host();
        var carrier = new FakeCarrier();
        await using var endpoint = Endpoint(host, carrier);
        await using MediaCall media = await ConnectAsync(endpoint, "CA1");

        await TestAudio.WaitUntilAsync(() => host.ActiveCalls == 1);
        Assert.True(host.TryGetCall("CA1", out AudioCall? call));
        var carrierCall = Assert.IsType<CarrierAudioCall>(call);
        Assert.Equal(AudioCallState.Connected, carrierCall.State);
        Assert.Equal(FakeCarrier.Account, carrierCall.Info.AccountId);

        media.Peer.SendStop();
        await media.Run.WaitAsync(Timeout);
        await TestAudio.WaitUntilAsync(() => host.ActiveCalls == 0);
        Assert.Equal(AudioCallEnd.RemoteHungUp, carrierCall.End);
        Assert.Equal(0, carrier.Control.Count);
    }

    [Theory]
    [InlineData("CA2", FakeCarrier.Account)]
    [InlineData("CA1", "AC9")]
    public async Task MediaSocket_ForAnotherCallOrAccount_Closes1008_AndAdmitsNothing(string startedCallId, string account)
    {
        await using var host = Host();
        await using var endpoint = Endpoint(host, new FakeCarrier());
        await using MediaCall media = await ConnectAsync(endpoint, "CA1", startedCallId, account);

        await media.Run.WaitAsync(Timeout);
        await media.Peer.Closed.WaitAsync(Timeout);

        Assert.Equal(WebSocketCloseStatus.PolicyViolation, media.Peer.CloseStatus);
        Assert.Equal(0, host.ActiveCalls);
        Assert.Contains(rejections, rejection => rejection.Reason == CarrierRejectionReason.CallMismatch);
    }

    [Fact]
    public async Task MediaSocket_WhenTheHostFilledUp_Closes1013_AndEndsTheCallAtTheCarrier()
    {
        await using var host = Host(maxCalls: 1);
        var carrier = new FakeCarrier();
        await using var endpoint = Endpoint(host, carrier);
        string late = Token(await endpoint.HandleWebhookAsync("fake", Webhook("CallId=CA2", signedUrl: PublicBase + "/phone/fake")));
        await using MediaCall first = await ConnectAsync(endpoint, "CA1");
        await TestAudio.WaitUntilAsync(() => host.ActiveCalls == 1);

        Assert.Null(endpoint.AuthorizeMediaSocket("fake", late, Upgrade(late), out CarrierMediaGrant? grant));
        (WebSocket server, WebSocket client) = LoopbackStream.CreateSocketPair();
        await using var peer = new FakeCarrierPeer(client);
        peer.SendStart("CA2");
        await endpoint.RunMediaSocketAsync(grant!, server).WaitAsync(Timeout);
        await peer.Closed.WaitAsync(Timeout);

        Assert.Equal((WebSocketCloseStatus)1013, peer.CloseStatus);
        Assert.Equal("CA2", carrier.Control.HangUps.Single().CallId);
        Assert.Equal(1, host.ActiveCalls);
    }

    [Fact]
    public async Task MediaSocket_RefusesBadTokensAndSignatures_BeforeTheUpgrade()
    {
        await using var host = Host();
        var fake = new FakeCarrier();
        var other = new FakeCarrier("other");
        await using var endpoint = Endpoint(host, fake, other);
        string token = Token(await endpoint.HandleWebhookAsync("fake", Webhook("CallId=CA1", signedUrl: PublicBase + "/phone/fake")));

        Assert.Equal(404, endpoint.AuthorizeMediaSocket("nope", token, Upgrade(token), out _)!.Status);
        Assert.Equal(403, endpoint.AuthorizeMediaSocket("fake", token, Upgrade(token, signed: false), out _)!.Status);
        Assert.Equal(403, endpoint.AuthorizeMediaSocket("other", token, Upgrade(token, carrier: "other"), out _)!.Status);
        Assert.Equal(403, endpoint.AuthorizeMediaSocket("fake", token[..^2], Upgrade(token[..^2]), out _)!.Status);
        Assert.Null(endpoint.AuthorizeMediaSocket("fake", token, Upgrade(token), out CarrierMediaGrant? grant));
        Assert.Equal("CA1", grant!.CallId);
        Assert.Equal("fake", grant.Carrier);
        CarrierHttpResponse? replay = endpoint.AuthorizeMediaSocket("fake", token, Upgrade(token), out _);

        Assert.Equal(new CarrierHttpResponse(403, null, null), replay);
        Assert.Contains(rejections, rejection => rejection.Reason == CarrierRejectionReason.InvalidMediaSignature);
        Assert.Equal(3, rejections.Count(rejection => rejection.Reason == CarrierRejectionReason.InvalidToken));
    }

    [Fact]
    public async Task MediaSocket_WithAnOptionalSignature_AcceptsAnUnsignedUpgrade()
    {
        await using var host = Host();
        await using var endpoint = Endpoint(host, new FakeCarrier { MediaSignature = CarrierSignatureMode.IfPresent });
        string first = Token(await endpoint.HandleWebhookAsync("fake", Webhook("CallId=CA1", signedUrl: PublicBase + "/phone/fake")));
        string second = Token(await endpoint.HandleWebhookAsync("fake", Webhook("CallId=CA2", signedUrl: PublicBase + "/phone/fake")));

        Assert.Null(endpoint.AuthorizeMediaSocket("fake", first, Upgrade(first, signed: false), out _));
        Assert.Equal(403, endpoint.AuthorizeMediaSocket("fake", second, Upgrade(second, signature: "forged"), out _)!.Status);
    }

    [Fact]
    public async Task ExtraWebhookPaths_AreSignatureCheckedAndDispatchedToTheCarrier()
    {
        await using var host = Host();
        var carrier = new FakeCarrier();
        await using var endpoint = Endpoint(host, carrier);
        string url = LocalWebhook + "/status";

        CarrierHttpResponse handled = await endpoint.HandleExtraWebhookAsync("fake", "status", Webhook("CallId=CA1&Status=ringing", signedUrl: PublicBase + "/phone/fake/status", url: url));
        CarrierHttpResponse unknownPath = await endpoint.HandleExtraWebhookAsync("fake", "nope", Webhook("CallId=CA1", signedUrl: PublicBase + "/phone/fake/nope", url: LocalWebhook + "/nope"));
        CarrierHttpResponse unknownCarrier = await endpoint.HandleExtraWebhookAsync("nope", "status", Webhook("CallId=CA1", signedUrl: null, url: url));
        CarrierHttpResponse unsigned = await endpoint.HandleExtraWebhookAsync("fake", "status", Webhook("CallId=CA1", signedUrl: null, url: url));

        Assert.Equal(204, handled.Status);
        Assert.Equal(404, unknownPath.Status);
        Assert.Equal(404, unknownCarrier.Status);
        Assert.Equal(403, unsigned.Status);
        (string path, CarrierHttpRequest request) = Assert.Single(carrier.ExtraRequests);
        Assert.Equal("status", path);
        Assert.Equal(PublicBase + "/phone/fake/status", request.Url);
        Assert.Contains(new KeyValuePair<string, string>("Status", "ringing"), request.Form!);
    }

    [Fact]
    public async Task Configuration_RefusesRepeatedNamesAndReservedPaths()
    {
        await using var host = Host();

        Assert.Throws<ArgumentException>(() => new CarrierCallEndpoint(host, new CarrierCallEndpointOptions { Carriers = [] }));
        Assert.Throws<ArgumentException>(() => new CarrierCallEndpoint(host, new CarrierCallEndpointOptions { Carriers = [new FakeCarrier(), new FakeCarrier()] }));
        Assert.Throws<ArgumentException>(() => new CarrierCallEndpoint(host, new CarrierCallEndpointOptions { Carriers = [new FakeCarrier("Fake")] }));
        Assert.Throws<ArgumentException>(() => new CarrierCallEndpoint(host, new CarrierCallEndpointOptions { Carriers = [new FakeCarrier { ExtraPaths = ["media"] }] }));
        Assert.Throws<ArgumentException>(() => new CarrierCallEndpoint(host, new CarrierCallEndpointOptions { Carriers = [new FakeCarrier { ExtraPaths = ["a/b"] }] }));
        Assert.Throws<ArgumentException>(() => new CarrierCallEndpoint(host, new CarrierCallEndpointOptions { Carriers = [new FakeCarrier()], PublicBaseUrl = "ftp://x" }));
        Assert.Throws<ArgumentException>(() => new CarrierCallEndpoint(host, new CarrierCallEndpointOptions { Carriers = [new FakeCarrier()], TokenKey = new byte[16] }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new CarrierCallEndpoint(host, new CarrierCallEndpointOptions { Carriers = [new FakeCarrier()], TokenLifetime = TimeSpan.Zero }));
    }

    [Fact]
    public async Task SharedTokenKey_LetsAnotherInstanceAcceptTheSocket_WithoutTheAnnouncedCall()
    {
        byte[] key = Enumerable.Repeat((byte)42, 32).ToArray();
        await using var host = Host();
        await using var webhooks = new CarrierCallEndpoint(host, new CarrierCallEndpointOptions { Carriers = [new FakeCarrier()], PublicBaseUrl = PublicBase, TokenKey = key });
        await using var media = new CarrierCallEndpoint(host, new CarrierCallEndpointOptions { Carriers = [new FakeCarrier()], PublicBaseUrl = PublicBase, TokenKey = key });
        string token = Token(await webhooks.HandleWebhookAsync("fake", Webhook("CallId=CA1", signedUrl: PublicBase + "/phone/fake")));

        Assert.Null(media.AuthorizeMediaSocket("fake", token, Upgrade(token), out CarrierMediaGrant? grant));
        Assert.Equal("CA1", grant!.CallId);
    }

    [Fact]
    public async Task Builder_CollectsCarriersAndSettings()
    {
        var builder = new CarrierCallsBuilder { PublicBaseUrl = PublicBase, TokenLifetime = TimeSpan.FromSeconds(30) };
        var carrier = new FakeCarrier();
        builder.Add(carrier);

        Assert.Throws<ArgumentException>(() => builder.Add(new FakeCarrier()));
        CarrierCallEndpointOptions options = builder.Build();
        Assert.Same(carrier, Assert.Single(options.Carriers));
        Assert.Equal(PublicBase, options.PublicBaseUrl);
        Assert.Equal(TimeSpan.FromSeconds(30), options.TokenLifetime);
        await using var host = Host();
        await using var endpoint = new CarrierCallEndpoint(host, options);
        Assert.Same(carrier, Assert.Single(endpoint.Carriers));
    }

    [Fact]
    public async Task Dispose_EndsTheCallsItAdmitted_AsHostStopped()
    {
        await using var host = Host();
        var endpoint = Endpoint(host, new FakeCarrier());
        await using MediaCall media = await ConnectAsync(endpoint, "CA1");
        await TestAudio.WaitUntilAsync(() => host.ActiveCalls == 1);
        Assert.True(host.TryGetCall("CA1", out AudioCall? call));

        await endpoint.DisposeAsync();

        Assert.Equal(AudioCallEnd.HostStopped, call!.End);
        await media.Run.WaitAsync(Timeout);
    }

    private static AudioCallHost Host(int? maxCalls = null) => new(
        async (call, ct) =>
        {
            try
            {
                await Task.Delay(System.Threading.Timeout.Infinite, ct);
            }
            catch (OperationCanceledException)
            {
            }
        },
        new AudioCallHostOptions { MaxCalls = maxCalls });

    private CarrierCallEndpoint Endpoint(AudioCallHost host, params Carrier[] carriers) => new(host, new CarrierCallEndpointOptions
    {
        Carriers = carriers,
        PublicBaseUrl = PublicBase,
        Rejected = rejections.Enqueue
    });

    private static CarrierHttpRequest Webhook(string form, string? signedUrl, string query = "", string contentType = "application/x-www-form-urlencoded", string? url = null)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (signedUrl is not null)
        {
            headers["X-Fake-Signature"] = FakeCarrier.Sign(signedUrl);
        }

        return new CarrierHttpRequest
        {
            Url = (url ?? LocalWebhook) + query,
            Method = "POST",
            Headers = headers,
            ContentType = contentType,
            Body = Encoding.UTF8.GetBytes(form)
        };
    }

    private static CarrierHttpRequest Upgrade(string token, bool signed = true, string carrier = "fake", string? signature = null)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (signed)
        {
            headers["X-Fake-Signature"] = signature ?? FakeCarrier.Sign($"wss://public.example/phone/{carrier}/media/{token}");
        }

        return new CarrierHttpRequest
        {
            Url = $"http://localhost:5211/phone/{carrier}/media/{token}",
            Method = "GET",
            Headers = headers
        };
    }

    private static string Token(CarrierHttpResponse response)
    {
        string url = response.Body!.Split(' ')[1];
        return url[(url.LastIndexOf('/') + 1)..];
    }

    private static async Task<MediaCall> ConnectAsync(CarrierCallEndpoint endpoint, string callId, string? startedCallId = null, string account = FakeCarrier.Account)
    {
        CarrierHttpResponse answer = await endpoint.HandleWebhookAsync("fake", Webhook($"CallId={callId}&AccountId={account}", signedUrl: PublicBase + "/phone/fake"));
        string token = Token(answer);
        Assert.Null(endpoint.AuthorizeMediaSocket("fake", token, Upgrade(token), out CarrierMediaGrant? grant));
        (WebSocket server, WebSocket client) = LoopbackStream.CreateSocketPair();
        var peer = new FakeCarrierPeer(client);
        peer.SendConnected();
        peer.SendStart(startedCallId ?? callId, account: account);
        return new MediaCall(peer, endpoint.RunMediaSocketAsync(grant!, server));
    }

    private sealed record MediaCall(FakeCarrierPeer Peer, Task Run) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await Peer.DisposeAsync();
            await Run.WaitAsync(Timeout);
        }
    }
}

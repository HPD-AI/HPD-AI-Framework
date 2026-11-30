#nullable enable

using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using HPD.Audio.Calls;
using HPD.Audio.Carriers;
using HPD.Audio.Carriers.Tests;
using HPD.RealtimeMedia.AspNetCore;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace HPD.RealtimeMedia.AspNetCore.Tests;

/// <summary>The carrier routes of <c>MapAudioCalls</c> over a test server: webhooks, media sockets, refusals, and lifetime, with the fake carrier.</summary>
public sealed class CarrierCallHttpTests
{
    private const string PublicBase = "https://public.example";
    private const string FormType = "application/x-www-form-urlencoded";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Webhook_AnswersWithTheCarriersResponse_AndAWssStreamUrl()
    {
        await using CarrierHost host = await CarrierHost.StartAsync(carriers => carriers.PublicBaseUrl = PublicBase);

        using HttpResponseMessage response = await host.PostWebhookAsync("/phone/fake?agent=sales", "CallId=CA1&AccountId=AC1", PublicBase + "/phone/fake?agent=sales");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/plain", response.Content.Headers.ContentType?.MediaType);
        string body = await response.Content.ReadAsStringAsync();
        Assert.StartsWith("connect wss://public.example/phone/fake/media/", body, StringComparison.Ordinal);
        Assert.EndsWith(" agent=sales", body, StringComparison.Ordinal);
        Assert.Matches("^[A-Za-z0-9_-]+$", Token(body));
    }

    [Fact]
    public async Task Webhook_WithoutAPublicBase_UsesTheUrlAsReceived()
    {
        await using CarrierHost host = await CarrierHost.StartAsync();

        using HttpResponseMessage response = await host.PostWebhookAsync("/phone/fake", "CallId=CA1", "http://localhost/phone/fake");

        Assert.StartsWith("connect ws://localhost/phone/fake/media/", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Webhook_WithAMissingOrInvalidSignature_Is403Empty()
    {
        var rejections = new ConcurrentQueue<CarrierRejection>();
        await using CarrierHost host = await CarrierHost.StartAsync(carriers =>
        {
            carriers.PublicBaseUrl = PublicBase;
            carriers.Rejected = rejections.Enqueue;
        });

        using HttpResponseMessage unsigned = await host.PostWebhookAsync("/phone/fake", "CallId=CA1", signedUrl: null);
        using HttpResponseMessage signedForTheLocalUrl = await host.PostWebhookAsync("/phone/fake", "CallId=CA1", "http://localhost/phone/fake");

        foreach (HttpResponseMessage response in new[] { unsigned, signedForTheLocalUrl })
        {
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.Empty(await response.Content.ReadAsByteArrayAsync());
        }

        Assert.Equal(2, rejections.Count(rejection => rejection.Reason == CarrierRejectionReason.InvalidSignature));
    }

    [Fact]
    public async Task Webhook_ThatIsNotAFormOrTooLarge_IsA400InvalidRequestProblem()
    {
        await using CarrierHost host = await CarrierHost.StartAsync();
        string url = "http://localhost/phone/fake";

        using HttpResponseMessage json = await host.PostWebhookAsync("/phone/fake", "{\"CallId\":\"CA1\"}", url, "application/json");
        using HttpResponseMessage none = await host.PostWebhookAsync("/phone/fake", "CallId=CA1", url, contentType: null);
        using HttpResponseMessage large = await host.PostWebhookAsync("/phone/fake", "CallId=CA1&Pad=" + new string('a', 70_000), url);
        using HttpResponseMessage repeated = await host.PostWebhookAsync("/phone/fake", "CallId=CA1&CallId=CA2", url);

        using HttpResponseMessage largeUnsized = await host.Client.PostAsync("/phone/fake", Unsized("CallId=CA1&Pad=" + new string('a', 70_000)));

        foreach (HttpResponseMessage response in new[] { json, none, large, largeUnsized, repeated })
        {
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
            JsonObject problem = (await response.Content.ReadFromJsonAsync(HttpTestJsonContext.Default.JsonObject))!;
            Assert.Equal("invalid_request", (string?)problem["reason"]);
        }
    }

    [Fact]
    public async Task Webhook_WithoutAContentLength_IsReadWhole()
    {
        await using CarrierHost host = await CarrierHost.StartAsync();
        HttpContent content = Unsized("CallId=CA1&Pad=" + new string('a', 60_000));

        using var request = new HttpRequestMessage(HttpMethod.Post, "/phone/fake") { Content = content };
        request.Headers.Add("X-Fake-Signature", FakeCarrier.Sign("http://localhost/phone/fake"));
        using HttpResponseMessage response = await host.Client.SendAsync(request);

        Assert.Null(content.Headers.ContentLength);
        Assert.StartsWith("connect ws://localhost/phone/fake/media/", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Webhook_BehindAProxy_RebuildsThePublicUrlFromForwardedHeaders()
    {
        await using CarrierHost host = await CarrierHost.StartAsync(forwardedHeaders: true);
        var forwarded = new Dictionary<string, string> { ["X-Forwarded-Proto"] = "https", ["X-Forwarded-Host"] = "public.example" };

        using HttpResponseMessage response = await host.PostWebhookAsync("/phone/fake", "CallId=CA1&AccountId=AC1", PublicBase + "/phone/fake", headers: forwarded);
        string body = await response.Content.ReadAsStringAsync();
        Assert.StartsWith("connect wss://public.example/phone/fake/media/", body, StringComparison.Ordinal);

        // The upgrade arrives through the same proxy; its signature covers the public wss URL.
        string token = Token(body);
        WebSocket socket = await host.ConnectMediaAsync(token, $"wss://public.example/phone/fake/media/{token}", forwarded);
        await using var peer = new FakeCarrierPeer(socket);
        peer.SendConnected();
        peer.SendStart("CA1");
        await TestAudio.WaitUntilAsync(() => host.Calls.ActiveCalls == 1, Timeout);
    }

    [Fact]
    public async Task Webhook_WhenTheHostIsFull_AnswersWithTheCarriersBusyReject()
    {
        await using CarrierHost host = await CarrierHost.StartAsync(maxCalls: 1);
        await using FakeCarrierPeer first = await host.StartCallAsync("CA1");
        await TestAudio.WaitUntilAsync(() => host.Calls.ActiveCalls == 1, Timeout);

        using HttpResponseMessage response = await host.PostWebhookAsync("/phone/fake", "CallId=CA2", "http://localhost/phone/fake");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("reject busy", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task MediaSocket_WithABadExpiredOrReusedToken_Is403WithoutAnUpgrade()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        await using CarrierHost host = await CarrierHost.StartAsync(carriers => carriers.TimeProvider = clock);

        string expired = await host.AnswerAsync("CA1");
        clock.Advance(TimeSpan.FromMinutes(2));
        string used = await host.AnswerAsync("CA2");
        await using FakeCarrierPeer peer = await host.StartCallAsync("CA2", used);

        foreach (string token in new[] { "not-a-token", expired, used })
        {
            InvalidOperationException refused = await Assert.ThrowsAsync<InvalidOperationException>(
                () => host.ConnectMediaAsync(token, $"ws://localhost/phone/fake/media/{token}"));
            Assert.Contains("403", refused.Message, StringComparison.Ordinal);
        }

        await TestAudio.WaitUntilAsync(() => host.Calls.ActiveCalls == 1, Timeout);
    }

    [Fact]
    public async Task MediaSocket_WithAnUnsignedUpgrade_Is403WithoutAnUpgrade()
    {
        await using CarrierHost host = await CarrierHost.StartAsync();
        string token = await host.AnswerAsync("CA1");

        InvalidOperationException refused = await Assert.ThrowsAsync<InvalidOperationException>(
            () => host.ConnectMediaAsync(token, signedUrl: null));

        Assert.Contains("403", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MediaSocket_ThatIsAPlainGet_IsA400Problem()
    {
        await using CarrierHost host = await CarrierHost.StartAsync();
        string token = await host.AnswerAsync("CA1");

        using HttpResponseMessage response = await host.Client.GetAsync($"/phone/fake/media/{token}");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        JsonObject problem = (await response.Content.ReadFromJsonAsync(HttpTestJsonContext.Default.JsonObject))!;
        Assert.Equal("invalid_request", (string?)problem["reason"]);
        Assert.Contains("UseWebSockets", (string?)problem["detail"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task MediaSocket_ForAnotherCall_Closes1008_AndAdmitsNothing()
    {
        await using CarrierHost host = await CarrierHost.StartAsync();
        string token = await host.AnswerAsync("CA1");
        WebSocket socket = await host.ConnectMediaAsync(token);
        await using var peer = new FakeCarrierPeer(socket);

        peer.SendConnected();
        peer.SendStart("CA2");
        await peer.Closed.WaitAsync(Timeout);

        Assert.Equal(WebSocketCloseStatus.PolicyViolation, peer.CloseStatus);
        Assert.Equal(0, host.Calls.ActiveCalls);
    }

    [Fact]
    public async Task MediaSocket_RunsAFullCallThroughTheHost()
    {
        var inbound = new CollectingSink();
        var ended = new TaskCompletionSource<AudioCallEnd?>(TaskCreationOptions.RunContinuationsAsynchronously);
        short[] outboundTone = TestAudio.Tone(160 * 25, frequency: 440);
        await using CarrierHost host = await CarrierHost.StartAsync(
            carriers => carriers.Call = new CarrierAudioCallOptions { InboundAudioSink = inbound },
            handler: async (call, _) =>
            {
                for (int i = 0; i < 25; i++)
                {
                    await call.OutboundAudio!.WriteAsync(TestAudio.Frame(outboundTone[(i * 160)..((i + 1) * 160)]));
                }

                await call.WaitForEndAsync();
                ended.TrySetResult(call.End);
            });
        await using FakeCarrierPeer peer = await host.StartCallAsync("CA1");
        await TestAudio.WaitUntilAsync(() => host.Calls.ActiveCalls == 1, Timeout);

        short[] inboundTone = TestAudio.Tone(160 * 50);
        for (int i = 0; i < 50; i++)
        {
            peer.SendMedia(inboundTone.AsSpan(i * 160, 160), i * 20L, i + 1);
        }

        await TestAudio.WaitUntilAsync(() => inbound.Frames == 50, Timeout, "The handler's inbound sink did not get 50 frames.");
        await TestAudio.WaitUntilAsync(() => peer.MediaCount == 25, Timeout, "The carrier did not get 25 outbound frames.");
        Assert.True(TestAudio.SnrDb(inbound.Samples(), 1000, 8000) >= 30);
        Assert.True(TestAudio.SnrDb(peer.ReceivedAudio(), 440, 8000) >= 30);

        peer.SendStop();

        Assert.Equal(AudioCallEnd.RemoteHungUp, await ended.Task.WaitAsync(Timeout));
        await TestAudio.WaitUntilAsync(() => host.Calls.ActiveCalls == 0, Timeout);
    }

    [Fact]
    public async Task ExtraWebhookPaths_AreMappedAndDispatchedToTheCarrier()
    {
        var carrier = new FakeCarrier { ExtraPaths = ["status", "call_events"] };
        await using CarrierHost host = await CarrierHost.StartAsync(carriers => carriers.Add(carrier), addFakeCarrier: false);

        using HttpResponseMessage status = await host.PostWebhookAsync("/phone/fake/status", "CallId=CA1&Status=completed", "http://localhost/phone/fake/status");
        using HttpResponseMessage events = await host.PostWebhookAsync("/phone/fake/call_events", "CallId=CA1", "http://localhost/phone/fake/call_events");
        using HttpResponseMessage unsigned = await host.PostWebhookAsync("/phone/fake/status", "CallId=CA1", signedUrl: null);
        using HttpResponseMessage unknown = await host.PostWebhookAsync("/phone/fake/other", "CallId=CA1", "http://localhost/phone/fake/other");

        Assert.Equal(HttpStatusCode.NoContent, status.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, events.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, unsigned.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Equal(["status", "call_events"], carrier.ExtraRequests.Select(request => request.Path));
        Assert.Contains(carrier.ExtraRequests.First().Request.Form!, field => field.Key == "Status" && field.Value == "completed");
    }

    [Fact]
    public async Task StoppingTheApplication_EndsTheCalls_AndDisposesTheCarriers()
    {
        var carrier = new DisposableCarrier();
        var ended = new TaskCompletionSource<AudioCallEnd?>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using CarrierHost host = await CarrierHost.StartAsync(
            carriers => carriers.Add(carrier),
            handler: async (call, _) =>
            {
                await call.WaitForEndAsync();
                ended.TrySetResult(call.End);
            },
            addFakeCarrier: false);
        await using FakeCarrierPeer peer = await host.StartCallAsync("CA1");
        await TestAudio.WaitUntilAsync(() => host.Calls.ActiveCalls == 1, Timeout);

        await host.StopAsync();

        Assert.Equal(AudioCallEnd.HostStopped, await ended.Task.WaitAsync(Timeout));
        Assert.True(carrier.Disposed);
    }

    [Fact]
    public async Task SeveralCarriers_AreMappedUnderTheCarrierPattern()
    {
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddAudioCalls((_, _) => Task.CompletedTask)
            .AddCarriers(carriers => carriers.Add(new FakeCarrier()).Add(new FakeCarrier("other")));
        await using WebApplication app = builder.Build();
        app.MapAudioCalls(carrierPattern: "/carriers");
        await app.StartAsync();
        using HttpClient client = app.GetTestClient();

        foreach (string carrier in new[] { "fake", "other" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"/carriers/{carrier}") { Content = new StringContent("CallId=CA1", Encoding.UTF8, FormType) };
            request.Headers.Add("X-Fake-Signature", FakeCarrier.Sign($"http://localhost/carriers/{carrier}"));
            using HttpResponseMessage response = await client.SendAsync(request);
            Assert.StartsWith($"connect ws://localhost/carriers/{carrier}/media/", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }

        using HttpResponseMessage unknown = await client.PostAsync("/carriers/nope", new StringContent("CallId=CA1", Encoding.UTF8, FormType));
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Equal("/carriers", app.Services.GetRequiredService<CarrierCallEndpoint>().Path);
        await app.StopAsync();
    }

    [Fact]
    public async Task MediaSocket_WithoutTheWebSocketMiddleware_IsA400NamingUseWebSockets_LoggedOnce()
    {
        var logs = new CapturingLoggerProvider();
        await using CarrierHost host = await CarrierHost.StartAsync(useWebSockets: false, logs: logs);
        string token = await host.AnswerAsync("CA1");

        for (int i = 0; i < 2; i++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"/phone/fake/media/{token}");
            request.Headers.Add("Connection", "Upgrade");
            request.Headers.Add("Upgrade", "websocket");
            request.Headers.Add("Sec-WebSocket-Version", "13");
            request.Headers.Add("Sec-WebSocket-Key", "dGhlIHNhbXBsZSBub25jZQ==");
            using HttpResponseMessage response = await host.Client.SendAsync(request);

            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            JsonObject problem = (await response.Content.ReadFromJsonAsync(HttpTestJsonContext.Default.JsonObject))!;
            Assert.Equal("invalid_request", (string?)problem["reason"]);
            Assert.Contains("app.UseWebSockets()", (string?)problem["detail"], StringComparison.Ordinal);
            Assert.Contains("middleware is missing", (string?)problem["detail"], StringComparison.Ordinal);
        }

        Assert.Single(logs.Entries, entry => entry.EventId.Id == 6100 && entry.Level == LogLevel.Error);
        Assert.Equal(0, host.Calls.ActiveCalls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ForwardedHeadersOptions_ForwardingHostAndScheme_SilenceTheNoPublicBaseUrlWarning(bool forwarded)
    {
        var logs = new CapturingLoggerProvider();
        await using CarrierHost host = await CarrierHost.StartAsync(
            logs: logs,
            services: services =>
            {
                if (forwarded)
                {
                    services.Configure<ForwardedHeadersOptions>(options => options.ForwardedHeaders = ForwardedHeaders.XForwardedHost | ForwardedHeaders.XForwardedProto);
                }
            });

        Assert.Equal(forwarded ? 0 : 1, logs.Entries.Count(entry => entry.EventId.Name == "CarrierNoPublicBaseUrl"));
        Assert.Single(logs.Entries, entry => entry.EventId.Name == "CarrierNoTokenKey");
    }

    /// <summary>A form body sent without a Content-Length, so the server reads it to the end.</summary>
    private static HttpContent Unsized(string form)
    {
        var content = new StreamContent(new UnsizedStream(Encoding.UTF8.GetBytes(form)));
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(FormType);
        return content;
    }

    private static string Token(string body)
    {
        string url = body.Split(' ')[1];
        return url[(url.LastIndexOf('/') + 1)..];
    }

    private sealed class UnsizedStream(byte[] data) : MemoryStream(data)
    {
        public override bool CanSeek => false;
    }

    /// <summary>A disposable carrier that otherwise behaves as <see cref="FakeCarrier"/>.</summary>
    private sealed class DisposableCarrier : Carrier, IDisposable
    {
        private readonly FakeCarrier inner = new();

        public bool Disposed { get; private set; }

        public override string Name => inner.Name;

        public override ICarrierCallControl? CallControl => inner.CallControl;

        public override bool ValidateWebhook(CarrierHttpRequest request) => inner.ValidateWebhook(request);

        public override bool ValidateMediaSocket(CarrierHttpRequest upgrade) => inner.ValidateMediaSocket(upgrade);

        public override CarrierIncomingCall ReadIncomingCall(CarrierHttpRequest request) => inner.ReadIncomingCall(request);

        public override CarrierHttpResponse Connect(CarrierIncomingCall call, string streamUrl, IReadOnlyDictionary<string, string> parameters) => inner.Connect(call, streamUrl, parameters);

        public override CarrierHttpResponse Reject(CarrierRejectReason reason) => inner.Reject(reason);

        public override ICarrierProtocol CreateProtocol() => inner.CreateProtocol();

        public override bool Matches(CarrierCallInfo start, CarrierIncomingCall? fromToken) => inner.Matches(start, fromToken);

        public void Dispose() => Disposed = true;
    }

    /// <summary>A test server with the WebSocket middleware, <c>AddAudioCalls</c> with <c>AddCarriers</c>, and <c>MapAudioCalls</c> at <c>/phone</c>.</summary>
    private sealed class CarrierHost : IAsyncDisposable
    {
        private readonly WebApplication app;
        private bool stopped;

        private CarrierHost(WebApplication app)
        {
            this.app = app;
            Calls = app.Services.GetRequiredService<AudioCallHost>();
            Server = app.GetTestServer();
            Client = app.GetTestClient();
        }

        public AudioCallHost Calls { get; }

        public TestServer Server { get; }

        public HttpClient Client { get; }

        public static async Task<CarrierHost> StartAsync(
            Action<CarrierCallsBuilder>? configure = null,
            AudioCallHandler? handler = null,
            int? maxCalls = null,
            bool forwardedHeaders = false,
            bool addFakeCarrier = true,
            bool useWebSockets = true,
            CapturingLoggerProvider? logs = null,
            Action<IServiceCollection>? services = null)
        {
            WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.UseTestServer();
            if (logs is not null)
            {
                builder.Logging.AddProvider(logs);
            }

            services?.Invoke(builder.Services);
            builder.Services.AddAudioCalls(handler ?? WaitForEndAsync, options => new AudioCallHostOptions { MaxCalls = maxCalls })
                .AddCarriers(carriers =>
                {
                    if (addFakeCarrier)
                    {
                        carriers.Add(new FakeCarrier());
                    }

                    configure?.Invoke(carriers);
                });
            WebApplication app = builder.Build();
            if (forwardedHeaders)
            {
                // The test server has no peer address; requests come from a loopback proxy, a known proxy by default.
                app.Use((context, next) =>
                {
                    context.Connection.RemoteIpAddress = IPAddress.Loopback;
                    return next(context);
                });
                app.UseForwardedHeaders(new ForwardedHeadersOptions { ForwardedHeaders = ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost });
            }

            if (useWebSockets)
            {
                app.UseWebSockets();
            }

            app.MapAudioCalls();
            await app.StartAsync();
            return new CarrierHost(app);
        }

        public async Task<HttpResponseMessage> PostWebhookAsync(
            string path,
            string form,
            string? signedUrl,
            string? contentType = FormType,
            IReadOnlyDictionary<string, string>? headers = null)
        {
            var content = new ByteArrayContent(Encoding.UTF8.GetBytes(form));
            if (contentType is not null)
            {
                content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(contentType);
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = content };
            if (signedUrl is not null)
            {
                request.Headers.Add("X-Fake-Signature", FakeCarrier.Sign(signedUrl));
            }

            foreach ((string name, string value) in headers ?? new Dictionary<string, string>())
            {
                request.Headers.Add(name, value);
            }

            return await Client.SendAsync(request);
        }

        /// <summary>Answers a webhook for <paramref name="callId"/> on the fake carrier and returns its stream token.</summary>
        public async Task<string> AnswerAsync(string callId)
        {
            using HttpResponseMessage response = await PostWebhookAsync("/phone/fake", $"CallId={callId}&AccountId={FakeCarrier.Account}", "http://localhost/phone/fake");
            string body = await response.Content.ReadAsStringAsync();
            Assert.StartsWith("connect ", body, StringComparison.Ordinal);
            return Token(body);
        }

        /// <summary>Opens the media socket for <paramref name="token"/>, signed for <paramref name="signedUrl"/> (default: the local ws URL).</summary>
        public Task<WebSocket> ConnectMediaAsync(string token, string? signedUrl = "", IReadOnlyDictionary<string, string>? headers = null)
        {
            WebSocketClient client = Server.CreateWebSocketClient();
            string? signature = signedUrl is null ? null : FakeCarrier.Sign(signedUrl.Length == 0 ? $"ws://localhost/phone/fake/media/{token}" : signedUrl);
            client.ConfigureRequest = request =>
            {
                if (signature is not null)
                {
                    request.Headers["X-Fake-Signature"] = signature;
                }

                foreach ((string name, string value) in headers ?? new Dictionary<string, string>())
                {
                    request.Headers[name] = value;
                }
            };
            using var timeout = new CancellationTokenSource(Timeout);
            return client.ConnectAsync(new Uri($"ws://localhost/phone/fake/media/{token}"), timeout.Token);
        }

        /// <summary>Answers a webhook (unless a token is given), opens the media socket, and starts the stream.</summary>
        public async Task<FakeCarrierPeer> StartCallAsync(string callId, string? token = null)
        {
            token ??= await AnswerAsync(callId);
            WebSocket socket = await ConnectMediaAsync(token);
            var peer = new FakeCarrierPeer(socket);
            peer.SendConnected();
            peer.SendStart(callId);
            return peer;
        }

        public async Task StopAsync()
        {
            stopped = true;
            await app.StopAsync();
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            if (!stopped)
            {
                await app.StopAsync();
            }

            await app.DisposeAsync();
        }

        private static async Task WaitForEndAsync(AudioCall call, CancellationToken cancellationToken) => await call.WaitForEndAsync();
    }
}

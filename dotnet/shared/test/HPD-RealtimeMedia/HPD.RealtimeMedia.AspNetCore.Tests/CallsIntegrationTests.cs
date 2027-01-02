#nullable enable

using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using HPD.Calls;
using HPD.Calls.Carriers;
using HPD.Calls.Carriers.Tests;
using HPD.Calls.Carriers.Twilio;
using HPD.Calls.Carriers.Twilio.Tests;
using HPD.Calls.Sip;
using HPD.Calls.WebRTC;
using HPD.Media.Tests.Shared.Sip;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace HPD.RealtimeMedia.AspNetCore.Tests;

/// <summary>
/// One web application with every route: a browser call over WebRTC, a Twilio call (signed webhook and media socket against
/// the emulated Twilio), and a SIP call from a scripted peer, all run by one handler with a scope per call; shutdown; and route
/// conventions that protect the browser routes but leave the carrier webhooks anonymous and signature-checked.
/// </summary>
public sealed class CallsIntegrationTests
{
    private const string WebhookUrl = "http://localhost/phone/twilio";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private static WebRtcCallOptions BrowserOptions => RealtimeMediaDefaults.WebRtc with { BindAddress = IPAddress.Loopback };

    [Fact]
    public async Task OneHandler_RunsWebRtcTwilioAndSipCalls_WithAScopeEach_AndStopEndsThemAll()
    {
        var api = new FakeTwilioApi();
        var handled = new ConcurrentQueue<(Call Call, CallScope Scope)>();
        var ended = new ConcurrentQueue<string>();
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddScoped<CallScope>();
        builder.Services.AddCalls(
                services =>
                {
                    CallScope scope = services.GetRequiredService<CallScope>();
                    return async (call, token) =>
                    {
                        handled.Enqueue((call, scope));
                        await Task.Delay(System.Threading.Timeout.Infinite, token);
                    };
                },
                options => new CallHostOptions { CallEnded = call => ended.Enqueue(call.Route) })
            .AddWebRtc(webrtc => webrtc with
            {
                Calls = BrowserOptions,
                IdentifyCaller = context => new CallParty { UserId = context.Request.Headers["X-User"].ToString() }
            })
            .AddTwilio(_ => TwilioTestValues.Options(api))
            .AddSip(_ => new SipEndpointOptions
            {
                Name = "lab",
                Listeners = [new HPD.Media.Sip.SipListenerOptions { Protocol = HPD.Media.Sip.SipTransportProtocol.Udp, EndPoint = new IPEndPoint(IPAddress.Loopback, 0) }],
                AcceptCallsWithoutTrunk = true,
                Calls = RealtimeMediaDefaults.Sip with { BindAddress = IPAddress.Loopback }
            });
        WebApplication app = builder.Build();
        app.UseWebSockets();
        app.MapCalls();
        await app.StartAsync();
        HttpClient client = app.GetTestClient();

        // The browser.
        await using WebRtcCall browser = await WebRtcCall.OfferAsync(BrowserOptions);
        using var offer = new HttpRequestMessage(HttpMethod.Post, "/offer") { Content = JsonContent.Create(new JsonObject { ["sdp"] = browser.LocalDescription.Sdp, ["type"] = "offer" }, HttpTestJsonContext.Default.JsonObject) };
        offer.Headers.Add("X-User", "alice");
        using HttpResponseMessage answered = await client.SendAsync(offer);
        Assert.Equal(HttpStatusCode.OK, answered.StatusCode);
        await browser.AcceptAnswerAsync(new WebRtcCallDescription { Sdp = (string)(await answered.Content.ReadFromJsonAsync(HttpTestJsonContext.Default.JsonObject))!["sdp"]! });
        await browser.WaitForConnectedAsync().WaitAsync(Timeout);

        // The phone, through Twilio.
        await using FakeTwilio twilio = await ConnectTwilioAsync(app, client);

        // The SIP peer.
        SipEndpoint sip = app.Services.GetRequiredService<SipEndpoint>();
        await using ScriptedSipPeer peer = ScriptedSipPeer.Start(new ScriptedSipPeerOptions { BindAddress = IPAddress.Loopback });
        var target = new IPEndPoint(IPAddress.Loopback, sip.Stack.Listeners[0].BoundEndPoint.Port);
        ScriptedSipCall phone = await peer.InviteAsync(new ScriptedInvite
        {
            Proxy = target,
            RequestUri = $"sip:agent@127.0.0.1:{target.Port}",
            Media = new ScriptedMediaOptions { Bind = IPAddress.Loopback }
        });

        await TestAudio.WaitUntilAsync(() => handled.Count == 3, Timeout, "The handler did not run all three calls.");
        (Call Call, CallScope Scope)[] calls = [.. handled];
        Assert.Equal(["sip", "twilio", "webrtc"], calls.Select(entry => entry.Call.Route).Order());
        Assert.Equal(3, calls.Select(entry => entry.Scope).Distinct().Count());
        Call webRtcCall = calls.Single(entry => entry.Call.Route == "webrtc").Call;
        Assert.Equal("alice", webRtcCall.From!.UserId);
        Call twilioCall = calls.Single(entry => entry.Call.Route == "twilio").Call;
        Assert.Equal("+14158675309", twilioCall.From!.Number);
        Assert.All(calls, entry => Assert.False(entry.Scope.Disposed));

        await app.StopAsync();

        // Routes stop in reverse order: SIP, then the carriers, then WebRTC; each call ends with HostStopped.
        Assert.Equal(["sip", "twilio", "webrtc"], ended);
        Assert.All(calls, entry => Assert.Equal(CallEnd.HostStopped, entry.Call.End));
        await TestAudio.WaitUntilAsync(() => calls.All(entry => entry.Scope.Disposed), Timeout, "A call's scope was not disposed.");
        Assert.True(app.Services.GetRequiredService<CallHost>().IsDisposed);
        await phone.RemoteBye.WaitAsync(Timeout);
        await browser.WaitForEndAsync().WaitAsync(Timeout);
        await app.DisposeAsync();
    }

    [Fact]
    public async Task RequireAuthorization_ProtectsWebRtcRoutes_CarrierWebhooksStayAnonymousAndSignatureChecked()
    {
        var api = new FakeTwilioApi();
        var handled = new TaskCompletionSource<Call>(TaskCreationOptions.RunContinuationsAsynchronously);
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddAuthentication(TestAuthentication.SchemeName).AddScheme<AuthenticationSchemeOptions, TestAuthentication>(TestAuthentication.SchemeName, null);

        // Even a fallback policy that requires a user leaves the carrier routes open: they allow anonymous callers.
        builder.Services.AddAuthorization(options => options.FallbackPolicy = new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build());
        builder.Services.AddCalls(async (call, token) =>
            {
                handled.TrySetResult(call);
                await Task.Delay(System.Threading.Timeout.Infinite, token);
            })
            .AddWebRtc(webrtc => webrtc with
            {
                Calls = BrowserOptions,
                IdentifyCaller = context => new CallParty { UserId = context.User.Identity?.Name }
            })
            .AddTwilio(_ => TwilioTestValues.Options(api));
        await using WebApplication app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseWebSockets();
        app.MapCalls().RequireAuthorization();
        await app.StartAsync();
        HttpClient client = app.GetTestClient();

        // Browser routes need a user.
        using HttpResponseMessage anonymousOffer = await client.PostAsJsonAsync("/offer", new JsonObject { ["sdp"] = "v=0", ["type"] = "offer" }, HttpTestJsonContext.Default.JsonObject);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymousOffer.StatusCode);
        using var anonymousHangUp = new HttpRequestMessage(HttpMethod.Delete, "/offer") { Content = JsonContent.Create(new JsonObject { ["pc_id"] = "pc_x" }, HttpTestJsonContext.Default.JsonObject) };
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(anonymousHangUp)).StatusCode);

        await using WebRtcCall browser = await WebRtcCall.OfferAsync(BrowserOptions);
        using var offer = new HttpRequestMessage(HttpMethod.Post, "/offer") { Content = JsonContent.Create(new JsonObject { ["sdp"] = browser.LocalDescription.Sdp, ["type"] = "offer" }, HttpTestJsonContext.Default.JsonObject) };
        offer.Headers.Add("Authorization", TestAuthentication.SchemeName + " alice");
        using HttpResponseMessage answered = await client.SendAsync(offer);
        Assert.Equal(HttpStatusCode.OK, answered.StatusCode);
        await browser.AcceptAnswerAsync(new WebRtcCallDescription { Sdp = (string)(await answered.Content.ReadFromJsonAsync(HttpTestJsonContext.Default.JsonObject))!["sdp"]! });
        await browser.WaitForConnectedAsync().WaitAsync(Timeout);
        Assert.Equal("alice", (await handled.Task.WaitAsync(Timeout)).From!.UserId);

        // Carrier webhooks need no user, but an unsigned one is refused.
        KeyValuePair<string, string>[] form = TwilioForm();
        using var unsigned = new HttpRequestMessage(HttpMethod.Post, "/phone/twilio") { Content = new FormUrlEncodedContent(form) };
        using HttpResponseMessage refused = await client.SendAsync(unsigned);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Empty(await refused.Content.ReadAsByteArrayAsync());

        using var signedStatus = new HttpRequestMessage(HttpMethod.Post, "/phone/twilio/status") { Content = new FormUrlEncodedContent([new("AccountSid", TwilioTestValues.AccountSid), new("CallSid", TwilioTestValues.CallSid), new("CallStatus", "completed")]) };
        signedStatus.Headers.Add("X-Twilio-Signature", TwilioCarrier.ComputeSignature(TwilioTestValues.AuthToken, WebhookUrl + "/status", [new("AccountSid", TwilioTestValues.AccountSid), new("CallSid", TwilioTestValues.CallSid), new("CallStatus", "completed")]));
        Assert.True((await client.SendAsync(signedStatus)).IsSuccessStatusCode);

        await using FakeTwilio twilio = await ConnectTwilioAsync(app, client);
        await app.StopAsync();
    }

    [Fact]
    public async Task MapCalls_WithoutAddCalls_Throws_AndUnmappedRoutesFailTheStart()
    {
        WebApplicationBuilder bare = WebApplication.CreateSlimBuilder();
        bare.WebHost.UseTestServer();
        await using WebApplication withoutCalls = bare.Build();
        Assert.Contains("AddCalls", Assert.Throws<InvalidOperationException>(() => withoutCalls.MapCalls()).Message, StringComparison.Ordinal);

        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddCalls((_, _) => Task.CompletedTask).AddWebRtc(webrtc => webrtc with { Calls = BrowserOptions });
        await using WebApplication unmapped = builder.Build();
        InvalidOperationException failure = await Assert.ThrowsAsync<InvalidOperationException>(() => unmapped.StartAsync());
        Assert.Contains("MapCalls", failure.Message, StringComparison.Ordinal);

        WebApplicationBuilder carriers = WebApplication.CreateSlimBuilder();
        carriers.WebHost.UseTestServer();
        carriers.Services.AddCalls((_, _) => Task.CompletedTask).AddCarriers(builder => builder.Add(new FakeCarrier()));
        await using WebApplication unmappedCarriers = carriers.Build();
        Assert.Contains("MapCalls", (await Assert.ThrowsAsync<InvalidOperationException>(() => unmappedCarriers.StartAsync())).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MapCalls_Twice_Throws()
    {
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddCalls((_, _) => Task.CompletedTask).AddWebRtc(webrtc => webrtc with { Calls = BrowserOptions }).AddCarriers(carriers => carriers.Add(new FakeCarrier()));
        await using WebApplication app = builder.Build();
        app.MapCalls();
        Assert.Throws<InvalidOperationException>(() => app.MapCalls());
    }

    [Fact]
    public void AddWebRtc_Configure_ReceivesTheDefaults_ReturnsTheOptionsToUse_AndNullIsRefused()
    {
        var services = new ServiceCollection();
        WebRtcRouteOptions? received = null;
        services.AddCalls((_, _) => Task.CompletedTask).AddWebRtc(webrtc =>
        {
            received = webrtc;
            return webrtc with { Pattern = "/gcm/offer", Calls = BrowserOptions };
        });

        Assert.NotNull(received);
        Assert.Null(received.Pattern);
        Assert.False(received.OpenApi);
        Assert.Null(received.IdentifyCaller);
        Assert.Equal(CallRoutes.OpenApiDocumentName, received.OpenApiDocumentName);
        Assert.Equal(RealtimeMediaDefaults.WebRtc.SrtpProfiles, received.Calls.SrtpProfiles);
        Assert.Equal(RealtimeMediaDefaults.WebRtc.Codecs.Select(codec => codec.RtpMap.EncodingName), received.Calls.Codecs.Select(codec => codec.RtpMap.EncodingName));

        InvalidOperationException failure = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddCalls((_, _) => Task.CompletedTask).AddWebRtc(_ => null!));
        Assert.Contains("AddWebRtc configure callback returned null", failure.Message, StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => new ServiceCollection().AddCalls((_, _) => Task.CompletedTask).AddWebRtc(webrtc => webrtc with { Pattern = "offer" }));
    }

    [Fact]
    public async Task TwilioFromConfiguration_InvalidValues_FailTheStartup_NamingTheKey()
    {
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Twilio:AccountSid"] = "AC123",
            ["Twilio:AuthToken"] = "super-secret-token"
        });
        builder.Services.AddCalls((_, _) => Task.CompletedTask).AddTwilio(builder.Configuration.GetSection("Twilio"));
        await using WebApplication app = builder.Build();

        // The carrier endpoint is built when its routes are mapped, so the configuration is validated there, before the start.
        OptionsValidationException failure = Assert.Throws<OptionsValidationException>(() => app.MapCalls());
        Assert.Contains("Twilio:AccountSid: 'AC123' is not an account SID", failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("super-secret-token", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TwilioFromConfiguration_MapsEveryKey()
    {
        var api = new FakeTwilioApi();
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        string tokenKey = Convert.ToBase64String(Enumerable.Range(0, 32).Select(i => (byte)i).ToArray());
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Twilio:AccountSid"] = TwilioTestValues.AccountSid,
            ["Twilio:AuthToken"] = TwilioTestValues.AuthToken,
            ["Twilio:PublicBaseUrl"] = "https://example.ngrok.app",
            ["Twilio:Region"] = "ie1",
            ["Twilio:Edge"] = "dublin",
            ["Twilio:TokenKey"] = tokenKey,
            ["Twilio:TokenLifetime"] = "00:00:30",
            ["Twilio:CallerId"] = "+15550001111",
            ["Twilio:ApiKeySid"] = "SK0123",
            ["Twilio:ApiKeySecret"] = "key-secret",
            ["Twilio:WebhookSharedKeySecret"] = "shared",
            ["Twilio:ApiBaseUrl"] = "http://twilio.test",
            ["Twilio:ValidateWebhookSignatures"] = "false",
            ["Twilio:MediaSocketSignature"] = "IfPresent",
            ["Twilio:RestTimeout"] = "00:00:04",
            ["Twilio:LogCallerIdentity"] = "true",
            ["Twilio:Calls:SampleRate"] = "16000",
            ["Twilio:Calls:FrameDuration"] = "00:00:00.040",
            ["Twilio:Calls:MaxQueuedDuration"] = "00:00:03",
            ["Twilio:Calls:PlayoutLead"] = "00:00:00.200",
            ["Twilio:Calls:SendDtmfAsTones"] = "false",
            ["Twilio:Calls:StartTimeout"] = "00:00:05",
            ["Twilio:Calls:MaxMessageBytes"] = "32768",
            ["Twilio:Calls:ConcealTimestampGaps"] = "false",
            ["Twilio:Calls:MaxConcealedGap"] = "00:00:00.500",
            ["Twilio:Calls:InboundFrameCapacity"] = "10",
            ["Twilio:Calls:DetectInBandDtmf"] = "true",
            ["Twilio:Calls:ResamplerQuality"] = "LowLatency",
            ["Twilio:Calls:InboundPlayout:InitialDelay"] = "00:00:00.080",
            ["Twilio:Calls:InboundPlayout:MinDelay"] = "00:00:00.040",
            ["Twilio:Calls:InboundPlayout:MaxDelay"] = "00:00:00.400"
        });
        TwilioCarrierOptions? configured = null;
        builder.Services.AddCalls((_, _) => Task.CompletedTask).AddTwilio(builder.Configuration.GetSection("Twilio"), options =>
        {
            configured = options;
            return TwilioTestValues.Options(api, options);
        });
        await using WebApplication app = builder.Build();
        app.MapCalls();
        await app.StartAsync();

        Assert.NotNull(configured);
        Assert.Equal(TwilioTestValues.AccountSid, configured.AccountSid);
        Assert.Equal(TwilioTestValues.AuthToken, configured.AuthToken);
        Assert.Equal("ie1", configured.Region);
        Assert.Equal("dublin", configured.Edge);
        Assert.Equal("+15550001111", configured.CallerId);
        Assert.Equal(("SK0123", "key-secret"), (configured.ApiKeySid, configured.ApiKeySecret));
        Assert.Equal("shared", configured.WebhookSharedKeySecret);
        Assert.Equal("http://twilio.test", configured.ApiBaseUrl);
        Assert.False(configured.ValidateWebhookSignatures);
        Assert.Equal(CarrierSignatureMode.IfPresent, configured.MediaSocketSignature);
        Assert.Equal(TimeSpan.FromSeconds(4), configured.RestTimeout);

        Assert.Same(app.Services.GetRequiredService<TwilioCarrier>(), app.Services.GetRequiredService<CarrierCallEndpoint>().Carriers.Single());
        TwilioConfiguration mapped = TwilioSettingsMapper.Map(app.Services.GetRequiredService<IOptionsMonitor<TwilioSettings>>().Get("HPD.RealtimeMedia.Twilio"), "Twilio");
        var endpoint = new CarrierCallsBuilder();
        mapped.Endpoint(endpoint);
        Assert.Equal("https://example.ngrok.app", endpoint.PublicBaseUrl);
        Assert.Equal(Convert.FromBase64String(tokenKey), endpoint.TokenKey.ToArray());
        Assert.Equal(TimeSpan.FromSeconds(30), endpoint.TokenLifetime);
        Assert.True(endpoint.LogCallerIdentity);
        CarrierCallOptions call = endpoint.Call;
        Assert.Equal(16000, call.SampleRate);
        Assert.Equal(TimeSpan.FromMilliseconds(40), call.FrameDuration);
        Assert.Equal(TimeSpan.FromSeconds(3), call.MaxQueuedDuration);
        Assert.Equal(TimeSpan.FromMilliseconds(200), call.PlayoutLead);
        Assert.False(call.SendDtmfAsTones);
        Assert.Equal(TimeSpan.FromSeconds(5), call.StartTimeout);
        Assert.Equal(32768, call.MaxMessageBytes);
        Assert.False(call.ConcealTimestampGaps);
        Assert.Equal(TimeSpan.FromMilliseconds(500), call.MaxConcealedGap);
        Assert.Equal(10, call.Audio.InboundFrameCapacity);
        Assert.True(call.Audio.DetectInBandDtmf);
        Assert.Equal(HPD.Audio.Resampling.AudioResamplerQuality.LowLatency, call.ResamplerQuality);
        Assert.Equal(new CarrierPlayoutOptions { InitialDelay = TimeSpan.FromMilliseconds(80), MinDelay = TimeSpan.FromMilliseconds(40), MaxDelay = TimeSpan.FromMilliseconds(400) }, call.InboundPlayout);
        await app.StopAsync();
    }

    [Fact]
    public void WebRtcFromConfiguration_MapsEveryKey_AndNamesBadKeys()
    {
        IConfigurationSection section = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["WebRtc:Pattern"] = "/calls/offer",
            ["WebRtc:OpenApi"] = "true",
            ["WebRtc:GatheringTimeout"] = "00:00:02",
            ["WebRtc:IcePolicy"] = "RelayOnly",
            ["WebRtc:IceTcp"] = "Enabled",
            ["WebRtc:IceServers:0:Url"] = "turn:turn.example.com:3478",
            ["WebRtc:IceServers:0:UserName"] = "user",
            ["WebRtc:IceServers:0:Credential"] = "pass",
            ["WebRtc:Ports"] = "50000-50100",
            ["WebRtc:BindAddress"] = "127.0.0.1",
            ["WebRtc:Codecs:0"] = "PCMU",
            ["WebRtc:JitterBuffer:MaxDelay"] = "00:00:00.150"
        }).Build().GetSection("WebRtc");
        var settings = new WebRtcSettings();
        section.Bind(settings);

        WebRtcRouteOptions options = WebRtcSettingsMapper.Map(settings, section.Path);
        Assert.Equal("/calls/offer", options.Pattern);
        Assert.True(options.OpenApi);
        Assert.Equal(TimeSpan.FromSeconds(2), options.Calls.GatheringTimeout);
        Assert.Equal(HPD.Media.WebRTC.IceGatheringPolicy.RelayOnly, options.Calls.IcePolicy);
        Assert.Equal(HPD.Media.WebRTC.IceTcpPolicy.Enabled, options.Calls.IceTcp);
        HPD.Media.WebRTC.IceServerOptions server = Assert.Single(options.Calls.IceServers.ToArray());
        Assert.Equal(("turn:turn.example.com:3478", "user", "pass"), (server.Uri.OriginalString, server.Username, server.Credential));
        Assert.Equal(50000, options.Calls.Ports!.First);
        Assert.Equal(IPAddress.Loopback, options.Calls.BindAddress);
        Assert.Equal(["PCMU"], options.Calls.Codecs.Select(codec => codec.RtpMap.EncodingName));
        Assert.Equal(TimeSpan.FromMilliseconds(150), options.Calls.JitterBuffer!.MaxDelay);
        Assert.NotNull(options.Calls.Dtls);

        var bad = new WebRtcSettings { IceServers = [new IceServerSettings { Url = "http://not-ice" }] };
        Assert.StartsWith("WebRtc:IceServers:0:Url: 'http://not-ice' must start with stun:, stuns:, turn:, or turns:", Assert.Throws<ArgumentException>(() => WebRtcSettingsMapper.Map(bad, "WebRtc")).Message, StringComparison.Ordinal);
        Assert.StartsWith("WebRtc:Pattern:", Assert.Throws<ArgumentException>(() => WebRtcSettingsMapper.Map(new WebRtcSettings { Pattern = "offer" }, "WebRtc")).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void WebRtcVideo_IsOffByDefault_AndItsKeysAreMappedAndNamed()
    {
        static HPD.Calls.Rtp.RtpVideoOptions? Map(params (string Key, string Value)[] keys)
        {
            IConfigurationSection section = new ConfigurationBuilder()
                .AddInMemoryCollection(keys.Select(key => new KeyValuePair<string, string?>("WebRtc:" + key.Key, key.Value)))
                .Build().GetSection("WebRtc");
            var settings = new WebRtcSettings();
            section.Bind(settings);
            return WebRtcSettingsMapper.Map(settings, section.Path).Calls.Video;
        }

        Assert.Null(Map());
        Assert.Null(Map(("Video:Enabled", "false")));
        Assert.Null(Map(("Video:MaxFrameRate", "15")));

        HPD.Calls.Rtp.RtpVideoOptions plain = Map(("Video:Enabled", "true"))!;
        Assert.Equal(30, plain.Send.MaxFrameRate);
        Assert.Null(plain.MaxBitrate);

        HPD.Calls.Rtp.RtpVideoOptions video = Map(("Video:Enabled", "true"), ("Video:MaxFrameRate", "15"), ("Video:MaxBitrate", "600000"))!;
        Assert.Equal(15, video.Send.MaxFrameRate);
        Assert.Equal(15, video.ScreenSend.MaxFrameRate);
        Assert.Equal(600_000, video.MaxBitrate);

        Assert.StartsWith("WebRtc:Video:Enabled:", Assert.Throws<ArgumentException>(() => Map(("Video:Enabled", "yes"))).Message, StringComparison.Ordinal);
        Assert.StartsWith("WebRtc:Video:MaxFrameRate:", Assert.Throws<ArgumentException>(() => Map(("Video:MaxFrameRate", "121"))).Message, StringComparison.Ordinal);
        Assert.StartsWith("WebRtc:Video:MaxBitrate:", Assert.Throws<ArgumentException>(() => Map(("Video:MaxBitrate", "29999"))).Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, HPD.Media.WebRTC.IceTcpPolicy.Disabled)]
    [InlineData("Disabled", HPD.Media.WebRTC.IceTcpPolicy.Disabled)]
    [InlineData("enabled", HPD.Media.WebRTC.IceTcpPolicy.Enabled)]
    public void WebRtcIceTcp_MapsToThePolicy_DisabledByDefault(string? value, HPD.Media.WebRTC.IceTcpPolicy expected)
    {
        IConfigurationSection section = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["WebRtc:IceTcp"] = value
        }).Build().GetSection("WebRtc");
        var settings = new WebRtcSettings();
        section.Bind(settings);
        Assert.Equal(expected, WebRtcSettingsMapper.Map(settings, "WebRtc").Calls.IceTcp);
    }

    [Theory]
    [InlineData("On")]
    [InlineData("true")]
    [InlineData("2")]
    public void WebRtcIceTcp_ThatIsNotAPolicy_IsRejected_NamingTheKey(string value)
    {
        var settings = new WebRtcSettings { IceTcp = value };
        string message = Assert.Throws<ArgumentException>(() => WebRtcSettingsMapper.Map(settings, "WebRtc")).Message;
        Assert.StartsWith("WebRtc:IceTcp:", message, StringComparison.Ordinal);
        Assert.Contains(value, message, StringComparison.Ordinal);
    }

    [Fact]
    public void WebRtcFromConfiguration_TakesEveryIceServerUrlForm_AndRejectsInvalidOnesWithTheReason()
    {
        string[] urls =
        [
            "stun:stun.example.com",
            "turn:203.0.113.5:3478?transport=udp",
            "turn:turn.example.com:3478?transport=tcp",
            "turns:turn.example.com:443?transport=tcp",
            "turns:[2001:db8::1]"
        ];
        var settings = new WebRtcSettings
        {
            IcePolicy = "RelayOnly",
            IceServers = [.. urls.Select(url => new IceServerSettings { Url = url, UserName = "user", Credential = "pass" })]
        };

        WebRtcRouteOptions options = WebRtcSettingsMapper.Map(settings, "WebRtc");

        Assert.Equal(urls, options.Calls.IceServers.ToArray().Select(server => server.Uri.OriginalString));
        Assert.Equal(HPD.Media.WebRTC.IceGatheringPolicy.RelayOnly, options.Calls.IcePolicy);

        var withSlashes = new WebRtcSettings { IceServers = [new IceServerSettings { Url = "turn://turn.example.com:3478" }] };
        Assert.Equal(
            "WebRtc:IceServers:0:Url: 'turn://turn.example.com:3478' has '//' after the scheme, which ICE server URLs do not use (RFC 7064, RFC 7065); write turn:host[:port].",
            Assert.Throws<ArgumentException>(() => WebRtcSettingsMapper.Map(withSlashes, "WebRtc")).Message);
        var dtls = new WebRtcSettings { IceServers = [new IceServerSettings { Url = "turn:ok.example.com" }, new IceServerSettings { Url = "turns:turn.example.com?transport=udp" }] };
        Assert.StartsWith(
            "WebRtc:IceServers:1:Url: 'turns:turn.example.com?transport=udp' asks for turns: over UDP (DTLS)",
            Assert.Throws<ArgumentException>(() => WebRtcSettingsMapper.Map(dtls, "WebRtc")).Message,
            StringComparison.Ordinal);
        var badPolicy = new WebRtcSettings { IcePolicy = "Relay" };
        Assert.StartsWith("WebRtc:IcePolicy:", Assert.Throws<ArgumentException>(() => WebRtcSettingsMapper.Map(badPolicy, "WebRtc")).Message, StringComparison.Ordinal);
    }

    /// <summary>Answers the Twilio webhook, opens the signed media socket, and starts the stream.</summary>
    internal static async Task<FakeTwilio> ConnectTwilioAsync(WebApplication app, HttpClient client, string webhookUrl = WebhookUrl, string localStreamPrefix = "ws://localhost")
    {
        KeyValuePair<string, string>[] form = TwilioForm();
        using var webhook = new HttpRequestMessage(HttpMethod.Post, "/phone/twilio") { Content = new FormUrlEncodedContent(form) };
        webhook.Headers.Add("X-Twilio-Signature", TwilioCarrier.ComputeSignature(TwilioTestValues.AuthToken, webhookUrl, form));
        using HttpResponseMessage response = await client.SendAsync(webhook);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        XDocument twiml = XDocument.Parse(await response.Content.ReadAsStringAsync());
        string streamUrl = twiml.Root!.Element("Connect")!.Element("Stream")!.Attribute("url")!.Value;
        string localUrl = localStreamPrefix + new Uri(streamUrl).PathAndQuery;

        WebSocketClient sockets = app.GetTestServer().CreateWebSocketClient();
        string signature = TwilioCarrier.ComputeSignature(TwilioTestValues.AuthToken, streamUrl, []);
        sockets.ConfigureRequest = request => request.Headers["X-Twilio-Signature"] = signature;
        using var timeout = new CancellationTokenSource(Timeout);
        WebSocket socket = await sockets.ConnectAsync(new Uri(localUrl), timeout.Token);
        var twilio = new FakeTwilio(socket);
        twilio.SendConnected();
        twilio.SendStart();
        return twilio;
    }

    private static KeyValuePair<string, string>[] TwilioForm() =>
    [
        new("AccountSid", TwilioTestValues.AccountSid),
        new("CallSid", TwilioTestValues.CallSid),
        new("Direction", "inbound"),
        new("From", "+14158675309"),
        new("To", "+18005551212")
    ];

    /// <summary>A service that lives for one call.</summary>
    private sealed class CallScope : IAsyncDisposable
    {
        public bool Disposed { get; private set; }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>Authenticates <c>Authorization: Test {name}</c> as the user <c>{name}</c>.</summary>
    private sealed class TestAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string SchemeName = "Test";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            string header = Request.Headers.Authorization.ToString();
            if (!header.StartsWith(SchemeName + " ", StringComparison.Ordinal))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, header[(SchemeName.Length + 1)..])], SchemeName);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName)));
        }
    }
}

#nullable enable

using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.RegularExpressions;
using HPD.Audio.Calls;

namespace HPD.Audio.Carriers.Twilio.Tests;

/// <summary>TwilioCarrier as a Carrier: webhooks, media-socket signatures, matching, the builder, the status callback, and a call through <see cref="CarrierCallEndpoint"/>.</summary>
public sealed partial class TwilioCarrierTests
{
    private const string PublicBase = "https://example.ngrok.app";
    private const string WebhookUrl = PublicBase + "/phone/twilio";

    internal static CarrierHttpRequest Webhook(
        IEnumerable<KeyValuePair<string, string>> form,
        string url = WebhookUrl,
        string? signature = null,
        string? settings = null)
    {
        KeyValuePair<string, string>[] fields = form.ToArray();
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        headers["X-Twilio-Signature"] = signature ?? TwilioCarrier.ComputeSignature(TwilioTestValues.AuthToken, url, fields);
        if (settings is not null)
        {
            headers["X-Twilio-Webhooks-Signature-Settings"] = settings;
        }

        return new CarrierHttpRequest
        {
            Url = url,
            Method = "POST",
            Headers = headers,
            Body = TwilioConformanceTests.FormBody(fields),
            ContentType = "application/x-www-form-urlencoded; charset=utf-8"
        };
    }

    internal static KeyValuePair<string, string>[] VoiceForm(string direction = "inbound", string callSid = TwilioTestValues.CallSid) =>
    [
        new("AccountSid", TwilioTestValues.AccountSid),
        new("ApiVersion", "2010-04-01"),
        new("CallSid", callSid),
        new("CallStatus", "ringing"),
        new("Called", "+18005551212"),
        new("Caller", "+14158675309"),
        new("Direction", direction),
        new("From", "+14158675309"),
        new("To", "+18005551212")
    ];

    [Fact]
    public void Webhook_SignedWithTheAuthToken_IsValid_AndTamperingIsNot()
    {
        using var carrier = new TwilioCarrier(TwilioTestValues.Options(new FakeTwilioApi()));

        Assert.True(carrier.ValidateWebhook(Webhook(VoiceForm())));
        string signature = TwilioCarrier.ComputeSignature(TwilioTestValues.AuthToken, WebhookUrl, VoiceForm());
        Assert.False(carrier.ValidateWebhook(Webhook(VoiceForm("outbound-api"), signature: signature)));
        Assert.False(carrier.ValidateWebhook(Webhook(VoiceForm(), url: WebhookUrl + "?x=1", signature: signature)));
        Assert.False(carrier.ValidateWebhook(Webhook(VoiceForm(), signature: TwilioCarrier.ComputeSignature("other-token", WebhookUrl, VoiceForm()))));

        CarrierHttpRequest unsigned = Webhook(VoiceForm());
        ((Dictionary<string, string>)unsigned.Headers).Remove("X-Twilio-Signature");
        Assert.False(carrier.ValidateWebhook(unsigned));
    }

    [Fact]
    public void Webhook_WithSignatureSettings_UsesTheSharedKey()
    {
        const string sharedKey = "shared-key-secret";
        const string settings = "key=webhooks_sharedkey_01abc,algorithm=HMAC_SHA256";
        string signature = TwilioCarrier.ComputeSignature(sharedKey, WebhookUrl, VoiceForm(), TwilioSignatureAlgorithm.HmacSha256);
        using var withKey = new TwilioCarrier(new TwilioCarrierOptions
        {
            AccountSid = TwilioTestValues.AccountSid,
            AuthToken = TwilioTestValues.AuthToken,
            WebhookSharedKeySecret = sharedKey,
            HttpHandler = new FakeTwilioApi()
        });
        using var withoutKey = new TwilioCarrier(TwilioTestValues.Options(new FakeTwilioApi()));

        Assert.True(withKey.ValidateWebhook(Webhook(VoiceForm(), signature: signature, settings: settings)));
        Assert.False(withKey.ValidateWebhook(Webhook(VoiceForm(), signature: signature)));
        Assert.False(withoutKey.ValidateWebhook(Webhook(VoiceForm(), signature: signature, settings: settings)));
        Assert.False(withKey.ValidateWebhook(Webhook(VoiceForm(), settings: settings)));
    }

    [Fact]
    public void Options_AreARecord_ValidatedByTheCarrier_AndToStringNeverRevealsTheSecrets()
    {
        var options = new TwilioCarrierOptions
        {
            AccountSid = TwilioTestValues.AccountSid,
            AuthToken = "auth-token-secret",
            WebhookSharedKeySecret = "shared-key-secret",
            ApiKeySid = "SK0123",
            ApiKeySecret = "api-key-secret",
            CallerId = "+15550001111",
            Region = "ie1"
        };

        TwilioCarrierOptions changed = options with { RestTimeout = TimeSpan.FromSeconds(3) };
        Assert.Equal(TimeSpan.FromSeconds(3), changed.RestTimeout);
        Assert.Equal(options with { RestTimeout = TimeSpan.FromSeconds(3) }, changed);
        Assert.Equal((options.AccountSid, options.AuthToken, options.ApiKeySecret), (changed.AccountSid, changed.AuthToken, changed.ApiKeySecret));

        // The record changes nothing about validation: the carrier still refuses invalid options when it is created.
        Assert.Throws<ArgumentException>(() => new TwilioCarrier(options with { AccountSid = "AC123" }));
        Assert.Throws<ArgumentException>(() => new TwilioCarrier(options with { AuthToken = "" }));
        Assert.Throws<ArgumentException>(() => new TwilioCarrier(options with { ApiKeySecret = null }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TwilioCarrier(options with { RestTimeout = TimeSpan.Zero }));

        string text = options.ToString();
        Assert.Contains(TwilioTestValues.AccountSid, text, StringComparison.Ordinal);
        Assert.Contains("ie1", text, StringComparison.Ordinal);
        Assert.Contains("AuthToken = ***", text, StringComparison.Ordinal);
        Assert.Contains("ApiKeySecret = ***", text, StringComparison.Ordinal);
        Assert.Contains("WebhookSharedKeySecret = ***", text, StringComparison.Ordinal);
        Assert.DoesNotContain("auth-token-secret", text, StringComparison.Ordinal);
        Assert.DoesNotContain("shared-key-secret", text, StringComparison.Ordinal);
        Assert.DoesNotContain("api-key-secret", text, StringComparison.Ordinal);
        Assert.DoesNotContain("+15550001111", text, StringComparison.Ordinal);
        Assert.Contains("WebhookSharedKeySecret = (none)", (options with { WebhookSharedKeySecret = null }).ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Webhook_ThatRepeatsAKey_IsRefused_AndSignatureCheckingCanBeTurnedOff()
    {
        using var carrier = new TwilioCarrier(TwilioTestValues.Options(new FakeTwilioApi()));
        var repeated = Webhook(
            [new("CallSid", TwilioTestValues.CallSid), new("Digits", "1"), new("Digits", "2")],
            signature: TwilioCarrier.ComputeSignature(TwilioTestValues.AuthToken, WebhookUrl, [new("CallSid", TwilioTestValues.CallSid), new("Digits", "1")]));
        Assert.Null(repeated.Form);
        Assert.False(carrier.ValidateWebhook(repeated));
        Assert.Throws<ArgumentException>(() => TwilioCarrier.ComputeSignature("t", WebhookUrl, [new("a", "1"), new("a", "2")]));

        using var unchecked_ = new TwilioCarrier(new TwilioCarrierOptions
        {
            AccountSid = TwilioTestValues.AccountSid,
            AuthToken = TwilioTestValues.AuthToken,
            ValidateWebhookSignatures = false,
            HttpHandler = new FakeTwilioApi()
        });
        Assert.True(unchecked_.ValidateWebhook(Webhook(VoiceForm(), signature: "nonsense")));
    }

    [Theory]
    [InlineData(CarrierSignatureMode.Required, true, true)]
    [InlineData(CarrierSignatureMode.Required, false, false)]
    [InlineData(CarrierSignatureMode.Required, null, false)]
    [InlineData(CarrierSignatureMode.IfPresent, true, true)]
    [InlineData(CarrierSignatureMode.IfPresent, false, false)]
    [InlineData(CarrierSignatureMode.IfPresent, null, true)]
    [InlineData(CarrierSignatureMode.Off, false, true)]
    [InlineData(CarrierSignatureMode.Off, null, true)]
    public void MediaSocket_SignatureFollowsTheMode(CarrierSignatureMode mode, bool? validSignature, bool accepted)
    {
        const string url = "wss://example.ngrok.app/phone/twilio/media/token";
        using var carrier = new TwilioCarrier(TwilioTestValues.Options(new FakeTwilioApi(), new TwilioCarrierOptions
        {
            AccountSid = TwilioTestValues.AccountSid,
            AuthToken = TwilioTestValues.AuthToken,
            MediaSocketSignature = mode
        }));
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (validSignature is { } valid)
        {
            headers["X-Twilio-Signature"] = valid ? TwilioCarrier.ComputeSignature(TwilioTestValues.AuthToken, url, []) : "bad";
        }

        Assert.Equal(accepted, carrier.ValidateMediaSocket(new CarrierHttpRequest { Url = url, Method = "GET", Headers = headers }));
    }

    [Fact]
    public void IncomingCall_ReadsTheVoiceWebhook()
    {
        using var carrier = new TwilioCarrier(TwilioTestValues.Options(new FakeTwilioApi()));

        CarrierIncomingCall inbound = carrier.ReadIncomingCall(Webhook(VoiceForm(), url: WebhookUrl + "?lobby=7"));
        Assert.Equal(TwilioCarrier.CarrierName, inbound.Carrier);
        Assert.Equal(TwilioTestValues.CallSid, inbound.CallId);
        Assert.Equal("+14158675309", inbound.From);
        Assert.Equal("+18005551212", inbound.To);
        Assert.Equal(TwilioTestValues.AccountSid, inbound.AccountId);
        Assert.Equal(AudioCallDirection.Inbound, inbound.Direction);
        Assert.Equal(9, inbound.Form.Count);
        Assert.Equal([new KeyValuePair<string, string>("lobby", "7")], inbound.Query);

        Assert.Equal(AudioCallDirection.Outbound, carrier.ReadIncomingCall(Webhook(VoiceForm("outbound-api"))).Direction);
        Assert.Throws<ArgumentException>(() => carrier.ReadIncomingCall(Webhook([new("From", "+1")])));
        Assert.Throws<ArgumentException>(() => carrier.ReadIncomingCall(Webhook([new("CallSid", "CA../x")])));
    }

    [Fact]
    public void Matches_TheAccount_AndTheAnnouncedCall()
    {
        using var carrier = new TwilioCarrier(TwilioTestValues.Options(new FakeTwilioApi()));
        CarrierCallInfo Start(string account) => new()
        {
            Carrier = TwilioCarrier.CarrierName,
            CallId = TwilioTestValues.CallSid,
            StreamId = TwilioTestValues.StreamSid,
            AccountId = account,
            MediaFormat = new HPD.Audio.Codecs.EncodedAudioFormat { Encoding = HPD.Audio.Codecs.AudioEncoding.Pcmu, SampleRate = 8000, ChannelCount = 1 }
        };
        CarrierIncomingCall announced = carrier.ReadIncomingCall(Webhook(VoiceForm()));

        Assert.True(carrier.Matches(Start(TwilioTestValues.AccountSid), announced));
        Assert.True(carrier.Matches(Start(TwilioTestValues.AccountSid), null));
        Assert.False(carrier.Matches(Start("AC00000000000000000000000000000000"), announced));
        Assert.False(carrier.Matches(Start(TwilioTestValues.AccountSid), carrier.ReadIncomingCall(Webhook(VoiceForm(callSid: "CAfedcba9876543210fedcba9876543210")))));
    }

    [Fact]
    public void AddTwilio_AddsAndReturnsTheCarrier_Once()
    {
        var builder = new CarrierCallsBuilder { PublicBaseUrl = PublicBase };

        using TwilioCarrier twilio = builder.AddTwilio(TwilioTestValues.Options(new FakeTwilioApi()));

        Assert.Same(twilio, Assert.Single(builder.Carriers));
        Assert.Same(twilio, Assert.Single(builder.Build().Carriers));
        Assert.Equal(["status"], twilio.ExtraWebhookPaths);
        Assert.IsType<TwilioProtocol>(twilio.CreateProtocol());
        Assert.Throws<ArgumentException>(() => builder.AddTwilio(TwilioTestValues.Options(new FakeTwilioApi())));
    }

    [Fact]
    public async Task StatusCallback_ThroughTheEndpoint_ReachesCallStatusChanged()
    {
        var statuses = new ConcurrentQueue<TwilioCallStatus>();
        var rejections = new ConcurrentQueue<CarrierRejection>();
        var builder = new CarrierCallsBuilder { PublicBaseUrl = PublicBase, Rejected = rejections.Enqueue };
        using TwilioCarrier twilio = builder.AddTwilio(TwilioTestValues.Options(new FakeTwilioApi(), new TwilioCarrierOptions
        {
            AccountSid = TwilioTestValues.AccountSid,
            AuthToken = TwilioTestValues.AuthToken,
            CallStatusChanged = statuses.Enqueue
        }));
        await using var host = new AudioCallHost((_, _) => Task.CompletedTask);
        await using var endpoint = new CarrierCallEndpoint(host, builder.Build());
        const string statusUrl = WebhookUrl + "/status";
        KeyValuePair<string, string>[] form =
        [
            new("AccountSid", TwilioTestValues.AccountSid),
            new("CallSid", TwilioTestValues.CallSid),
            new("CallStatus", "no-answer"),
            new("Direction", "outbound-api"),
            new("SequenceNumber", "2")
        ];

        // The framework passes the URL it saw (http behind the tunnel); the endpoint signs over the public one.
        CarrierHttpResponse response = await endpoint.HandleExtraWebhookAsync("twilio", "status", Webhook(form, url: "http://localhost:5211/phone/twilio/status", signature: TwilioCarrier.ComputeSignature(TwilioTestValues.AuthToken, statusUrl, form)));

        Assert.Equal(204, response.Status);
        Assert.Equal(new TwilioCallStatus(TwilioTestValues.CallSid, "no-answer", "outbound-api"), Assert.Single(statuses));

        CarrierHttpResponse forged = await endpoint.HandleExtraWebhookAsync("twilio", "status", Webhook(form, url: statusUrl, signature: "forged"));
        Assert.Equal(403, forged.Status);
        Assert.Null(forged.Body);
        Assert.Equal(CarrierRejectionReason.InvalidSignature, Assert.Single(rejections).Reason);

        KeyValuePair<string, string>[] incomplete = [new("CallSid", TwilioTestValues.CallSid)];
        Assert.Equal(400, (await endpoint.HandleExtraWebhookAsync("twilio", "status", Webhook(incomplete, url: statusUrl))).Status);
        Assert.Equal(404, (await endpoint.HandleExtraWebhookAsync("twilio", "other", Webhook(form, url: WebhookUrl + "/other"))).Status);
        Assert.Single(statuses);
    }

    [Fact]
    public async Task Call_ThroughTheEndpoint_WebhookThenSignedUpgradeThenTwilioStop()
    {
        var api = new FakeTwilioApi();
        var builder = new CarrierCallsBuilder { PublicBaseUrl = PublicBase };
        using TwilioCarrier twilio = builder.AddTwilio(TwilioTestValues.Options(api));
        var admitted = new TaskCompletionSource<AudioCall>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = new AudioCallHost(async (call, cancellationToken) =>
        {
            admitted.TrySetResult(call);
            await Task.Delay(Timeout.Infinite, cancellationToken);
        });
        await using var endpoint = new CarrierCallEndpoint(host, builder.Build());

        CarrierHttpResponse twiml = await endpoint.HandleWebhookAsync("twilio", Webhook(VoiceForm()));
        Assert.Equal(200, twiml.Status);
        Assert.Equal("text/xml", twiml.ContentType);
        Match stream = StreamUrl().Match(twiml.Body!);
        Assert.True(stream.Success, twiml.Body);
        Assert.EndsWith("</Stream></Connect></Response>", twiml.Body);
        Assert.Contains("<Parameter name=\"hpd_from\" value=\"+14158675309\" />", twiml.Body);
        string streamUrl = stream.Groups[1].Value;
        string token = streamUrl[(streamUrl.LastIndexOf('/') + 1)..];

        // Twilio signs the upgrade over the wss URL; the framework saw http on localhost.
        var upgrade = new CarrierHttpRequest
        {
            Url = "http://localhost:5211/phone/twilio/media/" + token,
            Method = "GET",
            Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["X-Twilio-Signature"] = TwilioCarrier.ComputeSignature(TwilioTestValues.AuthToken, streamUrl, [])
            }
        };
        Assert.Null(endpoint.AuthorizeMediaSocket("twilio", token, upgrade, out CarrierMediaGrant? grant));
        Assert.Equal(TwilioTestValues.CallSid, grant!.CallId);

        (WebSocket server, WebSocket client) = LoopbackStream.CreateSocketPair();
        await using var fake = new FakeTwilio(client);
        fake.SendConnected();
        fake.SendStart(customParameters: """{"hpd_from":"+14158675309","hpd_to":"+18005551212","hpd_direction":"inbound","lobby":"7"}""");
        Task running = endpoint.RunMediaSocketAsync(grant, server);
        var call = (CarrierAudioCall)await admitted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("+14158675309", call.Info.From);
        Assert.Equal("7", call.Info.CustomParameters["lobby"]);

        fake.SendStop();
        await running.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(AudioCallEnd.RemoteHungUp, call.End);
        Assert.Equal(0, api.Count);

        // The token was single use.
        Assert.Equal(403, endpoint.AuthorizeMediaSocket("twilio", token, upgrade, out _)!.Status);
    }

    [GeneratedRegex("<Stream url=\"(wss://example\\.ngrok\\.app/phone/twilio/media/[A-Za-z0-9_-]+)\">")]
    private static partial Regex StreamUrl();
}

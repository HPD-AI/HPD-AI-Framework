#nullable enable

using System.Diagnostics;
using System.Net;
using System.Text;

namespace HPD.Audio.Carriers.Twilio.Tests;

/// <summary>The REST client against <see cref="FakeTwilioApi"/>: auth, hosts, hang-up, retry, timeout, and dialing.</summary>
public sealed class TwilioRestTests
{
    private const string HangUpUrl = $"https://api.twilio.com/2010-04-01/Accounts/{TwilioTestValues.AccountSid}/Calls/{TwilioTestValues.CallSid}.json";

    [Fact]
    public async Task HangUp_PostsStatusCompleted_WithBasicAuthFromTheAccount()
    {
        var api = new FakeTwilioApi();
        using var carrier = new TwilioCarrier(TwilioTestValues.Options(api));

        Assert.True(await carrier.HangUpAsync(TwilioTestValues.CallSid));

        RecordedRequest request = Assert.Single(api.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal(HangUpUrl, request.Url);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{TwilioTestValues.AccountSid}:{TwilioTestValues.AuthToken}")), request.Authorization);
        Assert.Equal("application/x-www-form-urlencoded", request.ContentType);
        Assert.Equal([new KeyValuePair<string, string>("Status", "completed")], request.Form);
    }

    [Fact]
    public async Task ApiKey_AuthenticatesRest_WhileTheAccountStaysInThePath()
    {
        var api = new FakeTwilioApi();
        using var carrier = new TwilioCarrier(TwilioTestValues.Options(api, new TwilioCarrierOptions
        {
            AccountSid = TwilioTestValues.AccountSid,
            AuthToken = TwilioTestValues.AuthToken,
            ApiKeySid = "SK0123456789abcdef0123456789abcdef",
            ApiKeySecret = "key-secret"
        }));

        Assert.True(await carrier.HangUpAsync(TwilioTestValues.CallSid));

        RecordedRequest request = Assert.Single(api.Requests);
        Assert.Equal(HangUpUrl, request.Url);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("SK0123456789abcdef0123456789abcdef:key-secret")), request.Authorization);
    }

    [Theory]
    [InlineData(null, null, "api.twilio.com")]
    [InlineData("ie1", null, "api.ie1.twilio.com")]
    [InlineData(null, "dublin", "api.dublin.us1.twilio.com")]
    [InlineData("au1", "sydney", "api.sydney.au1.twilio.com")]
    public async Task RegionAndEdge_PickTheHost(string? region, string? edge, string host)
    {
        Assert.Equal(host, TwilioRestClient.GetHost(region, edge));
        var api = new FakeTwilioApi();
        using var carrier = new TwilioCarrier(TwilioTestValues.Options(api, new TwilioCarrierOptions
        {
            AccountSid = TwilioTestValues.AccountSid,
            AuthToken = TwilioTestValues.AuthToken,
            Region = region,
            Edge = edge
        }));

        await carrier.HangUpAsync(TwilioTestValues.CallSid);

        Assert.StartsWith($"https://{host}/2010-04-01/", api.Requests.Single().Url);
    }

    [Fact]
    public async Task ApiBaseUrl_ReplacesTheHost()
    {
        var api = new FakeTwilioApi();
        using var carrier = new TwilioCarrier(TwilioTestValues.Options(api, new TwilioCarrierOptions
        {
            AccountSid = TwilioTestValues.AccountSid,
            AuthToken = TwilioTestValues.AuthToken,
            ApiBaseUrl = "http://127.0.0.1:9/fake/"
        }));

        await carrier.HangUpAsync(TwilioTestValues.CallSid);

        Assert.Equal($"http://127.0.0.1:9/fake/2010-04-01/Accounts/{TwilioTestValues.AccountSid}/Calls/{TwilioTestValues.CallSid}.json", api.Requests.Single().Url);
    }

    [Fact]
    public async Task HangUp_OfACallAlreadyEnded_IsTrue()
    {
        var api = new FakeTwilioApi().Respond(HttpStatusCode.NotFound, """{"code":20404,"message":"The requested resource was not found","more_info":"https://www.twilio.com/docs/errors/20404","status":404}""");
        using var carrier = new TwilioCarrier(TwilioTestValues.Options(api));

        Assert.True(await carrier.HangUpAsync(TwilioTestValues.CallSid));
        Assert.Equal(1, api.Count);
    }

    [Fact]
    public async Task HangUp_RefusedOtherwise_IsFalse_WithoutRetry()
    {
        var api = new FakeTwilioApi()
            .Respond(HttpStatusCode.NotFound, """{"code":20001,"message":"other","status":404}""")
            .Respond(HttpStatusCode.Unauthorized, """{"code":20003,"message":"Authenticate","status":401}""");
        using var carrier = new TwilioCarrier(TwilioTestValues.Options(api));

        Assert.False(await carrier.HangUpAsync(TwilioTestValues.CallSid));
        Assert.False(await carrier.HangUpAsync(TwilioTestValues.CallSid));
        Assert.Equal(2, api.Count);
    }

    [Fact]
    public async Task HangUp_RetriesOnceAfter500ms_OnServerErrorOrNetworkFailure()
    {
        var api = new FakeTwilioApi().Respond(HttpStatusCode.ServiceUnavailable).Respond(HttpStatusCode.OK, """{"sid":"x","status":"completed"}""");
        using var carrier = new TwilioCarrier(TwilioTestValues.Options(api));

        Assert.True(await carrier.HangUpAsync(TwilioTestValues.CallSid));
        IReadOnlyList<RecordedRequest> requests = api.Requests;
        Assert.Equal(2, requests.Count);
        double gap = TestAudio.Milliseconds(requests[1].Timestamp - requests[0].Timestamp);
        Assert.InRange(gap, 480, 1500);

        api.Fail(new HttpRequestException("connection refused")).Fail(new HttpRequestException("connection refused"));
        Assert.False(await carrier.HangUpAsync(TwilioTestValues.CallSid));
        Assert.Equal(4, api.Count);

        api.Respond(HttpStatusCode.InternalServerError).Respond(HttpStatusCode.BadGateway);
        Assert.False(await carrier.HangUpAsync(TwilioTestValues.CallSid));
        Assert.Equal(6, api.Count);
    }

    [Fact]
    public async Task HangUp_TimesOutPerRequest_AndRetriesOnce()
    {
        var api = new FakeTwilioApi()
            .Respond(HttpStatusCode.OK, delay: TimeSpan.FromSeconds(10))
            .Respond(HttpStatusCode.OK, delay: TimeSpan.FromSeconds(10));
        using var carrier = new TwilioCarrier(TwilioTestValues.Options(api, new TwilioCarrierOptions
        {
            AccountSid = TwilioTestValues.AccountSid,
            AuthToken = TwilioTestValues.AuthToken,
            RestTimeout = TimeSpan.FromMilliseconds(200)
        }));

        var clock = Stopwatch.StartNew();
        Assert.False(await carrier.HangUpAsync(TwilioTestValues.CallSid));

        Assert.Equal(2, api.Count);
        Assert.InRange(clock.Elapsed, TimeSpan.FromMilliseconds(850), TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task HangUp_RefusesASidThatIsNotACallSid_BeforeAnyRequest()
    {
        var api = new FakeTwilioApi();
        using var carrier = new TwilioCarrier(TwilioTestValues.Options(api));

        foreach (string sid in new[] { "CA../../Accounts", "CA0123456789ABCDEF0123456789ABCDEF", "SM0123456789abcdef0123456789abcdef", "CA0123", "" })
        {
            await Assert.ThrowsAsync<ArgumentException>(() => carrier.HangUpAsync(sid).AsTask());
        }

        Assert.Equal(0, api.Count);
    }

    [Fact]
    public async Task Dial_PostsEveryField_IncludingRepeatedStatusCallbackEvents_AndReadsThe201()
    {
        const string dialed = "CAfedcba9876543210fedcba9876543210";
        var api = new FakeTwilioApi().Respond(HttpStatusCode.Created, $$"""{"sid":"{{dialed}}","status":"queued","direction":"outbound-api","to":"+14158675309"}""");
        using var carrier = new TwilioCarrier(TwilioTestValues.Options(api));

        TwilioOutboundCall call = await carrier.DialAsync(new TwilioDialRequest
        {
            To = "+14158675309",
            From = "+18005551212",
            WebhookUrl = "https://example.ngrok.app/phone/twilio",
            Parameters = new Dictionary<string, string> { ["lobby"] = "a b&c", ["agent"] = "sales" },
            RingTimeout = TimeSpan.FromSeconds(25),
            StatusCallbackUrl = "https://example.ngrok.app/phone/twilio/status"
        });

        Assert.Equal(new TwilioOutboundCall(dialed, "queued"), call);
        RecordedRequest request = Assert.Single(api.Requests);
        Assert.Equal($"https://api.twilio.com/2010-04-01/Accounts/{TwilioTestValues.AccountSid}/Calls.json", request.Url);
        Assert.Equal(
            [
                new("To", "+14158675309"),
                new("From", "+18005551212"),
                new("Url", "https://example.ngrok.app/phone/twilio?agent=sales&lobby=a%20b%26c"),
                new("Timeout", "25"),
                new("StatusCallback", "https://example.ngrok.app/phone/twilio/status"),
                new("StatusCallbackMethod", "POST"),
                new("StatusCallbackEvent", "initiated"),
                new("StatusCallbackEvent", "ringing"),
                new("StatusCallbackEvent", "answered"),
                new KeyValuePair<string, string>("StatusCallbackEvent", "completed")
            ],
            request.Form);

        // Hanging up the dialed call before it is answered cancels it.
        Assert.True(await carrier.HangUpAsync(dialed));
        Assert.Equal([new KeyValuePair<string, string>("Status", "canceled")], api.Requests[1].Form);
    }

    [Fact]
    public async Task Dial_AnsweredCall_HangsUpAsCompleted()
    {
        const string dialed = "CAfedcba9876543210fedcba9876543210";
        var api = new FakeTwilioApi().Respond(HttpStatusCode.Created, $$"""{"sid":"{{dialed}}","status":"queued"}""");
        using var carrier = new TwilioCarrier(TwilioTestValues.Options(api));
        await carrier.DialAsync(new TwilioDialRequest { To = "+14158675309", From = "+18005551212", WebhookUrl = "https://example.ngrok.app/phone/twilio" });

        // Twilio posts the webhook once the dialed call is answered.
        carrier.ReadIncomingCall(TwilioCarrierTests.Webhook([new("CallSid", dialed), new("Direction", "outbound-api")]));
        Assert.True(await carrier.HangUpAsync(dialed));

        // Only To, From and Url: Twilio requests the webhook with POST by default, and trial accounts refuse an explicit Method.
        Assert.Equal(["To", "From", "Url"], api.Requests[0].Form.Select(field => field.Key));
        Assert.Equal([new KeyValuePair<string, string>("Status", "completed")], api.Requests[1].Form);
    }

    [Fact]
    public async Task Dial_Refused_ThrowsTwilioRestException_WithTheCode()
    {
        var api = new FakeTwilioApi().Respond(HttpStatusCode.BadRequest, """{"code":21211,"message":"The 'To' number +1555 is not a valid phone number.","more_info":"https://www.twilio.com/docs/errors/21211","status":400}""");
        using var carrier = new TwilioCarrier(TwilioTestValues.Options(api));

        TwilioRestException exception = await Assert.ThrowsAsync<TwilioRestException>(() =>
            carrier.DialAsync(new TwilioDialRequest { To = "+1555", From = "+18005551212", WebhookUrl = "https://example.ngrok.app/phone/twilio" }));

        Assert.Equal(400, exception.Status);
        Assert.Equal(21211, exception.Code);
        Assert.Contains("not a valid phone number", exception.Message);
        Assert.Equal(1, api.Count);
    }

    [Fact]
    public async Task Dial_ValidatesTheRequest_BeforeAnyRequest()
    {
        var api = new FakeTwilioApi();
        using var carrier = new TwilioCarrier(TwilioTestValues.Options(api));
        TwilioDialRequest valid = new() { To = "+14158675309", From = "+18005551212", WebhookUrl = "https://example.ngrok.app/phone/twilio" };

        await Assert.ThrowsAsync<ArgumentException>(() => carrier.DialAsync(new TwilioDialRequest { To = valid.To, From = valid.From, WebhookUrl = "/phone/twilio" }));
        await Assert.ThrowsAsync<ArgumentException>(() => carrier.DialAsync(new TwilioDialRequest { To = "", From = valid.From, WebhookUrl = valid.WebhookUrl }));
        await Assert.ThrowsAsync<ArgumentException>(() => carrier.DialAsync(new TwilioDialRequest { To = valid.To, From = valid.From, WebhookUrl = valid.WebhookUrl, Parameters = new Dictionary<string, string> { ["hpd_from"] = "x" } }));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => carrier.DialAsync(new TwilioDialRequest { To = valid.To, From = valid.From, WebhookUrl = valid.WebhookUrl, RingTimeout = TimeSpan.FromSeconds(2) }));
        await Assert.ThrowsAsync<ArgumentException>(() => carrier.DialAsync(new TwilioDialRequest { To = valid.To, From = valid.From, WebhookUrl = valid.WebhookUrl, StatusCallbackUrl = "ftp://x" }));
        Assert.Equal(0, api.Count);
    }

    [Fact]
    public void Options_AreValidated()
    {
        var api = new FakeTwilioApi();
        Assert.Throws<ArgumentException>(() => new TwilioCarrier(new TwilioCarrierOptions { AccountSid = "AC123", AuthToken = "t", HttpHandler = api }));
        Assert.Throws<ArgumentException>(() => new TwilioCarrier(new TwilioCarrierOptions { AccountSid = TwilioTestValues.AccountSid, AuthToken = "", HttpHandler = api }));
        Assert.Throws<ArgumentException>(() => new TwilioCarrier(new TwilioCarrierOptions { AccountSid = TwilioTestValues.AccountSid, AuthToken = "t", ApiKeySid = "SK1", HttpHandler = api }));
        Assert.Throws<ArgumentException>(() => new TwilioCarrier(new TwilioCarrierOptions { AccountSid = TwilioTestValues.AccountSid, AuthToken = "t", ApiBaseUrl = "not a url", HttpHandler = api }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TwilioCarrier(new TwilioCarrierOptions { AccountSid = TwilioTestValues.AccountSid, AuthToken = "t", RestTimeout = TimeSpan.Zero, HttpHandler = api }));
    }
}

#nullable enable

using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Text.RegularExpressions;
using HPD.Calls;

namespace HPD.Calls.Carriers.Twilio.Tests;

/// <summary>
/// Dialing through Twilio (T-S8 design 4.4): the Calls.json form, the admitted pending call and its identity, the answered
/// call's stream attaching to it, status callbacks failing it, the ringing timeout cancelling it through REST, and the
/// route-level <see cref="ICallDialer"/>.
/// </summary>
public sealed partial class TwilioDialTests
{
    private const string PublicBase = "https://example.ngrok.app";
    private const string WebhookUrl = PublicBase + "/phone/twilio";
    private const string Dialed = "CAfedcba9876543210fedcba9876543210";
    private const string CallsUrl = $"https://api.twilio.com/2010-04-01/Accounts/{TwilioTestValues.AccountSid}/Calls.json";
    private const string DialedUrl = $"https://api.twilio.com/2010-04-01/Accounts/{TwilioTestValues.AccountSid}/Calls/{Dialed}.json";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task Dial_PostsEveryField_AndReturnsTheAdmittedCall_ConnectingWithTheCallSid()
    {
        await using Harness harness = await Harness.StartAsync();

        CarrierCall call = await harness.Twilio.DialAsync(new TwilioDialRequest
        {
            To = "+14158675309",
            From = "+18005551212",
            Parameters = new Dictionary<string, string> { ["lobby"] = "a b&c", ["agent"] = "sales" },
            RingingTimeout = TimeSpan.FromSeconds(25),
            DigitsAfterAnswer = "1234#"
        });

        RecordedRequest request = Assert.Single(harness.Api.Requests);
        Assert.Equal(CallsUrl, request.Url);
        Assert.Equal(
            [
                new("To", "+14158675309"),
                new("From", "+18005551212"),
                new("Url", WebhookUrl + "?agent=sales&lobby=a%20b%26c"),
                new("Timeout", "25"),
                new("SendDigits", "1234#"),
                new KeyValuePair<string, string>("StatusCallback", WebhookUrl + "/status")
            ],
            request.Form);
        Assert.Equal(Dialed, call.Id);
        Assert.Equal(CallState.Connecting, call.State);
        Assert.Equal(CallDirection.Outbound, call.Direction);
        Assert.Equal(TwilioCarrier.CarrierName, call.Route);
        Assert.Equal("+18005551212", call.From!.Number);
        Assert.Equal("+14158675309", call.To!.Number);
        Assert.Equal("sales", call.Info.CustomParameters["agent"]);
        Assert.True(harness.Host.TryGetCall(Dialed, out Call? admitted));
        Assert.Same(call, admitted);
    }

    [Fact]
    public async Task Dial_WithReportProgress_AsksForEveryStatusCallbackEvent()
    {
        await using Harness harness = await Harness.StartAsync();

        await harness.Twilio.DialAsync(new TwilioDialRequest { To = "+14158675309", From = "+18005551212", ReportProgress = true });

        Assert.Equal(
            ["initiated", "ringing", "answered", "completed"],
            harness.Api.Requests[0].Form.Where(field => field.Key == "StatusCallbackEvent").Select(field => field.Value));
        Assert.DoesNotContain(harness.Api.Requests[0].Form, field => field.Key is "Method" or "StatusCallbackMethod" or "Timeout");
    }

    [Fact]
    public async Task Answered_WebhookThenStream_ConnectsTheDialedCall()
    {
        await using Harness harness = await Harness.StartAsync();
        CarrierCall call = await harness.Twilio.DialAsync(new TwilioDialRequest { To = "+14158675309", From = "+18005551212" });

        // Twilio posts the dialed call's webhook once answered (From is our caller ID), then opens the stream.
        string streamUrl = await harness.AnswerAsync(direction: "outbound-api", from: "+18005551212", to: "+14158675309");
        await using FakeTwilio fake = harness.Stream(streamUrl, out Task running, customParameters: """{"hpd_from":"+18005551212","hpd_to":"+14158675309","hpd_direction":"outbound"}""");
        await call.WaitForConnectedAsync().WaitAsync(Timeout);

        Assert.Same(call, await harness.Handled.Task.WaitAsync(Timeout));
        Assert.Equal(TwilioTestValues.StreamSid, call.Info.StreamId);
        Assert.Equal(CallDirection.Outbound, call.Info.Direction);
        Assert.Equal("+18005551212", call.From!.Number);
        Assert.Equal("+14158675309", call.To!.Number);
        Assert.Equal(1, harness.Host.ActiveCalls);

        // A status callback after the answer does not touch the connected call.
        Assert.Equal(204, (await harness.StatusAsync("in-progress")).Status);
        Assert.Equal(CallState.Connected, call.State);

        await call.HangUpAsync();
        await running.WaitAsync(Timeout);

        // Answered: the REST hang-up completes the call rather than cancelling it.
        RecordedRequest hangUp = harness.Api.Requests[^1];
        Assert.Equal(DialedUrl, hangUp.Url);
        Assert.Equal([new KeyValuePair<string, string>("Status", "completed")], hangUp.Form);
    }

    [Theory]
    [InlineData("busy", CallFailure.RemoteBusy)]
    [InlineData("no-answer", CallFailure.NoAnswer)]
    [InlineData("failed", CallFailure.Unreachable)]
    [InlineData("canceled", CallFailure.Declined)]
    public async Task StatusCallback_FailsTheDialedCall(string status, CallFailure failure)
    {
        var statuses = new ConcurrentQueue<TwilioCallStatus>();
        await using Harness harness = await Harness.StartAsync(statuses: statuses);
        CarrierCall call = await harness.Twilio.DialAsync(new TwilioDialRequest { To = "+14158675309", From = "+18005551212" });

        Assert.Equal(204, (await harness.StatusAsync("ringing")).Status);
        Assert.Equal(CallState.Connecting, call.State);
        Assert.Equal(204, (await harness.StatusAsync(status)).Status);

        CallException exception = await Assert.ThrowsAsync<CallException>(() => call.WaitForConnectedAsync().WaitAsync(Timeout));
        Assert.Equal(failure, exception.Reason);
        await TestAudio.WaitUntilAsync(() => harness.Host.ActiveCalls == 0);
        Assert.Equal(failure, call.Failure);
        Assert.Single(harness.Api.Requests); // the dial only: Twilio already ended the call
        Assert.Equal(["ringing", status], statuses.Select(s => s.Status));
    }

    [Fact]
    public async Task StatusCallback_Completed_BeforeTheStream_EndsAsRemoteHungUp()
    {
        await using Harness harness = await Harness.StartAsync();
        CarrierCall call = await harness.Twilio.DialAsync(new TwilioDialRequest { To = "+14158675309", From = "+18005551212" });

        await harness.StatusAsync("completed");

        await call.WaitForEndAsync().WaitAsync(Timeout);
        await TestAudio.WaitUntilAsync(() => harness.Host.ActiveCalls == 0);
        Assert.Equal(CallEnd.RemoteHungUp, call.End);
        Assert.Single(harness.Api.Requests);
    }

    [Fact]
    public async Task RingingTimeout_FailsWithNoAnswer_AndCancelsThroughRest()
    {
        var clock = new ConcurrentManualTime();
        await using Harness harness = await Harness.StartAsync(clock: clock);
        CarrierCall call = await harness.Twilio.DialAsync(new TwilioDialRequest { To = "+14158675309", From = "+18005551212" });

        // Twilio's default ring timeout (60 s) plus 30 s.
        clock.Advance(TimeSpan.FromSeconds(89));
        Assert.Equal(CallState.Connecting, call.State);
        clock.Advance(TimeSpan.FromSeconds(1));

        CallException exception = await Assert.ThrowsAsync<CallException>(() => call.WaitForConnectedAsync().WaitAsync(Timeout));
        Assert.Equal(CallFailure.NoAnswer, exception.Reason);
        await TestAudio.WaitUntilAsync(() => harness.Api.Count == 2);
        RecordedRequest cancel = harness.Api.Requests[1];
        Assert.Equal(DialedUrl, cancel.Url);
        Assert.Equal([new KeyValuePair<string, string>("Status", "canceled")], cancel.Form);
    }

    [Fact]
    public async Task Dial_Refused_ThrowsTwilioRestException_AndAdmitsNothing()
    {
        var api = new FakeTwilioApi().Respond(HttpStatusCode.BadRequest, """{"code":21211,"message":"The 'To' number is not a valid phone number.","more_info":"https://www.twilio.com/docs/errors/21211","status":400}""");
        await using Harness harness = await Harness.StartAsync(api);

        TwilioRestException exception = await Assert.ThrowsAsync<TwilioRestException>(() =>
            harness.Twilio.DialAsync(new TwilioDialRequest { To = "+1555", From = "+18005551212" }));

        Assert.Equal(400, exception.Status);
        Assert.Equal(21211, exception.Code);
        Assert.Equal(1, api.Count);
        Assert.Equal(0, harness.Host.ActiveCalls);
    }

    [Fact]
    public async Task Dial_ValidatesTheRequest_BeforeAnyRequest()
    {
        await using Harness harness = await Harness.StartAsync();
        TwilioCarrier twilio = harness.Twilio;
        const string to = "+14158675309";
        const string from = "+18005551212";

        await Assert.ThrowsAsync<ArgumentException>(() => twilio.DialAsync(new TwilioDialRequest { To = "", From = from }));
        await Assert.ThrowsAsync<ArgumentException>(() => twilio.DialAsync(new TwilioDialRequest { To = to }));
        await Assert.ThrowsAsync<ArgumentException>(() => twilio.DialAsync(new TwilioDialRequest { To = to, From = from, Parameters = new Dictionary<string, string> { ["hpd_from"] = "x" } }));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => twilio.DialAsync(new TwilioDialRequest { To = to, From = from, RingingTimeout = TimeSpan.FromSeconds(2) }));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => twilio.DialAsync(new TwilioDialRequest { To = to, From = from, RingingTimeout = TimeSpan.FromSeconds(601) }));
        await Assert.ThrowsAsync<ArgumentException>(() => twilio.DialAsync(new TwilioDialRequest { To = to, From = from, DigitsAfterAnswer = "12w" }));
        await Assert.ThrowsAsync<ArgumentException>(() => twilio.DialAsync(new TwilioDialRequest { To = to, From = from, DigitsAfterAnswer = new string('1', 33) }));
        Assert.Equal(0, harness.Api.Count);
    }

    [Fact]
    public async Task Dial_NeedsAnEndpointWithAPublicBaseUrl()
    {
        var api = new FakeTwilioApi();
        using var alone = new TwilioCarrier(TwilioTestValues.Options(api));
        await Assert.ThrowsAsync<InvalidOperationException>(() => alone.DialAsync(new TwilioDialRequest { To = "+14158675309", From = "+18005551212" }));

        using var twilio = new TwilioCarrier(TwilioTestValues.Options(api));
        await using var host = new CallHost((_, _) => Task.CompletedTask);
        await using var endpoint = new CarrierCallEndpoint(host, new CarrierCallEndpointOptions { Carriers = [twilio] });
        await Assert.ThrowsAsync<InvalidOperationException>(() => twilio.DialAsync(new TwilioDialRequest { To = "+14158675309", From = "+18005551212" }));
        Assert.Equal(0, api.Count);
    }

    [Fact]
    public async Task Dialer_MapsTheRequest_OnTheTwilioRoute()
    {
        await using Harness harness = await Harness.StartAsync(callerId: "+18005551212");
        ICallDialer dialer = harness.Twilio;

        Assert.Equal(["twilio"], dialer.Routes);
        Call call = await dialer.DialAsync(new CallDialRequest
        {
            To = "+14158675309",
            Route = "twilio",
            RingingTimeout = TimeSpan.FromSeconds(30),
            DigitsAfterAnswer = "9",
            Parameters = new Dictionary<string, string> { ["ticket"] = "42" }
        });

        Assert.IsType<CarrierCall>(call);
        Assert.Equal(Dialed, call.Id);
        Assert.Equal("+18005551212", call.From!.Number); // the default caller ID
        Assert.Equal(
            [
                new("To", "+14158675309"),
                new("From", "+18005551212"),
                new("Url", WebhookUrl + "?ticket=42"),
                new("Timeout", "30"),
                new("SendDigits", "9"),
                new KeyValuePair<string, string>("StatusCallback", WebhookUrl + "/status")
            ],
            harness.Api.Requests[0].Form);
    }

    [Fact]
    public async Task Dialer_RefusesAnotherRoute_AndAnId_BeforeAnyRequest()
    {
        await using Harness harness = await Harness.StartAsync();
        ICallDialer dialer = harness.Twilio;

        await Assert.ThrowsAsync<ArgumentException>(() => dialer.DialAsync(new CallDialRequest { To = "+14158675309", From = "+18005551212", Route = "sip:telnyx" }).AsTask());
        await Assert.ThrowsAsync<ArgumentException>(() => dialer.DialAsync(new CallDialRequest { To = "+14158675309", From = "+18005551212", Id = "mine" }).AsTask());
        await Assert.ThrowsAsync<ArgumentException>(() => dialer.DialAsync(new CallDialRequest { To = "+14158675309" }).AsTask());
        Assert.Equal(0, harness.Api.Count);
    }

    [Fact]
    public async Task Dialer_RefusesAKindOfMediaTheRouteDoesNotCarry_WithMediaNotSupported_BeforeAnyRequest()
    {
        await using Harness harness = await Harness.StartAsync(callerId: "+18005551212");
        ICallDialer dialer = harness.Twilio;

        Assert.Equal(CallMediaKinds.Audio, dialer.Media);
        CallException refused = await Assert.ThrowsAsync<CallException>(() =>
            dialer.DialAsync(new CallDialRequest { To = "+14158675309", Route = "twilio", Media = CallMediaKinds.Video }).AsTask());
        Assert.Equal(CallFailure.MediaNotSupported, refused.Reason);
        Assert.Equal(0, harness.Api.Count);
    }

    [Fact]
    public async Task Dial_WhenTheHostIsFull_IsRefusedBeforeTwilioIsCalled()
    {
        await using Harness harness = await Harness.StartAsync(maxCalls: 1);
        await harness.Twilio.DialAsync(new TwilioDialRequest { To = "+14158675309", From = "+18005551212" });

        CallException exception = await Assert.ThrowsAsync<CallException>(() =>
            harness.Twilio.DialAsync(new TwilioDialRequest { To = "+14158675310", From = "+18005551212" }));

        Assert.Equal(CallFailure.Busy, exception.Reason);
        Assert.Equal(1, harness.Api.Count);
    }

    [Theory]
    [InlineData("queued", false, null)]
    [InlineData("initiated", false, null)]
    [InlineData("ringing", false, null)]
    [InlineData("in-progress", false, null)]
    [InlineData("completed", true, null)]
    [InlineData("busy", true, CallFailure.RemoteBusy)]
    [InlineData("no-answer", true, CallFailure.NoAnswer)]
    [InlineData("failed", true, CallFailure.Unreachable)]
    [InlineData("canceled", true, CallFailure.Declined)]
    public void Statuses_MapToOutcomes(string status, bool final, CallFailure? failure)
    {
        Assert.Equal(final, TwilioCarrier.TryMapOutcome(status, out CallFailure? mapped));
        Assert.Equal(failure, mapped);
    }

    /// <summary>A Twilio carrier served by an endpoint over a host, with the fake REST API and helpers for Twilio's requests.</summary>
    internal sealed partial class Harness : IAsyncDisposable
    {
        private Harness(FakeTwilioApi api, TwilioCarrier twilio, CallHost host, CarrierCallEndpoint endpoint)
        {
            Api = api;
            Twilio = twilio;
            Host = host;
            Endpoint = endpoint;
        }

        public FakeTwilioApi Api { get; }

        public TwilioCarrier Twilio { get; }

        public CallHost Host { get; }

        public CarrierCallEndpoint Endpoint { get; }

        public TaskCompletionSource<Call> Handled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public static Task<Harness> StartAsync(
            FakeTwilioApi? api = null,
            ConcurrentQueue<TwilioCallStatus>? statuses = null,
            TimeProvider? clock = null,
            string? callerId = null,
            int? maxCalls = null,
            Microsoft.Extensions.Logging.ILoggerFactory? logs = null,
            ReadOnlyMemory<byte> tokenKey = default)
        {
            // By default Twilio creates the dialed call; later requests (hang-ups) get 200.
            api ??= new FakeTwilioApi().Respond(HttpStatusCode.Created, $$"""{"sid":"{{Dialed}}","status":"queued"}""");

            var twilio = new TwilioCarrier(TwilioTestValues.Options(api, new TwilioCarrierOptions
            {
                AccountSid = TwilioTestValues.AccountSid,
                AuthToken = TwilioTestValues.AuthToken,
                CallStatusChanged = statuses is null ? null : statuses.Enqueue,
                CallerId = callerId,
                LoggerFactory = logs
            }));
            Harness? harness = null;
            var host = new CallHost(
                async (call, ct) =>
                {
                    harness!.Handled.TrySetResult(call);
                    try
                    {
                        await Task.Delay(System.Threading.Timeout.Infinite, ct);
                    }
                    catch (OperationCanceledException)
                    {
                    }
                },
                new CallHostOptions { MaxCalls = maxCalls, LoggerFactory = logs });
            var endpoint = new CarrierCallEndpoint(host, new CarrierCallEndpointOptions
            {
                Carriers = [twilio],
                PublicBaseUrl = PublicBase,
                TimeProvider = clock ?? TimeProvider.System,
                LoggerFactory = logs,
                TokenKey = tokenKey
            });
            harness = new Harness(api, twilio, host, endpoint);
            return Task.FromResult(harness);
        }

        /// <summary>Posts the signed voice webhook Twilio sends when the dialed call is answered; returns the stream URL.</summary>
        public async Task<string> AnswerAsync(string direction, string from, string to)
        {
            KeyValuePair<string, string>[] form =
            [
                new("AccountSid", TwilioTestValues.AccountSid),
                new("CallSid", Dialed),
                new("CallStatus", "in-progress"),
                new("Direction", direction),
                new("From", from),
                new("To", to)
            ];
            CarrierHttpResponse twiml = await Endpoint.HandleWebhookAsync("twilio", TwilioCarrierTests.Webhook(form));
            Assert.Equal(200, twiml.Status);
            Match stream = StreamUrl().Match(twiml.Body!);
            Assert.True(stream.Success, twiml.Body);
            return stream.Groups[1].Value;
        }

        /// <summary>Opens the signed media socket for <paramref name="streamUrl"/> and sends connected and start for the dialed call.</summary>
        public FakeTwilio Stream(string streamUrl, out Task running, string customParameters = """{"hpd_direction":"outbound"}""")
        {
            string token = streamUrl[(streamUrl.LastIndexOf('/') + 1)..];
            var upgrade = new CarrierHttpRequest
            {
                Url = "http://localhost:5211/phone/twilio/media/" + token,
                Method = "GET",
                Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["X-Twilio-Signature"] = TwilioCarrier.ComputeSignature(TwilioTestValues.AuthToken, streamUrl, [])
                }
            };
            Assert.Null(Endpoint.AuthorizeMediaSocket("twilio", token, upgrade, out CarrierMediaGrant? grant));
            (WebSocket server, WebSocket client) = LoopbackStream.CreateSocketPair();
            var fake = new FakeTwilio(client);
            fake.SendConnected();
            fake.SendStart(callSid: Dialed, customParameters: customParameters);
            running = Endpoint.RunMediaSocketAsync(grant!, server);
            return fake;
        }

        /// <summary>Posts a signed status callback for the dialed call.</summary>
        public ValueTask<CarrierHttpResponse> StatusAsync(string status)
        {
            KeyValuePair<string, string>[] form =
            [
                new("AccountSid", TwilioTestValues.AccountSid),
                new("CallSid", Dialed),
                new("CallStatus", status),
                new("Direction", "outbound-api")
            ];
            return Endpoint.HandleExtraWebhookAsync("twilio", "status", TwilioCarrierTests.Webhook(form, url: WebhookUrl + "/status"));
        }

        public async ValueTask DisposeAsync()
        {
            await Endpoint.DisposeAsync();
            await Host.DisposeAsync();
            Twilio.Dispose();
        }

        [GeneratedRegex("<Stream url=\"(wss://example\\.ngrok\\.app/phone/twilio/media/[A-Za-z0-9_-]+)\">")]
        private static partial Regex StreamUrl();
    }
}

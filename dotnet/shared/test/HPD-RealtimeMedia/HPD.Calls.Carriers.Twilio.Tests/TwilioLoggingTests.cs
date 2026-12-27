#nullable enable

using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.RegularExpressions;
using HPD.Calls;
using Microsoft.Extensions.Logging;

namespace HPD.Calls.Carriers.Twilio.Tests;

/// <summary>
/// Logging of the Twilio package (T-S8 design 8.1): event ids from a scan of the source, no leftover tracing, the
/// representative warnings, and a secret scan of a whole signed flow (dial, webhook, media socket, status callbacks, and
/// REST hang-up) at Trace level.
/// </summary>
public sealed partial class TwilioLoggingTests
{
    private const string Dialed = "CAfedcba9876543210fedcba9876543210";

    [Fact]
    public void EventIds_AreExplicitUniqueAndInThePackageRange()
    {
        List<(string File, int Id, string Name)> events = [];
        foreach (string file in SourceTree.Files("HPD-Calls.Carriers.Twilio"))
        {
            foreach (Match attribute in LoggerMessageAttribute().Matches(File.ReadAllText(file)))
            {
                string arguments = attribute.Groups["args"].Value;
                Match id = EventIdArgument().Match(arguments);
                Match name = EventNameArgument().Match(arguments);
                Assert.True(id.Success && name.Success, $"{Path.GetFileName(file)}: a [LoggerMessage] without an explicit EventId and EventName: {arguments}");
                events.Add((Path.GetFileName(file), int.Parse(id.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture), name.Groups[1].Value));
            }
        }

        Assert.True(events.Count >= 8, $"Only {events.Count} log events were found; the scan is not reading the sources.");
        Assert.All(events, e => Assert.InRange(e.Id, 4200, 4399));
        Assert.Empty(events.GroupBy(e => e.Id).Where(g => g.Count() > 1).Select(g => g.Key));
        Assert.Empty(events.GroupBy(e => e.Name, StringComparer.Ordinal).Where(g => g.Count() > 1).Select(g => g.Key));
    }

    [Fact]
    public void NoSystemDiagnosticsTraceRemains()
    {
        foreach (string file in SourceTree.Files("HPD-Calls.Carriers.Twilio"))
        {
            Assert.DoesNotMatch(TraceCall(), File.ReadAllText(file));
        }
    }

    [Fact]
    public async Task RefusedHangUp_IsAWarning_WithTheStatusAndCode_AndARetryAtDebug()
    {
        var logs = new CapturingLoggerFactory(LogLevel.Debug);
        var api = new FakeTwilioApi()
            .Respond(HttpStatusCode.ServiceUnavailable)
            .Respond(HttpStatusCode.BadRequest, """{"code":21220,"message":"Call is not in-progress.","status":400}""");
        using var twilio = new TwilioCarrier(TwilioTestValues.Options(api, new TwilioCarrierOptions
        {
            AccountSid = TwilioTestValues.AccountSid,
            AuthToken = TwilioTestValues.AuthToken,
            LoggerFactory = logs
        }));

        Assert.False(await twilio.HangUpAsync(TwilioTestValues.CallSid));

        Assert.Single(logs.WithId(4203));
        CapturedLog refused = Assert.Single(logs.WithId(4201));
        Assert.Equal(LogLevel.Warning, refused.Level);
        Assert.Equal("HPD.Calls.Carriers.Twilio.TwilioCarrier", refused.Category);
        Assert.Equal(400, refused["HttpStatus"]);
        Assert.Equal(21220, refused["TwilioErrorCode"]);
    }

    [Fact]
    public async Task FailingStatusCallback_IsAWarning_AndTheCallbackStillAnswers204()
    {
        var logs = new CapturingLoggerFactory(LogLevel.Debug);
        var builder = new CarrierCallsBuilder { PublicBaseUrl = "https://example.ngrok.app" };
        using TwilioCarrier twilio = builder.AddTwilio(TwilioTestValues.Options(new FakeTwilioApi(), new TwilioCarrierOptions
        {
            AccountSid = TwilioTestValues.AccountSid,
            AuthToken = TwilioTestValues.AuthToken,
            LoggerFactory = logs,
            CallStatusChanged = _ => throw new InvalidOperationException("application bug")
        }));
        await using var host = new CallHost((_, _) => Task.CompletedTask);
        await using var endpoint = new CarrierCallEndpoint(host, builder.Build());
        KeyValuePair<string, string>[] form = [new("CallSid", TwilioTestValues.CallSid), new("CallStatus", "ringing")];

        CarrierHttpResponse response = await endpoint.HandleExtraWebhookAsync("twilio", "status", TwilioCarrierTests.Webhook(form, url: "https://example.ngrok.app/phone/twilio/status"));

        Assert.Equal(204, response.Status);
        CapturedLog failed = Assert.Single(logs.WithId(4200));
        Assert.Equal(LogLevel.Warning, failed.Level);
        Assert.IsType<InvalidOperationException>(failed.Exception);
        CapturedLog received = Assert.Single(logs.WithId(4206));
        Assert.Equal("ringing", received["Status"]);
    }

    [Fact]
    public async Task SecretScan_OfASignedDialWebhookStreamAndHangUp_FindsNoSecret_AndNoNumberAboveDebug()
    {
        var logs = new CapturingLoggerFactory(LogLevel.Trace);
        byte[] tokenKey = Enumerable.Range(1, 32).Select(i => (byte)(i * 7)).ToArray();
        await using TwilioDialTests.Harness harness = await TwilioDialTests.Harness.StartAsync(logs: logs, tokenKey: tokenKey);

        // Dial, the answered call's signed webhook and signed upgrade, audio, a status callback, and our REST hang-up.
        CarrierCall call = await harness.Twilio.DialAsync(new TwilioDialRequest { To = "+14158675309", From = "+18005551212", ReportProgress = true });
        Assert.Equal(204, (await harness.StatusAsync("ringing")).Status);
        string streamUrl = await harness.AnswerAsync("outbound-api", "+18005551212", "+14158675309");
        string streamToken = streamUrl[(streamUrl.LastIndexOf('/') + 1)..];
        await using FakeTwilio fake = harness.Stream(streamUrl, out Task running);
        await call.WaitForConnectedAsync().WaitAsync(TimeSpan.FromSeconds(5));
        fake.SendMedia(new short[160], 0, 1);
        fake.SendDtmf('5');
        await call.HangUpAsync();
        await running.WaitAsync(TimeSpan.FromSeconds(5));

        // A rejected forgery is logged too; its signature must not be.
        KeyValuePair<string, string>[] forgedForm = [new("CallSid", Dialed), new("CallStatus", "busy")];
        const string forgedSignature = "Zm9yZ2VkLXNpZ25hdHVyZS12YWx1ZQ==";
        Assert.Equal(403, (await harness.Endpoint.HandleExtraWebhookAsync("twilio", "status", TwilioCarrierTests.Webhook(forgedForm, url: "https://example.ngrok.app/phone/twilio/status", signature: forgedSignature))).Status);

        // The host logs the call as connected (1001) and ended (1002) on its own tasks, which the media stream does not
        // wait for: the scan is of the whole flow only once both are there.
        await TestAudio.WaitUntilAsync(() => logs.WithId(1001).Count == 1 && logs.WithId(1002).Count == 1, message: "The host did not log the call's connection and end.");

        string all = logs.AllText;
        Assert.True(logs.Entries.Count >= 10, $"Only {logs.Entries.Count} events were logged; the scan saw too little.");
        string[] secrets =
        [
            TwilioTestValues.AuthToken,
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{TwilioTestValues.AccountSid}:{TwilioTestValues.AuthToken}")),
            TwilioCarrier.ComputeSignature(TwilioTestValues.AuthToken, streamUrl, []),
            TwilioCarrier.ComputeSignature(TwilioTestValues.AuthToken, "https://example.ngrok.app/phone/twilio/status", [new("AccountSid", TwilioTestValues.AccountSid), new("CallSid", Dialed), new("CallStatus", "ringing"), new("Direction", "outbound-api")]),
            forgedSignature,
            streamToken,
            Convert.ToBase64String(tokenKey),
            Convert.ToHexString(tokenKey),
            Convert.ToHexString(tokenKey).ToLowerInvariant()
        ];
        foreach (string secret in secrets)
        {
            Assert.DoesNotContain(secret, all, StringComparison.Ordinal);
        }

        foreach (CapturedLog entry in logs.Entries.Where(entry => entry.Level > LogLevel.Debug))
        {
            Assert.DoesNotContain("4158675309", entry.AllText, StringComparison.Ordinal);
            Assert.DoesNotContain("8005551212", entry.AllText, StringComparison.Ordinal);
        }

        // The flow was logged where it should be: placed, answered, attached, statuses, hung up.
        Assert.Single(logs.WithId(4204));
        Assert.Single(logs.WithId(4013));
        Assert.Single(logs.WithId(4020));
        Assert.Single(logs.WithId(4207));
        Assert.Contains(logs.Entries, entry => entry.EventId.Id == 4010 && entry.Level == LogLevel.Warning);
    }

    [GeneratedRegex(@"\[LoggerMessage\((?<args>[^\]]*?)\)\]", RegexOptions.Singleline)]
    private static partial Regex LoggerMessageAttribute();

    [GeneratedRegex(@"\bEventId\s*=\s*(\d+)")]
    private static partial Regex EventIdArgument();

    [GeneratedRegex("\\bEventName\\s*=\\s*\"([^\"]+)\"")]
    private static partial Regex EventNameArgument();

    [GeneratedRegex(@"\bTrace\.Trace(Error|Warning|Information)\b|System\.Diagnostics\.Trace\.")]
    private static partial Regex TraceCall();
}

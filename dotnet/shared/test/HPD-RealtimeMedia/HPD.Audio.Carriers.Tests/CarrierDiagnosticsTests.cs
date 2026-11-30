#nullable enable

using System.Net.WebSockets;
using System.Text;
using System.Text.RegularExpressions;
using HPD.Audio.Calls;
using Microsoft.Extensions.Logging;

namespace HPD.Audio.Carriers.Tests;

/// <summary>
/// Logging, metrics, and startup warnings of the carrier package (T-S8 design 7.3, 8.1, 8.2): event ids from a scan of the
/// source, no leftover tracing, the configuration warnings, numbers kept out of Information logs, the rejection counter,
/// and the refusal counter.
/// </summary>
[Collection(TimingCollection.Name)]
public sealed partial class CarrierDiagnosticsTests
{
    private const string PublicBase = "https://public.example";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [Fact]
    public void EventIds_AreExplicitUniqueAndInThePackageRange()
    {
        List<(string File, int Id, string Name)> events = ScanEvents("HPD-Audio.Carriers");

        Assert.True(events.Count >= 25, $"Only {events.Count} log events were found; the scan is not reading the sources.");
        Assert.All(events, e => Assert.InRange(e.Id, 4000, 4199));
        Assert.Empty(events.GroupBy(e => e.Id).Where(g => g.Count() > 1).Select(g => $"{g.Key}: {string.Join(", ", g.Select(e => e.Name))}"));
        Assert.Empty(events.GroupBy(e => e.Name, StringComparer.Ordinal).Where(g => g.Count() > 1).Select(g => g.Key));
    }

    [Fact]
    public void NoSystemDiagnosticsTraceRemains()
    {
        foreach (string file in SourceTree.Files("HPD-Audio.Carriers"))
        {
            Assert.DoesNotMatch(TraceCall(), File.ReadAllText(file));
        }
    }

    [Fact]
    public async Task StartupWarnings_FireOnTheirConditions_AndOnlyThen()
    {
        await using AudioCallHost host = Host();

        CapturingLoggerFactory bare = Logs(host, new CarrierCallEndpointOptions { Carriers = [new FakeCarrier()] }, out _);
        CapturedLog noKey = Assert.Single(bare.WithId(4001));
        Assert.Equal(LogLevel.Warning, noKey.Level);
        Assert.Equal("CarrierNoTokenKey", noKey.EventId.Name);
        Assert.Equal("HPD.Audio.Carriers.CarrierCallEndpoint", noKey.Category);
        CapturedLog noBase = Assert.Single(bare.WithId(4002));
        Assert.Equal(LogLevel.Warning, noBase.Level);
        Assert.Equal("CarrierNoPublicBaseUrl", noBase.EventId.Name);
        Assert.Single(bare.WithId(4000));

        CapturingLoggerFactory configured = Logs(host, new CarrierCallEndpointOptions
        {
            Carriers = [new FakeCarrier()],
            PublicBaseUrl = PublicBase,
            TokenKey = Enumerable.Repeat((byte)7, 32).ToArray()
        }, out _);
        Assert.DoesNotContain(configured.Entries, entry => entry.Level >= LogLevel.Warning);

        CapturingLoggerFactory forwarded = Logs(host, new CarrierCallEndpointOptions { Carriers = [new FakeCarrier()], RequestUrlIsPublic = true }, out _);
        Assert.Single(forwarded.WithId(4001));
        Assert.Empty(forwarded.WithId(4002));
    }

    [Fact]
    public async Task Numbers_StayOutOfInformationLogs_UnlessLogCallerIdentity()
    {
        await using AudioCallHost host = Host();
        const string form = "CallId=CA1&AccountId=AC1&From=%2B15550100&To=%2B15550199";

        CapturingLoggerFactory quiet = Logs(host, Options(), out CarrierCallEndpoint endpoint, LogLevel.Information);
        await using (endpoint)
        {
            await endpoint.HandleWebhookAsync("fake", Webhook(form));
        }

        Assert.DoesNotContain("15550100", quiet.AllText, StringComparison.Ordinal);
        Assert.DoesNotContain("15550199", quiet.AllText, StringComparison.Ordinal);

        CapturingLoggerFactory debug = Logs(host, Options(), out endpoint, LogLevel.Debug);
        await using (endpoint)
        {
            await endpoint.HandleWebhookAsync("fake", Webhook(form));
        }

        CapturedLog answered = Assert.Single(debug.WithId(4013));
        Assert.Equal(LogLevel.Debug, answered.Level);
        Assert.Equal("+15550100", answered["From"]);

        CapturingLoggerFactory identity = Logs(host, Options(logCallerIdentity: true), out endpoint, LogLevel.Information);
        await using (endpoint)
        {
            await endpoint.HandleWebhookAsync("fake", Webhook(form));
        }

        CapturedLog shown = Assert.Single(identity.WithId(4014));
        Assert.Equal(LogLevel.Information, shown.Level);
        Assert.Equal("+15550199", shown["To"]);
    }

    [Fact]
    public async Task Rejections_AreCountedAndLogged_WithBoundedTags()
    {
        using var meters = new TestMeterFactory();
        using var recorder = new MeasurementRecorder(meters);
        await using AudioCallHost host = Host();
        var logs = new CapturingLoggerFactory(LogLevel.Debug);
        await using var endpoint = new CarrierCallEndpoint(host, Options(
            loggerFactory: logs,
            meterFactory: meters,
            answer: (call, _) => ValueTask.FromResult(call.CallId == "CA3" ? CarrierAnswer.Reject(CarrierRejectReason.Rejected) : CarrierAnswer.Connect())));

        await endpoint.HandleWebhookAsync("fake", Webhook("CallId=CA1", signed: false));
        await endpoint.HandleExtraWebhookAsync("fake", "status", Webhook("CallId=CA1", signed: false, path: "/status"));
        await endpoint.HandleWebhookAsync("fake", Webhook("CallId=CA3"));
        Assert.Equal(403, endpoint.AuthorizeMediaSocket("fake", "not-a-token", Upgrade("not-a-token"), out _)!.Status);

        IReadOnlyList<Measurement> rejected = recorder.Of("hpd.carrier.webhooks.rejected");
        Assert.Equal(
            ["invalid_signature", "invalid_signature", "rejected", "invalid_token"],
            rejected.Select(m => (string)m.Tags["reason"]!));
        Assert.All(rejected, m => Assert.Equal("fake", m.Tags["carrier"]));
        Assert.All(rejected, m => Assert.Equal(["carrier", "reason"], m.Tags.Keys.Order()));

        // The status callback's bad signature refused no call; the others did.
        IReadOnlyList<Measurement> refused = recorder.Of("hpd.calls.refused");
        Assert.Equal(["auth", "rejected", "auth"], refused.Select(m => (string)m.Tags["reason"]!));
        Assert.All(refused, m => Assert.Equal("fake", m.Tags["route"]));

        Assert.Equal(3, logs.WithId(4010).Count);
        Assert.All(logs.WithId(4010), log => Assert.Equal(LogLevel.Warning, log.Level));
        Assert.Single(logs.WithId(4012));
        Assert.DoesNotContain("not-a-token", logs.AllText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HostFull_AtTheWebhook_IsCountedAsHostFull_AndAtTheStreamByTheHost()
    {
        using var meters = new TestMeterFactory();
        using var recorder = new MeasurementRecorder(meters);
        await using var host = new AudioCallHost(
            async (_, ct) =>
            {
                try
                {
                    await Task.Delay(System.Threading.Timeout.Infinite, ct);
                }
                catch (OperationCanceledException)
                {
                }
            },
            new AudioCallHostOptions { MaxCalls = 1, MeterFactory = meters });
        var carrier = new FakeCarrier();
        await using var endpoint = new CarrierCallEndpoint(host, Options(carrier, meterFactory: meters));
        string late = Token(await endpoint.HandleWebhookAsync("fake", Webhook("CallId=CA2&AccountId=AC1")));
        string first = Token(await endpoint.HandleWebhookAsync("fake", Webhook("CallId=CA1&AccountId=AC1")));
        await using FakeCarrierPeer firstPeer = await StreamAsync(endpoint, first, "CA1");
        await TestAudio.WaitUntilAsync(() => host.ActiveCalls == 1);

        Assert.Equal("reject busy", (await endpoint.HandleWebhookAsync("fake", Webhook("CallId=CA3"))).Body);
        await using FakeCarrierPeer latePeer = await StreamAsync(endpoint, late, "CA2");
        await latePeer.Closed.WaitAsync(Timeout);

        Assert.Equal(["busy", "busy"], recorder.Of("hpd.carrier.webhooks.rejected").Select(m => (string)m.Tags["reason"]!));
        Assert.Equal(["host_full", "host_full"], recorder.Of("hpd.calls.refused").Select(m => (string)m.Tags["reason"]!));
    }

    [Fact]
    public async Task NoStart_IsCountedAsAnInvalidStream()
    {
        using var meters = new TestMeterFactory();
        using var recorder = new MeasurementRecorder(meters);
        await using AudioCallHost host = Host();
        await using var endpoint = new CarrierCallEndpoint(host, Options(meterFactory: meters, call: new CarrierAudioCallOptions { StartTimeout = TimeSpan.FromMilliseconds(100) }));
        string token = Token(await endpoint.HandleWebhookAsync("fake", Webhook("CallId=CA1&AccountId=AC1")));
        Assert.Null(endpoint.AuthorizeMediaSocket("fake", token, Upgrade(token), out CarrierMediaGrant? grant));
        (WebSocket server, WebSocket client) = LoopbackStream.CreateSocketPair();
        await using var peer = new FakeCarrierPeer(client);

        await endpoint.RunMediaSocketAsync(grant!, server).WaitAsync(Timeout);

        Assert.Equal("no_start", Assert.Single(recorder.Of("hpd.carrier.webhooks.rejected")).Tags["reason"]);
        Assert.Equal("invalid_stream", Assert.Single(recorder.Of("hpd.calls.refused")).Tags["reason"]);
    }

    [Fact]
    public async Task Dialing_IsLogged_AndARefusedDialIsCounted()
    {
        using var meters = new TestMeterFactory();
        using var recorder = new MeasurementRecorder(meters);
        var logs = new CapturingLoggerFactory(LogLevel.Information);
        await using var host = new AudioCallHost((_, _) => Task.CompletedTask, new AudioCallHostOptions { MaxCalls = 1 });
        var carrier = new FakeCarrier();
        await using var endpoint = new CarrierCallEndpoint(host, Options(carrier, loggerFactory: logs, meterFactory: meters));

        CarrierAudioCall call = await carrier.DialAsync();
        await Assert.ThrowsAsync<AudioCallException>(() => carrier.DialAsync().AsTask());
        Assert.True(carrier.Report("CA9", AudioCallFailure.RemoteBusy));
        await call.WaitForEndAsync().WaitAsync(Timeout);

        Assert.Equal("host_full", Assert.Single(recorder.Of("hpd.calls.refused")).Tags["reason"]);
        Assert.Single(logs.WithId(4034));
        CapturedLog failed = Assert.Single(logs.WithId(4031));
        Assert.Equal(AudioCallFailure.RemoteBusy, failed["Failure"]);
        Assert.DoesNotContain("15557654321", logs.AllText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CarrierHangUpFailure_IsLoggedAsAWarning_NotThrown()
    {
        var logs = new CapturingLoggerFactory(LogLevel.Debug);
        (WebSocket server, WebSocket client) = LoopbackStream.CreateSocketPair();
        await using var peer = new FakeCarrierPeer(client);
        peer.SendStart("CA2");
        var protocol = new FakeJsonProtocol();
        CarrierCallInfo info = await CarrierAudioCall.ReadStartAsync(server, protocol, Timeout);
        CarrierAudioCall call = CarrierAudioCall.Start(server, protocol, info, new CarrierAudioCallOptions { LoggerFactory = logs }, new ThrowingControl());

        await call.HangUpAsync();

        CapturedLog failure = Assert.Single(logs.WithId(4100));
        Assert.Equal(LogLevel.Warning, failure.Level);
        Assert.Equal("HPD.Audio.Carriers.CarrierAudioCall", failure.Category);
        Assert.Equal("CA2", failure["CallId"]);
        Assert.IsType<HttpRequestException>(failure.Exception);
    }

    internal static List<(string File, int Id, string Name)> ScanEvents(string project)
    {
        List<(string File, int Id, string Name)> events = [];
        foreach (string file in SourceTree.Files(project))
        {
            string text = File.ReadAllText(file);
            foreach (Match attribute in LoggerMessageAttribute().Matches(text))
            {
                string arguments = attribute.Groups["args"].Value;
                Match id = EventIdArgument().Match(arguments);
                Match name = EventNameArgument().Match(arguments);
                Assert.True(id.Success, $"{Path.GetFileName(file)}: a [LoggerMessage] without an explicit EventId: {arguments}");
                Assert.True(name.Success, $"{Path.GetFileName(file)}: a [LoggerMessage] without an EventName: {arguments}");
                events.Add((Path.GetFileName(file), int.Parse(id.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture), name.Groups[1].Value));
            }
        }

        return events;
    }

    private static AudioCallHost Host() => new(
        async (_, ct) =>
        {
            try
            {
                await Task.Delay(System.Threading.Timeout.Infinite, ct);
            }
            catch (OperationCanceledException)
            {
            }
        });

    private static CarrierCallEndpointOptions Options(
        FakeCarrier? carrier = null,
        ILoggerFactory? loggerFactory = null,
        System.Diagnostics.Metrics.IMeterFactory? meterFactory = null,
        Func<CarrierIncomingCall, CancellationToken, ValueTask<CarrierAnswer>>? answer = null,
        bool logCallerIdentity = false,
        CarrierAudioCallOptions? call = null) => new()
    {
        Carriers = [carrier ?? new FakeCarrier()],
        PublicBaseUrl = PublicBase,
        LoggerFactory = loggerFactory,
        MeterFactory = meterFactory,
        Answer = answer,
        LogCallerIdentity = logCallerIdentity,
        Call = call ?? new CarrierAudioCallOptions()
    };

    private static CapturingLoggerFactory Logs(AudioCallHost host, CarrierCallEndpointOptions options, out CarrierCallEndpoint endpoint, LogLevel level = LogLevel.Debug)
    {
        var logs = new CapturingLoggerFactory(level);
        endpoint = new CarrierCallEndpoint(host, new CarrierCallEndpointOptions
        {
            Carriers = options.Carriers,
            PublicBaseUrl = options.PublicBaseUrl,
            TokenKey = options.TokenKey,
            RequestUrlIsPublic = options.RequestUrlIsPublic,
            LogCallerIdentity = options.LogCallerIdentity,
            LoggerFactory = logs
        });
        return logs;
    }

    private static CarrierHttpRequest Webhook(string form, bool signed = true, string path = "")
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (signed)
        {
            headers["X-Fake-Signature"] = FakeCarrier.Sign(PublicBase + "/phone/fake" + path);
        }

        return new CarrierHttpRequest
        {
            Url = "http://localhost:5211/phone/fake" + path,
            Method = "POST",
            Headers = headers,
            ContentType = "application/x-www-form-urlencoded",
            Body = Encoding.UTF8.GetBytes(form)
        };
    }

    private static CarrierHttpRequest Upgrade(string token) => new()
    {
        Url = $"http://localhost:5211/phone/fake/media/{token}",
        Method = "GET",
        Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["X-Fake-Signature"] = FakeCarrier.Sign($"wss://public.example/phone/fake/media/{token}") }
    };

    private static string Token(CarrierHttpResponse response)
    {
        string url = response.Body!.Split(' ')[1];
        return url[(url.LastIndexOf('/') + 1)..];
    }

    private static Task<FakeCarrierPeer> StreamAsync(CarrierCallEndpoint endpoint, string token, string callId)
    {
        Assert.Null(endpoint.AuthorizeMediaSocket("fake", token, Upgrade(token), out CarrierMediaGrant? grant));
        (WebSocket server, WebSocket client) = LoopbackStream.CreateSocketPair();
        var peer = new FakeCarrierPeer(client);
        peer.SendStart(callId);
        _ = endpoint.RunMediaSocketAsync(grant!, server);
        return Task.FromResult(peer);
    }

    [GeneratedRegex(@"\[LoggerMessage\((?<args>[^\]]*?)\)\]", RegexOptions.Singleline)]
    private static partial Regex LoggerMessageAttribute();

    [GeneratedRegex(@"\bEventId\s*=\s*(\d+)")]
    private static partial Regex EventIdArgument();

    [GeneratedRegex("\\bEventName\\s*=\\s*\"([^\"]+)\"")]
    private static partial Regex EventNameArgument();

    [GeneratedRegex(@"\bTrace\.Trace(Error|Warning|Information)\b|System\.Diagnostics\.Trace\.")]
    private static partial Regex TraceCall();

    private sealed class ThrowingControl : ICarrierCallControl
    {
        public ValueTask<bool> HangUpAsync(CarrierCallInfo call, CancellationToken cancellationToken) =>
            ValueTask.FromException<bool>(new HttpRequestException("unreachable"));
    }
}

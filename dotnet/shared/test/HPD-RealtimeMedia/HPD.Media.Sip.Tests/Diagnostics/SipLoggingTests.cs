#nullable enable

using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
using HPD.Media.Sip.Tests.Sessions.Invite;
using HPD.Media.Sip.Tests.Transport;
using HPD.Media.Sip.Tests.Ua;
using Microsoft.Extensions.Logging;

namespace HPD.Media.Sip.Tests.Logging;

/// <summary>
/// Logging of the SIP stack (T-S8 design 8.1 and 11.1): stable event ids in the package's range, levels, categories,
/// representative warnings and errors, the message trace at Trace level, and the secret scan of a digest-authenticated run.
/// </summary>
public sealed partial class SipLoggingTests
{
    private const string Password = "Pa55-w0rd-NEVER-LOGGED";

    // ---- event ids: a scan of the source ----

    /// <summary>
    /// Every <c>[LoggerMessage]</c> under <c>src/HPD-Media.Sip</c> names an explicit event id in 2000-2999 and an event name,
    /// and no id or name repeats. The scan reads the attributes from the source files (no reflection), so a new event in any
    /// file is checked without updating a list here.
    /// </summary>
    [Fact]
    public void EventIdsAreExplicitUniqueAndInThePackageRange()
    {
        List<(string File, int Id, string Name)> events = [];
        foreach (string file in SourceFiles())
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

        Assert.True(events.Count >= 60, $"Only {events.Count} log events were found; the scan is not reading the sources.");
        Assert.All(events, e => Assert.InRange(e.Id, 2000, 2999));
        Assert.Empty(events.GroupBy(e => e.Id).Where(g => g.Count() > 1).Select(g => $"{g.Key}: {string.Join(", ", g.Select(e => e.Name))}"));
        Assert.Empty(events.GroupBy(e => e.Name, StringComparer.Ordinal).Where(g => g.Count() > 1).Select(g => g.Key));
    }

    [Fact]
    public void NoSystemDiagnosticsTraceRemainsInTheStack()
    {
        foreach (string file in SourceFiles())
        {
            string text = File.ReadAllText(file);
            Assert.DoesNotMatch(TraceCall(), text);
        }
    }

    // ---- representative warnings and errors ----

    [Fact]
    public async Task RepeatedRegistrationFailuresLogARetryAtDebugAndAWarningWithoutTheUserPart()
    {
        var logs = new CapturingLoggerFactory(LogLevel.Debug);
        var clock = new ConcurrentManualTime();
        await using StackHarness harness = StackHarness.Create(o => o with { LoggerFactory = logs }, clock);
        harness.Peer.Reply = m => m.Method == "REGISTER" ? [LoopPeer.Respond(m.Request, 500, "reg")] : [];
        SipRegistration registration = harness.Stack.CreateRegistration(new SipRegistrationOptions
        {
            Registrar = SipUri.Parse("sip:192.0.2.10"),
            AddressOfRecord = SipNameAddress.Parse("<sip:alice-5551234@example.com>"),
            Expires = TimeSpan.FromSeconds(600)
        });
        registration.JitterSource = () => 0.0;   // backoffs 30 s, 60 s
        Task start = registration.StartAsync().AsTask();
        await harness.PumpUntilAsync(() => start.IsCompleted);
        await Assert.ThrowsAsync<SipRegistrationException>(() => start);

        CapturedLog retry = Assert.Single(logs.WithId(2110));
        Assert.Equal(LogLevel.Debug, retry.Level);
        Assert.Equal("SipRegistrationRetryScheduled", retry.EventId.Name);
        Assert.Equal("HPD.Media.Sip.SipRegistration", retry.Category);
        Assert.Equal(500, retry["StatusCode"]);
        Assert.Equal(TimeSpan.FromSeconds(30), retry["RetryDelay"]);
        Assert.Empty(logs.WithId(2103));

        // The third failure in a row is reported to the operator.
        await harness.AdvanceAsync(TimeSpan.FromSeconds(31), TimeSpan.FromMilliseconds(500));
        await harness.PumpUntilAsync(() => registration.Failures == 2);
        await harness.AdvanceAsync(TimeSpan.FromSeconds(61), TimeSpan.FromMilliseconds(500));
        await harness.PumpUntilAsync(() => logs.WithId(2103).Count == 1);

        CapturedLog warning = Assert.Single(logs.WithId(2103));
        Assert.Equal(LogLevel.Warning, warning.Level);
        Assert.Equal("example.com", warning["Domain"]);
        Assert.Equal(3, warning["FailureCount"]);
        Assert.Equal(500, warning["StatusCode"]);
        Assert.DoesNotContain("5551234", warning.AllText, StringComparison.Ordinal);
        Assert.Equal(3, logs.WithId(2110).Count);
        AssertNoUrisAboveDebug(logs);
    }

    [Fact]
    public async Task TransactionTimeoutIsLoggedAtDebugWithMethodTimerAndCallId()
    {
        var logs = new CapturingLoggerFactory(LogLevel.Debug);
        var clock = new ConcurrentManualTime();
        await using StackHarness harness = StackHarness.Create(o => o with { LoggerFactory = logs }, clock);
        SipRequest request = harness.Stack.CreateRequest(SipMethod.Options, SipUri.Parse("sip:192.0.2.10"), SipNameAddress.Parse("<sip:a@example.com>"), SipNameAddress.Parse("<sip:192.0.2.10>"));
        Task<SipResponse> sending = harness.Stack.SendRequestAsync(request).AsTask();
        await harness.AdvanceAsync(TimeSpan.FromSeconds(33), TimeSpan.FromMilliseconds(250));
        await harness.PumpUntilAsync(() => sending.IsCompleted);
        Assert.Equal(408, (await sending).StatusCode);

        CapturedLog timeout = Assert.Single(logs.WithId(2310));
        Assert.Equal(LogLevel.Debug, timeout.Level);
        Assert.Equal("HPD.Media.Sip.SipTransactionLayer", timeout.Category);
        Assert.Equal(SipMethod.Options, timeout["Method"]);
        Assert.Equal(HPD.Media.Diagnostics.SipTransactionTimer.F, timeout["Timer"]);
        Assert.Equal(request.CallId, timeout["CallId"]);
    }

    [Fact]
    public async Task TlsCertificateRejectionIsLoggedAsAWarningWithTheExpectedName()
    {
        var logs = new CapturingLoggerFactory(LogLevel.Debug);
        X509Certificate2 certificate = TestCertificates.Issue("sip.example.test", dnsNames: ["sip.example.test"], addresses: [IPAddress.Loopback]);
        await using SipTransportManager server = SipTransportManager.Create(TransportTest.Options(TransportTest.Tls(certificate)));
        server.Start(new RecordingSink());
        await using SipTransportManager client = SipTransportManager.Create(TransportTest.Options(TransportTest.Udp()) with { LoggerFactory = logs });
        client.Start(new RecordingSink());
        var target = new SipSendTarget(SipTransportProtocol.Tls, server.Listeners[0].BoundEndPoint) { Host = "sip.example.test" };

        await Assert.ThrowsAsync<SipTransportException>(async () => await client.SendAsync(target, TransportTest.Bytes("x"), default));

        CapturedLog rejected = Assert.Single(logs.WithId(2202));
        Assert.Equal(LogLevel.Warning, rejected.Level);
        Assert.Equal("HPD.Media.Sip.SipTlsTransport", rejected.Category);
        Assert.Equal("sip.example.test", rejected["TlsHost"]);
        Assert.Equal(server.Listeners[0].BoundEndPoint, rejected["RemoteEndPoint"]);
        Assert.NotNull(rejected.Exception);
    }

    [Fact]
    public async Task ExecutorFaultWithoutAHandlerIsLoggedAsAnError()
    {
        var logs = new CapturingLoggerFactory();
        await using var executor = new SipSerialExecutor(16, TimeProvider.System, unhandledException: null, logger: logs.CreateLogger("HPD.Media.Sip.SipSerialExecutor"));
        Assert.True(executor.TryPost(static (_, _) => throw new InvalidOperationException("work item bug"), 0));
        await executor.InvokeAsync(static _ => ValueTask.CompletedTask);

        CapturedLog fault = Assert.Single(logs.WithId(2420));
        Assert.Equal(LogLevel.Error, fault.Level);
        Assert.Equal("SipExecutorWorkItemFailed", fault.EventId.Name);
        Assert.Equal("work item bug", fault.Exception!.Message);
        Assert.Equal(1, executor.FaultCount);
    }

    [Fact]
    public async Task ExecutorHandlerFailureIsLoggedAsAnErrorWithBothExceptions()
    {
        var logs = new CapturingLoggerFactory();
        await using var executor = new SipSerialExecutor(16, TimeProvider.System, _ => throw new FormatException("handler bug"), logs.CreateLogger("HPD.Media.Sip.SipSerialExecutor"));
        Assert.True(executor.TryPost(static (_, _) => throw new InvalidOperationException("work item bug"), 0));
        await executor.InvokeAsync(static _ => ValueTask.CompletedTask);

        CapturedLog fault = Assert.Single(logs.WithId(2421));
        Assert.Equal(LogLevel.Error, fault.Level);
        var both = Assert.IsType<AggregateException>(fault.Exception);
        Assert.Contains(both.InnerExceptions, e => e.Message == "work item bug");
        Assert.Contains(both.InnerExceptions, e => e.Message == "handler bug");
        Assert.Empty(logs.WithId(2420));
    }

    [Fact]
    public async Task DialogHandlerFailureThroughTheStackIsLoggedAsAWarning()
    {
        var logs = new CapturingLoggerFactory(LogLevel.Information);
        await using StackHarness harness = StackHarness.Create(o => o with { LoggerFactory = logs });
        harness.Stack.MapRequest(SipMethod.Message, (_, _) => throw new InvalidOperationException("application bug"));
        harness.SendToStack(StackHarness.Request("MESSAGE", callId: "log-handler"));
        Assert.Equal(500, (await harness.Peer.WaitForAsync(m => m.Status >= 200)).Status);
        await UaWait.UntilAsync(() => logs.WithId(2002).Count == 1);

        CapturedLog failure = Assert.Single(logs.WithId(2002));
        Assert.Equal(LogLevel.Warning, failure.Level);
        Assert.Equal("HPD.Media.Sip.SipStack", failure.Category);
        Assert.Equal(SipMethod.Message, failure["Method"]);
        Assert.Equal("log-handler", failure["CallId"]);
        Assert.Equal("application bug", failure.Exception!.Message);
    }

    [Fact]
    public void RateLimitHitIsLoggedOncePerSourcePerMinute()
    {
        var logs = new CapturingLoggerFactory();
        var clock = new ConcurrentManualTime();
        var limiter = new SipLimiter(new SipLimits { NewRequestsPerSecondPerSource = 10, NewRequestBurstPerSource = 5 }, clock)
        {
            Logger = logs.CreateLogger("HPD.Media.Sip.SipLimiter")
        };
        IPAddress source = IPAddress.Parse("198.51.100.7");
        for (int i = 0; i < 5; i++)
        {
            Assert.True(limiter.TryTake(SipLimitKind.NewRequests, source));
        }

        Assert.False(limiter.TryTake(SipLimitKind.NewRequests, source));
        Assert.False(limiter.TryTake(SipLimitKind.NewRequests, source));

        CapturedLog hit = Assert.Single(logs.WithId(2010));
        Assert.Equal(LogLevel.Warning, hit.Level);
        Assert.Equal("HPD.Media.Sip.SipLimiter", hit.Category);
        Assert.Equal(source, hit["RemoteAddress"]);
        Assert.Equal(SipLimitKind.NewRequests, hit["LimitKind"]);

        clock.Advance(TimeSpan.FromSeconds(61));
        while (limiter.TryTake(SipLimitKind.NewRequests, source))
        {
        }

        Assert.Equal(2, logs.WithId(2010).Count);
    }

    [Fact]
    public async Task PeerDownIsLoggedWithTheHostOnlyAndHealthChangesAtDebug()
    {
        var logs = new CapturingLoggerFactory(LogLevel.Debug);
        var clock = new ConcurrentManualTime();
        await using StackHarness harness = StackHarness.Create(o => o with { LoggerFactory = logs }, clock);
        SipOptionsPinger pinger = harness.Stack.CreateOptionsPinger(new SipOptionsPingerOptions
        {
            Target = SipUri.Parse("sip:+15551234567@192.0.2.10:5070"),
            Interval = TimeSpan.FromSeconds(10),
            Timeout = TimeSpan.FromSeconds(2),
            FailureThreshold = 2
        });
        await harness.AdvanceAsync(TimeSpan.FromSeconds(13), TimeSpan.FromMilliseconds(250));
        await harness.PumpUntilAsync(() => pinger.State == SipPeerHealth.Down);

        CapturedLog down = Assert.Single(logs.WithId(2150));
        Assert.Equal(LogLevel.Warning, down.Level);
        Assert.Equal("192.0.2.10:5070", down["Peer"]);
        Assert.Equal(2, down["FailureThreshold"]);
        Assert.DoesNotContain("5551234567", down.AllText, StringComparison.Ordinal);
        CapturedLog changed = Assert.Single(logs.WithId(2151));
        Assert.Equal(LogLevel.Debug, changed.Level);
        Assert.Equal(SipPeerHealth.Down, changed["Health"]);
        await pinger.DisposeAsync();
    }

    // ---- the message trace ----

    [Fact]
    public async Task MessagesAreLoggedAtTraceLevelUnderTheTraceCategory()
    {
        var logs = new CapturingLoggerFactory();
        await using StackHarness harness = StackHarness.Create(o => o with { LoggerFactory = logs });
        harness.SendToStack(StackHarness.Request("OPTIONS", callId: "trace-log-1"));
        await harness.Peer.WaitForAsync(m => m.Status == 200);
        await UaWait.UntilAsync(() => logs.WithId(2900).Count(e => SipTraceDirection.Sent.Equals(e["Direction"])) == 1);

        CapturedLog received = logs.WithId(2900).First(e => SipTraceDirection.Received.Equals(e["Direction"]));
        Assert.Equal(LogLevel.Trace, received.Level);
        Assert.Equal("HPD.Media.Sip.SipTrace", received.Category);
        Assert.Equal(StackHarness.PeerEndPoint, received["RemoteEndPoint"]);
        Assert.Equal(SipTransportProtocol.Udp, received["Protocol"]);
        Assert.StartsWith("OPTIONS sip:ua@192.0.2.1 SIP/2.0", (string)received["SipMessage"]!, StringComparison.Ordinal);
        CapturedLog sent = logs.WithId(2900).First(e => SipTraceDirection.Sent.Equals(e["Direction"]));
        Assert.StartsWith("SIP/2.0 200 ", (string)sent["SipMessage"]!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NoMessageIsLoggedWhenTheTraceLevelIsOff()
    {
        var logs = new CapturingLoggerFactory(LogLevel.Debug);
        await using StackHarness harness = StackHarness.Create(o => o with { LoggerFactory = logs });
        harness.SendToStack(StackHarness.Request("OPTIONS", callId: "trace-off"));
        await harness.Peer.WaitForAsync(m => m.Status == 200);
        Assert.Empty(logs.WithId(2900));
        Assert.Contains("HPD.Media.Sip.SipStack", logs.Categories);
        Assert.Contains("HPD.Media.Sip.SipTrace", logs.Categories);
    }

    [Fact]
    public async Task TheLoggedTraceIsRedactedEvenWhenTheHandlerRedactsNothing()
    {
        var logs = new CapturingLoggerFactory();
        var handlerEntries = new System.Collections.Concurrent.ConcurrentQueue<SipTraceEntry>();
        await using StackHarness harness = StackHarness.Create(o => o with { LoggerFactory = logs, Trace = handlerEntries.Enqueue, TraceRedaction = SipRedaction.None });
        harness.SendToStack(StackHarness.Request("OPTIONS", callId: "trace-nored", extraHeaders: "Authorization: Digest username=\"x\", realm=\"r\", nonce=\"n\", uri=\"sip:ua@192.0.2.1\", response=\"deadbeefcafe\""));
        await harness.Peer.WaitForAsync(m => m.Status == 200);
        await UaWait.UntilAsync(() => handlerEntries.Any(e => e.Direction == SipTraceDirection.Received) && logs.WithId(2900).Count > 0);

        // The handler asked for no redaction and gets it; the log never does.
        Assert.Contains("deadbeefcafe", handlerEntries.First(e => e.Direction == SipTraceDirection.Received).Text, StringComparison.Ordinal);
        CapturedLog logged = logs.WithId(2900).First(e => SipTraceDirection.Received.Equals(e["Direction"]));
        Assert.Contains("response=\"***\"", (string)logged["SipMessage"]!, StringComparison.Ordinal);
        Assert.All(logs.Entries, e => Assert.DoesNotContain("deadbeefcafe", e.AllText, StringComparison.Ordinal));
    }

    [Fact]
    public async Task AThrowingTraceHandlerIsLoggedOnce()
    {
        var logs = new CapturingLoggerFactory(LogLevel.Information);
        await using StackHarness harness = StackHarness.Create(o => o with { LoggerFactory = logs, Trace = _ => throw new InvalidOperationException("tracer bug") });
        harness.SendToStack(StackHarness.Request("OPTIONS", callId: "trace-throw-1"));
        harness.SendToStack(StackHarness.Request("OPTIONS", callId: "trace-throw-2"));
        await harness.Peer.WaitForCountAsync(m => m.Status == 200, 2);

        CapturedLog failure = Assert.Single(logs.WithId(2901));
        Assert.Equal(LogLevel.Warning, failure.Level);
        Assert.Equal("tracer bug", failure.Exception!.Message);
    }

    // ---- the secret scan ----

    /// <summary>
    /// A registration answered with a digest challenge and an INVITE challenged with 407, both with credentials, run with every
    /// category at Trace level: no event shows the password, a digest response, or a client nonce, while the trace did see
    /// the authorized requests (masked).
    /// </summary>
    [Fact]
    public async Task DigestAuthenticatedFlowsNeverLogSecrets()
    {
        var logs = new CapturingLoggerFactory();
        await using StackHarness harness = StackHarness.Create(o => o with { LoggerFactory = logs });
        int registers = 0;
        int invites = 0;
        harness.Peer.Reply = m =>
        {
            switch (m.Method)
            {
                case "REGISTER":
                    return Interlocked.Increment(ref registers) == 1
                        ? [LoopPeer.Respond(m.Request, 401, "reg", "WWW-Authenticate: Digest realm=\"example.com\", nonce=\"reg-nonce-1\", qop=\"auth\", algorithm=MD5")]
                        : [RegisterOk(m.Request)];
                case "INVITE":
                    return Interlocked.Increment(ref invites) == 1
                        ? [LoopPeer.Respond(m.Request, 407, "inv", "Proxy-Authenticate: Digest realm=\"example.com\", nonce=\"inv-nonce-1\", qop=\"auth\", algorithm=SHA-256")]
                        : [LoopPeer.Respond(m.Request, 486, "inv")];
                default:
                    return [];
            }
        };
        var credentials = new SipCredentials { UserName = "alice", Password = Password };

        SipRegistration registration = harness.Stack.CreateRegistration(new SipRegistrationOptions
        {
            Registrar = SipUri.Parse("sip:192.0.2.10"),
            AddressOfRecord = SipNameAddress.Parse("<sip:alice@example.com>"),
            Expires = TimeSpan.FromSeconds(600),
            Credentials = credentials
        });
        await registration.StartAsync().WithTimeout();
        Assert.Equal(SipRegistrationState.Registered, registration.State);

        SipInviteSession session = harness.Stack.CreateInvite(
            new SipInviteOptions
            {
                Target = SipUri.Parse("sip:bob@192.0.2.10"),
                From = SipNameAddress.Parse("<sip:alice@example.com>"),
                Credentials = [credentials]
            },
            new TestDescriptions("alice"));
        SipInviteOutcome outcome = await session.InviteAsync().AsTask().WithTimeout();
        Assert.Equal(486, outcome.StatusCode);
        await registration.DisposeAsync();
        await UaWait.UntilAsync(() => harness.Peer.Requests("REGISTER").Count() == 3);

        // The secrets that went on the wire.
        string registerAuthorization = harness.Peer.Requests("REGISTER").ElementAt(1).Request.Headers.Get("Authorization")!;
        string inviteAuthorization = harness.Peer.Requests("INVITE").ElementAt(1).Request.Headers.Get("Proxy-Authorization")!;
        string[] secrets =
        [
            Password,
            DigestParameter(registerAuthorization, "response"),
            DigestParameter(registerAuthorization, "cnonce"),
            DigestParameter(inviteAuthorization, "response"),
            DigestParameter(inviteAuthorization, "cnonce")
        ];
        Assert.All(secrets, secret => Assert.True(secret.Length >= 8, $"'{secret}' is too short to scan for."));

        // The trace saw the authorized requests, masked.
        await UaWait.UntilAsync(() => logs.WithId(2900).Count(e => ((string)e["SipMessage"]!).StartsWith("INVITE ", StringComparison.Ordinal)) >= 2);
        Assert.Contains(logs.WithId(2900), e => ((string)e["SipMessage"]!).Contains("Authorization: Digest username=\"alice\"", StringComparison.Ordinal) &&
                                                ((string)e["SipMessage"]!).Contains("response=\"***\"", StringComparison.Ordinal));
        Assert.Contains(logs.WithId(2900), e => ((string)e["SipMessage"]!).Contains("Proxy-Authorization: Digest username=\"alice\"", StringComparison.Ordinal));
        Assert.Contains(logs.Entries, e => e.EventId.Id == 2510);   // the challenged INVITE at Debug

        IReadOnlyList<CapturedLog> entries = logs.Entries;
        Assert.True(entries.Count > 10);
        foreach (CapturedLog entry in entries)
        {
            string text = entry.AllText;
            foreach (string secret in secrets)
            {
                Assert.False(text.Contains(secret, StringComparison.Ordinal), $"Event {entry.EventId} ({entry.Category}) logged a secret:\n{text}");
            }
        }

        AssertNoUrisAboveDebug(logs);
    }

    // ---- helpers ----

    private static string RegisterOk(SipRequest register)
    {
        var headers = register.Contact.Where(c => c.Expires != 0).Select(c => "Contact: " + c.Address).ToArray();
        return LoopPeer.Respond(register, 200, "reg", headers);
    }

    private static string DigestParameter(string header, string name)
    {
        Match match = Regex.Match(header, "(?:^|[ ,])" + name + "=\"?(?<value>[^\",]+)\"?", RegexOptions.CultureInvariant);
        Assert.True(match.Success, $"{name} is not in: {header}");
        return match.Groups["value"].Value;
    }

    /// <summary>Events at Information and above carry no SIP URI.</summary>
    private static void AssertNoUrisAboveDebug(CapturingLoggerFactory logs)
    {
        foreach (CapturedLog entry in logs.Entries.Where(e => e.Level >= LogLevel.Information))
        {
            Assert.DoesNotMatch(SipUriText(), entry.Message);
            Assert.All(entry.State, pair => Assert.IsNotType<SipUri>(pair.Value));
        }
    }

    private static IEnumerable<string> SourceFiles()
    {
        DirectoryInfo? current = new(AppContext.BaseDirectory);
        while (current is not null)
        {
            string candidate = Path.Combine(current.FullName, "dotnet", "shared", "src", "HPD-RealtimeMedia", "src", "HPD-Media.Sip");
            if (Directory.Exists(candidate))
            {
                string[] files = Directory.EnumerateFiles(candidate, "*.cs", SearchOption.AllDirectories)
                    .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal) &&
                                   !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
                    .ToArray();
                Assert.NotEmpty(files);
                return files;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate the HPD-Media.Sip sources from " + AppContext.BaseDirectory);
    }

    [GeneratedRegex(@"\[LoggerMessage\((?<args>[^\]]*?)\)\]", RegexOptions.Singleline)]
    private static partial Regex LoggerMessageAttribute();

    [GeneratedRegex(@"\bEventId\s*=\s*(\d+)")]
    private static partial Regex EventIdArgument();

    [GeneratedRegex("\\bEventName\\s*=\\s*\"([^\"]+)\"")]
    private static partial Regex EventNameArgument();

    [GeneratedRegex(@"\bTrace\.Trace(Error|Warning|Information)\b|System\.Diagnostics\.Trace\.")]
    private static partial Regex TraceCall();

    [GeneratedRegex(@"\bsips?:[^\s]+@")]
    private static partial Regex SipUriText();
}

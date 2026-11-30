#nullable enable

using System.Text.RegularExpressions;
using HPD.Audio.Calls;
using HPD.Audio.Sip.Tests.Calls;
using HPD.Audio.Sip.Tests.Endpoint;
using HPD.Media.Sip;
using Microsoft.Extensions.Logging;
using static HPD.Audio.Sip.Tests.Endpoint.EndpointKit;
using SipNameAddress = HPD.Media.Sip.SipNameAddress;

namespace HPD.Audio.Sip.Tests.Diagnostics;

/// <summary>
/// Logging of SIP endpoints and calls (T-S8 design 8.1 and 11.1): stable event ids in the package's range and no
/// <c>System.Diagnostics.Trace</c> left, trunk registration and lifecycle at Information, caller identity only at Debug
/// unless <see cref="SipEndpointOptions.LogCallerIdentity"/>, the logger factory reaching the stack, and the secret scan of a
/// digest-authenticated inbound call and a challenged outbound call.
/// </summary>
public sealed partial class SipEndpointLoggingTests
{
    private const string Password = "Tr-unk-Pa55-NEVER-LOGGED";

    // ---- event ids: a scan of the source ----

    /// <summary>
    /// Every <c>[LoggerMessage]</c> under <c>src/HPD-Audio.Sip</c> names an explicit event id in 3000-3299 and an event name,
    /// and no id or name repeats. The scan reads the attributes from the source files, so a new event in any file is checked
    /// without updating a list here.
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

        Assert.True(events.Count >= 40, $"Only {events.Count} log events were found; the scan is not reading the sources.");
        Assert.All(events, e => Assert.InRange(e.Id, 3000, 3299));
        Assert.Empty(events.GroupBy(e => e.Id).Where(g => g.Count() > 1).Select(g => $"{g.Key}: {string.Join(", ", g.Select(e => e.Name))}"));
        Assert.Empty(events.GroupBy(e => e.Name, StringComparer.Ordinal).Where(g => g.Count() > 1).Select(g => g.Key));
    }

    [Fact]
    public void NoSystemDiagnosticsTraceRemainsInTheSipPackage()
    {
        foreach (string file in SourceFiles())
        {
            Assert.DoesNotMatch(TraceCall(), File.ReadAllText(file));
        }
    }

    // ---- lifecycle and trunks ----

    [Fact]
    public async Task TrunkRegisteredAndUnregistered_AreInformation()
    {
        var logs = new CapturingLoggerFactory(LogLevel.Information);
        await using EndpointNode registrar = await StartRegistrarAsync(() => false);

        EndpointNode phone = await EndpointNode.StartAsync("phone", configure: o => o with
        {
            Name = "edge-2",
            LoggerFactory = logs,
            Trunks = [RegistrationTrunk(registrar.Port)]
        });
        try
        {
            await CallKit.EventuallyAsync(() => logs.WithId(3100).Count == 1, "the trunk registers");
            CapturedLog registered = Assert.Single(logs.WithId(3100));
            Assert.Equal(LogLevel.Information, registered.Level);
            Assert.Equal("edge-2", registered["Endpoint"]);
            Assert.Equal("pbx", registered["Trunk"]);
        }
        finally
        {
            await phone.DisposeAsync();
        }

        CapturedLog unregistered = Assert.Single(logs.WithId(3101));
        Assert.Equal(LogLevel.Information, unregistered.Level);
        Assert.Equal("pbx", unregistered["Trunk"]);
        Assert.Single(logs.WithId(3100));
        Assert.Single(logs.WithId(3001));
        Assert.Empty(logs.WithId(3103));
        AssertNoIdentityAboveDebug(logs);
    }

    [Fact]
    public async Task ALostRegistration_IsAWarningWithTheStatus()
    {
        var logs = new CapturingLoggerFactory(LogLevel.Information);
        int refuse = 0;
        await using EndpointNode registrar = await StartRegistrarAsync(() => Volatile.Read(ref refuse) == 1);
        await using EndpointNode phone = await EndpointNode.StartAsync("phone", configure: o => o with { LoggerFactory = logs, Trunks = [RegistrationTrunk(registrar.Port)] });
        await CallKit.EventuallyAsync(() => logs.WithId(3100).Count == 1, "the trunk registers");

        // The registrar refuses the refresh (due within 2 s): the registration is lost.
        Volatile.Write(ref refuse, 1);
        await CallKit.EventuallyAsync(() => logs.WithId(3103).Count == 1, "the registration is lost", TimeSpan.FromSeconds(15));
        CapturedLog lost = logs.WithId(3103)[0];
        Assert.Equal(LogLevel.Warning, lost.Level);
        Assert.Equal(503, lost["StatusCode"]);
        Assert.Equal("pbx", lost["Trunk"]);
    }

    [Fact]
    public async Task TheFirstRegistrationFailure_IsAWarningWithTheStatus()
    {
        var logs = new CapturingLoggerFactory(LogLevel.Information);
        await using EndpointNode registrar = await EndpointNode.StartAsync("registrar", configure: o => o with { Trunks = [LoopbackInbound()] });
        registrar.Endpoint.Stack.MapRequest(SipMethod.Register, (request, token) => request.RespondAsync(403, cancellationToken: token));

        await using EndpointNode phone = await EndpointNode.StartAsync("phone", configure: o => o with { LoggerFactory = logs, Trunks = [RegistrationTrunk(registrar.Port)] });

        await CallKit.EventuallyAsync(() => logs.WithId(3102).Count == 1, "the failure is logged");
        CapturedLog failed = logs.WithId(3102)[0];
        Assert.Equal(LogLevel.Warning, failed.Level);
        Assert.Equal(403, failed["StatusCode"]);
        Assert.Empty(logs.WithId(3100));
    }

    // ---- caller identity ----

    [Fact]
    public async Task CallerIdentity_IsLoggedAtDebugByDefault()
    {
        var logs = new CapturingLoggerFactory(LogLevel.Debug);
        await RunCallAsync(logs, logCallerIdentity: false);

        CapturedLog incoming = Assert.Single(logs.WithId(3150));
        Assert.Equal(LogLevel.Debug, incoming.Level);
        Assert.Equal("+15551110000", incoming["Caller"]);
        Assert.Equal("+15552220000", incoming["Called"]);
        Assert.Equal("sip:loopback", incoming["Route"]);
        CapturedLog outbound = Assert.Single(logs.WithId(3200));
        Assert.Equal(LogLevel.Debug, outbound.Level);
        Assert.Equal("sip:peer", outbound["Route"]);
        Assert.Equal(incoming["SipCallId"], outbound["SipCallId"]);
        AssertNoIdentityAboveDebug(logs);
    }

    [Fact]
    public async Task CallerIdentity_IsInformationWithLogCallerIdentity()
    {
        var logs = new CapturingLoggerFactory(LogLevel.Information);
        await RunCallAsync(logs, logCallerIdentity: true);

        Assert.Equal(LogLevel.Information, Assert.Single(logs.WithId(3150)).Level);
        Assert.Equal(LogLevel.Information, Assert.Single(logs.WithId(3200)).Level);
    }

    [Fact]
    public async Task CallerIdentity_IsNotWrittenAtInformationWithoutTheOption()
    {
        var logs = new CapturingLoggerFactory(LogLevel.Information);
        await RunCallAsync(logs, logCallerIdentity: false);

        Assert.Empty(logs.WithId(3150));
        Assert.Empty(logs.WithId(3200));
        AssertNoIdentityAboveDebug(logs);
    }

    // ---- the logger factory reaches the stack ----

    [Fact]
    public async Task TheLoggerFactoryReachesTheStack_UnlessTheStackOptionsSetOne()
    {
        var endpointLogs = new CapturingLoggerFactory(LogLevel.Trace);
        await using (EndpointNode node = await EndpointNode.StartAsync("logs", configure: o => o with { LoggerFactory = endpointLogs }))
        {
            Assert.Contains("HPD.Media.Sip.SipStack", endpointLogs.Categories);
            Assert.Contains("HPD.Audio.Sip.SipEndpoint", endpointLogs.Categories);
        }

        var ownLogs = new CapturingLoggerFactory(LogLevel.Trace);
        var stackLogs = new CapturingLoggerFactory(LogLevel.Trace);
        await using (EndpointNode node = await EndpointNode.StartAsync("logs", configure: o => o with { LoggerFactory = ownLogs, Stack = o.Stack! with { LoggerFactory = stackLogs } }))
        {
            Assert.Contains("HPD.Media.Sip.SipStack", stackLogs.Categories);
            Assert.DoesNotContain("HPD.Media.Sip.SipStack", ownLogs.Categories);
            Assert.Contains("HPD.Audio.Sip.SipEndpoint", ownLogs.Categories);
        }
    }

    // ---- the secret scan ----

    /// <summary>
    /// A call through a digest-authenticated inbound trunk: the caller's outbound INVITE is challenged (401), answered with
    /// credentials, verified, admitted, and hung up; then a retry with a wrong password is refused. Both endpoints and their
    /// stacks log at Trace level. No event shows the password, a digest response, or a client nonce, and no event at
    /// Information or above names a number or URI.
    /// </summary>
    [Fact]
    public async Task DigestAuthenticatedInboundAndChallengedOutboundCalls_NeverLogSecrets()
    {
        var logs = new CapturingLoggerFactory(LogLevel.Trace);
        SipCredentials credentials = Credentials("trunk-user", Password);
        await using EndpointNode callee = await EndpointNode.StartAsync("callee", configure: o => o with
        {
            LoggerFactory = logs,
            Trunks = [LoopbackInbound("authenticated", inbound => inbound with { Authentication = credentials })],
            // The test's own trace handler sees the credentials unmasked, to know what to scan for; the log is always redacted.
            Stack = o.Stack! with { TraceRedaction = SipRedaction.None }
        });
        await using EndpointNode caller = await EndpointNode.StartAsync("caller", configure: o => o with
        {
            LoggerFactory = logs,
            Trunks = [callee.TrunkTo(configure: outbound => outbound with { Credentials = credentials })]
        });
        await using EndpointNode wrong = await EndpointNode.StartAsync("wrong", configure: o => o with
        {
            LoggerFactory = logs,
            Trunks = [callee.TrunkTo(configure: outbound => outbound with { Credentials = Credentials("trunk-user", "a-wrong-password-123") })]
        });

        SipAudioCall call = await caller.Endpoint.PlaceCallAsync(Dial("+15552220000"));
        SipAudioCall atCallee = await callee.NextSipCallAsync();
        await call.WaitForConnectedAsync().WithTimeout();
        Assert.Equal("authenticated", atCallee.Info.Trunk?.Name);
        await call.HangUpAsync();
        await ClosedAsync(atCallee);

        SipAudioCall refused = await wrong.Endpoint.PlaceCallAsync(Dial("+15552220000"));
        Assert.Equal(AudioCallFailure.Declined, await OutcomeAsync(refused));
        Assert.Equal(403, refused.Termination?.StatusCode);
        await ClosedAsync(refused);

        // The secrets that went on the wire: every Authorization the callee received.
        List<string> secrets = [Password, "a-wrong-password-123"];
        foreach (string invite in callee.Received(text => text.StartsWith("INVITE ", StringComparison.Ordinal)))
        {
            foreach (Match header in Regex.Matches(invite, "Authorization: (?<value>Digest[^\r\n]+)"))
            {
                secrets.Add(DigestParameter(header.Groups["value"].Value, "response"));
                secrets.Add(DigestParameter(header.Groups["value"].Value, "cnonce"));
            }
        }

        Assert.True(secrets.Count >= 6, "both authenticated INVITEs were seen");
        Assert.All(secrets, secret => Assert.True(secret.Length >= 8, $"'{secret}' is too short to scan for."));

        IReadOnlyList<CapturedLog> entries = logs.Entries;
        Assert.Contains(entries, e => e.EventId.Id == 3157);   // the failed verification at Debug
        Assert.Contains(entries, e => e.EventId.Id == 2900);   // the stack's message trace at Trace
        Assert.True(entries.Count > 20);
        foreach (CapturedLog entry in entries)
        {
            string text = entry.AllText;
            foreach (string secret in secrets)
            {
                Assert.False(text.Contains(secret, StringComparison.Ordinal), $"Event {entry.EventId} ({entry.Category}) logged a secret:\n{text}");
            }
        }

        AssertNoIdentityAboveDebug(logs);
    }

    // ---- helpers ----

    private static async Task RunCallAsync(CapturingLoggerFactory logs, bool logCallerIdentity)
    {
        await using EndpointNode callee = await EndpointNode.StartAsync("callee", configure: o => o with
        {
            LoggerFactory = logs,
            LogCallerIdentity = logCallerIdentity,
            Trunks = [LoopbackInbound()]
        });
        await using EndpointNode caller = await EndpointNode.StartAsync("caller", configure: o => o with
        {
            LoggerFactory = logs,
            LogCallerIdentity = logCallerIdentity,
            Trunks = [callee.TrunkTo()]
        });

        SipAudioCall call = await caller.Endpoint.PlaceCallAsync(Dial("+15552220000"));
        SipAudioCall atCallee = await callee.NextSipCallAsync();
        await call.WaitForConnectedAsync().WithTimeout();
        await call.HangUpAsync();
        await ClosedAsync(atCallee);
    }

    /// <summary>A registrar that grants 2 s bindings, or answers 503 while <paramref name="refuse"/> says so.</summary>
    private static async Task<EndpointNode> StartRegistrarAsync(Func<bool> refuse)
    {
        EndpointNode registrar = await EndpointNode.StartAsync("registrar", configure: o => o with { Trunks = [LoopbackInbound()] });
        registrar.Endpoint.Stack.MapRequest(SipMethod.Register, async (request, token) =>
        {
            if (refuse())
            {
                await request.RespondAsync(503, cancellationToken: token);
                return;
            }

            bool removing = request.Request.Headers.Get("Expires") == "0";
            SipResponse ok = request.CreateResponse(200);
            foreach (SipContact contact in request.Request.Contact)
            {
                if (!removing && contact.Expires != 0)
                {
                    ok.Headers.Add(SipHeaderNames.Contact, contact.Address + ";expires=2");
                }
            }

            await request.SendResponseAsync(ok, token);
        });
        return registrar;
    }

    private static SipTrunk RegistrationTrunk(int registrarPort) => new()
    {
        Name = "pbx",
        Registration = new SipTrunkRegistration
        {
            Registrar = SipUri.Parse($"sip:127.0.0.1:{registrarPort}"),
            AddressOfRecord = SipNameAddress.Parse("<sip:+15553330000@pbx.test>"),
            Credentials = Credentials("1001", "x"),
            Expires = TimeSpan.FromSeconds(2)
        }
    };

    private static string DigestParameter(string header, string name)
    {
        Match match = Regex.Match(header, "(?:^|[ ,])" + name + "=\"?(?<value>[^\",]+)\"?", RegexOptions.CultureInvariant);
        Assert.True(match.Success, $"{name} is not in: {header}");
        return match.Groups["value"].Value;
    }

    /// <summary>Events at Information and above carry no SIP URI and no phone number.</summary>
    private static void AssertNoIdentityAboveDebug(CapturingLoggerFactory logs)
    {
        foreach (CapturedLog entry in logs.Entries.Where(e => e.Level >= LogLevel.Information && e.EventId.Id is not (3150 or 3200)))
        {
            Assert.DoesNotMatch(SipUriText(), entry.Message);
            Assert.DoesNotMatch(PhoneNumberText(), entry.Message);
            Assert.All(entry.State, pair => Assert.IsNotType<SipUri>(pair.Value));
        }
    }

    private static IEnumerable<string> SourceFiles()
    {
        DirectoryInfo? current = new(AppContext.BaseDirectory);
        while (current is not null)
        {
            string candidate = Path.Combine(current.FullName, "dotnet", "shared", "src", "HPD-RealtimeMedia", "src", "HPD-Audio.Sip");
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

        throw new DirectoryNotFoundException("Could not locate the HPD-Audio.Sip sources from " + AppContext.BaseDirectory);
    }

    [GeneratedRegex(@"\[LoggerMessage\((?<args>[^\]]*?)\)\]", RegexOptions.Singleline)]
    private static partial Regex LoggerMessageAttribute();

    [GeneratedRegex(@"\bEventId\s*=\s*(\d+)")]
    private static partial Regex EventIdArgument();

    [GeneratedRegex("\\bEventName\\s*=\\s*\"([^\"]+)\"")]
    private static partial Regex EventNameArgument();

    [GeneratedRegex(@"\bTrace\.Trace(Error|Warning|Information)\b|System\.Diagnostics\.Trace\.")]
    private static partial Regex TraceCall();

    [GeneratedRegex(@"\b(sips?|tel):[^\s]*\d|\bsips?:[^\s]+@")]
    private static partial Regex SipUriText();

    [GeneratedRegex(@"\+\d{8,15}")]
    private static partial Regex PhoneNumberText();
}

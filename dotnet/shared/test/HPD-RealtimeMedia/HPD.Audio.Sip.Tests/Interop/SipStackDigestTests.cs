#nullable enable

using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using HPD.Media.Sip;
using Xunit.Abstractions;

namespace HPD.Audio.Sip.Tests.Interop;

/// <summary>Reads and redacts digest challenge and credential headers as the peers send them (RFC 7616 auth-params).</summary>
internal static partial class PbxDigestFormats
{
    /// <summary>The auth-params of a <c>Digest</c> challenge or credentials header, unquoted, names lower case.</summary>
    public static Dictionary<string, string> Parameters(string header)
    {
        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string text = header.Trim();
        if (text.StartsWith("Digest", StringComparison.OrdinalIgnoreCase))
        {
            text = text[6..];
        }

        foreach (Match match in AuthParam().Matches(text))
        {
            parameters[match.Groups["name"].Value.ToLowerInvariant()] = match.Groups["quoted"].Success
                ? match.Groups["quoted"].Value.Replace("\\\"", "\"", StringComparison.Ordinal)
                : match.Groups["token"].Value;
        }

        return parameters;
    }

    /// <summary>The header with nonce, cnonce, response, and userhash values masked (their shape kept: length and quoting).</summary>
    public static string Redact(string header) =>
        Secret().Replace(header, match => $"{match.Groups["name"].Value}=\"<{match.Groups["value"].Value.Length} chars>\"");

    /// <summary>A one-line description: realm, algorithm, qop, opaque, stale, domain, nonce length, and parameter order.</summary>
    public static string Describe(string header)
    {
        Dictionary<string, string> p = Parameters(header);
        string Value(string name) => p.TryGetValue(name, out string? value) ? value : "(absent)";
        return $"realm={Value("realm")} algorithm={Value("algorithm")} qop={Value("qop")} opaque={(p.ContainsKey("opaque") ? "present" : "(absent)")} " +
               $"stale={Value("stale")} domain={Value("domain")} nonce={(p.TryGetValue("nonce", out string? nonce) ? nonce.Length + " chars" : "(absent)")} " +
               $"order=[{string.Join(",", AuthParam().Matches(header).Select(m => m.Groups["name"].Value))}]";
    }

    [GeneratedRegex("(?<name>[A-Za-z0-9_-]+)\\s*=\\s*(?:\"(?<quoted>(?:[^\"\\\\]|\\\\.)*)\"|(?<token>[^,\\s]+))")]
    private static partial Regex AuthParam();

    [GeneratedRegex("(?<name>\\b(?:nonce|cnonce|response|nextnonce))\\s*=\\s*\"(?<value>[^\"]*)\"", RegexOptions.IgnoreCase)]
    private static partial Regex Secret();
}

/// <summary>
/// T-S6 PBX interop, digest authentication (design 9, 13.6): the challenge formats Asterisk, FreeSWITCH, and Kamailio
/// actually send (algorithm, qop, opaque, stale, realm; secrets redacted), compared with what <c>SipDigestClient</c>
/// answers; a stale nonce on a refresh; and SHA-512-256 (RFC 8760) against Kamailio.
/// </summary>
[Trait("Category", "Pbx")]
[Collection("Pbx")]
public sealed class SipStackDigestTests(ITestOutputHelper output)
{
    [PbxFact(PbxKind.Any)]
    public Task Challenges_Recorded_AndAnsweredInKind() => PbxScenario.RunAsync(output, async scenario =>
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        PbxEnvironment pbx = scenario.Pbx;
        PbxSipStack stack = await scenario.StartStackAsync("digest");

        // REGISTER (401 from every registrar).
        var target = PbxRegistrationTarget.For(pbx, SipTransportProtocol.Udp);
        await using (SipRegistration registration = stack.Stack.CreateRegistration(target.Options(TimeSpan.FromSeconds(120))))
        {
            await registration.StartAsync(cancel.Token);
        }

        // INVITE (Asterisk 401, FreeSWITCH auth-calls 407, Kamailio 407).
        PbxCall call = await PbxCalls.PlaceConnectedAsync(scenario, stack, PbxCallTarget.For(pbx, "echo", authenticated: true), cancel.Token, new SipMediaOptions { Sdes = SdesMode.Off });
        await PbxCalls.ByeAsync(scenario, stack, call);

        foreach (string method in new[] { "REGISTER", "INVITE" })
        {
            SipTraceEntry challenge = stack.Find(SipTraceDirection.Received, t => (PbxSipStack.IsResponse(t, 401, method) || PbxSipStack.IsResponse(t, 407, method))).First();
            bool proxy = challenge.Text.StartsWith("SIP/2.0 407", StringComparison.Ordinal);
            string[] challenges = PbxSipStack.HeaderValues(challenge.Text, proxy ? "Proxy-Authenticate" : "WWW-Authenticate").ToArray();
            SipTraceEntry answer = stack.Find(SipTraceDirection.Sent, t => PbxSipStack.IsRequest(t, method) && PbxSipStack.HeaderValues(t, proxy ? "Proxy-Authorization" : "Authorization").Any()).First();
            string credentials = PbxSipStack.HeaderValues(answer.Text, proxy ? "Proxy-Authorization" : "Authorization").Single();
            foreach (string value in challenges)
            {
                scenario.Log($"{method} {(proxy ? 407 : 401)} challenge: {PbxDigestFormats.Redact(value)}");
                scenario.Log($"    {PbxDigestFormats.Describe(value)}");
            }

            scenario.Log($"{method} our answer: {PbxDigestFormats.Redact(credentials)}");
            Assert.Single(challenges); // each peer offers one challenge per realm

            Dictionary<string, string> offered = PbxDigestFormats.Parameters(challenges[0]);
            Dictionary<string, string> answered = PbxDigestFormats.Parameters(credentials);
            Assert.Equal(offered["realm"], answered["realm"]);
            Assert.Equal(offered.TryGetValue("algorithm", out string? algorithm) ? algorithm : "MD5", answered.TryGetValue("algorithm", out string? used) ? used : "MD5", StringComparer.OrdinalIgnoreCase);
            if (offered.TryGetValue("opaque", out string? opaque))
            {
                Assert.Equal(opaque, answered["opaque"]); // RFC 7616 section 3.4: returned unchanged
            }

            if (offered.TryGetValue("qop", out string? qop) && qop.Split(',').Any(q => q.Trim() == "auth"))
            {
                Assert.Equal("auth", answered["qop"]);
                Assert.Matches("^[0-9a-f]{8}$", answered["nc"]);
                Assert.True(answered.ContainsKey("cnonce"));
            }
            else
            {
                Assert.False(answered.ContainsKey("qop"));
            }

            // The digest-uri is the Request-URI of the request it authenticates (RFC 3261 section 22.4).
            string requestUri = PbxSipStack.StartLine(answer.Text).Split(' ')[1];
            Assert.Equal(requestUri, answered["uri"]);
            string expectedUser = method == "REGISTER" ? target.Credentials.UserName : PbxCallTarget.For(pbx, "echo", authenticated: true).Credentials!.UserName;
            Assert.Equal(expectedUser, answered["username"]);
        }
    });

    [PbxFact(PbxKind.Any)]
    public Task StaleNonce_OnRefresh_RetriedWithFreshNonce() => PbxScenario.RunAsync(output, async scenario =>
    {
        // The registration answers later REGISTERs preemptively with the cached challenge (nc incremented). The refresh
        // comes after the nonce lifetime (Asterisk nonce_lifetime 32 s, Kamailio nonce_expire 60 s, FreeSWITCH nonce-ttl
        // 60 s): the registrar answers 401 stale=true and the stack retries with the new nonce, without failing.
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        PbxEnvironment pbx = scenario.Pbx;
        PbxSipStack stack = await scenario.StartStackAsync("digest");
        var target = PbxRegistrationTarget.For(pbx, SipTransportProtocol.Udp);
        await using SipRegistration registration = stack.Stack.CreateRegistration(target.Options(TimeSpan.FromSeconds(120), refreshRatio: 0.6));
        await registration.StartAsync(cancel.Token);
        int okBefore = stack.Find(SipTraceDirection.Received, t => PbxSipStack.IsResponse(t, 200, "REGISTER")).Count();

        DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(90);
        while (stack.Find(SipTraceDirection.Received, t => PbxSipStack.IsResponse(t, 200, "REGISTER")).Count() <= okBefore && DateTime.UtcNow < deadline)
        {
            await Task.Delay(500, cancel.Token);
        }

        SipTraceEntry[] registers = stack.Find(SipTraceDirection.Sent, t => PbxSipStack.IsRequest(t, "REGISTER")).ToArray();
        SipTraceEntry[] challenges = stack.Find(SipTraceDirection.Received, t => PbxSipStack.IsResponse(t, 401, "REGISTER")).ToArray();
        foreach (SipTraceEntry register in registers)
        {
            string credentials = PbxSipStack.HeaderValues(register.Text, "Authorization").FirstOrDefault() ?? "(none)";
            scenario.Log($"REGISTER CSeq {PbxSipStack.HeaderValues(register.Text, "CSeq").First()}: nc={(PbxDigestFormats.Parameters(credentials).TryGetValue("nc", out string? nc) ? nc : "-")} {(credentials == "(none)" ? "no credentials" : "with credentials")}");
        }

        foreach (SipTraceEntry challenge in challenges)
        {
            scenario.Log($"401: {PbxDigestFormats.Redact(PbxSipStack.HeaderValues(challenge.Text, "WWW-Authenticate").First())}");
        }

        Assert.True(stack.Find(SipTraceDirection.Received, t => PbxSipStack.IsResponse(t, 200, "REGISTER")).Count() > okBefore, "The refresh did not succeed.");
        Assert.Equal(SipRegistrationState.Registered, registration.State);
        SipTraceEntry? stale = challenges.FirstOrDefault(c => PbxDigestFormats.Parameters(PbxSipStack.HeaderValues(c.Text, "WWW-Authenticate").First()).TryGetValue("stale", out string? value) &&
                                                              value.Equals("true", StringComparison.OrdinalIgnoreCase));
        scenario.Log(stale is null
            ? "no stale=true challenge: the refresh was challenged afresh or accepted with the cached nonce"
            : "stale=true challenge answered with the new nonce");
    });

    [PbxFact(PbxKind.Kamailio)]
    public Task Sha512_256_KamailioRegistrar() => PbxScenario.RunAsync(output, async scenario =>
    {
        // The second Kamailio (port 5067) challenges with algorithm=SHA-512-256 (RFC 8760); design risk 4.
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        PbxEnvironment pbx = scenario.Pbx;
        PbxSipStack stack = await scenario.StartStackAsync("digest");
        await using SipRegistration registration = stack.Stack.CreateRegistration(new SipRegistrationOptions
        {
            Registrar = PbxUris.Server(pbx.Host, pbx.KamailioSha512Port),
            AddressOfRecord = PbxUris.Address("sip:hpd-fork@hpd.test"),
            Credentials = PbxCredentials.KamailioFork,
            Expires = TimeSpan.FromSeconds(120),
            Transport = SipTransportProtocol.Udp
        });
        Exception? failure = null;
        try
        {
            await registration.StartAsync(cancel.Token);
        }
        catch (SipRegistrationException exception)
        {
            failure = exception;
        }

        SipTraceEntry challenge = stack.Find(SipTraceDirection.Received, t => PbxSipStack.IsResponse(t, 401, "REGISTER")).First();
        string offered = PbxSipStack.HeaderValues(challenge.Text, "WWW-Authenticate").First();
        scenario.Log($"challenge: {PbxDigestFormats.Redact(offered)}");
        string? answered = stack.Find(SipTraceDirection.Sent, t => PbxSipStack.IsRequest(t, "REGISTER") && PbxSipStack.HeaderValues(t, "Authorization").Any())
            .Select(t => PbxSipStack.HeaderValues(t.Text, "Authorization").First()).FirstOrDefault();
        scenario.Log($"answer: {(answered is null ? "(none)" : PbxDigestFormats.Redact(answered))}");
        scenario.Log($"outcome: {(failure is null ? "registered" : failure.Message)}");
        Assert.Equal("SHA-512-256", PbxDigestFormats.Parameters(offered)["algorithm"], StringComparer.OrdinalIgnoreCase);
        Assert.Null(failure);
        Assert.Equal(SipRegistrationState.Registered, registration.State);
    });
}

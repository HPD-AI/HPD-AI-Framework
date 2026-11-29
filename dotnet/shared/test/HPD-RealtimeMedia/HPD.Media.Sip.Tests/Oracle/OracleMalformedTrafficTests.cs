#nullable enable

using System.Text;
using HPD.Media.Tests.Shared.Sip;

namespace HPD.Media.Sip.Tests.Oracle;

/// <summary>
/// RFC 4475 messages and malformed traffic sent over a real UDP socket to the stack (design sections 3.2, 3.6, 6.4,
/// 10.6, 12.1): each gets the response the design names, 400, 505, 420, 416, 415 and the rest, or is dropped, and the
/// stack keeps serving afterwards. The expectations are written from the design and the RFCs, not from the stack's own
/// parser tests; responses are read from the wire.
/// </summary>
public sealed class OracleMalformedTrafficTests
{
    /// <summary>What the stack does with a message.</summary>
    public enum Outcome
    {
        /// <summary>A final response with the expected status.</summary>
        Respond,

        /// <summary>An INVITE that reaches the application's INVITE handler (the test rejects it 486).</summary>
        Invite,

        /// <summary>Nothing is sent back.</summary>
        Drop
    }

    /// <summary>Every RFC 4475 message (plus the archive's extra <c>test.dat</c>) with design 3.6's outcome.</summary>
    public static TheoryData<string, Outcome, int> Rfc4475Messages => new()
    {
        { "wsinv", Outcome.Respond, 481 },        // 3.1.1.1 parses; its To tag names a dialog that does not exist (design 7.2)
        { "intmeth", Outcome.Respond, 501 },      // 3.1.1.2 unknown extension method
        { "esc01", Outcome.Invite, 0 },           // 3.1.1.3
        { "escnull", Outcome.Respond, 405 },      // 3.1.1.4 REGISTER is not served by a UA
        { "esc02", Outcome.Respond, 501 },        // 3.1.1.5 RE%47IST%45R is not REGISTER
        { "lwsdisp", Outcome.Respond, 200 },      // 3.1.1.6 OPTIONS
        { "longreq", Outcome.Invite, 0 },         // 3.1.1.7
        { "dblreq", Outcome.Respond, 405 },       // 3.1.1.8 first REGISTER only
        { "semiuri", Outcome.Respond, 200 },      // 3.1.1.9
        { "transports", Outcome.Respond, 200 },   // 3.1.1.10
        { "mpart01", Outcome.Respond, 405 },      // 3.1.1.11 MESSAGE without a handler
        { "unreason", Outcome.Drop, 0 },          // 3.1.1.12 a response matching no transaction
        { "noreason", Outcome.Drop, 0 },          // 3.1.1.13
        // badinv01 (3.1.2.1, 400) has its own test below: the stack sends nothing (a stack bug, reported).
        { "clerr", Outcome.Respond, 400 },        // 3.1.2.2 body shorter than Content-Length on UDP
        { "ncl", Outcome.Respond, 400 },          // 3.1.2.3 negative Content-Length
        { "scalar02", Outcome.Respond, 400 },     // 3.1.2.4
        { "scalarlg", Outcome.Drop, 0 },          // 3.1.2.5 a response is never answered
        { "quotbal", Outcome.Respond, 400 },      // 3.1.2.6
        { "ltgtruri", Outcome.Respond, 400 },     // 3.1.2.7
        { "lwsruri", Outcome.Respond, 400 },      // 3.1.2.8
        { "lwsstart", Outcome.Respond, 400 },     // 3.1.2.9
        { "trws", Outcome.Respond, 400 },         // 3.1.2.10
        { "escruri", Outcome.Respond, 400 },      // 3.1.2.11
        { "baddate", Outcome.Invite, 0 },         // 3.1.2.12 Date is parsed lazily
        { "regbadct", Outcome.Respond, 405 },     // 3.1.2.13
        { "badaspec", Outcome.Respond, 400 },     // 3.1.2.14
        { "baddn", Outcome.Respond, 400 },        // 3.1.2.15
        { "badvers", Outcome.Respond, 505 },      // 3.1.2.16
        { "mismatch01", Outcome.Respond, 400 },   // 3.1.2.17
        { "mismatch02", Outcome.Respond, 501 },   // 3.1.2.18 RFC 4475 prefers 501, accepts 400 (design 3.6 lists 400)
        { "bigcode", Outcome.Drop, 0 },           // 3.1.2.19
        { "badbranch", Outcome.Respond, 400 },    // 3.2.1 branch is only the magic cookie (decision 17)
        { "insuf", Outcome.Respond, 400 },        // 3.3.1 missing mandatory headers
        { "unkscm", Outcome.Respond, 416 },       // 3.3.2
        { "novelsc", Outcome.Respond, 416 },      // 3.3.3
        { "unksm2", Outcome.Respond, 405 },       // 3.3.4
        { "bext01", Outcome.Respond, 420 },       // 3.3.5
        { "invut", Outcome.Respond, 415 },        // 3.3.6
        { "regaut01", Outcome.Respond, 405 },     // 3.3.7
        { "multi01", Outcome.Respond, 400 },      // 3.3.8
        { "mcl01", Outcome.Respond, 400 },        // 3.3.9
        { "bcast", Outcome.Drop, 0 },             // 3.3.10
        { "zeromf", Outcome.Respond, 200 },       // 3.3.11 Max-Forwards 0 is processed by a UA (decision 21)
        { "cparam01", Outcome.Respond, 405 },     // 3.3.12
        { "cparam02", Outcome.Respond, 405 },     // 3.3.13
        { "regescrt", Outcome.Respond, 405 },     // 3.3.14
        { "sdp01", Outcome.Respond, 406 },        // 3.3.15 Accept excludes every answer type
        { "inv2543", Outcome.Invite, 0 },         // 3.4.1 RFC 2543 INVITE without branch
        { "test", Outcome.Drop, 0 },              // archive extra: no SIP version and no Via
    };

    [Theory]
    [MemberData(nameof(Rfc4475Messages))]
    public async Task Rfc4475MessageOverTheWire(string name, Outcome outcome, int status)
    {
        byte[] original = await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "Messages", "TestData", "Rfc4475", name + ".dat"));
        await using OracleRig rig = await OracleRig.StartAsync(o => o with { Timers = OracleRig.FastTimers });
        byte[] bytes = ScriptedSipPeer.ReaddressTopVia(original, rig.Peer.LocalEndPoint);
        await rig.Peer.SendRawAsync(bytes, rig.To);

        switch (outcome)
        {
            case Outcome.Respond:
                ScriptedSipDatagram response = await FinalResponseAsync(rig);
                Assert.True(status == response.Status, $"{name}: expected {status}, got {response.StartLine}");
                AssertResponseExtras(name, response);
                break;

            case Outcome.Invite:
                await rig.Peer.TakeDatagramAsync(d => d.Status == 100);
                SipIncomingInvite invite = await rig.NextInviteAsync();
                Assert.Equal("INVITE", invite.Request.Method.Name);
                await invite.RejectAsync(486);
                ScriptedSipDatagram busy = await FinalResponseAsync(rig);
                Assert.Equal(486, busy.Status);
                if (SipWireMessage.TryParse(bytes, out SipWireMessage? request, out _) && busy.Message is { } final)
                {
                    await rig.SendAsync(rig.Peer.CreateAck(request!, final));
                }

                break;

            case Outcome.Drop:
                IReadOnlyList<ScriptedSipDatagram> sent = await CollectAnyAsync(rig, TimeSpan.FromMilliseconds(500));
                Assert.True(sent.Count == 0, $"{name}: expected silence, got {string.Join(", ", sent.Select(d => d.StartLine))}");
                break;
        }

        // Responses are never answered (design 12.1), and the stack keeps serving.
        Assert.DoesNotContain(rig.Peer.Captured, d => d.Message is { IsRequest: true });
        await rig.AssertHealthyAsync();
    }

    /// <summary>Hand-written malformed and unclaimed requests: design 3.2's validation rules and 10.6's core responder.</summary>
    public static TheoryData<string, Outcome, int> CraftedMessages => new()
    {
        { "unknown-method", Outcome.Respond, 501 },
        { "subscribe-no-handler", Outcome.Respond, 405 },
        { "message-no-handler", Outcome.Respond, 405 },
        { "bye-unknown-dialog", Outcome.Respond, 481 },
        { "options-require-unknown", Outcome.Respond, 420 },
        { "invite-require-unknown", Outcome.Respond, 420 },
        { "ack-unknown-dialog", Outcome.Drop, 0 },
        { "version-3", Outcome.Respond, 505 },
        { "http-request-uri", Outcome.Respond, 416 },
        { "invite-text-body", Outcome.Respond, 415 },
        { "invite-gzip-body", Outcome.Respond, 415 },
        { "missing-call-id", Outcome.Respond, 400 },
        { "duplicate-cseq", Outcome.Respond, 400 },
        { "cseq-method-mismatch", Outcome.Respond, 400 },
        { "content-length-too-long", Outcome.Respond, 400 },
        { "max-forwards-zero", Outcome.Respond, 200 },
        { "unknown-header-binary", Outcome.Respond, 200 },
        { "stray-response", Outcome.Drop, 0 },
        { "garbage", Outcome.Drop, 0 },
        { "crlf-keepalive", Outcome.Drop, 0 },
        { "linphone-ping", Outcome.Drop, 0 },
        { "start-line-only", Outcome.Drop, 0 },
        { "oversized-header-line", Outcome.Respond, -1 },   // 400 or 513 (design 3.3: limits produce one of them)
    };

    [Theory]
    [MemberData(nameof(CraftedMessages))]
    public async Task CraftedMessageOverTheWire(string name, Outcome outcome, int status)
    {
        await using OracleRig rig = await OracleRig.StartAsync(o => o with { Timers = OracleRig.FastTimers });
        byte[] bytes = Craft(rig, name);
        await rig.Peer.SendRawAsync(bytes, rig.To);
        if (outcome == Outcome.Drop)
        {
            IReadOnlyList<ScriptedSipDatagram> sent = await CollectAnyAsync(rig, TimeSpan.FromMilliseconds(500));
            Assert.True(sent.Count == 0, $"{name}: expected silence, got {string.Join(", ", sent.Select(d => d.StartLine))}");
        }
        else
        {
            ScriptedSipDatagram response = await FinalResponseAsync(rig);
            if (status < 0)
            {
                Assert.True(response.Status is 400 or 513, $"{name}: expected 400 or 513, got {response.StartLine}");
            }
            else
            {
                Assert.True(status == response.Status, $"{name}: expected {status}, got {response.StartLine}");
            }

            switch (name)
            {
                case "subscribe-no-handler" or "message-no-handler":
                    // Allow lists exactly the methods handled (decision 20): the core methods, never the unhandled one.
                    string allow = response.RawHeader("Allow") ?? throw new Xunit.Sdk.XunitException("405 without Allow");
                    string[] methods = allow.Split(',', StringSplitOptions.TrimEntries);
                    Assert.Contains("INVITE", methods);
                    Assert.Contains("ACK", methods);
                    Assert.Contains("BYE", methods);
                    Assert.Contains("CANCEL", methods);
                    Assert.Contains("OPTIONS", methods);
                    Assert.DoesNotContain("SUBSCRIBE", methods);
                    Assert.DoesNotContain("MESSAGE", methods);
                    Assert.DoesNotContain("REGISTER", methods);
                    break;
                case "options-require-unknown" or "invite-require-unknown":
                    Assert.Equal("x-oracle-unknown", response.RawHeader("Unsupported"));
                    break;
                case "invite-text-body":
                    Assert.Contains("application/sdp", response.RawHeader("Accept") ?? string.Empty, StringComparison.OrdinalIgnoreCase);
                    break;
                case "invite-gzip-body":
                    Assert.Equal("identity", response.RawHeader("Accept-Encoding"));
                    break;
            }

            if (response.Status != 200 && response.Message is { } wire && SipWireMessage.TryParse(bytes, out SipWireMessage? request, out _) && request!.Method == "INVITE")
            {
                await rig.SendAsync(rig.Peer.CreateAck(request, wire));
            }
        }

        Assert.DoesNotContain(rig.Peer.Captured, d => d.Message is { IsRequest: true });
        await rig.AssertHealthyAsync();
    }

    [Fact]
    public async Task Rfc4475ExtraneousSeparatorsGet400()
    {
        byte[] original = await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "Messages", "TestData", "Rfc4475", "badinv01.dat"));
        await using OracleRig rig = await OracleRig.StartAsync(o => o with { Timers = OracleRig.FastTimers });
        await rig.Peer.SendRawAsync(ScriptedSipPeer.ReaddressTopVia(original, rig.Peer.LocalEndPoint), rig.To);
        ScriptedSipDatagram response = await FinalResponseAsync(rig);
        Assert.Equal(400, response.Status);
        Assert.Contains("badinv01.0ha0isndaksdjasdf3234nas", response.Text, StringComparison.Ordinal);
        await rig.AssertHealthyAsync();
    }

    [Fact]
    public async Task Rfc4475ExtraneousSeparatorsLeaveTheStackHealthy()
    {
        // Whatever the response, the malformed Via must not hurt the receive path: the stack keeps serving.
        byte[] original = await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "Messages", "TestData", "Rfc4475", "badinv01.dat"));
        await using OracleRig rig = await OracleRig.StartAsync();
        for (int i = 0; i < 3; i++)
        {
            await rig.Peer.SendRawAsync(ScriptedSipPeer.ReaddressTopVia(original, rig.Peer.LocalEndPoint), rig.To);
        }

        await rig.AssertHealthyAsync();
        Assert.DoesNotContain(rig.Peer.Captured, d => d.Status is >= 200 and not 400 && !d.Text.Contains("OPTIONS", StringComparison.Ordinal));
    }

    [Fact]
    public async Task MergedRequestGets482()
    {
        await using OracleRig rig = await OracleRig.StartAsync();
        SipWireMessage first = rig.Peer.CreateInvite(rig.StackUri(), Wire.PeerSdp);
        await rig.SendAsync(first);
        SipIncomingInvite pending = await rig.NextInviteAsync();

        // RFC 3261 section 8.2.2.2: the same request arriving by another path (new branch, same From tag, Call-ID, CSeq)
        // while the first is in progress is a merged request: 482 (design 6.2).
        SipWireMessage merged = SipWireMessage.TryParse(first.ToString(), out SipWireMessage? copy, out _) ? copy! : throw new InvalidOperationException();
        merged.Remove("Via");
        rig.Peer.AddVia(merged, SipWireMessage.NewBranch());
        await rig.SendAsync(merged);
        ScriptedSipDatagram loop = await rig.Peer.TakeDatagramAsync(d => d.Message is { } m && m.IsResponse(482, "INVITE", first.CallId));
        Assert.Equal(merged.TopVia!.Branch, loop.Wire.TopVia!.Branch);

        await pending.RejectAsync(603);
        SipWireMessage declined = await rig.ResponseAsync(603, "INVITE", first.CallId);
        Assert.Equal(first.TopVia!.Branch, declined.TopVia!.Branch);
        await rig.SendAsync(rig.Peer.CreateAck(first, declined));
        await rig.AssertHealthyAsync();
    }

    [Fact]
    public async Task MalformedFloodIsRateLimitedAndTheStackStaysHealthy()
    {
        await using OracleRig rig = await OracleRig.StartAsync();
        long mark = rig.Peer.Mark();
        for (int i = 0; i < 100; i++)
        {
            await rig.Peer.SendRawAsync(Craft(rig, "missing-call-id"), rig.To);
        }

        await Task.Delay(500);

        // Design 6.4: stateless errors are rate limited per source (10 per second by default), so a flood of malformed
        // requests cannot turn the stack into a reflector.
        int answered = rig.Peer.DatagramsSince(mark, d => d.Status == 400).Count;
        Assert.InRange(answered, 1, 25);
        await rig.AssertHealthyAsync();
    }

    private static void AssertResponseExtras(string name, ScriptedSipDatagram response)
    {
        switch (name)
        {
            case "bext01":
                // RFC 3261 section 8.2.2.3: Unsupported lists the unsupported Require tags; Proxy-Require is ignored by a UA.
                string unsupported = response.RawHeader("Unsupported") ?? throw new Xunit.Sdk.XunitException("420 without Unsupported");
                string[] tags = unsupported.Split(',', StringSplitOptions.TrimEntries);
                Assert.Contains("nothingSupportsThis", tags);
                Assert.Contains("nothingSupportsThisEither", tags);
                Assert.DoesNotContain("noProxiesSupportThis", tags);
                break;
            case "invut":
                string accept = response.RawHeader("Accept") ?? throw new Xunit.Sdk.XunitException("415 without Accept");
                Assert.Contains("application/sdp", accept, StringComparison.OrdinalIgnoreCase);
                break;
            case "sdp01":
                string warning = response.RawHeader("Warning") ?? throw new Xunit.Sdk.XunitException("406 without Warning");
                Assert.StartsWith("399 ", warning, StringComparison.Ordinal);
                break;
            case "badvers":
                Assert.StartsWith("SIP/2.0 505", response.StartLine, StringComparison.Ordinal);
                break;
        }
    }

    /// <summary>Waits for the first final (non-100) response the stack sends.</summary>
    private static Task<ScriptedSipDatagram> FinalResponseAsync(OracleRig rig) =>
        rig.Peer.TakeDatagramAsync(d => d.Status >= 101 || (d.Status == 0 && d.Message is null && d.Bytes.Length > 4));

    private static async Task<IReadOnlyList<ScriptedSipDatagram>> CollectAnyAsync(OracleRig rig, TimeSpan window)
    {
        long mark = rig.Peer.Mark();
        await Task.Delay(window);
        return rig.Peer.DatagramsSince(mark, _ => true);
    }

    private static byte[] Craft(OracleRig rig, string name)
    {
        string via = $"SIP/2.0/UDP 127.0.0.1:{rig.Peer.LocalEndPoint.Port};branch=z9hG4bK{Guid.NewGuid():N};rport";
        string uri = rig.StackUri();
        string callId = Guid.NewGuid().ToString("N") + "@oracle";

        string Request(string method, string? requestUri = null, string version = "SIP/2.0", string? toTag = null, string cseq = "", string extra = "", string body = "", bool callIdHeader = true)
        {
            var builder = new StringBuilder();
            builder.Append(method).Append(' ').Append(requestUri ?? uri).Append(' ').Append(version).Append("\r\n");
            builder.Append("Via: ").Append(via).Append("\r\n");
            builder.Append("Max-Forwards: 70\r\n");
            builder.Append("From: <sip:oracle@127.0.0.1>;tag=f").Append(callId[..8]).Append("\r\n");
            builder.Append("To: <").Append(uri).Append('>').Append(toTag is null ? string.Empty : ";tag=" + toTag).Append("\r\n");
            if (callIdHeader)
            {
                builder.Append("Call-ID: ").Append(callId).Append("\r\n");
            }

            builder.Append("CSeq: ").Append(cseq.Length > 0 ? cseq : "1 " + method).Append("\r\n");
            builder.Append("Contact: <sip:oracle@127.0.0.1:").Append(rig.Peer.LocalEndPoint.Port).Append(">\r\n");
            foreach (string line in extra.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                builder.Append(line.TrimEnd('\r')).Append("\r\n");
            }

            if (!extra.Contains("Content-Length", StringComparison.OrdinalIgnoreCase))
            {
                builder.Append("Content-Length: ").Append(Encoding.UTF8.GetByteCount(body)).Append("\r\n");
            }

            builder.Append("\r\n").Append(body);
            return builder.ToString();
        }

        return name switch
        {
            "unknown-method" => Encoding.UTF8.GetBytes(Request("FROBNICATE")),
            "subscribe-no-handler" => Encoding.UTF8.GetBytes(Request("SUBSCRIBE", extra: "Event: presence\nExpires: 60")),
            "message-no-handler" => Encoding.UTF8.GetBytes(Request("MESSAGE", extra: "Content-Type: text/plain", body: "hello")),
            "bye-unknown-dialog" => Encoding.UTF8.GetBytes(Request("BYE", toTag: "nobody")),
            "options-require-unknown" => Encoding.UTF8.GetBytes(Request("OPTIONS", extra: "Require: x-oracle-unknown")),
            "invite-require-unknown" => Encoding.UTF8.GetBytes(Request("INVITE", extra: "Require: x-oracle-unknown\nContent-Type: application/sdp", body: Wire.PeerSdp)),
            "ack-unknown-dialog" => Encoding.UTF8.GetBytes(Request("ACK", toTag: "nobody", extra: "Require: x-oracle-unknown")),
            "version-3" => Encoding.UTF8.GetBytes(Request("OPTIONS", version: "SIP/3.0")),
            "http-request-uri" => Encoding.UTF8.GetBytes(Request("OPTIONS", requestUri: "http://example.com/oracle")),
            "invite-text-body" => Encoding.UTF8.GetBytes(Request("INVITE", extra: "Content-Type: text/plain", body: "not a session description")),
            "invite-gzip-body" => Encoding.UTF8.GetBytes(Request("INVITE", extra: "Content-Type: application/sdp\nContent-Encoding: gzip", body: Wire.PeerSdp)),
            "missing-call-id" => Encoding.UTF8.GetBytes(Request("OPTIONS", callIdHeader: false)),
            "duplicate-cseq" => Encoding.UTF8.GetBytes(Request("OPTIONS", extra: "CSeq: 2 OPTIONS")),
            "cseq-method-mismatch" => Encoding.UTF8.GetBytes(Request("OPTIONS", cseq: "1 INVITE")),
            "content-length-too-long" => Encoding.UTF8.GetBytes(Request("MESSAGE", extra: "Content-Type: text/plain\nContent-Length: 5000", body: "short")),
            "max-forwards-zero" => Encoding.UTF8.GetBytes(Request("OPTIONS").Replace("Max-Forwards: 70", "Max-Forwards: 0", StringComparison.Ordinal)),
            "unknown-header-binary" => [.. Encoding.UTF8.GetBytes(Request("OPTIONS", extra: "X-Oracle-Junk: ~JUNK~")).SelectMany(b => b == (byte)'~' ? new byte[] { 0xFF, 0xFE } : [b])],
            "stray-response" => Encoding.UTF8.GetBytes($"SIP/2.0 200 OK\r\nVia: SIP/2.0/UDP 127.0.0.1:{rig.StackEndPoint.Port};branch=z9hG4bKnotours\r\nFrom: <sip:a@127.0.0.1>;tag=1\r\nTo: <sip:b@127.0.0.1>;tag=2\r\nCall-ID: {callId}\r\nCSeq: 1 INVITE\r\nContent-Length: 0\r\n\r\n"),
            "garbage" => Garbage(),
            "crlf-keepalive" => "\r\n\r\n"u8.ToArray(),
            "linphone-ping" => "jaK\0"u8.ToArray(),
            "start-line-only" => "INVITE sip:oracle@127.0.0.1"u8.ToArray(),
            "oversized-header-line" => Encoding.UTF8.GetBytes(Request("OPTIONS", extra: "X-Oracle-Long: " + new string('a', 8300))),
            _ => throw new ArgumentOutOfRangeException(nameof(name), name, null)
        };

        static byte[] Garbage()
        {
            var random = new Random(4475);
            byte[] bytes = new byte[300];
            random.NextBytes(bytes);
            bytes[0] = 0x7F;   // not STUN (0x00/0x01), not a CR/LF keep-alive
            return bytes;
        }
    }
}

#nullable enable

using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using HPD.Media.Sip;

/// <summary>
/// The SIP signaling block of the AOT smoke app: an RFC 4475 parse, two stacks on loopback over UDP, TCP, and TLS (an
/// in-memory self-signed certificate), a digest-authenticated REGISTER to a handler backed by a SipDigestServer and routed
/// through RFC 3263 NAPTR and SRV records served by a fake DNS server in this process, and INVITE/200/ACK/BYE with an
/// opaque body on each transport.
/// </summary>
internal static class SipSignalingSmoke
{
    private const string BodyType = "application/x-hpd-smoke";
    private const string Realm = "smoke.test";

    public static void Run()
    {
        SmokeRfc4475Parse();
        RunAsync().GetAwaiter().GetResult();
    }

    /// <summary>RFC 4475 section 3.1.1.1 (wsinv): a short tortuous INVITE, parsed, written, and parsed again.</summary>
    private static void SmokeRfc4475Parse()
    {
        const string wsinv =
            "INVITE sip:vivekg@chair-dnrc.example.com;unknownparam SIP/2.0\r\n" +
            "TO :\r\n" +
            " sip:vivekg@chair-dnrc.example.com ;   tag    = 1918181833n\r\n" +
            "from   : \"J Rosenberg \\\\\\\"\"       <sip:jdrosen@example.com>\r\n" +
            "  ;\r\n" +
            "  tag = 98asjd8\r\n" +
            "MaX-fOrWaRdS: 0068\r\n" +
            "Call-ID: wsinv.ndaksdj@192.0.2.1\r\n" +
            "Content-Length   : 150\r\n" +
            "cseq: 0009\r\n" +
            "  INVITE\r\n" +
            "Via  : SIP  /   2.0\r\n" +
            " /UDP\r\n" +
            "    192.0.2.2;branch=390skdjuw\r\n" +
            "s :\r\n" +
            "NewFangledHeader:   newfangled value\r\n" +
            " continued newfangled value\r\n" +
            "UnknownHeaderWithUnusualValue: ;;,,;;,;\r\n" +
            "Content-Type: application/sdp\r\n" +
            "Route:\r\n" +
            " <sip:services.example.com;lr;unknownwith=value;unknown-no-value>\r\n" +
            "v:  SIP  / 2.0  / TCP     spindle.example.com   ;\r\n" +
            "  branch  =   z9hG4bK9ikj8  ,\r\n" +
            " SIP  /    2.0   / UDP  192.168.255.111   ; branch=\r\n" +
            " z9hG4bK30239\r\n" +
            "m:\"Quoted string \\\"\\\"\" <sip:jdrosen@example.com> ; newparam =\r\n" +
            "      newvalue ;\r\n" +
            "  secondparam ; q = 0.33\r\n" +
            "\r\n" +
            "v=0\r\n" +
            "o=mhandley 29739 7272939 IN IP4 192.0.2.3\r\n" +
            "s=-\r\n" +
            "c=IN IP4 192.0.2.4\r\n" +
            "t=0 0\r\n" +
            "m=audio 49217 RTP/AVP 0 12\r\n" +
            "m=video 3227 RTP/AVP 31\r\n" +
            "a=rtpmap:31 LPC\r\n";

        byte[] bytes = Encoding.UTF8.GetBytes(wsinv);
        Require(bytes.Length == 1001, "The RFC 4475 wsinv message is not byte-exact.");
        SipParseResult result = SipMessageParser.Parse(bytes, SipParseMode.Datagram);
        Require(result.Status == SipParseStatus.Success, $"RFC 4475 wsinv did not parse: {result.Error}");
        var request = (SipRequest)result.Message!;
        Require(request.Method == SipMethod.Invite, "wsinv: wrong method.");
        Require(request.RequestUri.ToString() == "sip:vivekg@chair-dnrc.example.com;unknownparam", "wsinv: wrong Request-URI.");
        Require(request.To.Tag == "1918181833n" && request.From.Tag == "98asjd8", "wsinv: wrong tags.");
        Require(request.From.DisplayName == "J Rosenberg \\\"", "wsinv: wrong From display name.");
        Require(request.MaxForwards == 68 && request.CSeq == new SipCSeq(9, SipMethod.Invite), "wsinv: wrong Max-Forwards or CSeq.");
        Require(request.Via.Count == 3 && request.Via[1].Branch == "z9hG4bK9ikj8" && !request.Via[0].HasRfc3261Branch, "wsinv: wrong Via values.");
        Require(request.Headers.Get("NewFangledHeader") == "newfangled value continued newfangled value", "wsinv: folding not unfolded.");
        Require(request.Contact.Count == 1 && request.Contact[0].Q == 0.33, "wsinv: wrong Contact.");
        Require(request.Body.Length == 150, "wsinv: wrong body length.");

        byte[] written = SipMessageWriter.ToArray(request);
        SipParseResult reparsed = SipMessageParser.Parse(written, SipParseMode.Stream);
        Require(reparsed.Status == SipParseStatus.Success && reparsed.BytesConsumed == written.Length, "wsinv: the written message did not parse.");
        Require(((SipRequest)reparsed.Message!).CallId == "wsinv.ndaksdj@192.0.2.1", "wsinv: the written message changed.");
    }

    private static async Task RunAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        CancellationToken token = timeout.Token;
        using X509Certificate2 certificate = CreateCertificate();
        var trust = new X509ChainPolicy { TrustMode = X509ChainTrustMode.CustomRootTrust, RevocationMode = X509RevocationMode.NoCheck };
        trust.CustomTrustStore.Add(certificate);

        await using SmokeDnsServer dns = SmokeDnsServer.Start();
        var resolver = new SipDnsResolver(new SipDnsResolverOptions
        {
            NameServers = [dns.EndPoint],
            OperatingSystemAddressLookup = false
        });

        var traces = new ConcurrentQueue<SipTraceEntry>();
        SipStack caller = await SipStack.StartAsync(Options(certificate, trust) with { Resolver = resolver, Trace = traces.Enqueue }, token);
        SipStack callee = await SipStack.StartAsync(Options(certificate, trust), token);
        try
        {
            int calleeTcpPort = Port(callee, SipTransportProtocol.Tcp);
            dns.Add("smoke.test", SmokeDnsServer.Naptr, SmokeDnsServer.NaptrRecord(10, 10, "s", "SIP+D2T", "_sip._tcp.smoke.test"));
            dns.Add("_sip._tcp.smoke.test", SmokeDnsServer.Srv, SmokeDnsServer.SrvRecord(0, 10, (ushort)calleeTcpPort, "pbx.smoke.test"));
            dns.Add("pbx.smoke.test", SmokeDnsServer.A, IPAddress.Loopback.GetAddressBytes());

            await SmokeDnsResolution(caller, calleeTcpPort, token);
            await SmokeOptions(caller, callee, token);
            await SmokeDigestRegister(caller, callee, traces, token);
            foreach (SipTransportProtocol protocol in new[] { SipTransportProtocol.Udp, SipTransportProtocol.Tcp, SipTransportProtocol.Tls })
            {
                await SmokeInviteAndBye(caller, callee, protocol, token);
            }

            Require(caller.Statistics.DnsQueries >= 3, "The DNS resolver sent fewer queries than NAPTR, SRV, and A.");
            Require(callee.Statistics.GetSessionsEnded(SipSessionEndCause.RemoteBye) == 3, "The callee did not see three BYEs.");
            Require(callee.Statistics.TlsHandshakeFailures == 0 && caller.Statistics.TlsHandshakeFailures == 0, "A TLS handshake failed.");
            Console.WriteLine(
                $"SIP smoke: RFC 4475 wsinv parsed; OPTIONS and INVITE/200/ACK/BYE over UDP, TCP, TLS; digest REGISTER via NAPTR/SRV/A " +
                $"({caller.Statistics.DnsQueries} DNS queries, {callee.Statistics.GetSessionsEnded(SipSessionEndCause.RemoteBye)} calls).");
        }
        finally
        {
            await caller.DisposeAsync();
            await callee.DisposeAsync();
            await resolver.DisposeAsync();
        }
    }

    private static SipStackOptions Options(X509Certificate2 certificate, X509ChainPolicy trust) => new()
    {
        Listeners =
        [
            new SipListenerOptions { Protocol = SipTransportProtocol.Udp, EndPoint = new IPEndPoint(IPAddress.Loopback, 0) },
            new SipListenerOptions { Protocol = SipTransportProtocol.Tcp, EndPoint = new IPEndPoint(IPAddress.Loopback, 0) },
            new SipListenerOptions
            {
                Protocol = SipTransportProtocol.Tls,
                EndPoint = new IPEndPoint(IPAddress.Loopback, 0),
                Tls = new SipTlsServerOptions { Certificate = certificate }
            }
        ],
        TlsClient = new SipTlsClientOptions { ChainPolicy = trust },
        SessionContentTypes = [BodyType],
        UserAgent = "HPD-AotSmoke"
    };

    /// <summary>RFC 3263 through the fake DNS server: NAPTR SIP+D2T, then SRV _sip._tcp, then A.</summary>
    private static async Task SmokeDnsResolution(SipStack caller, int calleeTcpPort, CancellationToken token)
    {
        IReadOnlyList<SipTarget> targets = await caller.Resolver.ResolveAsync(SipUri.Parse("sip:smoke.test"), new SipResolveRequest(null, false), token);
        Require(targets.Count == 1, $"smoke.test resolved to {targets.Count} targets.");
        Require(targets[0].Protocol == SipTransportProtocol.Tcp, "NAPTR SIP+D2T did not select TCP.");
        Require(targets[0].EndPoint.Equals(new IPEndPoint(IPAddress.Loopback, calleeTcpPort)), $"SRV and A resolved to {targets[0].EndPoint}.");
    }

    /// <summary>OPTIONS to the callee over each transport (TLS validated against the in-memory certificate).</summary>
    private static async Task SmokeOptions(SipStack caller, SipStack callee, CancellationToken token)
    {
        foreach (SipTransportProtocol protocol in new[] { SipTransportProtocol.Udp, SipTransportProtocol.Tcp, SipTransportProtocol.Tls })
        {
            SipUri target = UriOf(callee, protocol, user: null);
            SipRequest options = caller.CreateRequest(SipMethod.Options, target, SipNameAddress.Parse("<sip:alice@smoke.test>"), new SipNameAddress(target));
            SipResponse response = await caller.SendRequestAsync(options, cancellationToken: token);
            Require(response.StatusCode == 200, $"OPTIONS over {protocol} got {response.StatusCode}.");
            Require(response.Headers.Get("Server") == "HPD-AotSmoke", $"OPTIONS over {protocol} lacks the Server header.");
            Require(response.Transport?.Protocol == protocol, $"OPTIONS answer arrived over {response.Transport?.Protocol}, not {protocol}.");
        }
    }

    /// <summary>A REGISTER to sip:smoke.test (resolved through DNS to TCP), challenged and verified by a SipDigestServer.</summary>
    private static async Task SmokeDigestRegister(SipStack caller, SipStack callee, ConcurrentQueue<SipTraceEntry> traces, CancellationToken token)
    {
        var digest = new SipDigestServer(new SipDigestServerOptions { Realm = Realm, Key = RandomNumberGenerator.GetBytes(32) });
        SipDigestSecretLookup lookup = (user, realm, _) =>
            ValueTask.FromResult<SipDigestSecret?>(user == "alice" && realm == Realm ? new SipDigestSecret { Password = "smoke-secret" } : null);
        int challenges = 0;
        string? registered = null;
        callee.MapRequest(SipMethod.Register, async (request, cancellationToken) =>
        {
            SipDigestVerification verification = await digest.VerifyAsync(request.Request, lookup, cancellationToken: cancellationToken);
            if (!verification.IsValid)
            {
                Interlocked.Increment(ref challenges);
                SipResponse challenge = digest.CreateChallenge(request.Request, stale: verification.ChallengeStale);
                SipResponse unauthorized = request.CreateResponse(challenge.StatusCode);
                foreach (string value in challenge.Headers.GetAll("WWW-Authenticate"))
                {
                    unauthorized.Headers.Add("WWW-Authenticate", value);
                }

                await request.SendResponseAsync(unauthorized, cancellationToken);
                return;
            }

            registered = verification.UserName;
            SipResponse ok = request.CreateResponse(200);
            foreach (SipContact contact in request.Request.Contact)
            {
                ok.Headers.Add("Contact", contact.Address + ";expires=300");
            }

            await request.SendResponseAsync(ok, cancellationToken);
        });

        SipRegistration registration = caller.CreateRegistration(new SipRegistrationOptions
        {
            Registrar = SipUri.Parse("sip:smoke.test"),
            AddressOfRecord = SipNameAddress.Parse("<sip:alice@smoke.test>"),
            Credentials = new SipCredentials { UserName = "alice", Password = "smoke-secret", Realm = Realm },
            Expires = TimeSpan.FromSeconds(300)
        });
        await registration.StartAsync(token);
        Require(registration.State == SipRegistrationState.Registered, $"The registration is {registration.State}.");
        Require(registered == "alice" && Volatile.Read(ref challenges) == 1, $"Digest: user {registered}, {challenges} challenges.");
        Require(registration.Contact?.Transport == "tcp", "The REGISTER did not follow NAPTR to TCP.");
        Require(caller.Statistics.AuthenticationChallengesAnswered == 1, "The caller did not count the answered challenge.");

        // The trace hides the digest response by default.
        SipTraceEntry sent = traces.First(entry => entry.Direction == SipTraceDirection.Sent && entry.Text.Contains("Authorization: Digest", StringComparison.Ordinal));
        Require(sent.Text.Contains("response=\"***\"", StringComparison.Ordinal) && sent.Text.Contains("username=\"alice\"", StringComparison.Ordinal), "The trace did not redact the digest response.");

        await registration.DisposeAsync();
        Require(registration.State == SipRegistrationState.Unregistered, $"After disposal the registration is {registration.State}.");
        callee.UnmapRequest(SipMethod.Register);
    }

    /// <summary>INVITE, 180, 200, ACK, BYE between the stacks over <paramref name="protocol"/>, with opaque bodies.</summary>
    private static async Task SmokeInviteAndBye(SipStack caller, SipStack callee, SipTransportProtocol protocol, CancellationToken token)
    {
        var calleeHandler = new SmokeDescriptions("answer-" + protocol);
        var callerHandler = new SmokeDescriptions("offer-" + protocol);
        var accepted = new TaskCompletionSource<SipInviteSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        callee.IncomingInvite = async (invite, cancellationToken) =>
        {
            SipInviteSession session = invite.Accept(calleeHandler);
            accepted.TrySetResult(session);
            await session.SendProvisionalAsync(180, cancellationToken: cancellationToken);
            await session.AcceptAsync(cancellationToken);
        };

        SipInviteSession call = caller.CreateInvite(
            new SipInviteOptions { Target = UriOf(callee, protocol, "bob"), From = SipNameAddress.Parse("\"Alice\" <sip:alice@smoke.test>") },
            callerHandler);
        SipInviteOutcome outcome = await call.InviteAsync(token);
        Require(outcome.Kind == SipInviteOutcomeKind.Connected, $"INVITE over {protocol}: {outcome.Kind} {outcome.StatusCode}.");
        Require(call.State == SipInviteSessionState.Confirmed, $"INVITE over {protocol}: the caller is {call.State}.");

        SipInviteSession answered = await accepted.Task.WaitAsync(token);
        await WaitUntilAsync(() => answered.State == SipInviteSessionState.Confirmed, token, $"the callee to confirm over {protocol}");
        Require(answered.Request.Transport?.Protocol == protocol, $"The INVITE arrived over {answered.Request.Transport?.Protocol}, not {protocol}.");
        Require(calleeHandler.ReceivedOffer == "offer-" + protocol, $"The callee got the offer '{calleeHandler.ReceivedOffer}'.");
        Require(callerHandler.ReceivedAnswer == "answer-" + protocol, $"The caller got the answer '{callerHandler.ReceivedAnswer}'.");

        await call.EndAsync(cancellationToken: token);
        Require(call.Termination?.Cause == SipSessionEndCause.LocalBye, $"The caller ended with {call.Termination?.Cause}.");

        var callerEvents = new List<SipSessionEvent>();
        await foreach (SipSessionEvent item in call.ReadEventsAsync(token))
        {
            callerEvents.Add(item);
        }

        var calleeEvents = new List<SipSessionEvent>();
        await foreach (SipSessionEvent item in answered.ReadEventsAsync(token))
        {
            calleeEvents.Add(item);
        }

        Require(callerEvents.OfType<SipSessionEvent.Provisional>().Any(p => p.Response.StatusCode == 180), $"The caller saw no 180 over {protocol}.");
        Require(callerEvents.OfType<SipSessionEvent.Connected>().Count() == 1, $"The caller saw no Connected over {protocol}.");
        Require(calleeEvents.Last() is SipSessionEvent.Terminated { Termination.Cause: SipSessionEndCause.RemoteBye }, $"The callee did not end with the BYE over {protocol}.");
        Require(callerHandler.Failures == 0 && calleeHandler.Failures == 0, "An offer failed or an answer was discarded.");
        callee.IncomingInvite = null;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken token, string what)
    {
        while (!condition())
        {
            Require(!token.IsCancellationRequested, "Timed out waiting for " + what + ".");
            await Task.Delay(10, CancellationToken.None);
        }
    }

    private static int Port(SipStack stack, SipTransportProtocol protocol) =>
        stack.Listeners.First(listener => listener.Protocol == protocol).BoundEndPoint.Port;

    private static SipUri UriOf(SipStack stack, SipTransportProtocol protocol, string? user)
    {
        string transport = protocol switch
        {
            SipTransportProtocol.Tcp => ";transport=tcp",
            SipTransportProtocol.Tls => ";transport=tls",
            _ => ""
        };
        return SipUri.Parse($"sip:{(user is null ? "" : user + "@")}127.0.0.1:{Port(stack, protocol)}{transport}");
    }

    /// <summary>A self-signed certificate for 127.0.0.1 and localhost, created in memory and reloaded so SslStream can use its key.</summary>
    private static X509Certificate2 CreateCertificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1"), new Oid("1.3.6.1.5.5.7.3.2")], false));
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        using X509Certificate2 created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(7));
        return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.Exportable);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException("SIP smoke: " + message);
        }
    }
}

/// <summary>
/// A minimal offer/answer handler over opaque bodies: offers and answers one fixed text, records what it receives, and
/// counts failed offers and discarded answers.
/// </summary>
internal sealed class SmokeDescriptions(string text) : ISipSessionDescriptionHandler
{
    private int failures;

    public IReadOnlyList<string> ContentTypes { get; } = ["application/x-hpd-smoke"];

    public string? ReceivedOffer { get; private set; }

    public string? ReceivedAnswer { get; private set; }

    public int Failures => Volatile.Read(ref failures);

    public ValueTask<SipBody> CreateOfferAsync(SipOfferContext context, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Body());

    public ValueTask<SipAnswerResult> AnswerAsync(SipBody offer, SipOfferContext context, CancellationToken cancellationToken)
    {
        ReceivedOffer = offer.GetText();
        return ValueTask.FromResult(SipAnswerResult.Accept(Body()));
    }

    public ValueTask<SipApplyResult> ApplyAnswerAsync(SipBody answer, SipAnswerContext context, CancellationToken cancellationToken)
    {
        ReceivedAnswer = answer.GetText();
        return ValueTask.FromResult(SipApplyResult.Accept());
    }

    public void OfferFailed(SipOfferContext context, SipResponse? response) => Interlocked.Increment(ref failures);

    public void AnswerDiscarded(SipOfferContext context) => Interlocked.Increment(ref failures);

    private SipBody Body() => new(ContentTypes[0], Encoding.UTF8.GetBytes(text));
}

/// <summary>
/// A DNS server on loopback UDP that answers NAPTR, SRV, and A questions from a fixed zone (RFC 1035, 2782, 3403):
/// NODATA for a known name without records of the asked type, NXDOMAIN for an unknown name.
/// </summary>
internal sealed class SmokeDnsServer : IAsyncDisposable
{
    public const ushort A = 1;
    public const ushort Srv = 33;
    public const ushort Naptr = 35;

    private readonly Socket socket;
    private readonly CancellationTokenSource stop = new();
    private readonly ConcurrentDictionary<(string Name, ushort Type), byte[]> zone = new();
    private readonly Task loop;

    private SmokeDnsServer(Socket socket)
    {
        this.socket = socket;
        EndPoint = (IPEndPoint)socket.LocalEndPoint!;
        loop = Task.Run(ServeAsync);
    }

    public IPEndPoint EndPoint { get; }

    public static SmokeDnsServer Start()
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return new SmokeDnsServer(socket);
    }

    /// <summary>Adds one record: its owner name, type, and RDATA.</summary>
    public void Add(string name, ushort type, byte[] data) => zone[(name.ToLowerInvariant(), type)] = data;

    public static byte[] NaptrRecord(ushort order, ushort preference, string flags, string services, string replacement)
    {
        var data = new List<byte>();
        AppendUInt16(data, order);
        AppendUInt16(data, preference);
        AppendCharacterString(data, flags);
        AppendCharacterString(data, services);
        AppendCharacterString(data, "");
        AppendName(data, replacement);
        return [.. data];
    }

    public static byte[] SrvRecord(ushort priority, ushort weight, ushort port, string target)
    {
        var data = new List<byte>();
        AppendUInt16(data, priority);
        AppendUInt16(data, weight);
        AppendUInt16(data, port);
        AppendName(data, target);
        return [.. data];
    }

    private async Task ServeAsync()
    {
        byte[] buffer = new byte[1500];
        EndPoint any = new IPEndPoint(IPAddress.Any, 0);
        while (!stop.IsCancellationRequested)
        {
            SocketReceiveFromResult received;
            try
            {
                received = await socket.ReceiveFromAsync(buffer, SocketFlags.None, any, stop.Token);
            }
            catch (Exception) when (stop.IsCancellationRequested)
            {
                return;
            }
            catch (SocketException)
            {
                continue;
            }

            if (Answer(buffer.AsSpan(0, received.ReceivedBytes)) is { } reply)
            {
                await socket.SendToAsync(reply, SocketFlags.None, received.RemoteEndPoint, CancellationToken.None);
            }
        }
    }

    /// <summary>Answers one query: header, the echoed question, and the matching record when the zone has it.</summary>
    private byte[]? Answer(ReadOnlySpan<byte> query)
    {
        if (query.Length < 12 || BinaryPrimitives.ReadUInt16BigEndian(query[4..]) != 1)
        {
            return null;
        }

        int offset = 12;
        var name = new StringBuilder();
        while (offset < query.Length && query[offset] != 0)
        {
            int length = query[offset++];
            if (length > 63 || offset + length > query.Length)
            {
                return null;
            }

            name.Append(name.Length == 0 ? "" : ".").Append(Encoding.ASCII.GetString(query.Slice(offset, length)));
            offset += length;
        }

        offset++;
        if (offset + 4 > query.Length)
        {
            return null;
        }

        ushort type = BinaryPrimitives.ReadUInt16BigEndian(query[offset..]);
        int questionEnd = offset + 4;
        string owner = name.ToString().ToLowerInvariant();
        bool known = zone.Keys.Any(key => key.Name == owner);
        zone.TryGetValue((owner, type), out byte[]? data);

        var reply = new List<byte>();
        AppendUInt16(reply, BinaryPrimitives.ReadUInt16BigEndian(query));
        AppendUInt16(reply, (ushort)(0x8000 | 0x0400 | 0x0100 | 0x0080 | (known ? 0 : 3)));
        AppendUInt16(reply, 1);
        AppendUInt16(reply, (ushort)(data is null ? 0 : 1));
        AppendUInt16(reply, 0);
        AppendUInt16(reply, 0);
        reply.AddRange(query[12..questionEnd].ToArray());
        if (data is not null)
        {
            AppendUInt16(reply, 0xC00C);
            AppendUInt16(reply, type);
            AppendUInt16(reply, 1);
            AppendUInt16(reply, 0);
            AppendUInt16(reply, 300);
            AppendUInt16(reply, (ushort)data.Length);
            reply.AddRange(data);
        }

        return [.. reply];
    }

    private static void AppendUInt16(List<byte> destination, ushort value)
    {
        destination.Add((byte)(value >> 8));
        destination.Add((byte)value);
    }

    private static void AppendCharacterString(List<byte> destination, string value)
    {
        destination.Add((byte)value.Length);
        destination.AddRange(Encoding.ASCII.GetBytes(value));
    }

    private static void AppendName(List<byte> destination, string name)
    {
        foreach (string label in name.TrimEnd('.').Split('.'))
        {
            destination.Add((byte)label.Length);
            destination.AddRange(Encoding.ASCII.GetBytes(label));
        }

        destination.Add(0);
    }

    public async ValueTask DisposeAsync()
    {
        stop.Cancel();
        socket.Dispose();
        try
        {
            await loop;
        }
        catch (Exception)
        {
        }

        stop.Dispose();
    }
}

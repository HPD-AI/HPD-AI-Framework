#nullable enable

using System.Net;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using HPD.Media.Diagnostics;

namespace HPD.Media.Sip.Tests.Transport;

public sealed class SipTlsTransportTests
{
    private static readonly Lazy<X509Certificate2> ServerCertificate = new(() =>
        TestCertificates.Issue("sip.example.test", dnsNames: ["sip.example.test"], addresses: [IPAddress.Loopback]));

    [Fact]
    public async Task ExchangesMessagesOverTlsWithTheDefaultValidation()
    {
        await using SipTransportManager server = SipTransportManager.Create(TransportTest.Options(TransportTest.Tls(ServerCertificate.Value)));
        var serverSink = new RecordingSink();
        server.Start(serverSink);
        await using SipTransportManager client = SipTransportManager.Create(ClientOptions());
        var clientSink = new RecordingSink();
        client.Start(clientSink);

        var target = new SipSendTarget(SipTransportProtocol.Tls, server.Listeners[0].BoundEndPoint) { Host = "sip.example.test" };
        SipSendRoute route = await client.SendRequestAsync(target, TransportTest.Tail(bodyBytes: 5), TransportTest.ViaEncoder, default);
        Assert.Equal(SipTransportProtocol.Tls, route.Protocol);
        Assert.Equal("TLS", route.ViaTransport);
        Assert.Equal("sip.example.test", route.Connection!.TlsHost);
        Assert.NotNull(route.Connection.RemoteCertificate);

        RecordingSink.Received request = await serverSink.NextMessageAsync();
        Assert.Contains("Via: SIP/2.0/TLS ", request.Text);
        Assert.Equal(SipTransportProtocol.Tls, request.Source.Protocol);
        await server.SendToSourceAsync(request.Source, TransportTest.Bytes("SIP/2.0 200 OK\r\nContent-Length: 0\r\n\r\n"), default);
        RecordingSink.Received reply = await clientSink.NextMessageAsync();
        Assert.StartsWith("SIP/2.0 200 OK", reply.Text);

        // Reuse for the same name; the certificate also proves 127.0.0.1, so an IP target reuses it too.
        SipSendRoute again = await client.SendAsync(target, TransportTest.Bytes(TransportTest.Request()), default);
        Assert.Same(route.Connection, again.Connection);
        Assert.Equal(1, client.Counters.ConnectionsOpenedCount);
        await serverSink.NextMessageAsync();
    }

    [Fact]
    public async Task RejectsACertificateForAnotherName()
    {
        await using SipTransportManager server = SipTransportManager.Create(TransportTest.Options(TransportTest.Tls(ServerCertificate.Value)));
        server.Start(new RecordingSink());
        await using SipTransportManager client = SipTransportManager.Create(ClientOptions());
        client.Start(new RecordingSink());
        var target = new SipSendTarget(SipTransportProtocol.Tls, server.Listeners[0].BoundEndPoint) { Host = "other.example.test" };
        SipTransportException exception = await Assert.ThrowsAsync<SipTransportException>(
            async () => await client.SendAsync(target, TransportTest.Bytes("x"), default));
        Assert.Equal(SipTransportError.TlsCertificateRejected, exception.Error);
        Assert.Equal(1, client.Counters.TlsHandshakeFailuresCount);
        Assert.Equal(0, client.Connections.Count);
    }

    [Fact]
    public async Task RejectsAnUntrustedChain()
    {
        await using SipTransportManager server = SipTransportManager.Create(TransportTest.Options(TransportTest.Tls(ServerCertificate.Value)));
        server.Start(new RecordingSink());
        await using SipTransportManager client = SipTransportManager.Create(TransportTest.Options(TransportTest.Udp()));
        client.Start(new RecordingSink());
        var target = new SipSendTarget(SipTransportProtocol.Tls, server.Listeners[0].BoundEndPoint) { Host = "sip.example.test" };
        SipTransportException exception = await Assert.ThrowsAsync<SipTransportException>(
            async () => await client.SendAsync(target, TransportTest.Bytes("x"), default));
        Assert.Equal(SipTransportError.TlsCertificateRejected, exception.Error);
    }

    [Fact]
    public async Task ACustomValidationCallbackReplacesTheDefault()
    {
        await using SipTransportManager server = SipTransportManager.Create(TransportTest.Options(TransportTest.Tls(ServerCertificate.Value)));
        var serverSink = new RecordingSink();
        server.Start(serverSink);
        int calls = 0;
        SipTransportOptions options = TransportTest.Options(TransportTest.Udp()) with
        {
            TlsClient = new SipTlsClientOptions
            {
                ServerCertificateValidation = (_, certificate, _, _) =>
                {
                    Interlocked.Increment(ref calls);
                    return certificate is not null;
                }
            }
        };
        await using SipTransportManager client = SipTransportManager.Create(options);
        client.Start(new RecordingSink());
        var target = new SipSendTarget(SipTransportProtocol.Tls, server.Listeners[0].BoundEndPoint) { Host = "anything.invalid" };
        await client.SendAsync(target, TransportTest.Bytes(TransportTest.Request()), default);
        await serverSink.NextMessageAsync();
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task AcceptsWildcardsUnlessRfc5922IdentityIsRequired()
    {
        X509Certificate2 wildcard = TestCertificates.Issue("wildcard", dnsNames: ["*.example.test"]);
        await using SipTransportManager server = SipTransportManager.Create(TransportTest.Options(TransportTest.Tls(wildcard)));
        var serverSink = new RecordingSink();
        server.Start(serverSink);
        var target = new SipSendTarget(SipTransportProtocol.Tls, server.Listeners[0].BoundEndPoint) { Host = "trunk.example.test" };

        await using (SipTransportManager lenient = SipTransportManager.Create(ClientOptions()))
        {
            lenient.Start(new RecordingSink());
            await lenient.SendAsync(target, TransportTest.Bytes(TransportTest.Request()), default);
            await serverSink.NextMessageAsync();
        }

        await using SipTransportManager strict = SipTransportManager.Create(ClientOptions(strict: true));
        strict.Start(new RecordingSink());
        SipTransportException exception = await Assert.ThrowsAsync<SipTransportException>(
            async () => await strict.SendAsync(target, TransportTest.Bytes("x"), default));
        Assert.Equal(SipTransportError.TlsCertificateRejected, exception.Error);
    }

    [Fact]
    public async Task AcceptsASipUriSubjectAltName()
    {
        X509Certificate2 uriCertificate = TestCertificates.Issue("domain", uris: ["sip:example.test"]);
        await using SipTransportManager server = SipTransportManager.Create(TransportTest.Options(TransportTest.Tls(uriCertificate)));
        var serverSink = new RecordingSink();
        server.Start(serverSink);
        await using SipTransportManager client = SipTransportManager.Create(ClientOptions(strict: true));
        client.Start(new RecordingSink());
        var target = new SipSendTarget(SipTransportProtocol.Tls, server.Listeners[0].BoundEndPoint) { Host = "example.test" };
        await client.SendAsync(target, TransportTest.Bytes(TransportTest.Request()), default);
        await serverSink.NextMessageAsync();
    }

    [Fact]
    public async Task MutualTlsAliasesOnlyForTheCertifiedIdentity()
    {
        X509ChainPolicy trust = TestCertificates.TrustTestAuthority();
        await using SipTransportManager server = SipTransportManager.Create(
            TransportTest.Options(TransportTest.Tls(ServerCertificate.Value, requireClientCertificate: true, chainPolicy: trust)));
        var serverSink = new RecordingSink();
        server.Start(serverSink);

        X509Certificate2 clientCertificate = TestCertificates.Issue("pbx.example.test", dnsNames: ["pbx.example.test"], client: true);
        SipTransportOptions clientOptions = ClientOptions() with
        {
            TlsClient = ClientOptions().TlsClient with { ClientCertificates = new X509CertificateCollection { clientCertificate } }
        };
        await using SipTransportManager client = SipTransportManager.Create(clientOptions);
        client.Start(new RecordingSink());
        var target = new SipSendTarget(SipTransportProtocol.Tls, server.Listeners[0].BoundEndPoint) { Host = "sip.example.test" };
        await client.SendAsync(target, TransportTest.Bytes(TransportTest.Request()), default);
        SipStreamConnection inbound = (await serverSink.NextMessageAsync()).Source.Connection!;
        Assert.NotNull(inbound.RemoteCertificate);

        // RFC 5923 section 5: only the identity the client certificate proves.
        Assert.False(server.TryAddAlias(inbound, "evil.example.test", 5061));
        Assert.Equal(1, server.Counters.AliasesRefusedCount);
        Assert.True(server.TryAddAlias(inbound, "pbx.example.test", 5061));
        SipSendRoute back = await server.SendAsync(
            new SipSendTarget(SipTransportProtocol.Tls, new IPEndPoint(IPAddress.Loopback, 5061)) { Host = "pbx.example.test" },
            TransportTest.Bytes(TransportTest.Request(callId: "back")),
            default);
        Assert.Same(inbound, back.Connection);
    }

    [Fact]
    public async Task TlsWithoutAClientCertificateIsNeverAliased()
    {
        await using SipTransportManager server = SipTransportManager.Create(TransportTest.Options(TransportTest.Tls(ServerCertificate.Value)));
        var serverSink = new RecordingSink();
        server.Start(serverSink);
        await using SipTransportManager client = SipTransportManager.Create(ClientOptions());
        client.Start(new RecordingSink());
        await client.SendAsync(new SipSendTarget(SipTransportProtocol.Tls, server.Listeners[0].BoundEndPoint) { Host = "sip.example.test" }, TransportTest.Bytes(TransportTest.Request()), default);
        SipStreamConnection inbound = (await serverSink.NextMessageAsync()).Source.Connection!;
        Assert.Null(inbound.RemoteCertificate);
        Assert.False(server.TryAddAlias(inbound, "127.0.0.1", 5061));
    }

    [Fact]
    public async Task AClientWithoutTheRequiredCertificateIsRefused()
    {
        X509ChainPolicy trust = TestCertificates.TrustTestAuthority();
        await using SipTransportManager server = SipTransportManager.Create(
            TransportTest.Options(TransportTest.Tls(ServerCertificate.Value, requireClientCertificate: true, chainPolicy: trust)));
        var serverSink = new RecordingSink();
        server.Start(serverSink);
        await using SipTransportManager client = SipTransportManager.Create(ClientOptions());
        client.Start(new RecordingSink());
        var target = new SipSendTarget(SipTransportProtocol.Tls, server.Listeners[0].BoundEndPoint) { Host = "sip.example.test" };
        try
        {
            await client.SendAsync(target, TransportTest.Bytes(TransportTest.Request()), default);
        }
        catch (SipTransportException)
        {
            // TLS 1.3 may report the server's refusal only after the client finished its handshake.
        }

        await TransportTest.WaitUntilAsync(() => server.Counters.TlsHandshakeFailuresCount == 1, what: "server handshake failure");
        Assert.True(await serverSink.NoMessageWithinAsync(100));
    }

    [Fact]
    public async Task SelectsTheServerCertificateBySni()
    {
        X509Certificate2 a = TestCertificates.Issue("a.example.test", dnsNames: ["a.example.test"]);
        X509Certificate2 b = TestCertificates.Issue("b.example.test", dnsNames: ["b.example.test"]);
        var requested = new List<string?>();
        var listener = new SipListenerOptions
        {
            Protocol = SipTransportProtocol.Tls,
            EndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            Tls = new SipTlsServerOptions
            {
                CertificateSelection = (_, name) =>
                {
                    lock (requested)
                    {
                        requested.Add(name);
                    }

                    return name == "b.example.test" ? b : a;
                }
            }
        };

        await using SipTransportManager server = SipTransportManager.Create(TransportTest.Options(listener));
        var serverSink = new RecordingSink();
        server.Start(serverSink);
        await using SipTransportManager client = SipTransportManager.Create(ClientOptions());
        client.Start(new RecordingSink());
        await client.SendAsync(new SipSendTarget(SipTransportProtocol.Tls, server.Listeners[0].BoundEndPoint) { Host = "b.example.test" }, TransportTest.Bytes(TransportTest.Request()), default);
        await serverSink.NextMessageAsync();
        Assert.Contains("b.example.test", requested);
    }

    [Fact]
    public async Task AHandshakeThatNeverStartsTimesOut()
    {
        var time = new ConcurrentManualTime();
        await using SipTransportManager server = SipTransportManager.Create(TransportTest.Options(TransportTest.Tls(ServerCertificate.Value)) with { TimeProvider = time });
        server.Start(new RecordingSink());
        using var client = new System.Net.Sockets.TcpClient();
        await client.ConnectAsync(server.Listeners[0].BoundEndPoint);
        await Task.Delay(50);
        time.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal(string.Empty, await TransportTest.ReadToCloseAsync(client.GetStream()));
        await TransportTest.WaitUntilAsync(() => server.Counters.TlsHandshakeFailuresCount == 1, what: "handshake timeout");
    }

    private static SipTransportOptions ClientOptions(bool strict = false) =>
        TransportTest.Options(TransportTest.Udp()) with
        {
            TlsClient = new SipTlsClientOptions
            {
                ChainPolicy = TestCertificates.TrustTestAuthority(),
                RequireRfc5922Identity = strict
            }
        };
}

public sealed class SipTlsIdentityTests
{
    [Fact]
    public void MatchesDnsNamesCaseInsensitivelyAndIgnoresATrailingDot()
    {
        X509Certificate2 certificate = TestCertificates.Issue("cn.example.test", dnsNames: ["Sip.Example.Test"]);
        Assert.True(SipTlsIdentity.Matches(certificate, "sip.example.test", strict: true));
        Assert.True(SipTlsIdentity.Matches(certificate, "SIP.EXAMPLE.TEST.", strict: true));
        Assert.False(SipTlsIdentity.Matches(certificate, "cn.example.test", strict: false));   // CN ignored when a SAN exists
    }

    [Fact]
    public void FallsBackToTheCommonNameOnlyWithoutSubjectAltNames()
    {
        X509Certificate2 certificate = TestCertificates.Issue("legacy.example.test");
        Assert.True(SipTlsIdentity.Matches(certificate, "legacy.example.test", strict: true));
        Assert.False(SipTlsIdentity.Matches(certificate, "other.example.test", strict: false));
    }

    [Fact]
    public void WildcardsMatchExactlyOneLeftMostLabel()
    {
        X509Certificate2 certificate = TestCertificates.Issue("w", dnsNames: ["*.example.test"]);
        Assert.True(SipTlsIdentity.Matches(certificate, "a.example.test", strict: false));
        Assert.False(SipTlsIdentity.Matches(certificate, "a.b.example.test", strict: false));
        Assert.False(SipTlsIdentity.Matches(certificate, "example.test", strict: false));
        Assert.False(SipTlsIdentity.Matches(certificate, "a.example.test", strict: true));
        Assert.False(SipTlsIdentity.MatchesDnsName("*.test", "a.test", strict: false));
        Assert.False(SipTlsIdentity.MatchesDnsName("a*.example.test", "ab.example.test", strict: false));
        Assert.False(SipTlsIdentity.MatchesDnsName("*.*.test", "a.b.test", strict: false));
    }

    [Fact]
    public void SipUriEntriesNameTheDomain()
    {
        X509Certificate2 certificate = TestCertificates.Issue("x", uris: ["sip:example.test", "https://web.example.test/"]);
        Assert.True(SipTlsIdentity.Matches(certificate, "example.test", strict: true));
        Assert.False(SipTlsIdentity.Matches(certificate, "web.example.test", strict: false));
        X509Certificate2 withUser = TestCertificates.Issue("y", uris: ["sip:alice@user.example.test"]);
        Assert.False(SipTlsIdentity.Matches(withUser, "user.example.test", strict: false));
    }

    [Fact]
    public void IpAddressesMatchIpEntriesOnly()
    {
        X509Certificate2 certificate = TestCertificates.Issue("ip", dnsNames: ["127.0.0.1"], addresses: [IPAddress.Parse("192.0.2.7"), IPAddress.IPv6Loopback]);
        Assert.True(SipTlsIdentity.Matches(certificate, "192.0.2.7", strict: true));
        Assert.True(SipTlsIdentity.Matches(certificate, "[::1]", strict: true));
        Assert.False(SipTlsIdentity.Matches(certificate, "127.0.0.1", strict: false));
    }

    [Fact]
    public void ServerValidationRequiresAChainWithoutErrors()
    {
        X509Certificate2 certificate = TestCertificates.Issue("v", dnsNames: ["v.example.test"]);
        Assert.True(SipTlsIdentity.ValidateServer(certificate, SslPolicyErrors.RemoteCertificateNameMismatch, "v.example.test", strict: false));
        Assert.False(SipTlsIdentity.ValidateServer(certificate, SslPolicyErrors.RemoteCertificateChainErrors, "v.example.test", strict: false));
        Assert.False(SipTlsIdentity.ValidateServer(null, SslPolicyErrors.None, "v.example.test", strict: false));
    }
}

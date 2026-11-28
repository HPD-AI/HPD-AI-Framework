#nullable enable

using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Channels;
using HPD.Audio.WebRTC;
using HPD.Media.Srtp;
using HPD.Media.Transport;
using HPD.Media.WebRTC;

namespace HPD.Media.Dtls.BouncyCastle.Tests;

public sealed class BouncyCastleDtlsSrtpHandshakeTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(20);

    [Fact]
    public async Task Handshake_ServerPreferenceSelectsTheProfileAndBothSidesSeeThePeerCertificate()
    {
        using X509Certificate2 clientCertificate = CreateEcdsaCertificate("CN=client");
        using X509Certificate2 serverCertificate = CreateEcdsaCertificate("CN=server");
        (InMemoryPath clientPath, InMemoryPath serverPath) = InMemoryPath.CreatePair();

        (SecureHandshakeResult client, SecureHandshakeResult server) = await HandshakeAsync(
            clientPath, clientCertificate, [SrtpProtectionProfile.Aes128CmHmacSha1_80, SrtpProtectionProfile.AeadAes128Gcm],
            serverPath, serverCertificate, [SrtpProtectionProfile.AeadAes128Gcm, SrtpProtectionProfile.Aes128CmHmacSha1_80]);

        Assert.Equal(DtlsRole.Client, client.LocalRole);
        Assert.Equal(DtlsRole.Server, server.LocalRole);
        Assert.Equal(SrtpProtectionProfile.AeadAes128Gcm, client.NegotiatedSrtpProfile);
        Assert.Equal(SrtpProtectionProfile.AeadAes128Gcm, server.NegotiatedSrtpProfile);
        Assert.Equal(serverCertificate.RawData, client.PeerProof.CertificateDer.ToArray());
        Assert.Equal(clientCertificate.RawData, server.PeerProof.CertificateDer.ToArray());
    }

    [Theory]
    [InlineData(SrtpProtectionProfile.Aes128CmHmacSha1_80)]
    [InlineData(SrtpProtectionProfile.Aes128CmHmacSha1_32)]
    [InlineData(SrtpProtectionProfile.AeadAes128Gcm)]
    public async Task Handshake_KeysSrtpThatTheOtherSideCanUnprotect(SrtpProtectionProfile profile)
    {
        using X509Certificate2 clientCertificate = CreateEcdsaCertificate("CN=client");
        using X509Certificate2 serverCertificate = CreateEcdsaCertificate("CN=server");
        (InMemoryPath clientPath, InMemoryPath serverPath) = InMemoryPath.CreatePair();

        (SecureHandshakeResult client, SecureHandshakeResult server) = await HandshakeAsync(
            clientPath, clientCertificate, [profile], serverPath, serverCertificate, [profile]);

        var schedule = new WebRtcSrtpKeySchedule();
        SrtpProtectionMaterial clientMaterial = schedule.Derive(client);
        SrtpProtectionMaterial serverMaterial = schedule.Derive(server);
        Assert.Equal(clientMaterial.OutboundMasterKey.ToArray(), serverMaterial.InboundMasterKey.ToArray());
        Assert.Equal(clientMaterial.OutboundMasterSalt.ToArray(), serverMaterial.InboundMasterSalt.ToArray());
        Assert.Equal(serverMaterial.OutboundMasterKey.ToArray(), clientMaterial.InboundMasterKey.ToArray());
        Assert.NotEqual(clientMaterial.OutboundMasterKey.ToArray(), clientMaterial.InboundMasterKey.ToArray());
        AssertSrtpRoundTrip(clientMaterial, serverMaterial);
        AssertSrtpRoundTrip(serverMaterial, clientMaterial);
    }

    [Fact]
    public async Task Handshake_WorksWithRsaAndMixedCertificateTypes()
    {
        using X509Certificate2 rsaClient = CreateRsaCertificate("CN=rsa-client");
        using X509Certificate2 rsaServer = CreateRsaCertificate("CN=rsa-server");
        using X509Certificate2 ecdsaServer = CreateEcdsaCertificate("CN=ecdsa-server");

        (InMemoryPath a, InMemoryPath b) = InMemoryPath.CreatePair();
        (SecureHandshakeResult rsaToRsa, _) = await HandshakeAsync(
            a, rsaClient, [SrtpProtectionProfile.Aes128CmHmacSha1_80], b, rsaServer, [SrtpProtectionProfile.Aes128CmHmacSha1_80]);
        Assert.Equal(rsaServer.RawData, rsaToRsa.PeerProof.CertificateDer.ToArray());

        (InMemoryPath c, InMemoryPath d) = InMemoryPath.CreatePair();
        (SecureHandshakeResult rsaToEcdsa, SecureHandshakeResult ecdsaSide) = await HandshakeAsync(
            c, rsaClient, [SrtpProtectionProfile.Aes128CmHmacSha1_80], d, ecdsaServer, [SrtpProtectionProfile.Aes128CmHmacSha1_80]);
        Assert.Equal(ecdsaServer.RawData, rsaToEcdsa.PeerProof.CertificateDer.ToArray());
        Assert.Equal(rsaClient.RawData, ecdsaSide.PeerProof.CertificateDer.ToArray());
    }

    [Fact]
    public async Task Handshake_PeerCertificateVerifiesAgainstTheSdpFingerprint()
    {
        using X509Certificate2 clientCertificate = CreateEcdsaCertificate("CN=client");
        using X509Certificate2 serverCertificate = CreateEcdsaCertificate("CN=server");
        using X509Certificate2 impostor = CreateEcdsaCertificate("CN=impostor");
        (InMemoryPath clientPath, InMemoryPath serverPath) = InMemoryPath.CreatePair();

        (SecureHandshakeResult client, _) = await HandshakeAsync(
            clientPath, clientCertificate, [SrtpProtectionProfile.AeadAes128Gcm],
            serverPath, serverCertificate, [SrtpProtectionProfile.AeadAes128Gcm]);

        var verifier = new CertificateFingerprintPeerIdentityVerifier();
        Assert.True(verifier.Verify(client.PeerProof, Fingerprint(serverCertificate)).IsVerified);
        Assert.False(verifier.Verify(client.PeerProof, Fingerprint(impostor)).IsVerified);
    }

    [Fact]
    public async Task Handshake_FailsWhenNoSrtpProfileIsShared()
    {
        using X509Certificate2 clientCertificate = CreateEcdsaCertificate("CN=client");
        using X509Certificate2 serverCertificate = CreateEcdsaCertificate("CN=server");
        (InMemoryPath clientPath, InMemoryPath serverPath) = InMemoryPath.CreatePair();
        var handshake = new BouncyCastleDtlsSrtpHandshake(new BouncyCastleDtlsOptions { HandshakeTimeout = TimeSpan.FromSeconds(3) });

        Task<SecureHandshakeResult> client = handshake.HandshakeAsync(
            clientPath, new LocalCertificate { Certificate = clientCertificate }, Options(DtlsRole.Client, SrtpProtectionProfile.Aes128CmHmacSha1_80)).AsTask();
        Task<SecureHandshakeResult> server = handshake.HandshakeAsync(
            serverPath, new LocalCertificate { Certificate = serverCertificate }, Options(DtlsRole.Server, SrtpProtectionProfile.AeadAes128Gcm)).AsTask();

        await Assert.ThrowsAnyAsync<Exception>(() => server.WaitAsync(TestTimeout));
        await Assert.ThrowsAnyAsync<Exception>(() => client.WaitAsync(TestTimeout));
    }

    [Fact]
    public async Task Handshake_RecoversFromLostDatagramsByRetransmitting()
    {
        using X509Certificate2 clientCertificate = CreateEcdsaCertificate("CN=client");
        using X509Certificate2 serverCertificate = CreateEcdsaCertificate("CN=server");
        (InMemoryPath clientPath, InMemoryPath serverPath) = InMemoryPath.CreatePair();
        clientPath.DropNextSends = 1;
        serverPath.DropNextSends = 1;

        (SecureHandshakeResult client, SecureHandshakeResult server) = await HandshakeAsync(
            clientPath, clientCertificate, [SrtpProtectionProfile.AeadAes128Gcm],
            serverPath, serverCertificate, [SrtpProtectionProfile.AeadAes128Gcm]);

        Assert.Equal(server.NegotiatedSrtpProfile, client.NegotiatedSrtpProfile);
        Assert.True(clientPath.DroppedSends + serverPath.DroppedSends >= 2);
    }

    [Fact]
    public async Task Handshake_IgnoresNonDtlsDatagramsThatArriveDuringIt()
    {
        using X509Certificate2 clientCertificate = CreateEcdsaCertificate("CN=client");
        using X509Certificate2 serverCertificate = CreateEcdsaCertificate("CN=server");
        (InMemoryPath clientPath, InMemoryPath serverPath) = InMemoryPath.CreatePair();
        await serverPath.SendAsync(new byte[] { 0x80, 0x60, 0x00, 0x01, 0, 0, 0, 0, 0, 0, 0, 1 });
        await clientPath.SendAsync(new byte[] { 0x00, 0x01, 0x00, 0x00 });

        (SecureHandshakeResult client, _) = await HandshakeAsync(
            clientPath, clientCertificate, [SrtpProtectionProfile.AeadAes128Gcm],
            serverPath, serverCertificate, [SrtpProtectionProfile.AeadAes128Gcm]);

        Assert.Equal(SrtpProtectionProfile.AeadAes128Gcm, client.NegotiatedSrtpProfile);
    }

    [Fact]
    public async Task Handshake_IsCanceledByTheCallerWithoutWaitingForTheTimeout()
    {
        using X509Certificate2 certificate = CreateEcdsaCertificate("CN=client");
        (InMemoryPath clientPath, _) = InMemoryPath.CreatePair();
        var handshake = new BouncyCastleDtlsSrtpHandshake(new BouncyCastleDtlsOptions { HandshakeTimeout = TimeSpan.FromMinutes(1) });
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await handshake
            .HandshakeAsync(clientPath, new LocalCertificate { Certificate = certificate }, Options(DtlsRole.Client, SrtpProtectionProfile.AeadAes128Gcm), cancellation.Token)
            .AsTask()
            .WaitAsync(TestTimeout));
    }

    [Fact]
    public async Task Handshake_FailsAfterTheHandshakeTimeoutWhenThePeerIsSilent()
    {
        using X509Certificate2 certificate = CreateEcdsaCertificate("CN=client");
        (InMemoryPath clientPath, _) = InMemoryPath.CreatePair();
        var handshake = new BouncyCastleDtlsSrtpHandshake(new BouncyCastleDtlsOptions { HandshakeTimeout = TimeSpan.FromSeconds(1) });

        await Assert.ThrowsAnyAsync<Exception>(async () => await handshake
            .HandshakeAsync(clientPath, new LocalCertificate { Certificate = certificate }, Options(DtlsRole.Client, SrtpProtectionProfile.AeadAes128Gcm))
            .AsTask()
            .WaitAsync(TestTimeout));
    }

    [Fact]
    public async Task SecurityContext_RunsDtlsOverRealIcePathsAndProducesMatchingSrtpMaterial()
    {
        // The full HPD stack: authenticated ICE selects a path, DTLS runs over it, the SDP fingerprint
        // is verified, and SRTP material is derived through WebRtcAudioSecurityContext.
        await using var controlling = new PublicHostFullIceDatagramPathFactory(IceOptions(IceRole.Controlling));
        await using var controlled = new PublicHostFullIceDatagramPathFactory(IceOptions(IceRole.Controlled));
        Assert.True(controlled.TryReadCandidateEvent(out IceCandidateEvent controlledCandidate));
        while (controlling.TryReadCandidateEvent(out _))
        {
        }

        await controlling.SetRemoteCredentialsAsync(controlled.LocalCredentials);
        await controlled.SetRemoteCredentialsAsync(controlling.LocalCredentials);
        await controlling.AddRemoteCandidateAsync(controlledCandidate.Candidate);
        IDatagramPath[] paths = await ConnectBothAsync(controlling, controlled).WaitAsync(TestTimeout);
        await using IDatagramPath clientPath = paths[0];
        await using IDatagramPath serverPath = paths[1];

        using X509Certificate2 clientCertificate = CreateEcdsaCertificate("CN=client");
        using X509Certificate2 serverCertificate = CreateEcdsaCertificate("CN=server");
        var handshake = new BouncyCastleDtlsSrtpHandshake();
        Task<WebRtcAudioSecurityContext?> client = WebRtcAudioSecurityContext.CreateAsync(
            SecurityOptions(clientPath, handshake, clientCertificate, DtlsRole.Client, Fingerprint(serverCertificate))).AsTask();
        Task<WebRtcAudioSecurityContext?> server = WebRtcAudioSecurityContext.CreateAsync(
            SecurityOptions(serverPath, handshake, serverCertificate, DtlsRole.Server, Fingerprint(clientCertificate))).AsTask();
        WebRtcAudioSecurityContext?[] contexts = await Task.WhenAll(client, server).WaitAsync(TestTimeout);

        Assert.NotNull(contexts[0]);
        Assert.NotNull(contexts[1]);
        Assert.Equal(contexts[0]!.ProtectionMaterial.OutboundMasterKey.ToArray(), contexts[1]!.ProtectionMaterial.InboundMasterKey.ToArray());
        AssertSrtpRoundTrip(contexts[0]!.ProtectionMaterial, contexts[1]!.ProtectionMaterial);
    }

    private static WebRtcAudioSecurityOptions SecurityOptions(
        IDatagramPath path,
        ISecureHandshake handshake,
        X509Certificate2 certificate,
        DtlsRole role,
        ExpectedPeerIdentity expectedPeer)
    {
        return new WebRtcAudioSecurityOptions
        {
            Path = path,
            SecureHandshake = handshake,
            LocalCertificate = new LocalCertificate { Certificate = certificate },
            HandshakeOptions = Options(role, SrtpProtectionProfile.AeadAes128Gcm, SrtpProtectionProfile.Aes128CmHmacSha1_80),
            KeySchedule = new WebRtcSrtpKeySchedule(),
            PacketProtectorFactoryProvider = new SrtpFactoryProvider(),
            PeerIdentityVerifier = new CertificateFingerprintPeerIdentityVerifier(),
            ExpectedPeerIdentity = expectedPeer
        };
    }

    private static IceDatagramPathOptions IceOptions(IceRole role)
    {
        return new IceDatagramPathOptions
        {
            Mode = IceMode.PublicHostFull,
            BindEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            Role = role
        };
    }

    private static async Task<(SecureHandshakeResult Client, SecureHandshakeResult Server)> HandshakeAsync(
        IDatagramPath clientPath,
        X509Certificate2 clientCertificate,
        SrtpProtectionProfile[] clientProfiles,
        IDatagramPath serverPath,
        X509Certificate2 serverCertificate,
        SrtpProtectionProfile[] serverProfiles)
    {
        var handshake = new BouncyCastleDtlsSrtpHandshake();
        Task<SecureHandshakeResult> client = handshake.HandshakeAsync(
            clientPath, new LocalCertificate { Certificate = clientCertificate }, Options(DtlsRole.Client, clientProfiles)).AsTask();
        Task<SecureHandshakeResult> server = handshake.HandshakeAsync(
            serverPath, new LocalCertificate { Certificate = serverCertificate }, Options(DtlsRole.Server, serverProfiles)).AsTask();
        SecureHandshakeResult[] results = await Task.WhenAll(client, server).WaitAsync(TestTimeout);
        return (results[0], results[1]);
    }

    private static SecureHandshakeOptions Options(DtlsRole role, params SrtpProtectionProfile[] profiles)
    {
        return new SecureHandshakeOptions { PreferredLocalRole = role, SrtpProfiles = profiles };
    }

    private static void AssertSrtpRoundTrip(SrtpProtectionMaterial sender, SrtpProtectionMaterial receiver)
    {
        const uint Ssrc = 0x0A0B0C0D;
        var builder = new AesCmSha1SrtpPacketProtectorFactoryBuilder();
        IPacketProtector outbound = builder.Create(sender, new SrtpPacketProtectionOptions())
            .Create(PacketProtectionPurpose.Rtp, PacketDirection.Outbound, Ssrc);
        IPacketProtector inbound = builder.Create(receiver, new SrtpPacketProtectionOptions())
            .Create(PacketProtectionPurpose.Rtp, PacketDirection.Inbound, Ssrc);
        byte[] packet = new byte[64];
        packet[0] = 0x80;
        packet[1] = 0x6F;
        packet[8] = 0x0A;
        packet[9] = 0x0B;
        packet[10] = 0x0C;
        packet[11] = 0x0D;
        packet.AsSpan(12, 8).Fill(0x42);
        byte[] plain = packet[..20];

        Assert.Equal(PacketProtectionStatus.Success, outbound.Protect(packet, 20, out int protectedLength));
        Assert.Equal(PacketProtectionStatus.Success, inbound.Unprotect(packet, protectedLength, out int plainLength));
        Assert.Equal(plain, packet[..plainLength]);
    }

    private static ExpectedPeerIdentity Fingerprint(X509Certificate2 certificate)
    {
        return new ExpectedPeerIdentity
        {
            FingerprintAlgorithm = CertificateFingerprintAlgorithm.Sha256,
            Fingerprint = SHA256.HashData(certificate.RawData)
        };
    }

    private static X509Certificate2 CreateEcdsaCertificate(string subject)
    {
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return new CertificateRequest(subject, key, HashAlgorithmName.SHA256)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
    }

    private static X509Certificate2 CreateRsaCertificate(string subject)
    {
        using RSA key = RSA.Create(2048);
        return new CertificateRequest(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
    }

    /// <summary>
    /// Connects both agents. A selected path answers its peer's checks only while it is read, so the
    /// side that connects first keeps reading until the other has connected too.
    /// </summary>
    private static async Task<IDatagramPath[]> ConnectBothAsync(IIceDatagramPathFactory first, IIceDatagramPathFactory second)
    {
        using var bothConnected = new CancellationTokenSource();
        var serving = new List<Task>();
        async Task<IDatagramPath> ConnectAsync(IIceDatagramPathFactory factory)
        {
            IDatagramPath path = await factory.ConnectAsync();
            lock (serving)
            {
                serving.Add(ServeAsync(path, bothConnected.Token));
            }

            return path;
        }

        try
        {
            return await Task.WhenAll(ConnectAsync(first), ConnectAsync(second));
        }
        finally
        {
            bothConnected.Cancel();
            Task[] servers;
            lock (serving)
            {
                servers = [.. serving];
            }

            await Task.WhenAll(servers);
        }
    }

    private static async Task ServeAsync(IDatagramPath path, CancellationToken stop)
    {
        byte[] buffer = new byte[2048];
        try
        {
            while (!stop.IsCancellationRequested)
            {
                await path.ReceiveAsync(buffer, stop);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private sealed class SrtpFactoryProvider : IWebRtcAudioPacketProtectorFactoryProvider
    {
        public IPacketProtectorFactory Create(SrtpProtectionMaterial material)
        {
            return new AesCmSha1SrtpPacketProtectorFactoryBuilder().Create(material, new SrtpPacketProtectionOptions());
        }
    }

    /// <summary>An in-process datagram link that can drop sends to exercise DTLS retransmission.</summary>
    private sealed class InMemoryPath : IDatagramPath
    {
        private readonly Channel<byte[]> inbound = Channel.CreateUnbounded<byte[]>();
        private InMemoryPath? peer;

        public int DropNextSends { get; set; }

        public int DroppedSends { get; private set; }

        public IPEndPoint LocalEndPoint { get; private init; } = null!;

        public IPEndPoint RemoteEndPoint { get; private init; } = null!;

        public PathState State => PathState.Ready;

        public static (InMemoryPath Left, InMemoryPath Right) CreatePair()
        {
            var left = new InMemoryPath { LocalEndPoint = new IPEndPoint(IPAddress.Loopback, 1), RemoteEndPoint = new IPEndPoint(IPAddress.Loopback, 2) };
            var right = new InMemoryPath { LocalEndPoint = new IPEndPoint(IPAddress.Loopback, 2), RemoteEndPoint = new IPEndPoint(IPAddress.Loopback, 1) };
            left.peer = right;
            right.peer = left;
            return (left, right);
        }

        public ValueTask<PathStateChange?> ReadStateChangeAsync(CancellationToken cancellationToken = default) => new((PathStateChange?)null);

        public async ValueTask<DatagramReceiveResult> ReceiveAsync(Memory<byte> destination, CancellationToken cancellationToken = default)
        {
            byte[] datagram = await inbound.Reader.ReadAsync(cancellationToken);
            datagram.CopyTo(destination);
            return new DatagramReceiveResult
            {
                HasDatagram = true,
                BytesWritten = datagram.Length,
                LocalEndPoint = LocalEndPoint,
                RemoteEndPoint = RemoteEndPoint,
                ReceivedAt = DateTimeOffset.UtcNow,
                Hint = DatagramProtocolClassifier.Classify(datagram)
            };
        }

        public ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
        {
            if (DropNextSends > 0)
            {
                DropNextSends--;
                DroppedSends++;
                return ValueTask.CompletedTask;
            }

            peer!.inbound.Writer.TryWrite(payload.ToArray());
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

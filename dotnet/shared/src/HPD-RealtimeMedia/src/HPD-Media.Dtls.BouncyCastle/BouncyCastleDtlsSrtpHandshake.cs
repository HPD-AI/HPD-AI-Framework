#nullable enable

using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using HPD.Media.Transport;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Security;
using Org.BouncyCastle.Tls;
using Org.BouncyCastle.Tls.Crypto;
using Org.BouncyCastle.Tls.Crypto.Impl.BC;
using BcCertificateRequest = Org.BouncyCastle.Tls.CertificateRequest;
using BcHashAlgorithm = Org.BouncyCastle.Tls.HashAlgorithm;
using BcSrtpProfile = Org.BouncyCastle.Tls.SrtpProtectionProfile;
using SrtpProtectionProfile = HPD.Media.Transport.SrtpProtectionProfile;

namespace HPD.Media.Dtls.BouncyCastle;

/// <summary>
/// Configures <see cref="BouncyCastleDtlsSrtpHandshake"/>.
/// </summary>
public sealed class BouncyCastleDtlsOptions
{
    /// <summary>Gets the time the whole handshake may take, including retransmissions.</summary>
    public TimeSpan HandshakeTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Gets the largest DTLS datagram sent. Handshake messages are fragmented to fit; 1200 bytes
    /// leaves room for ICE, TURN, and IPv6 headers on common paths.
    /// </summary>
    public int MaximumDatagramSize { get; init; } = 1200;

    /// <summary>
    /// Gets how long a DTLS server keeps reading after the handshake to answer a client that
    /// retransmits its final flight because the server's last flight was lost (RFC 6347 section
    /// 4.2.4). Zero, the default, disables it. Set it to at least the peer's handshake timeout: a
    /// client retransmits with a doubling timer, so a short linger can stop listening before the
    /// retransmission arrives and leave the client to time out. It ends early when the path
    /// completes. Enable it only on a path that carries nothing but
    /// DTLS, such as the DTLS view of <c>WebRtcAudioMediaSession</c>; on a shared path the lingering
    /// reader would consume media.
    /// </summary>
    public TimeSpan ServerRetransmitLinger { get; init; } = TimeSpan.Zero;
}

/// <summary>
/// Runs a DTLS 1.2 handshake with the use_srtp extension (RFC 5764) over a selected datagram path,
/// with mutual certificate authentication as WebRTC requires (RFC 8827 section 6.5).
/// </summary>
/// <remarks>
/// <para>
/// The local role comes from <see cref="SecureHandshakeOptions.PreferredLocalRole"/> (SDP
/// <c>a=setup:active</c> is the client); it defaults to client. The server selects the first of
/// its <see cref="SecureHandshakeOptions.SrtpProfiles"/> that the client offered. Peer
/// certificates are not chain-validated here: WebRTC peers use self-signed certificates and
/// identity is checked against the SDP fingerprint by an <see cref="IPeerIdentityVerifier"/>.
/// </para>
/// <para>
/// The path is read only for the duration of the handshake. Non-DTLS datagrams that arrive while
/// it runs, such as early SRTP from a peer that finished first, are dropped. A DTLS server that
/// must answer a retransmitted final flight after completing can keep reading for
/// <see cref="BouncyCastleDtlsOptions.ServerRetransmitLinger"/> on a DTLS-only path.
/// </para>
/// </remarks>
public sealed class BouncyCastleDtlsSrtpHandshake : ISecureHandshake
{
    private readonly BouncyCastleDtlsOptions options;

    /// <summary>Initializes a new instance of the <see cref="BouncyCastleDtlsSrtpHandshake"/> class.</summary>
    /// <summary>
    /// Creates a handshake per call for its DTLS role. As server it lingers for the handshake timeout
    /// (at least) to answer a retransmitted client final flight; as client it does not linger.
    /// </summary>
    /// <param name="options">Base options; the linger is set from the role and the handshake timeout.</param>
    public static Func<DtlsRole, ISecureHandshake> ForCalls(BouncyCastleDtlsOptions? options = null)
    {
        BouncyCastleDtlsOptions baseOptions = options ?? new BouncyCastleDtlsOptions();
        return role => new BouncyCastleDtlsSrtpHandshake(new BouncyCastleDtlsOptions
        {
            HandshakeTimeout = baseOptions.HandshakeTimeout,
            MaximumDatagramSize = baseOptions.MaximumDatagramSize,
            ServerRetransmitLinger = role == DtlsRole.Server
                ? (baseOptions.ServerRetransmitLinger > baseOptions.HandshakeTimeout ? baseOptions.ServerRetransmitLinger : baseOptions.HandshakeTimeout)
                : TimeSpan.Zero
        });
    }

    public BouncyCastleDtlsSrtpHandshake(BouncyCastleDtlsOptions? options = null)
    {
        this.options = options ?? new BouncyCastleDtlsOptions();
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(this.options.HandshakeTimeout, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(this.options.MaximumDatagramSize, 256);
    }

    /// <inheritdoc />
    public async ValueTask<SecureHandshakeResult> HandshakeAsync(
        IDatagramPath path,
        LocalCertificate localCertificate,
        SecureHandshakeOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(localCertificate);
        ArgumentNullException.ThrowIfNull(localCertificate.Certificate);
        ArgumentNullException.ThrowIfNull(options);

        int[] profiles = MapProfiles(options.SrtpProfiles.Span);
        if (profiles.Length == 0)
        {
            throw new ArgumentException("At least one supported SRTP protection profile is required.", nameof(options));
        }

        DtlsRole role = options.PreferredLocalRole ?? DtlsRole.Client;
        var crypto = new BcTlsCrypto(new SecureRandom());
        LocalCredentials credentials = LocalCredentials.Create(localCertificate.Certificate, crypto);
        int timeoutMillis = (int)Math.Min(int.MaxValue, this.options.HandshakeTimeout.TotalMilliseconds);

        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var transport = new DatagramPathTransport(path, this.options.MaximumDatagramSize, cancellation.Token);
        bool lingering = false;
        try
        {
            (SecureHandshakeResult result, DtlsTransport dtls) = await Task.Factory.StartNew(
                () => role == DtlsRole.Client
                    ? RunClient(crypto, credentials, profiles, timeoutMillis, transport)
                    : RunServer(crypto, credentials, profiles, timeoutMillis, transport),
                cancellation.Token,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default).ConfigureAwait(false);

            if (role == DtlsRole.Server && this.options.ServerRetransmitLinger > TimeSpan.Zero)
            {
                lingering = true;
                _ = LingerAsync(dtls, transport, cancellation, this.options.ServerRetransmitLinger);
            }

            return result;
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        finally
        {
            if (!lingering)
            {
                await cancellation.CancelAsync().ConfigureAwait(false);
                await transport.DisposeAsync().ConfigureAwait(false);
                cancellation.Dispose();
            }
        }
    }

    /// <summary>
    /// Keeps the server's DTLS record layer reading so a retransmitted client final flight is
    /// answered with the server's final flight again, then releases the transport.
    /// </summary>
    private static async Task LingerAsync(
        DtlsTransport dtls,
        DatagramPathTransport transport,
        CancellationTokenSource cancellation,
        TimeSpan linger)
    {
        try
        {
            await Task.Factory.StartNew(
                () =>
                {
                    byte[] buffer = new byte[dtls.GetReceiveLimit()];
                    DateTime deadline = DateTime.UtcNow + linger;
                    while (DateTime.UtcNow < deadline && !cancellation.IsCancellationRequested && !transport.IsPathCompleted)
                    {
                        // A retransmitted flight wakes the receive at once; the wait only bounds how
                        // soon the deadline or a completed path is noticed. Each BouncyCastle receive
                        // allocates record buffers, so polling rarely keeps the linger cheap.
                        int wait = (int)Math.Clamp((deadline - DateTime.UtcNow).TotalMilliseconds, 1, 1000);
                        try
                        {
                            _ = dtls.Receive(buffer, 0, buffer.Length, wait);
                        }
                        catch (Exception)
                        {
                            return;
                        }
                    }
                },
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default).ConfigureAwait(false);
        }
        finally
        {
            await cancellation.CancelAsync().ConfigureAwait(false);
            await transport.DisposeAsync().ConfigureAwait(false);
            cancellation.Dispose();
        }
    }

    private static (SecureHandshakeResult Result, DtlsTransport Dtls) RunClient(
        BcTlsCrypto crypto,
        LocalCredentials credentials,
        int[] profiles,
        int timeoutMillis,
        DatagramPathTransport transport)
    {
        var client = new SrtpClient(crypto, credentials, profiles, timeoutMillis);
        DtlsTransport dtls = new DtlsClientProtocol().Connect(client, transport);
        return (CreateResult(DtlsRole.Client, client.PeerCertificateDer, client.SelectedProfile, client.SrtpKeyingMaterial), dtls);
    }

    private static (SecureHandshakeResult Result, DtlsTransport Dtls) RunServer(
        BcTlsCrypto crypto,
        LocalCredentials credentials,
        int[] profiles,
        int timeoutMillis,
        DatagramPathTransport transport)
    {
        var server = new SrtpServer(crypto, credentials, profiles, timeoutMillis);
        DtlsTransport dtls = new DtlsServerProtocol().Accept(server, transport);
        return (CreateResult(DtlsRole.Server, server.PeerCertificateDer, server.SelectedProfile, server.SrtpKeyingMaterial), dtls);
    }

    private static SecureHandshakeResult CreateResult(
        DtlsRole role,
        byte[]? peerCertificate,
        int selectedProfile,
        byte[]? srtpKeyingMaterial)
    {
        if (peerCertificate is null || selectedProfile < 0 || srtpKeyingMaterial is null)
        {
            throw new TlsFatalAlert(AlertDescription.handshake_failure);
        }

        return new SecureHandshakeResult
        {
            LocalRole = role,
            PeerProof = new PeerProofMaterial { CertificateDer = peerCertificate },
            NegotiatedSrtpProfile = MapProfile(selectedProfile),
            KeyExporter = new KeyExporter(srtpKeyingMaterial)
        };
    }

    private static int[] MapProfiles(ReadOnlySpan<SrtpProtectionProfile> profiles)
    {
        var mapped = new List<int>(profiles.Length);
        foreach (SrtpProtectionProfile profile in profiles)
        {
            int value = profile switch
            {
                SrtpProtectionProfile.Aes128CmHmacSha1_80 => BcSrtpProfile.SRTP_AES128_CM_HMAC_SHA1_80,
                SrtpProtectionProfile.Aes128CmHmacSha1_32 => BcSrtpProfile.SRTP_AES128_CM_HMAC_SHA1_32,
                SrtpProtectionProfile.AeadAes128Gcm => BcSrtpProfile.SRTP_AEAD_AES_128_GCM,
                _ => -1
            };

            if (value >= 0 && !mapped.Contains(value))
            {
                mapped.Add(value);
            }
        }

        return [.. mapped];
    }

    private static SrtpProtectionProfile MapProfile(int profile)
    {
        return profile switch
        {
            BcSrtpProfile.SRTP_AES128_CM_HMAC_SHA1_80 => SrtpProtectionProfile.Aes128CmHmacSha1_80,
            BcSrtpProfile.SRTP_AES128_CM_HMAC_SHA1_32 => SrtpProtectionProfile.Aes128CmHmacSha1_32,
            BcSrtpProfile.SRTP_AEAD_AES_128_GCM => SrtpProtectionProfile.AeadAes128Gcm,
            _ => throw new TlsFatalAlert(AlertDescription.illegal_parameter)
        };
    }

    /// <summary>The local certificate and private key in BouncyCastle form.</summary>
    private sealed class LocalCredentials
    {
        private LocalCredentials(Certificate certificate, AsymmetricKeyParameter privateKey, bool isEcdsa)
        {
            Certificate = certificate;
            PrivateKey = privateKey;
            IsEcdsa = isEcdsa;
        }

        public Certificate Certificate { get; }

        public AsymmetricKeyParameter PrivateKey { get; }

        public bool IsEcdsa { get; }

        public SignatureAndHashAlgorithm SignatureAlgorithm => SignatureAndHashAlgorithm.GetInstance(
            BcHashAlgorithm.sha256,
            IsEcdsa ? Org.BouncyCastle.Tls.SignatureAlgorithm.ecdsa : Org.BouncyCastle.Tls.SignatureAlgorithm.rsa);

        public static LocalCredentials Create(X509Certificate2 certificate, BcTlsCrypto crypto)
        {
            byte[] pkcs8;
            bool isEcdsa;
            using (ECDsa? ecdsa = certificate.GetECDsaPrivateKey())
            using (RSA? rsa = ecdsa is null ? certificate.GetRSAPrivateKey() : null)
            {
                if (ecdsa is not null)
                {
                    pkcs8 = ExportPkcs8(ecdsa);
                    isEcdsa = true;
                }
                else if (rsa is not null)
                {
                    pkcs8 = ExportPkcs8(rsa);
                    isEcdsa = false;
                }
                else
                {
                    throw new ArgumentException("The local DTLS certificate needs an ECDSA or RSA private key.", nameof(certificate));
                }
            }

            try
            {
                var chain = new Certificate([crypto.CreateCertificate(certificate.RawData)]);
                return new LocalCredentials(chain, PrivateKeyFactory.CreateKey(pkcs8), isEcdsa);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(pkcs8);
            }
        }

        private static byte[] ExportPkcs8(AsymmetricAlgorithm key)
        {
            try
            {
                return key.ExportPkcs8PrivateKey();
            }
            catch (CryptographicException)
            {
                // Some platform key stores only allow encrypted export.
                byte[] password = RandomNumberGenerator.GetBytes(16);
                var parameters = new PbeParameters(PbeEncryptionAlgorithm.Aes128Cbc, HashAlgorithmName.SHA256, 1);
                byte[] encrypted = key.ExportEncryptedPkcs8PrivateKey(password, parameters);
                using AsymmetricAlgorithm copy = key is ECDsa ? ECDsa.Create() : RSA.Create();
                copy.ImportEncryptedPkcs8PrivateKey(password, encrypted, out _);
                return copy.ExportPkcs8PrivateKey();
            }
        }

        public TlsCredentialedSigner CreateSigner(TlsContext context, BcTlsCrypto crypto)
        {
            return new BcDefaultTlsCredentialedSigner(
                new TlsCryptoParameters(context),
                crypto,
                PrivateKey,
                Certificate,
                SignatureAlgorithm);
        }

        public int[] CipherSuites => IsEcdsa
            ?
            [
                CipherSuite.TLS_ECDHE_ECDSA_WITH_AES_128_GCM_SHA256,
                CipherSuite.TLS_ECDHE_ECDSA_WITH_AES_256_GCM_SHA384,
                CipherSuite.TLS_ECDHE_ECDSA_WITH_AES_128_CBC_SHA
            ]
            :
            [
                CipherSuite.TLS_ECDHE_RSA_WITH_AES_128_GCM_SHA256,
                CipherSuite.TLS_ECDHE_RSA_WITH_AES_256_GCM_SHA384,
                CipherSuite.TLS_ECDHE_RSA_WITH_AES_128_CBC_SHA
            ];
    }

    private static readonly int[] AllCipherSuites =
    [
        CipherSuite.TLS_ECDHE_ECDSA_WITH_AES_128_GCM_SHA256,
        CipherSuite.TLS_ECDHE_RSA_WITH_AES_128_GCM_SHA256,
        CipherSuite.TLS_ECDHE_ECDSA_WITH_AES_256_GCM_SHA384,
        CipherSuite.TLS_ECDHE_RSA_WITH_AES_256_GCM_SHA384,
        CipherSuite.TLS_ECDHE_ECDSA_WITH_AES_128_CBC_SHA,
        CipherSuite.TLS_ECDHE_RSA_WITH_AES_128_CBC_SHA
    ];

    private sealed class SrtpClient(BcTlsCrypto crypto, LocalCredentials credentials, int[] profiles, int timeoutMillis)
        : DefaultTlsClient(crypto)
    {
        public byte[]? PeerCertificateDer { get; private set; }

        public int SelectedProfile { get; private set; } = -1;

        public byte[]? SrtpKeyingMaterial { get; private set; }

        public override int GetHandshakeTimeoutMillis() => timeoutMillis;

        public override void NotifyHandshakeComplete()
        {
            base.NotifyHandshakeComplete();
            SrtpKeyingMaterial = KeyExporter.Capture(m_context);
        }

        protected override ProtocolVersion[] GetSupportedVersions() => ProtocolVersion.DTLSv12.Only();

        protected override int[] GetSupportedCipherSuites() => AllCipherSuites;

        public override IDictionary<int, byte[]> GetClientExtensions()
        {
            IDictionary<int, byte[]> extensions = base.GetClientExtensions() ?? new Dictionary<int, byte[]>();
            TlsSrtpUtilities.AddUseSrtpExtension(extensions, new UseSrtpData(profiles, []));
            return extensions;
        }

        public override void ProcessServerExtensions(IDictionary<int, byte[]> serverExtensions)
        {
            base.ProcessServerExtensions(serverExtensions);
            UseSrtpData? selected = TlsSrtpUtilities.GetUseSrtpExtension(serverExtensions);

            // RFC 5764 section 4.1.1: the server returns exactly one profile the client offered.
            if (selected is null ||
                selected.ProtectionProfiles.Length != 1 ||
                Array.IndexOf(profiles, selected.ProtectionProfiles[0]) < 0)
            {
                throw new TlsFatalAlert(AlertDescription.illegal_parameter);
            }

            SelectedProfile = selected.ProtectionProfiles[0];
        }

        public override TlsAuthentication GetAuthentication() => new ClientAuthentication(this);

        private sealed class ClientAuthentication(SrtpClient client) : TlsAuthentication
        {
            public void NotifyServerCertificate(TlsServerCertificate serverCertificate)
            {
                if (serverCertificate.Certificate is null || serverCertificate.Certificate.IsEmpty)
                {
                    throw new TlsFatalAlert(AlertDescription.bad_certificate);
                }

                client.PeerCertificateDer = serverCertificate.Certificate.GetCertificateAt(0).GetEncoded();
            }

            public TlsCredentials GetClientCredentials(BcCertificateRequest certificateRequest)
            {
                return client.credentials.CreateSigner(client.m_context, client.crypto);
            }
        }

        private readonly LocalCredentials credentials = credentials;
        private readonly BcTlsCrypto crypto = crypto;
    }

    private sealed class SrtpServer(BcTlsCrypto crypto, LocalCredentials credentials, int[] profiles, int timeoutMillis)
        : DefaultTlsServer(crypto)
    {
        private UseSrtpData? selection;

        public byte[]? PeerCertificateDer { get; private set; }

        public int SelectedProfile { get; private set; } = -1;

        public byte[]? SrtpKeyingMaterial { get; private set; }

        public override int GetHandshakeTimeoutMillis() => timeoutMillis;

        public override void NotifyHandshakeComplete()
        {
            base.NotifyHandshakeComplete();
            SrtpKeyingMaterial = KeyExporter.Capture(m_context);
        }

        protected override ProtocolVersion[] GetSupportedVersions() => ProtocolVersion.DTLSv12.Only();

        protected override int[] GetSupportedCipherSuites() => credentials.CipherSuites;

        public override void ProcessClientExtensions(IDictionary<int, byte[]> clientExtensions)
        {
            base.ProcessClientExtensions(clientExtensions);
            UseSrtpData? offered = TlsSrtpUtilities.GetUseSrtpExtension(clientExtensions);
            if (offered is null)
            {
                throw new TlsFatalAlert(AlertDescription.handshake_failure);
            }

            // The server's preference order wins among the profiles the client offered.
            foreach (int profile in profiles)
            {
                if (Array.IndexOf(offered.ProtectionProfiles, profile) >= 0)
                {
                    SelectedProfile = profile;
                    selection = new UseSrtpData([profile], []);
                    return;
                }
            }

            throw new TlsFatalAlert(AlertDescription.handshake_failure);
        }

        public override IDictionary<int, byte[]> GetServerExtensions()
        {
            IDictionary<int, byte[]> extensions = base.GetServerExtensions() ?? new Dictionary<int, byte[]>();
            TlsSrtpUtilities.AddUseSrtpExtension(extensions, selection!);
            return extensions;
        }

        public override BcCertificateRequest GetCertificateRequest()
        {
            // WebRTC requires the client certificate too (RFC 8827 section 6.5).
            short[] certificateTypes = [ClientCertificateType.ecdsa_sign, ClientCertificateType.rsa_sign];
            var algorithms = new List<SignatureAndHashAlgorithm>
            {
                SignatureAndHashAlgorithm.GetInstance(BcHashAlgorithm.sha256, Org.BouncyCastle.Tls.SignatureAlgorithm.ecdsa),
                SignatureAndHashAlgorithm.GetInstance(BcHashAlgorithm.sha256, Org.BouncyCastle.Tls.SignatureAlgorithm.rsa),
                SignatureAndHashAlgorithm.GetInstance(BcHashAlgorithm.sha384, Org.BouncyCastle.Tls.SignatureAlgorithm.ecdsa),
                SignatureAndHashAlgorithm.GetInstance(BcHashAlgorithm.sha384, Org.BouncyCastle.Tls.SignatureAlgorithm.rsa)
            };
            return new BcCertificateRequest(certificateTypes, algorithms, null);
        }

        public override void NotifyClientCertificate(Certificate clientCertificate)
        {
            if (clientCertificate is null || clientCertificate.IsEmpty)
            {
                throw new TlsFatalAlert(AlertDescription.certificate_required);
            }

            PeerCertificateDer = clientCertificate.GetCertificateAt(0).GetEncoded();
        }

        protected override TlsCredentialedSigner GetECDsaSignerCredentials() =>
            credentials.IsEcdsa ? credentials.CreateSigner(m_context, crypto) : base.GetECDsaSignerCredentials();

        protected override TlsCredentialedSigner GetRsaSignerCredentials() =>
            !credentials.IsEcdsa ? credentials.CreateSigner(m_context, crypto) : base.GetRsaSignerCredentials();

        private readonly BcTlsCrypto crypto = crypto;
    }

    /// <summary>
    /// Serves the DTLS-SRTP exporter output (RFC 5764 section 4.2). BouncyCastle discards the master
    /// secret when the handshake completes, so the block is exported once, at completion, at the
    /// largest length any supported profile needs. TLS 1.2 PRF output is a stream, so a shorter
    /// request is a prefix of it. Other labels, and requests with a context, are not available.
    /// </summary>
    private sealed class KeyExporter(byte[] srtpKeyingMaterial) : IKeyExporter
    {
        private const string DtlsSrtpLabel = "EXTRACTOR-dtls_srtp";

        // Two master keys and two master salts: 2 * (16 + 14) for AES-CM, the largest profile.
        private const int MaximumLength = 60;

        public static byte[] Capture(TlsContext context)
        {
            return context.ExportKeyingMaterial(DtlsSrtpLabel, null, MaximumLength);
        }

        public bool TryExport(string label, ReadOnlySpan<byte> contextValue, Span<byte> destination)
        {
            if (!string.Equals(label, DtlsSrtpLabel, StringComparison.Ordinal) ||
                !contextValue.IsEmpty ||
                destination.Length > srtpKeyingMaterial.Length)
            {
                return false;
            }

            srtpKeyingMaterial.AsSpan(0, destination.Length).CopyTo(destination);
            return true;
        }
    }

    /// <summary>
    /// Adapts an async <see cref="IDatagramPath"/> to BouncyCastle's blocking DTLS transport. A pump
    /// reads DTLS datagrams into a queue for the handshake thread and stops when disposed.
    /// </summary>
    private sealed class DatagramPathTransport : DatagramTransport, IAsyncDisposable
    {
        private const int ReceiveLimit = 2048;
        private const int MaxQueuedDatagrams = 64;

        private readonly IDatagramPath path;
        private readonly int sendLimit;
        private readonly CancellationToken cancellationToken;
        private readonly BlockingCollection<byte[]> received = new(MaxQueuedDatagrams);
        private readonly CancellationTokenSource stopPump = new();
        private readonly Task pump;
        private volatile bool pathCompleted;

        public DatagramPathTransport(IDatagramPath path, int sendLimit, CancellationToken cancellationToken)
        {
            this.path = path;
            this.sendLimit = sendLimit;
            this.cancellationToken = cancellationToken;
            pump = Task.Run(() => PumpAsync(stopPump.Token));
        }

        /// <summary>Gets a value indicating whether the path stopped delivering datagrams.</summary>
        public bool IsPathCompleted => pathCompleted;

        public int GetReceiveLimit() => ReceiveLimit;

        public int GetSendLimit() => sendLimit;

        public int Receive(byte[] buf, int off, int len, int waitMillis) => Receive(buf.AsSpan(off, len), waitMillis);

        public int Receive(Span<byte> buffer, int waitMillis)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (!received.TryTake(out byte[]? datagram, waitMillis, cancellationToken))
                {
                    return -1;
                }

                int length = Math.Min(datagram.Length, buffer.Length);
                datagram.AsSpan(0, length).CopyTo(buffer);
                return length;
            }
            catch (InvalidOperationException)
            {
                return -1;
            }
        }

        public void Send(byte[] buf, int off, int len) => Send(buf.AsSpan(off, len));

        public void Send(ReadOnlySpan<byte> buffer)
        {
            cancellationToken.ThrowIfCancellationRequested();
            path.SendAsync(buffer.ToArray(), cancellationToken).AsTask().GetAwaiter().GetResult();
        }

        public void Close()
        {
            // The path belongs to the caller; the handshake does not close it.
        }

        public async ValueTask DisposeAsync()
        {
            await stopPump.CancelAsync().ConfigureAwait(false);
            try
            {
                await pump.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }

            received.CompleteAdding();
            received.Dispose();
            stopPump.Dispose();
        }

        private async Task PumpAsync(CancellationToken stop)
        {
            byte[] buffer = new byte[ReceiveLimit];
            while (!stop.IsCancellationRequested)
            {
                DatagramReceiveResult result;
                try
                {
                    result = await path.ReceiveAsync(buffer, stop).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex) when (ex is ObjectDisposedException or System.Net.Sockets.SocketException)
                {
                    pathCompleted = true;
                    return;
                }

                if (!result.HasDatagram)
                {
                    pathCompleted = true;
                    return;
                }

                // RFC 7983: only DTLS belongs to the handshake; anything else is not ours to keep.
                if (result.Hint == DatagramProtocolHint.Dtls)
                {
                    _ = received.TryAdd(buffer.AsSpan(0, result.BytesWritten).ToArray());
                }
            }
        }
    }
}

#nullable enable

using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using HPD.Audio.Codecs;
using HPD.Audio.Codecs.G711;
using HPD.Audio.Codecs.Opus;
using HPD.Audio.Primitives;
using HPD.Audio.WebRTC;
using HPD.Media.Sdp;
using HPD.Media.Srtp;
using HPD.Media.Transport;
using HPD.Media.WebRTC;

namespace HPD.Media.Dtls.BouncyCastle.Tests;

/// <summary>
/// Two HPD peers over the whole stack: authenticated ICE on loopback, SDP offer/answer through the
/// session state and media map, DTLS-SRTP, SRTP, RTP, and a real codec, with audio frames going in
/// one side and coming out the other.
/// </summary>
public sealed class WebRtcAudioMediaSessionTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task Pcmu_AudioFlowsBothWaysThroughTheWholeStack()
    {
        var codec = new Codec(
            new SdpRtpMap { PayloadType = 0, EncodingName = "PCMU", ClockRate = 8000 },
            Fmtp: null,
            new G711CodecFactory(),
            SampleRate: 8000,
            Channels: 1);

        await AssertAudioFlowsBothWays(codec);
    }

    [OpusFact]
    public async Task Opus_AudioFlowsBothWaysThroughTheWholeStack()
    {
        Assert.True(LibOpusCodecProviderFactory.TryCreate(
            new LibOpusOptions { LibraryPath = OpusLibrary.Path }, out LibOpusCodecProviderFactory? opus, out string? error), error);
        using (opus)
        {
            var codec = new Codec(
                new SdpRtpMap { PayloadType = 111, EncodingName = "opus", ClockRate = 48000, ChannelCount = 2 },
                new SdpFmtp { PayloadType = 111, Parameters = "minptime=10;useinbandfec=1" },
                new OpusCodecFactory(opus!),
                SampleRate: 48000,
                Channels: 2);

            await AssertAudioFlowsBothWays(codec);
        }
    }

    [Fact]
    public async Task EarlySrtp_ThatArrivesBeforeTheFinalDtlsFlightIsReplayedOnceKeysExist()
    {
        // Hold the offerer's final DTLS flight (ChangeCipherSpec and epoch-1 Finished) at the
        // answerer. The offerer, the DTLS server, completes and sends SRTP that reaches the answerer
        // while it still has no keys; only then is the final flight released.
        var codec = new Codec(
            new SdpRtpMap { PayloadType = 0, EncodingName = "PCMU", ClockRate = 8000 },
            Fmtp: null,
            new G711CodecFactory(),
            SampleRate: 8000,
            Channels: 1);
        FinalFlightGatePath? gate = null;
        await using Peers peers = await Peers.ConnectAsync(codec, answererPath => gate = new FinalFlightGatePath(answererPath));

        Task<WebRtcAudioMediaSession?> answererStart = WebRtcAudioMediaSession.StartAsync(peers.AnswererOptions).AsTask();
        WebRtcAudioMediaSession? offerer = await WebRtcAudioMediaSession.StartAsync(peers.OffererOptions).AsTask().WaitAsync(TestTimeout);
        Assert.NotNull(offerer);
        await using (offerer)
        {
            const int Frames = 10;
            await SendTone(offerer.OutboundAudio!, codec, 440, Frames);
            await gate!.WaitForMediaAsync(Frames).WaitAsync(TestTimeout);
            Assert.False(answererStart.IsCompleted);

            gate.ReleaseFinalFlight();
            WebRtcAudioMediaSession? answerer = await answererStart.WaitAsync(TestTimeout);
            Assert.NotNull(answerer);
            await using (answerer)
            {
                _ = await ReceiveSamples(answerer.InboundAudio!, codec, Frames);
                Assert.Equal(Frames, answerer.ReceivedRtpPackets);
                Assert.Equal(0, answerer.DroppedRtpPackets);
            }
        }
    }

    private static async Task AssertAudioFlowsBothWays(Codec codec)
    {
        await using Peers peers = await Peers.ConnectAsync(codec);

        // The offerer is the DTLS server and finishes first; it starts sending immediately, so its
        // first packets reach the answerer before the answerer has keys and must be replayed.
        Task<WebRtcAudioMediaSession?> offererStart = WebRtcAudioMediaSession.StartAsync(peers.OffererOptions).AsTask();
        Task<WebRtcAudioMediaSession?> answererStart = WebRtcAudioMediaSession.StartAsync(peers.AnswererOptions).AsTask();
        WebRtcAudioMediaSession? offerer = await offererStart.WaitAsync(TestTimeout);
        Assert.NotNull(offerer);
        await using (offerer)
        {
            const int Frames = 25;
            Task sendEarly = SendTone(offerer.OutboundAudio!, codec, 440, Frames);
            WebRtcAudioMediaSession? answerer = await answererStart.WaitAsync(TestTimeout);
            Assert.NotNull(answerer);
            await using (answerer)
            {
                await sendEarly;
                short[] atAnswerer = await ReceiveSamples(answerer.InboundAudio!, codec, Frames);
                Assert.Equal(Frames, answerer.ReceivedRtpPackets);
                Assert.Equal(0, answerer.DroppedRtpPackets);
                AssertTone(atAnswerer, codec.SampleRate, 440, 1300);

                await SendTone(answerer.OutboundAudio!, codec, 600, Frames);
                short[] atOfferer = await ReceiveSamples(offerer.InboundAudio!, codec, Frames);
                Assert.Equal(Frames, offerer.ReceivedRtpPackets);
                AssertTone(atOfferer, codec.SampleRate, 600, 1500);

                Assert.Equal(
                    offerer.Security.ProtectionMaterial.OutboundMasterKey.ToArray(),
                    answerer.Security.ProtectionMaterial.InboundMasterKey.ToArray());
            }
        }
    }

    private static async Task SendTone(IAudioSink sink, Codec codec, double frequency, int frames)
    {
        int samples = codec.SampleRate / 50;
        for (int frame = 0; frame < frames; frame++)
        {
            byte[] pcm = new byte[samples * codec.Channels * 2];
            for (int i = 0; i < samples; i++)
            {
                short value = (short)(Math.Sin(2 * Math.PI * frequency * ((frame * samples) + i) / codec.SampleRate) * 10000);
                for (int channel = 0; channel < codec.Channels; channel++)
                {
                    BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(((i * codec.Channels) + channel) * 2), value);
                }
            }

            await sink.WriteAsync(new AudioFrame { Data = pcm, Format = sink.PreferredFormat!.Value, SamplesPerChannel = samples });
        }
    }

    private static async Task<short[]> ReceiveSamples(IAudioSource source, Codec codec, int frames)
    {
        var samples = new List<short>();
        using var timeout = new CancellationTokenSource(TestTimeout);
        for (int i = 0; i < frames; i++)
        {
            AudioReadResult result = await source.ReadAsync(timeout.Token);
            Assert.True(result.HasFrame);
            ReadOnlySpan<byte> data = result.Frame.Data.Span;
            for (int offset = 0; offset < data.Length; offset += codec.Channels * 2)
            {
                samples.Add(BinaryPrimitives.ReadInt16LittleEndian(data[offset..]));
            }
        }

        return [.. samples];
    }

    private static void AssertTone(short[] samples, int sampleRate, double tone, double other)
    {
        // Skip the first 100 ms (codec lookahead and onset).
        ReadOnlySpan<short> steady = samples.AsSpan(sampleRate / 10);
        Assert.True(Goertzel(steady, sampleRate, tone) > 50 * Goertzel(steady, sampleRate, other));
    }

    private static double Goertzel(ReadOnlySpan<short> samples, int sampleRate, double frequency)
    {
        double coefficient = 2 * Math.Cos(2 * Math.PI * frequency / sampleRate);
        double previous = 0;
        double beforePrevious = 0;
        foreach (short sample in samples)
        {
            double current = sample + (coefficient * previous) - beforePrevious;
            beforePrevious = previous;
            previous = current;
        }

        return (previous * previous) + (beforePrevious * beforePrevious) - (coefficient * previous * beforePrevious);
    }

    private sealed record Codec(SdpRtpMap RtpMap, SdpFmtp? Fmtp, IAudioCodecFactory Factory, int SampleRate, int Channels);

    /// <summary>Two ICE-connected peers with negotiated media maps and session options.</summary>
    private sealed class Peers : IAsyncDisposable
    {
        private readonly List<IAsyncDisposable> owned = [];
        private readonly List<IDisposable> certificates = [];

        public WebRtcAudioMediaSessionOptions OffererOptions { get; private set; } = null!;

        public WebRtcAudioMediaSessionOptions AnswererOptions { get; private set; } = null!;

        public static async Task<Peers> ConnectAsync(Codec codec, Func<IDatagramPath, IDatagramPath>? wrapAnswererPath = null)
        {
            var peers = new Peers();
            var offererIce = new PublicHostFullIceDatagramPathFactory(IceOptions(IceRole.Controlling));
            var answererIce = new PublicHostFullIceDatagramPathFactory(IceOptions(IceRole.Controlled));
            peers.owned.Add(offererIce);
            peers.owned.Add(answererIce);
            IceCandidate offererCandidate = TakeHostCandidate(offererIce);
            IceCandidate answererCandidate = TakeHostCandidate(answererIce);
            X509Certificate2 offererCertificate = CreateCertificate("CN=offerer");
            X509Certificate2 answererCertificate = CreateCertificate("CN=answerer");
            peers.certificates.Add(offererCertificate);
            peers.certificates.Add(answererCertificate);

            // Offer/answer through the real builder, parser, session state, and media map.
            var parser = new SdpParser();
            var writer = new SdpWriter();
            var offererState = new WebRtcSessionState(new WebRtcSessionStateOptions { SdpParser = parser });
            var answererState = new WebRtcSessionState(new WebRtcSessionStateOptions { SdpParser = parser });
            Assert.True(WebRtcSessionDescriptionBuilder.TryCreateOffer(
                DescriptionOptions(codec, offererIce.LocalCredentials, offererCertificate, offererCandidate), writer, out WebRtcSessionDescription offer, out _));
            Assert.Equal(WebRtcSessionStatus.Success, offererState.ApplyLocalOffer(offer, out string negotiationId));
            Assert.Equal(WebRtcSessionStatus.Success, answererState.ApplyRemoteOffer(offer, negotiationId, out WebRtcParsedSessionDescription parsedOffer));
            Assert.True(WebRtcSessionDescriptionBuilder.TryCreateAnswer(
                parsedOffer, DescriptionOptions(codec, answererIce.LocalCredentials, answererCertificate, answererCandidate), writer, out WebRtcSessionDescription answer, out _));
            Assert.Equal(WebRtcSessionStatus.Success, answererState.ApplyLocalAnswer(answer, out WebRtcMediaGeneration? answererGeneration));
            Assert.Equal(WebRtcSessionStatus.Success, offererState.ApplyRemoteAnswer(answer, negotiationId, out WebRtcMediaGeneration? offererGeneration));
            Assert.Equal(WebRtcAudioMediaMapStatus.Success, WebRtcAudioMediaMap.TryCreate(offererGeneration!, null, null, out WebRtcAudioMediaMap? offererMap));
            Assert.Equal(WebRtcAudioMediaMapStatus.Success, WebRtcAudioMediaMap.TryCreate(answererGeneration!, null, null, out WebRtcAudioMediaMap? answererMap));

            // ICE with the credentials and candidates the SDP carried.
            await offererIce.SetRemoteCredentialsAsync(offererGeneration!.RemoteIceCredentials);
            await answererIce.SetRemoteCredentialsAsync(answererGeneration!.RemoteIceCredentials);
            foreach (IceCandidate candidate in offererGeneration.RemoteDescription.MediaDescriptions.Span[0].IceCandidates.ToArray())
            {
                await offererIce.AddRemoteCandidateAsync(candidate);
            }

            IDatagramPath[] paths = await Task.WhenAll(offererIce.ConnectAsync().AsTask(), answererIce.ConnectAsync().AsTask()).WaitAsync(TestTimeout);
            peers.owned.Add(paths[0]);
            peers.owned.Add(paths[1]);

            // The answer resolved a=setup:actpass to active, so the answerer is the DTLS client.
            peers.OffererOptions = SessionOptions(
                paths[0], offererCertificate, DtlsRole.Server, offererGeneration.RemoteDescription.MediaDescriptions.Span[0].ExpectedPeerIdentity!.Value, offererMap!, codec);
            IDatagramPath answererPath = wrapAnswererPath?.Invoke(paths[1]) ?? paths[1];
            peers.AnswererOptions = SessionOptions(
                answererPath, answererCertificate, DtlsRole.Client, answererGeneration.RemoteDescription.MediaDescriptions.Span[0].ExpectedPeerIdentity!.Value, answererMap!, codec);
            return peers;
        }

        public async ValueTask DisposeAsync()
        {
            for (int i = owned.Count - 1; i >= 0; i--)
            {
                await owned[i].DisposeAsync();
            }

            foreach (IDisposable certificate in certificates)
            {
                certificate.Dispose();
            }
        }

        private static WebRtcAudioMediaSessionOptions SessionOptions(
            IDatagramPath path,
            X509Certificate2 certificate,
            DtlsRole role,
            ExpectedPeerIdentity expectedPeer,
            WebRtcAudioMediaMap map,
            Codec codec)
        {
            return new WebRtcAudioMediaSessionOptions
            {
                Path = path,
                SecureHandshake = new BouncyCastleDtlsSrtpHandshake(new BouncyCastleDtlsOptions
                {
                    ServerRetransmitLinger = role == DtlsRole.Server ? TimeSpan.FromSeconds(10) : TimeSpan.Zero
                }),
                LocalCertificate = new LocalCertificate { Certificate = certificate },
                HandshakeOptions = new SecureHandshakeOptions
                {
                    PreferredLocalRole = role,
                    SrtpProfiles = new[] { SrtpProtectionProfile.AeadAes128Gcm, SrtpProtectionProfile.Aes128CmHmacSha1_80 }
                },
                KeySchedule = new WebRtcSrtpKeySchedule(),
                PacketProtectorFactoryProvider = new SrtpFactoryProvider(),
                PeerIdentityVerifier = new CertificateFingerprintPeerIdentityVerifier(),
                ExpectedPeerIdentity = expectedPeer,
                MediaMap = map,
                CodecFactory = codec.Factory
            };
        }

        private static WebRtcAudioSessionDescriptionOptions DescriptionOptions(
            Codec codec,
            IceCredentials credentials,
            X509Certificate2 certificate,
            IceCandidate candidate)
        {
            return new WebRtcAudioSessionDescriptionOptions
            {
                LocalIceCredentials = credentials,
                LocalCertificate = new LocalCertificate { Certificate = certificate },
                PayloadTypes = new[] { codec.RtpMap.PayloadType },
                RtpMaps = new[] { codec.RtpMap },
                Fmtps = codec.Fmtp is { } fmtp ? new[] { fmtp } : [],
                LocalCandidates = new[] { candidate },
                EndOfCandidates = true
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

        private static IceCandidate TakeHostCandidate(PublicHostFullIceDatagramPathFactory factory)
        {
            Assert.True(factory.TryReadCandidateEvent(out IceCandidateEvent candidate));
            while (factory.TryReadCandidateEvent(out _))
            {
            }

            return candidate.Candidate;
        }

        private static X509Certificate2 CreateCertificate(string subject)
        {
            using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            return new CertificateRequest(subject, key, HashAlgorithmName.SHA256)
                .CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
        }
    }

    /// <summary>
    /// Holds DTLS datagrams whose first record is ChangeCipherSpec or in epoch 1 or later (the
    /// peer's final flight) until released, and counts the media datagrams it passes through.
    /// </summary>
    private sealed class FinalFlightGatePath(IDatagramPath inner) : IDatagramPath
    {
        private readonly System.Threading.Channels.Channel<(byte[] Data, DatagramReceiveResult Result)> ready =
            System.Threading.Channels.Channel.CreateUnbounded<(byte[] Data, DatagramReceiveResult Result)>();
        private readonly List<(byte[] Data, DatagramReceiveResult Result)> held = [];
        private readonly CancellationTokenSource stop = new();
        private readonly object gate = new();
        private readonly TaskCompletionSource mediaSeen = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Task? pump;
        private bool released;
        private int mediaDatagrams;
        private int mediaTarget = int.MaxValue;

        public IPEndPoint LocalEndPoint => inner.LocalEndPoint;

        public IPEndPoint RemoteEndPoint => inner.RemoteEndPoint;

        public PathState State => inner.State;

        public Task WaitForMediaAsync(int count)
        {
            lock (gate)
            {
                mediaTarget = count;
                if (mediaDatagrams >= count)
                {
                    mediaSeen.TrySetResult();
                }
            }

            return mediaSeen.Task;
        }

        public void ReleaseFinalFlight()
        {
            lock (gate)
            {
                released = true;
                foreach ((byte[] Data, DatagramReceiveResult Result) item in held)
                {
                    ready.Writer.TryWrite(item);
                }

                held.Clear();
            }
        }

        public ValueTask<PathStateChange?> ReadStateChangeAsync(CancellationToken cancellationToken = default) =>
            inner.ReadStateChangeAsync(cancellationToken);

        public async ValueTask<DatagramReceiveResult> ReceiveAsync(Memory<byte> destination, CancellationToken cancellationToken = default)
        {
            pump ??= PumpAsync(stop.Token);
            (byte[] data, DatagramReceiveResult result) = await ready.Reader.ReadAsync(cancellationToken);
            data.CopyTo(destination);
            return result;
        }

        public ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default) =>
            inner.SendAsync(payload, cancellationToken);

        public async ValueTask DisposeAsync()
        {
            await stop.CancelAsync();
            stop.Dispose();
        }

        private async Task PumpAsync(CancellationToken cancellationToken)
        {
            byte[] buffer = new byte[2048];
            while (!cancellationToken.IsCancellationRequested)
            {
                DatagramReceiveResult result;
                try
                {
                    result = await inner.ReceiveAsync(buffer, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                byte[] data = buffer[..result.BytesWritten];
                lock (gate)
                {
                    // DTLS record header: content type (1 byte), version (2), epoch (2), ...
                    bool finalFlight = result.Hint == DatagramProtocolHint.Dtls &&
                        data.Length >= 5 &&
                        (data[0] == 20 || ((data[3] << 8) | data[4]) > 0);
                    if (finalFlight && !released)
                    {
                        held.Add((data, result));
                        continue;
                    }

                    if (result.Hint == DatagramProtocolHint.SrtpOrSrtcp && ++mediaDatagrams >= mediaTarget)
                    {
                        mediaSeen.TrySetResult();
                    }

                    ready.Writer.TryWrite((data, result));
                }
            }
        }
    }

    private sealed class SrtpFactoryProvider : IWebRtcAudioPacketProtectorFactoryProvider
    {
        public IPacketProtectorFactory Create(SrtpProtectionMaterial material) =>
            new AesCmSha1SrtpPacketProtectorFactoryBuilder().Create(material, new SrtpPacketProtectionOptions());
    }
}

/// <summary>Runs only when libopus is available through HPD_LIBOPUS_PATH or a standard location.</summary>
public sealed class OpusFactAttribute : FactAttribute
{
    public OpusFactAttribute()
    {
        if (OpusLibrary.Path is null)
        {
            Skip = "libopus not found; set HPD_LIBOPUS_PATH to a libopus shared library.";
        }
    }
}

internal static class OpusLibrary
{
    public static readonly string? Path = Find();

    private static string? Find()
    {
        string? configured = Environment.GetEnvironmentVariable("HPD_LIBOPUS_PATH");
        if (!string.IsNullOrEmpty(configured))
        {
            return File.Exists(configured) ? configured : null;
        }

        return new[]
        {
            "/opt/homebrew/lib/libopus.dylib",
            "/usr/local/lib/libopus.dylib",
            "/usr/lib/x86_64-linux-gnu/libopus.so.0",
            "/usr/lib/aarch64-linux-gnu/libopus.so.0"
        }.FirstOrDefault(File.Exists);
    }
}

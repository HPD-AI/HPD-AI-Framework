#nullable enable

using System.Net;
using System.Security.Cryptography.X509Certificates;
using HPD.Audio.Codecs;
using HPD.Audio.Primitives;
using HPD.Audio.Calls;
using HPD.Audio.Rtp;
using HPD.Audio.WebRTC;
using HPD.Media.Rtp;
using HPD.Media.Rtp.Audio;
using HPD.Media.Transport;

namespace HPD.Audio.Rtp.Tests.Pipeline;

public sealed class DtlsSrtpKeyingTests
{
    private static readonly AudioFormat PcmFormat = new()
    {
        SampleRate = 8000,
        ChannelCount = 1,
        SampleFormat = AudioSampleFormat.Pcm16
    };

    private static readonly EncodedAudioFormat PcmuFormat = new()
    {
        Encoding = AudioEncoding.Pcmu,
        SampleRate = 8000,
        ChannelCount = 1,
        RtpClockRate = 8000
    };

    private static readonly ExpectedPeerIdentity AnyFingerprint = new()
    {
        FingerprintAlgorithm = CertificateFingerprintAlgorithm.Sha256,
        Fingerprint = new byte[32]
    };

    [Fact]
    public async Task EstablishAsync_RunsHandshakeVerifiesDerivesAndCreatesDirectionalPumps()
    {
        var handshake = new SuccessfulHandshake();
        var keySchedule = new FixedKeySchedule();
        var keying = new DtlsSrtpKeying
        {
            Handshake = handshake,
            Certificate = new LocalCertificate { Certificate = new X509Certificate2() },
            Options = new SecureHandshakeOptions(),
            ExpectedPeerIdentity = AnyFingerprint,
            Verifier = new AcceptingPeerVerifier(),
            KeySchedule = keySchedule
        };
        var path = new ReadyDatagramPath();

        Assert.Null(keying.Result);
        IPacketProtectorFactory protectors = await keying.EstablishAsync(path, CancellationToken.None);

        Assert.Same(path, handshake.Path);
        Assert.Equal(1, keySchedule.DeriveCount);
        Assert.NotNull(keying.Result);
        Assert.Equal(SrtpProtectionProfile.Aes128CmHmacSha1_80, keying.Result.Value.NegotiatedSrtpProfile);

        var formatMap = new RtpAudioFormatMap(
            1,
            [
                new RtpAudioFormatBinding
                {
                    PayloadType = 0,
                    EncodedFormat = PcmuFormat,
                    DefaultPacketTime = TimeSpan.FromMilliseconds(20)
                }
            ]);

        // The fixed key schedule keys both directions alike, so an outbound-protected packet
        // unprotects with the inbound protector for the same SSRC.
        var packetSink = new CapturingProtectedPacketSink();
        var outbound = new RtpAudioOutboundPump(
            new PassthroughEncoder(PcmFormat, PcmuFormat),
            formatMap,
            protectors.Create(PacketProtectionPurpose.Rtp, PacketDirection.Outbound, 0x22222222),
            packetSink,
            ssrc: 0x22222222,
            payloadType: 0,
            initialSequenceNumber: 9,
            initialTimestamp: 160);
        var decodedSink = new CountingFrameSink();
        var inbound = new RtpAudioInboundPump(
            protectors.Create(PacketProtectionPurpose.Rtp, PacketDirection.Inbound, 0x22222222),
            formatMap,
            new PassthroughDecoder(PcmFormat),
            decodedSink);

        byte[] scratch = new byte[128];
        byte[] pcm = new byte[320];
        Assert.Equal(RtpAudioOutboundStatus.Success, outbound.ProcessFrame(new AudioFrameView(pcm, PcmFormat, 160), scratch));
        Assert.Equal(1, packetSink.PacketCount);

        // SRTP adds an authentication tag, so the packet on the wire is longer than the clear RTP.
        Assert.True(packetSink.LastPacket.Length > 12 + 1);
        byte[] wire = packetSink.LastPacket.ToArray();
        Assert.Equal(RtpAudioInboundStatus.Success, inbound.ProcessPacket(wire, wire.Length));
        Assert.Equal(1, decodedSink.FrameCount);
    }

    [Fact]
    public async Task EstablishAsync_ThrowsDtlsFailedWhenPeerIdentityFails()
    {
        var keying = new DtlsSrtpKeying
        {
            Handshake = new SuccessfulHandshake(),
            Certificate = new LocalCertificate { Certificate = new X509Certificate2() },
            Options = new SecureHandshakeOptions(),
            ExpectedPeerIdentity = AnyFingerprint,
            Verifier = new RejectingPeerVerifier(),
            KeySchedule = new FixedKeySchedule()
        };

        AudioCallException failure = await Assert.ThrowsAsync<AudioCallException>(
            async () => await keying.EstablishAsync(new ReadyDatagramPath(), CancellationToken.None));

        Assert.Equal(AudioCallFailure.DtlsFailed, failure.Reason);
        Assert.Null(keying.Result);
    }

    [Fact]
    public async Task EstablishAsync_DefaultVerifierRejectsCertificateThatDoesNotMatchFingerprint()
    {
        var keying = new DtlsSrtpKeying
        {
            Handshake = new SuccessfulHandshake(),
            Certificate = new LocalCertificate { Certificate = new X509Certificate2() },
            Options = new SecureHandshakeOptions(),
            ExpectedPeerIdentity = AnyFingerprint,
            KeySchedule = new FixedKeySchedule()
        };

        AudioCallException failure = await Assert.ThrowsAsync<AudioCallException>(
            async () => await keying.EstablishAsync(new ReadyDatagramPath(), CancellationToken.None));

        Assert.Equal(AudioCallFailure.DtlsFailed, failure.Reason);
        Assert.Null(keying.Result);
    }

    [Fact]
    public async Task EstablishAsync_ThrowsDtlsFailedWhenHandshakeFails()
    {
        var keying = new DtlsSrtpKeying
        {
            Handshake = new FailingHandshake(),
            Certificate = new LocalCertificate { Certificate = new X509Certificate2() },
            Options = new SecureHandshakeOptions(),
            ExpectedPeerIdentity = AnyFingerprint,
            Verifier = new AcceptingPeerVerifier(),
            KeySchedule = new FixedKeySchedule()
        };

        AudioCallException failure = await Assert.ThrowsAsync<AudioCallException>(
            async () => await keying.EstablishAsync(new ReadyDatagramPath(), CancellationToken.None));

        Assert.Equal(AudioCallFailure.DtlsFailed, failure.Reason);
        Assert.Null(keying.Result);
    }

    [Fact]
    public async Task None_ReturnsPassthroughProtectors()
    {
        IPacketProtectorFactory protectors = await RtpKeying.None.EstablishAsync(new ReadyDatagramPath(), CancellationToken.None);

        Span<byte> packet = stackalloc byte[64];
        int length = WriteRtpPacket(packet, payloadType: 0, sequenceNumber: 7, timestamp: 160, ssrc: 0x11111111);
        byte[] original = packet[..length].ToArray();
        foreach (PacketProtectionPurpose purpose in new[] { PacketProtectionPurpose.Rtp, PacketProtectionPurpose.Rtcp })
        {
            IPacketProtector outbound = protectors.Create(purpose, PacketDirection.Outbound, 0x11111111);
            IPacketProtector inbound = protectors.Create(purpose, PacketDirection.Inbound, 0x11111111);
            Assert.Equal(0, outbound.MaximumExpansionBytes);
            Assert.Equal(PacketProtectionStatus.Success, outbound.Protect(packet, length, out int protectedLength));
            Assert.Equal(length, protectedLength);
            Assert.Equal(original, packet[..protectedLength].ToArray());
            Assert.Equal(PacketProtectionStatus.Success, inbound.Unprotect(packet, protectedLength, out int clearLength));
            Assert.Equal(length, clearLength);
            Assert.Equal(original, packet[..clearLength].ToArray());
        }
    }

    private static int WriteRtpPacket(
        Span<byte> destination,
        byte payloadType,
        ushort sequenceNumber,
        uint timestamp,
        uint ssrc)
    {
        var packet = new RtpPacket
        {
            Header = new RtpHeader
            {
                PayloadType = payloadType,
                SequenceNumber = sequenceNumber,
                Timestamp = timestamp,
                Ssrc = ssrc
            },
            Payload = new byte[] { 0x7F },
            ArrivalTime = DateTimeOffset.UtcNow
        };
        Assert.Equal(RtpPacketStatus.Success, RtpPacketWriter.TryWrite(packet, destination, out int bytesWritten));
        return bytesWritten;
    }

    private sealed class SuccessfulHandshake : ISecureHandshake
    {
        public IDatagramPath? Path { get; private set; }

        public ValueTask<SecureHandshakeResult> HandshakeAsync(
            IDatagramPath path,
            LocalCertificate localCertificate,
            SecureHandshakeOptions options,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Path = path;
            return new ValueTask<SecureHandshakeResult>(new SecureHandshakeResult
            {
                PeerProof = new PeerProofMaterial { CertificateDer = new byte[] { 0x01, 0x02, 0x03 } },
                LocalRole = DtlsRole.Client,
                NegotiatedSrtpProfile = SrtpProtectionProfile.Aes128CmHmacSha1_80,
                KeyExporter = new FixedKeyExporter()
            });
        }
    }

    private sealed class FailingHandshake : ISecureHandshake
    {
        public ValueTask<SecureHandshakeResult> HandshakeAsync(
            IDatagramPath path,
            LocalCertificate localCertificate,
            SecureHandshakeOptions options,
            CancellationToken cancellationToken = default)
        {
            return ValueTask.FromException<SecureHandshakeResult>(new InvalidOperationException("Handshake alert from test."));
        }
    }

    private sealed class FixedKeyExporter : IKeyExporter
    {
        public bool TryExport(string label, ReadOnlySpan<byte> context, Span<byte> destination)
        {
            destination.Fill(0x11);
            return true;
        }
    }

    private sealed class FixedKeySchedule : ISrtpKeySchedule
    {
        public int DeriveCount { get; private set; }

        public SrtpProtectionMaterial Derive(SecureHandshakeResult handshake)
        {
            DeriveCount++;
            return new SrtpProtectionMaterial
            {
                Profile = handshake.NegotiatedSrtpProfile,
                OutboundMasterKey = new byte[16],
                OutboundMasterSalt = new byte[14],
                InboundMasterKey = new byte[16],
                InboundMasterSalt = new byte[14]
            };
        }
    }

    private sealed class AcceptingPeerVerifier : IPeerIdentityVerifier
    {
        public PeerIdentityVerificationResult Verify(PeerProofMaterial proof, ExpectedPeerIdentity expected)
        {
            return new PeerIdentityVerificationResult { IsVerified = true };
        }
    }

    private sealed class RejectingPeerVerifier : IPeerIdentityVerifier
    {
        public PeerIdentityVerificationResult Verify(PeerProofMaterial proof, ExpectedPeerIdentity expected)
        {
            return new PeerIdentityVerificationResult
            {
                IsVerified = false,
                FailureReason = "Rejected by test."
            };
        }
    }

    private sealed class PassthroughDecoder(AudioFormat outputFormat) : IRealtimeAudioDecoder
    {
        public AudioFormat OutputFormat { get; } = outputFormat;

        public AudioDecoderCapabilities Capabilities => AudioDecoderCapabilities.None;

        public AudioCodecStatus Decode(in AudioDecodeInputView input, IAudioFrameViewSink sink)
        {
            Span<byte> pcm = stackalloc byte[320];
            return sink.TryWrite(new AudioFrameView(pcm, OutputFormat, 160))
                ? AudioCodecStatus.Success
                : AudioCodecStatus.SinkBackpressure;
        }
    }

    private sealed class PassthroughEncoder(AudioFormat inputFormat, EncodedAudioFormat outputFormat) : IRealtimeAudioEncoder
    {
        public AudioFormat InputFormat { get; } = inputFormat;

        public EncodedAudioFormat OutputFormat { get; } = outputFormat;

        public AudioCodecStatus Encode(in AudioFrameView frame, IEncodedAudioFrameViewSink sink)
        {
            ReadOnlySpan<byte> payload = [0x7F];
            return sink.TryWrite(new EncodedAudioFrameView(OutputFormat, payload, frame.Duration))
                ? AudioCodecStatus.Success
                : AudioCodecStatus.SinkBackpressure;
        }
    }

    private sealed class CountingFrameSink : IAudioFrameViewSink
    {
        public int FrameCount { get; private set; }

        public bool TryWrite(in AudioFrameView frame)
        {
            FrameCount++;
            return true;
        }
    }

    private sealed class CapturingProtectedPacketSink : IProtectedRtpPacketSink
    {
        private byte[] lastPacket = [];

        public int PacketCount { get; private set; }

        public ReadOnlySpan<byte> LastPacket => lastPacket;

        public bool TryWrite(ReadOnlySpan<byte> packet)
        {
            PacketCount++;
            lastPacket = packet.ToArray();
            return true;
        }
    }

    private sealed class ReadyDatagramPath : IDatagramPath
    {
        public IPEndPoint LocalEndPoint { get; } = new(IPAddress.Loopback, 10000);

        public IPEndPoint RemoteEndPoint { get; } = new(IPAddress.Loopback, 10001);

        public PathState State => PathState.Ready;

        public ValueTask<PathStateChange?> ReadStateChangeAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new ValueTask<PathStateChange?>((PathStateChange?)null);
        }

        public ValueTask<DatagramReceiveResult> ReceiveAsync(Memory<byte> destination, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new ValueTask<DatagramReceiveResult>(new DatagramReceiveResult { HasDatagram = false });
        }

        public ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

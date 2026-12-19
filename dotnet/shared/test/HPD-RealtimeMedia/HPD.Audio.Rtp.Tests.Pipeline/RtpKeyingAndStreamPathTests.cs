#nullable enable

using System.Buffers.Binary;
using System.Net;
using System.Threading.Channels;
using HPD.Audio.Primitives;
using HPD.Media.Rtp;
using HPD.Media.Rtp.Audio.Sdp;
using HPD.Media.Sdp;
using HPD.Media.Transport;

namespace HPD.Audio.Rtp.Tests.Pipeline;

/// <summary>
/// Keying without a handshake (<see cref="RtpKeying.None"/>, <see cref="RtpKeying.ProtectedByPath"/>), a session on an
/// <see cref="IRtpStreamPath"/> whose owner applies SRTP, and the RFC 6464 audio level it measures before encoding.
/// </summary>
public sealed class RtpKeyingAndStreamPathTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task None_ReturnsPassthroughProtectors() =>
        await AssertPassthroughAsync(RtpKeying.None);

    [Fact]
    public async Task ProtectedByPath_ReturnsPassthroughProtectors() =>
        await AssertPassthroughAsync(RtpKeying.ProtectedByPath);

    [Fact]
    public async Task ProtectedByPath_NeedsAStreamPathAndNoSeparateRtcpPath()
    {
        await using var plain = new FakeStreamPath();
        RtpAudioMediaMap map = PcmuMap();
        var notStream = new PlainPath();
        ArgumentException refused = await Assert.ThrowsAsync<ArgumentException>(() => RtpAudioSession.StartAsync(new RtpAudioSessionOptions
        {
            Path = notStream,
            Keying = RtpKeying.ProtectedByPath,
            MediaMap = map,
            Codecs = RtpAudioCodec.Combine([RtpAudioCodec.Pcmu()])
        }).AsTask());
        Assert.Equal("options.Path", refused.ParamName);

        ArgumentException rtcp = await Assert.ThrowsAsync<ArgumentException>(() => RtpAudioSession.StartAsync(new RtpAudioSessionOptions
        {
            Path = plain,
            RtcpPath = notStream,
            Keying = RtpKeying.ProtectedByPath,
            MediaMap = map,
            Codecs = RtpAudioCodec.Combine([RtpAudioCodec.Pcmu()])
        }).AsTask());
        Assert.Equal("options.RtcpPath", rtcp.ParamName);
    }

    [Fact]
    public async Task StreamPathSession_SendsPlaintextRtpWithTheLevelOfEachFrame_AndReadsPlaintextFromThePath()
    {
        await using var path = new FakeStreamPath();
        var received = new CountingSink();
        await using RtpAudioSession session = await RtpAudioSession.StartAsync(new RtpAudioSessionOptions
        {
            Path = path,
            Keying = RtpKeying.ProtectedByPath,
            LocalSsrc = 0x01020304,
            MediaMap = PcmuMap(),
            Codecs = RtpAudioCodec.Combine([RtpAudioCodec.Pcmu()]),
            InboundAudioSink = received,
            RtcpInterval = TimeSpan.FromMilliseconds(100)
        });

        AudioFormat format = session.OutboundAudio!.PreferredFormat!.Value;
        Assert.True(session.OutboundAudio.TryWrite(Frame(format, amplitude: 0)));
        Assert.True(session.OutboundAudio.TryWrite(Frame(format, amplitude: 16384)));
        (byte[] silent, RtpAudioLevel silentLevel) = await path.Rtp.Reader.ReadAsync().AsTask().WaitAsync(Timeout);
        (byte[] loud, RtpAudioLevel loudLevel) = await path.Rtp.Reader.ReadAsync().AsTask().WaitAsync(Timeout);

        // Plain RTP (no SRTP tag, no extension: the path adds those) with the session's SSRC.
        Assert.Equal(12 + 160, silent.Length);
        Assert.Equal(0x01020304u, BinaryPrimitives.ReadUInt32BigEndian(silent.AsSpan(8, 4)));
        Assert.Equal(0, silent[0] & 0x10);
        Assert.Equal(RtpAudioLevel.Silence, silentLevel);

        // A half-scale sine: RMS = 0.5 / sqrt(2) of full scale, -9.03 dBov, so 9, and voice.
        Assert.Equal(12 + 160, loud.Length);
        Assert.True(loudLevel.HasValue);
        Assert.Equal(9, loudLevel.Level);
        Assert.True(loudLevel.Voice);

        // RTCP goes out as plaintext through SendAsync for the path to protect.
        byte[] report = await path.Other.Reader.ReadAsync().AsTask().WaitAsync(Timeout);
        Assert.Equal(200, report[1]);

        // Plaintext RTP from the path is decoded: the path authenticated it.
        for (ushort sequence = 1; sequence <= 3; sequence++)
        {
            path.Deliver(PcmuPacket(sequence, 0x0A0B0C0D));
        }

        await WaitUntilAsync(() => received.Frames == 3);
        Assert.Equal(3, session.ReceivedRtpPackets);
    }

    [Fact]
    public async Task StreamPathSession_CarriesThePathsCanonicalNameInSdes()
    {
        await using var path = new FakeStreamPath { CanonicalName = "peer-cname-7" };
        await using RtpAudioSession session = await StartOnAsync(path, canonicalName: null);
        Assert.Equal("peer-cname-7", await ReadSdesCnameAsync(path, 0x01020304));
    }

    [Fact]
    public async Task OptionsCanonicalName_TakesPrecedenceOverThePaths()
    {
        await using var path = new FakeStreamPath { CanonicalName = "from-the-path" };
        await using RtpAudioSession session = await StartOnAsync(path, canonicalName: "from-signaling");
        Assert.Equal("from-signaling", await ReadSdesCnameAsync(path, 0x01020304));
    }

    [Fact]
    public async Task WithoutAnyCanonicalName_EachSessionHasItsOwnRandomOne()
    {
        await using var first = new FakeStreamPath();
        await using var second = new FakeStreamPath();
        await using RtpAudioSession one = await StartOnAsync(first, canonicalName: null);
        await using RtpAudioSession two = await StartOnAsync(second, canonicalName: null);
        string a = await ReadSdesCnameAsync(first, 0x01020304);
        string b = await ReadSdesCnameAsync(second, 0x01020304);
        Assert.Equal(16, a.Length);
        Assert.NotEqual(a, b);
    }

    [Theory]
    [InlineData("")]
    [InlineData("has space")]
    [InlineData("tab\there")]
    [InlineData(null)]
    public async Task CanonicalName_IsValidatedUpFront(string? invalid)
    {
        string value = invalid ?? new string('x', 256);
        await using var path = new FakeStreamPath();
        ArgumentException refused = await Assert.ThrowsAsync<ArgumentException>(() => StartOnAsync(path, value));
        Assert.Equal("options.CanonicalName", refused.ParamName);
    }

    [Theory]
    [InlineData(0, 127, false)]
    [InlineData(-1, 0, true)]
    [InlineData(32767, 3, true)]
    [InlineData(16384, 9, true)]
    [InlineData(1036, 33, true)]
    [InlineData(33, 63, false)]
    public void Meter_GivesTheRfc6465LevelOfASineOrSquare(int amplitude, byte expected, bool voice)
    {
        // amplitude -1 is a full-scale square wave (the RFC 6464 0 dBov reference); otherwise a 400 Hz sine at 8 kHz.
        byte[] pcm = new byte[160 * 2];
        for (int i = 0; i < 160; i++)
        {
            short sample = amplitude < 0
                ? (short)(i % 20 < 10 ? 32767 : -32768)
                : (short)Math.Round(amplitude * Math.Sin(2 * Math.PI * 400 * i / 8000.0));
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 2), sample);
        }

        RtpAudioLevel level = RtpAudioLevelMeter.Measure(pcm, channelCount: 1);
        Assert.Equal(expected, level.Level);
        Assert.Equal(voice, level.Voice);
    }

    [Fact]
    public void Meter_FlagsBroadbandNoiseAsNotVoice_AndCountsEveryChannel()
    {
        var random = new Random(7);
        byte[] noise = new byte[960 * 2];
        for (int i = 0; i < 960; i++)
        {
            BinaryPrimitives.WriteInt16LittleEndian(noise.AsSpan(i * 2), (short)random.Next(-12000, 12000));
        }

        RtpAudioLevel hiss = RtpAudioLevelMeter.Measure(noise, channelCount: 1);
        Assert.True(hiss.Level < RtpAudioLevelMeter.VoiceThreshold);
        Assert.False(hiss.Voice);

        // Stereo with one silent channel: half the energy of the mono tone, 3 dB quieter.
        byte[] mono = new byte[480 * 2];
        byte[] stereo = new byte[480 * 4];
        for (int i = 0; i < 480; i++)
        {
            short sample = (short)Math.Round(16384 * Math.Sin(2 * Math.PI * 300 * i / 48000.0));
            BinaryPrimitives.WriteInt16LittleEndian(mono.AsSpan(i * 2), sample);
            BinaryPrimitives.WriteInt16LittleEndian(stereo.AsSpan(i * 4), sample);
        }

        Assert.Equal(9, RtpAudioLevelMeter.Measure(mono, 1).Level);
        Assert.Equal(12, RtpAudioLevelMeter.Measure(stereo, 2).Level);
        Assert.Equal(0x80 | 9, RtpAudioLevelMeter.Measure(mono, 1).ToExtensionByte());
        Assert.Equal(RtpAudioLevel.FromExtensionByte(0x89), RtpAudioLevelMeter.Measure(mono, 1));
    }

    private static async Task AssertPassthroughAsync(IRtpKeying keying)
    {
        IPacketProtectorFactory protectors = await keying.EstablishAsync(new PlainPath(), CancellationToken.None);
        byte[] packet = PcmuPacket(7, 0x11111111);
        byte[] original = [.. packet];
        foreach (PacketProtectionPurpose purpose in new[] { PacketProtectionPurpose.Rtp, PacketProtectionPurpose.Rtcp })
        {
            IPacketProtector outbound = protectors.Create(purpose, PacketDirection.Outbound, 0x11111111);
            IPacketProtector inbound = protectors.Create(purpose, PacketDirection.Inbound, 0x11111111);
            Assert.Equal(0, outbound.MaximumExpansionBytes);
            Assert.Equal(PacketProtectionStatus.Success, outbound.Protect(packet, packet.Length, out int protectedLength));
            Assert.Equal(original, packet[..protectedLength]);
            Assert.Equal(PacketProtectionStatus.Success, inbound.Unprotect(packet, protectedLength, out int clearLength));
            Assert.Equal(original, packet[..clearLength]);
        }
    }

    private static RtpAudioMediaMap PcmuMap()
    {
        RtpAudioCodec codec = RtpAudioCodec.Pcmu();
        var audio = new SdpMediaOfferOptions { Kind = SdpMediaKind.Audio, Formats = new[] { new SdpMediaFormat { RtpMap = codec.RtpMap } } };
        SdpMediaSection offer = SdpMediaNegotiator.CreateOffer(audio, "UDP/TLS/RTP/SAVPF");
        Assert.True(SdpMediaNegotiator.TryAnswer(offer, audio, "UDP/TLS/RTP/SAVPF", SdpAnswerPolicy.Default, AudioSdpFormatRules.Default, out SdpMediaSection answer));
        Assert.Equal(
            RtpAudioMediaMapStatus.Success,
            RtpAudioMediaMap.TryCreate(answer, offer, RtpAudioNegotiationRole.Answerer, SdpMediaDirection.SendRecv, answer.Mid, 1, null, out RtpAudioMediaMap? map));
        return map!;
    }

    private static AudioFrame Frame(AudioFormat format, int amplitude)
    {
        int samples = format.SampleRate / 50;
        byte[] pcm = new byte[samples * 2 * format.ChannelCount];
        for (int i = 0; i < samples; i++)
        {
            short value = (short)Math.Round(amplitude * Math.Sin(2 * Math.PI * 400 * i / format.SampleRate));
            for (int channel = 0; channel < format.ChannelCount; channel++)
            {
                BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(((i * format.ChannelCount) + channel) * 2), value);
            }
        }

        return new AudioFrame { Data = pcm, Format = format, SamplesPerChannel = samples };
    }

    private static byte[] PcmuPacket(ushort sequence, uint ssrc)
    {
        byte[] packet = new byte[12 + 160];
        Assert.Equal(RtpPacketStatus.Success, RtpPacketWriter.TryWrite(
            new RtpHeader { PayloadType = 0, SequenceNumber = sequence, Timestamp = sequence * 160u, Ssrc = ssrc },
            ReadOnlySpan<uint>.Empty,
            new byte[160].AsSpan(),
            ReadOnlySpan<byte>.Empty,
            packet,
            out _));
        return packet;
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(clock.Elapsed < Timeout, "The condition did not hold in time.");
            await Task.Delay(10);
        }
    }

    private sealed class CountingSink : IAudioFrameViewSink
    {
        private int frames;

        public int Frames => Volatile.Read(ref frames);

        public bool TryWrite(in AudioFrameView frame)
        {
            Interlocked.Increment(ref frames);
            return true;
        }
    }

    private static async Task<RtpAudioSession> StartOnAsync(FakeStreamPath path, string? canonicalName) =>
        await RtpAudioSession.StartAsync(new RtpAudioSessionOptions
        {
            Path = path,
            Keying = RtpKeying.ProtectedByPath,
            LocalSsrc = 0x01020304,
            CanonicalName = canonicalName,
            MediaMap = PcmuMap(),
            Codecs = RtpAudioCodec.Combine([RtpAudioCodec.Pcmu()]),
            RtcpInterval = TimeSpan.FromMilliseconds(100)
        });

    /// <summary>Reads the path's sent RTCP until a compound with SDES, and returns the CNAME of <paramref name="ssrc"/>.</summary>
    private static async Task<string> ReadSdesCnameAsync(FakeStreamPath path, uint ssrc)
    {
        while (true)
        {
            byte[] compound = await path.Other.Reader.ReadAsync().AsTask().WaitAsync(Timeout);
            if (RtcpCname.TryFind(compound, ssrc, out string? cname))
            {
                return cname!;
            }
        }
    }

    /// <summary>A stream path whose owner would apply SRTP: it records what the session sends and hands it plaintext.</summary>
    private sealed class FakeStreamPath : IRtpStreamPath
    {
        private readonly Channel<byte[]> inbound = Channel.CreateUnbounded<byte[]>();

        public Channel<(byte[] Packet, RtpAudioLevel Level)> Rtp { get; } = Channel.CreateUnbounded<(byte[], RtpAudioLevel)>();

        public Channel<byte[]> Other { get; } = Channel.CreateUnbounded<byte[]>();

        public IPEndPoint LocalEndPoint { get; } = new(IPAddress.Loopback, 10000);

        public IPEndPoint RemoteEndPoint { get; } = new(IPAddress.Loopback, 10001);

        public PathState State => PathState.Ready;

        public string? CanonicalName { get; init; }

        public void Deliver(byte[] packet) => inbound.Writer.TryWrite(packet);

        public ValueTask<PathStateChange?> ReadStateChangeAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<PathStateChange?>(null);

        public async ValueTask<DatagramReceiveResult> ReceiveAsync(Memory<byte> destination, CancellationToken cancellationToken = default)
        {
            if (!await inbound.Reader.WaitToReadAsync(cancellationToken) || !inbound.Reader.TryRead(out byte[]? packet))
            {
                return new DatagramReceiveResult { HasDatagram = false };
            }

            packet.CopyTo(destination);
            return new DatagramReceiveResult
            {
                HasDatagram = true,
                BytesWritten = packet.Length,
                LocalEndPoint = LocalEndPoint,
                RemoteEndPoint = RemoteEndPoint,
                ReceivedAt = DateTimeOffset.UtcNow,
                Hint = DatagramProtocolHint.SrtpOrSrtcp
            };
        }

        public ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
        {
            Other.Writer.TryWrite(payload.ToArray());
            return ValueTask.CompletedTask;
        }

        public ValueTask SendRtpAsync(ReadOnlyMemory<byte> packet, RtpAudioLevel audioLevel, CancellationToken cancellationToken = default)
        {
            Rtp.Writer.TryWrite((packet.ToArray(), audioLevel));
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            inbound.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class PlainPath : IDatagramPath
    {
        public IPEndPoint LocalEndPoint { get; } = new(IPAddress.Loopback, 10000);

        public IPEndPoint RemoteEndPoint { get; } = new(IPAddress.Loopback, 10001);

        public PathState State => PathState.Ready;

        public ValueTask<PathStateChange?> ReadStateChangeAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<PathStateChange?>(null);

        public ValueTask<DatagramReceiveResult> ReceiveAsync(Memory<byte> destination, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new DatagramReceiveResult { HasDatagram = false });

        public ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>Finds the SDES CNAME of an SSRC in a plaintext RTCP compound (RFC 3550 section 6.5).</summary>
    private static class RtcpCname
    {
        public static bool TryFind(ReadOnlySpan<byte> compound, uint ssrc, out string? cname)
        {
            cname = null;
            int offset = 0;
            while (offset + 4 <= compound.Length)
            {
                int count = compound[offset] & 0x1F;
                int length = (BinaryPrimitives.ReadUInt16BigEndian(compound[(offset + 2)..]) + 1) * 4;
                if (offset + length > compound.Length)
                {
                    return false;
                }

                if (compound[offset + 1] == 202)
                {
                    int end = offset + length;
                    int chunk = offset + 4;
                    for (int c = 0; c < count && chunk + 4 <= end; c++)
                    {
                        uint source = BinaryPrimitives.ReadUInt32BigEndian(compound[chunk..]);
                        int item = chunk + 4;
                        while (item + 2 <= end && compound[item] != 0)
                        {
                            int itemLength = compound[item + 1];
                            if (compound[item] == 1 && source == ssrc)
                            {
                                cname = System.Text.Encoding.UTF8.GetString(compound.Slice(item + 2, itemLength));
                                return true;
                            }

                            item += 2 + itemLength;
                        }

                        // The item list ends with a zero octet, padded to the next 32-bit boundary.
                        chunk = (item + 4) & ~3;
                    }
                }

                offset += length;
            }

            return false;
        }
    }
}

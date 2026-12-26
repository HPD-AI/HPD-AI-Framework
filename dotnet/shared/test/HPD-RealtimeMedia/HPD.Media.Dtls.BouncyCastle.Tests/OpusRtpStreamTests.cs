#nullable enable

using HPD.Media.TestSupport;
using System.Buffers.Binary;
using System.Net;
using HPD.Audio.Codecs;
using HPD.Audio.Codecs.Opus;
using HPD.Audio.Primitives;
using HPD.Audio.Rtp;
using HPD.Media.Rtp.Audio.Sdp;
using HPD.Media.Sdp;
using HPD.Media.Transport;

namespace HPD.Media.Dtls.BouncyCastle.Tests;

/// <summary>
/// The Opus RTP stream is the same stream the audio session wrote before the RTP transport carried it (V-S1: every byte on the wire
/// stays, but the behaviours the design lists). Ten 20 ms frames of a fixed tone go through the audio pipeline and the transport of
/// plain RTP; each packet is compared, header and payload, with the packet the previous implementation wrote for the same input,
/// SSRC and libopus: the version and flag bits, the payload type, the sequence number and timestamp steps, the SSRC and every
/// payload byte. (The first sequence number and timestamp are random; the steps from them are fixed.)
/// </summary>
public sealed class OpusRtpStreamTests
{
    // Captured from the implementation before V-S1: "byte0 byte1 sequenceStep timestampStep ssrc payload".
    private const string Reference = """
80 6F 0 0 0A0B0C0D 7C87FCCA5E4E09C34250000038A0B2B88B6B9D901663A8D200D99C9F7033930E0C7280090000C88AE0F0AC0130CCB1E2B098760FF22CAE80DD0C988DC06567DC2BEC4E872F58C48ED243548F95B82EC28FDA0005
80 6F 1 960 0A0B0C0D 7CC7FCE46105557B99933B0E5F39AF575F415FAE014EB77226614122C77BD07950E06D6EF1185DC20574A1D4846041EACA3BAD3C7D5C308F4CF9BA38136E623842E389BCF1C36B28AA11F3FE6A7826508BB474150A354C02396BCAD7F36630416BCF
80 6F 2 1920 0A0B0C0D 7CC8008830CC4C18D6D2E7CCCE51EE761654912F10F4871C2EDA40E047DFB47A99F18EB0C7D508E20C2EF684BC3FB19F639299D319AC1530504F7FDA7E9EDDC91675A5BF7C37F920977E3BB6D2CB44B2FFB7C99C3F011039223DD48067152C68EFEB3F
80 6F 3 2880 0A0B0C0D 7CC802AC3A6752A9637A8CB2CA6F03028C0CAF6A788F1F124432397B4BE357B131AB42DD7B450E0772842EB16020466C714CE8672B38602C7C0EAA2C78AFF25CD066236B5455605C5D346DAFDCC41EC81FA886D6788FA78C1D872913000B0A
80 6F 4 3840 0A0B0C0D 7CC802AC34C3AD6A15E542DBC76F6B69F5D3FA3F0555F40AB87FE1B368B4B3A729041169C3BB6C9C664F43B6F194FB1D2F3B9BE55DA38D891750B4DBF3AE707F6AA2063F2F688270AA5063FD8465FE2AFDB19A08A47C455946FCE1892BF7110A
80 6F 5 4800 0A0B0C0D 7CC802B5051612A963136EEC266D30D85B659701C4F77325F3F88CC5FC412299B3D199A7F4603F3E356FEBAA94964296151534E836AC25CECF4B50CAAFA21188C1E280563EED8D9E82367F7772B8861F680E3D333A
80 6F 6 5760 0A0B0C0D 7CC802B5051612A9637A8D470CD18DC8247BDC6D1B6875819AD5EC062E5E71F3C5E09D728C4E6496EBC53AD3243A3CD43706062F1771C5278B24AFB43CF3EDA1696A469F0D3B354B17AE907849EA201BF25A7486BEEF0A
80 6F 7 6720 0A0B0C0D 7CC802B50516125185E7B95A370658D95CECBFF1CC35629BF9BBD0C92A2CA20CD86431B18B9134D832132C5CDC42A47B12CD698A774D4A0B24945B6491A3C71D9EF7C0DAD89F63BAA5F85D8587965263A9D52237298EFA9C3F
80 6F 8 7680 0A0B0C0D 7CC802B5051612A96352B0FB4BA4FFE51C34AAEDFE0DE7B28F980F1F8F7151309E82CAF71B9AD78C69EB2F46AD9B53146A876B0E64D62E9867E61C7F31AFE124E7A4B838608537D3914E0B6ED20AB736916EE63709710AF9A50A
80 6F 9 8640 0A0B0C0D 4CC802B5051612A963545270E1F7793618CC8F78B786BB88713F3A13645BEAAF8B8C967AF4FA5839C9123331EDF59E84542D6FEB822E8F803E7D75EA911A83BF0C3F98E3A52C1AFC4D2E96711F69360DAF78
""";

    [OpusFact]
    public async Task TenFramesOfATone_ProduceTheSameOpusRtpPacketsAsBefore()
    {
        Assert.True(LibOpusCodecProviderFactory.TryCreate(new LibOpusOptions { LibraryPath = OpusLibrary.Path }, out LibOpusCodecProviderFactory? opus, out string? error), error);
        using (opus)
        {
            var codecs = new OpusCodecFactory(opus!);
            SdpMediaSection section = InboundKit.Section(
                [111, 110],
                [InboundKit.Map(111, "opus", 48000, 2), InboundKit.Map(110, "telephone-event", 48000)],
                [new SdpFmtp { PayloadType = 111, Parameters = "minptime=10;useinbandfec=1" }, new SdpFmtp { PayloadType = 110, Parameters = "0-15" }]);
            var path = new CapturePath();
            await using MediaSession session = await MediaSession.StartAsync(new MediaSessionOptions
            {
                Path = path,
                MediaMap = InboundKit.MapOf(section, section),
                Codecs = codecs,
                LocalSsrc = 0x0A0B0C0D,
                SendPacketTime = TimeSpan.FromMilliseconds(20),
                RtcpInterval = TimeSpan.FromMinutes(5)
            });
            AudioFormat format = session.OutboundAudio!.PreferredFormat!.Value;
            int samples = format.SampleRate / 50;

            // Written as one: the pipeline sends by the real clock, and a stall between two writes would start a new talkspurt (marker, later timestamp).
            byte[] tone = new byte[10 * samples * format.ChannelCount * 2];
            for (int frame = 0; frame < 10; frame++)
            {
                Span<byte> pcm = tone.AsSpan(frame * (tone.Length / 10));
                for (int i = 0; i < samples; i++)
                {
                    short value = (short)(Math.Sin(2 * Math.PI * 440 * ((frame * samples) + i) / format.SampleRate) * 8000);
                    for (int channel = 0; channel < format.ChannelCount; channel++)
                    {
                        BinaryPrimitives.WriteInt16LittleEndian(pcm[(((i * format.ChannelCount) + channel) * 2)..], value);
                    }
                }
            }

            Assert.True(session.OutboundAudio!.TryWrite(new AudioFrame { Data = tone, Format = format, SamplesPerChannel = 10 * samples }));

            using var timeout = new CancellationTokenSource(10000);
            while (path.Media().Count < 10)
            {
                await Task.Delay(10, timeout.Token);
            }

            string[] expected = Reference.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);
            List<byte[]> sent = path.Media();
            Assert.Equal(expected.Length, sent.Count);
            ushort firstSequence = BinaryPrimitives.ReadUInt16BigEndian(sent[0].AsSpan(2));
            uint firstTimestamp = BinaryPrimitives.ReadUInt32BigEndian(sent[0].AsSpan(4));
            for (int i = 0; i < expected.Length; i++)
            {
                byte[] datagram = sent[i];
                string actual = string.Join(
                    ' ',
                    datagram[0].ToString("X2", System.Globalization.CultureInfo.InvariantCulture),
                    datagram[1].ToString("X2", System.Globalization.CultureInfo.InvariantCulture),
                    (ushort)(BinaryPrimitives.ReadUInt16BigEndian(datagram.AsSpan(2)) - firstSequence),
                    BinaryPrimitives.ReadUInt32BigEndian(datagram.AsSpan(4)) - firstTimestamp,
                    BinaryPrimitives.ReadUInt32BigEndian(datagram.AsSpan(8)).ToString("X8", System.Globalization.CultureInfo.InvariantCulture),
                    Convert.ToHexString(datagram.AsSpan(12)));
                Assert.Equal(expected[i], actual);
            }
        }
    }

    private sealed class CapturePath : IDatagramPath
    {
        private readonly List<byte[]> sent = [];

        public List<byte[]> Media()
        {
            lock (sent)
            {
                return [.. sent.Where(datagram => (datagram[1] & 0x7F) == 111)];
            }
        }

        public IPEndPoint LocalEndPoint { get; } = new(IPAddress.Loopback, 10000);

        public IPEndPoint RemoteEndPoint { get; } = new(IPAddress.Loopback, 20000);

        public PathState State => PathState.Ready;

        public ValueTask<PathStateChange?> ReadStateChangeAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<PathStateChange?>(null);

        public async ValueTask<DatagramReceiveResult> ReceiveAsync(Memory<byte> destination, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return default;
        }

        public ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
        {
            lock (sent)
            {
                sent.Add(payload.ToArray());
            }

            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

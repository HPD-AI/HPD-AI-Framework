#nullable enable

using HPD.Media.TestSupport;
using HPD.Media.RtpTransport;
using System.Net;
using System.Net.Sockets;
using HPD.Audio.Codecs;
using HPD.Audio.Codecs.Opus;
using HPD.Audio.Primitives;
using HPD.Audio.Rtp;
using HPD.Media.Rtp;
using HPD.Media.Sdp;
using HPD.Media.Transport;
using Xunit.Abstractions;

namespace HPD.Media.Dtls.BouncyCastle.Tests;

/// <summary>
/// Opus through the session's jitter-buffered playout (design T-S5 2.2, 7): a steady stream plays without a quiet
/// stretch beyond the decoder's own start-up delay, and a lost frame counts as recovered from in-band FEC only
/// when the packet after it carries LBRR data.
/// </summary>
[Collection(RealtimeTimingCollection.Name)]
public sealed class MediaSessionOpusPlayoutTests(ITestOutputHelper output)
{
    private const int SampleRate = 48000;
    private const int FrameUnits = 960;

    // libopus delays its output by the encoder lookahead: 2.5 ms of analysis plus 4 ms of delay compensation,
    // 312 samples at 48 kHz (OPUS_GET_LOOKAHEAD for the VoIP and audio applications).
    private const int OpusLookaheadSamples = 312;

    [OpusFact]
    public async Task SteadyStream_PlaysWithoutAQuietStretch_BeyondTheDecodersLookahead()
    {
        using LibOpusCodecProviderFactory opus = CreateOpus(new LibOpusOptions { LibraryPath = OpusLibrary.Path });
        var codecs = new OpusCodecFactory(opus);
        RtpAudioMediaMap map = OpusMap();
        await using SteadyHarness harness = await SteadyHarness.StartAsync(map, codecs);
        List<byte[]> audio = InboundKit.EncodeTone(codecs, map.PrimaryFormat.EncodedFormat, 440, 150);

        await InboundKit.StreamWithDigitsAsync(harness.Peer, 111, audio, FrameUnits, 110, SampleRate, string.Empty, TimeSpan.Zero, 150, 0, 0);
        await InboundKit.WaitUntilAsync(() => harness.Sink.FrameCount >= 150, $"Frames played: {harness.Sink.FrameCount}.");

        RtpJitterBufferStatistics statistics = harness.Session.JitterBufferStatistics!.Value;
        output.WriteLine(statistics.ToString());
        Assert.Equal(0, statistics.Restarts);
        Assert.Equal(0, statistics.ConcealedFrames);
        Assert.Equal(150, statistics.PlayedPackets);

        (short[] samples, var frames) = harness.Sink.Snapshot();
        Assert.True(frames.Skip(1).All(frame => (frame.Flags & AudioFrameFlags.Discontinuity) == 0), "A frame after the first was a discontinuity.");

        // The stream starts with the decoder's lookahead, the only quiet stretch: the tone is at full level from
        // the first sample after it.
        int firstLoud = Array.FindIndex(samples, sample => Math.Abs((int)sample) > 1000);
        output.WriteLine($"First loud sample at {firstLoud} ({firstLoud * 1000.0 / SampleRate:F1} ms).");
        Assert.InRange(firstLoud, 0, OpusLookaheadSamples + (SampleRate / 1000));

        // From there to the end of the 150 packets (3 s of tone), no near-zero run longer than a sine's zero
        // crossing (six samples at 48 kHz, one at 8 kHz).
        int end = Math.Min(samples.Length, OpusLookaheadSamples + (150 * FrameUnits));
        List<(int Start, int Length)> runs = MediaSessionOutboundDtmfTests.QuietRuns(samples.AsSpan(firstLoud, end - firstLoud), 200, SampleRate / 8000, 0);
        output.WriteLine($"{runs.Count} quiet runs: " + string.Join(", ", runs.Select(run => $"{(firstLoud + run.Start) * 1000.0 / SampleRate:F1} ms +{run.Length * 1000.0 / SampleRate:F2} ms")));
        Assert.Empty(runs);
    }

    [OpusFact]
    public async Task LostFrames_CountAsFecRecovered_OnlyWhenTheNextPacketCarriesLbrr()
    {
        // The encoder adds LBRR (in-band FEC) to the SILK frames its bit budget allows when it expects loss.
        using LibOpusCodecProviderFactory opus = CreateOpus(new LibOpusOptions { LibraryPath = OpusLibrary.Path, ExpectedPacketLossPercent = 20 });
        Assert.True(opus.CanInspectLbrr);
        var codecs = new OpusCodecFactory(opus);
        RtpAudioMediaMap map = OpusMap();
        List<byte[]> audio = EncodeSpeechLike(codecs, map.PrimaryFormat.EncodedFormat, 150);
        Assert.True(codecs.TryCreateDecoder(map.PrimaryFormat.EncodedFormat, out IAudioDecoder inspector));
        bool[] hasLbrr;
        await using (inspector)
        {
            hasLbrr = [.. audio.Select(packet => ((OpusDecoder)inspector).PacketHasLbrr(packet) == true)];
        }

        // Single losses, spaced so each is concealed on its own, chosen so some successors carry LBRR and some do not.
        var lost = new List<int>();
        for (int i = 30; i < 140 && lost.Count < 12; i += 6)
        {
            bool wantLbrr = lost.Count % 2 == 0;
            int pick = Enumerable.Range(i, 5).FirstOrDefault(index => hasLbrr[index + 1] == wantLbrr, -1);
            if (pick >= 0)
            {
                lost.Add(pick);
            }
        }

        int recoverable = lost.Count(index => hasLbrr[index + 1]);
        output.WriteLine($"LBRR in {hasLbrr.Count(flag => flag)} of {hasLbrr.Length} packets; losing {string.Join(", ", lost)} ({recoverable} recoverable).");
        Assert.InRange(recoverable, 1, lost.Count - 1);

        await using SteadyHarness harness = await SteadyHarness.StartAsync(map, codecs);
        using (var pacer = new InboundKit.Pacer())
        {
            for (int i = 0; i < audio.Count; i++)
            {
                await pacer.NextAsync();
                if (lost.Contains(i))
                {
                    harness.Peer.Sequence++;
                    harness.Peer.Timestamp += FrameUnits;
                    continue;
                }

                harness.Peer.SendAudio(111, audio[i], FrameUnits, marker: i == 0);
            }
        }

        await InboundKit.WaitUntilAsync(
            () => harness.Session.JitterBufferStatistics!.Value.PlayedPackets == audio.Count - lost.Count,
            $"Played: {harness.Session.JitterBufferStatistics!.Value}.");

        RtpJitterBufferStatistics statistics = harness.Session.JitterBufferStatistics!.Value;
        output.WriteLine(statistics.ToString());

        // A packet the machine held back stretches playout by a concealed frame, and is no loss.
        int stretched = (int)statistics.Underruns;
        Assert.Equal(lost.Count, statistics.ConcealedFrames - stretched);
        Assert.Equal(recoverable, statistics.FecRecoveredFrames);

        // Every loss produced exactly one frame: rebuilt from FEC when the successor had LBRR, concealed otherwise.
        var frames = harness.Sink.Snapshot().Frames;
        Assert.Equal(recoverable, frames.Count(frame => frame.Recovery == AudioRecoveryKind.ForwardErrorCorrection));
        Assert.Equal(lost.Count - recoverable + stretched, frames.Take(audio.Count + stretched).Count(frame => frame.Recovery == AudioRecoveryKind.PacketLossConcealment));
    }

    private static LibOpusCodecProviderFactory CreateOpus(LibOpusOptions options)
    {
        Assert.True(LibOpusCodecProviderFactory.TryCreate(options, out LibOpusCodecProviderFactory? opus, out string? error), error);
        return opus!;
    }

    private static RtpAudioMediaMap OpusMap()
    {
        SdpMediaSection section = InboundKit.Section(
            [111, 110],
            [InboundKit.Map(111, "opus", 48000, 2), InboundKit.Map(110, "telephone-event", 48000)],
            [new SdpFmtp { PayloadType = 111, Parameters = "minptime=10;useinbandfec=1" }, new SdpFmtp { PayloadType = 110, Parameters = "0-15" }]);
        return InboundKit.MapOf(section, section);
    }

    // A voiced, speech-like signal (harmonics of a gliding pitch), which the encoder codes with SILK, the layer
    // that carries LBRR.
    private static List<byte[]> EncodeSpeechLike(IAudioCodecFactory codecs, in EncodedAudioFormat format, int frames)
    {
        var pcmFormat = new AudioFormat { SampleFormat = AudioSampleFormat.Pcm16, SampleRate = format.SampleRate, ChannelCount = format.ChannelCount };
        Assert.True(codecs.TryCreateEncoder(pcmFormat, format, new AudioEncodingOptions { Bitrate = 24_000 }, out IAudioEncoder encoder));
        var payloads = new List<byte[]>();
        var sink = new PayloadSink(payloads);
        try
        {
            int samples = format.SampleRate / 50;
            double phase = 0;
            for (int frame = 0; frame < frames; frame++)
            {
                byte[] pcm = new byte[samples * format.ChannelCount * 2];
                for (int i = 0; i < samples; i++)
                {
                    double t = ((frame * samples) + i) / (double)format.SampleRate;
                    double pitch = 140 + (40 * Math.Sin(2 * Math.PI * 0.7 * t));
                    phase += 2 * Math.PI * pitch / format.SampleRate;
                    double value = 0;
                    for (int h = 1; h <= 20; h++)
                    {
                        double f = h * pitch;
                        double formants = (1 / (1 + Math.Pow((f - 700) / 150, 2))) + (0.5 / (1 + Math.Pow((f - 1200) / 200, 2)));
                        value += formants * Math.Sin(h * phase);
                    }

                    short sample = (short)Math.Clamp(value * 6000, short.MinValue, short.MaxValue);
                    for (int channel = 0; channel < format.ChannelCount; channel++)
                    {
                        System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(((i * format.ChannelCount) + channel) * 2), sample);
                    }
                }

                Assert.Equal(AudioCodecStatus.Success, encoder.Encode(new AudioFrame { Data = pcm, Format = pcmFormat, SamplesPerChannel = samples }, sink));
            }
        }
        finally
        {
            _ = encoder.DisposeAsync();
        }

        Assert.Equal(frames, payloads.Count);
        return payloads;
    }

    /// <summary>
    /// A session on loopback UDP fed by a <see cref="RawRtpPeer"/>, its jitter buffer floored above the loopback
    /// scheduling jitter (timer ticks up to ~40 ms apart), so no packet arrives late and every loss is one the
    /// test made.
    /// </summary>
    private sealed class SteadyHarness : IAsyncDisposable
    {
        private SteadyHarness(MediaSession session, RawRtpPeer peer, CollectingFrameSink sink, IDatagramPath path)
        {
            Session = session;
            Peer = peer;
            Sink = sink;
            Path = path;
        }

        public MediaSession Session { get; }

        public RawRtpPeer Peer { get; }

        public CollectingFrameSink Sink { get; }

        private IDatagramPath Path { get; }

        public static async Task<SteadyHarness> StartAsync(RtpAudioMediaMap map, IAudioCodecFactory codecs)
        {
            var peer = new RawRtpPeer();
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            IDatagramPath path = new UdpDatagramPath(socket, peer.LocalEndPoint);
            peer.Destination = (IPEndPoint)socket.LocalEndPoint!;
            var sink = new CollectingFrameSink();
            MediaSession session = await MediaSession.StartAsync(new MediaSessionOptions
            {
                Path = path,
                Keying = RtpKeying.None,
                MediaMap = map,
                Codecs = codecs,
                InboundAudioSink = sink,
                JitterBuffer = new RtpJitterBufferOptions { MinDelay = TimeSpan.FromMilliseconds(60) },
                RtcpInterval = TimeSpan.FromMilliseconds(500)
            }).AsTask().WaitAsync(InboundKit.Timeout);
            return new SteadyHarness(session, peer, sink, path);
        }

        public async ValueTask DisposeAsync()
        {
            await Session.DisposeAsync();
            await Path.DisposeAsync();
            await Peer.DisposeAsync();
        }
    }

    private sealed class PayloadSink(List<byte[]> payloads) : IEncodedAudioFrameSink
    {
        public bool TryWrite(in EncodedAudioFrame frame)
        {
            payloads.Add(frame.Data.ToArray());
            return true;
        }
    }
}

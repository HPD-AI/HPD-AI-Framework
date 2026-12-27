#nullable enable

using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using HPD.Audio.Codecs.G711;
using HPD.Audio.Primitives;
using HPD.Audio.Rtp;
using HPD.Media.Rtp.Audio;
using HPD.Media.Rtp.Audio.Sdp;
using HPD.Media.RtpTransport;
using HPD.Media.Sdp;
using HPD.Media.Transport;
using HPD.Video.Pipeline;
using HPD.Video.Primitives;
using Xunit.Abstractions;

namespace HPD.Video.RoundTrip.Tests;

/// <summary>
/// Audio under video in real time (design section 10): two peers on real clocks and threads over UDP loopback, each sending
/// audio and 720p VP8 and decoding the other's, so the process runs two 720p encodes and two decodes beside the audio.
/// </summary>
/// <remarks>
/// <para>
/// Windows without video and with it alternate in one run, so that whatever else the machine does meets both alike. What is
/// measured is the time between consecutive audio datagrams as each transport hands them to its path.
/// </para>
/// <para>
/// The machine's own lateness is measured by a thread of its own, outside the thread pool, that sleeps 10 ms at a time and
/// notes how late it wakes. Its 99th percentile over the windows <em>without</em> video is added to the bar: on a quiet
/// machine it is nothing, and a busy one is allowed what it delays a thread that does no work. The probe's windows with video
/// are not used, since the video's own load on the processors is the product's to answer for.
/// </para>
/// </remarks>
[Collection(VideoMeasurementCollection.Name)]
public sealed class RealTimeTests(ITestOutputHelper output)
{
    private const int Cycles = 8;
    private const int WindowMilliseconds = 2_500;
    private const int SettleMilliseconds = 500;
    private const double BarMilliseconds = 10;

    // Far below the 30 fps written: it shows that the video ran, and is no bar on the encoder's speed. A machine whose
    // processors are taken twice over still reaches it.
    private const double LeastFramesPerSecond = 2;

    [LibVpxFact]
    public async Task AudioBesideTwo720pEncodesAndDecodes_LosesNothing_AndKeepsItsInterval()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        using var codecs = new RealCodecs(needVp8: true, needH264: false);
        Socket first = Bind();
        Socket second = Bind();
        (RtpKeying left, RtpKeying right) = SrtpKeys.Pair();
        await using var a = Peer.Start(codecs, first, (IPEndPoint)second.LocalEndPoint!, left, offerer: true, ssrc: 0x1000);
        await using var b = Peer.Start(codecs, second, (IPEndPoint)first.LocalEndPoint!, right, offerer: false, ssrc: 0x2000);

        VideoFrame[] pictures = new VideoFrame[30];
        for (int i = 0; i < pictures.Length; i++)
        {
            VideoFrame drawn = TestPattern.Draw(TestPattern.Create(1280, 720), i);
            pictures[i] = new VideoFrame { Format = drawn.Format, Y = drawn.Y, U = drawn.U, V = drawn.V };
        }

        long origin = Stopwatch.GetTimestamp();
        double Now() => Stopwatch.GetElapsedTime(origin).TotalMilliseconds;
        using var stop = new CancellationTokenSource();
        var lateness = new List<(double At, double Late)>(8_192);
        var probe = new Thread(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                double before = Now();
                Thread.Sleep(10);
                double after = Now();
                lateness.Add((before, Math.Max(0, after - before - 10)));
            }
        });
        probe.Start();
        Task audio = Task.WhenAll(a.SpeakAsync(stop.Token), b.SpeakAsync(stop.Token));

        // Odd windows carry video.
        var windows = new (double From, double To, bool Video)[2 * Cycles];
        double videoSeconds = 0;
        var video = new Thread(() =>
        {
            int index = 0;
            for (int window = 0; window < windows.Length; window++)
            {
                double from = Now();
                double to = from + WindowMilliseconds;
                bool on = window % 2 == 1;
                for (double due = from; due < to && !deadline.IsCancellationRequested; due += 1000.0 / 30)
                {
                    int wait = (int)(due - Now());
                    if (wait > 0)
                    {
                        Thread.Sleep(wait);
                    }

                    if (on)
                    {
                        a.Show(pictures[index % pictures.Length]);
                        b.Show(pictures[index % pictures.Length]);
                        index++;
                    }
                }

                windows[window] = (from, Now(), on);
                videoSeconds += on ? (windows[window].To - from) / 1000 : 0;
            }
        });
        video.Start();
        while (video.IsAlive)
        {
            await Task.Delay(100, deadline.Token);
        }

        stop.Cancel();
        probe.Join();
        await audio.WaitAsync(deadline.Token);
        await a.Speaking.FlushAsync(deadline.Token);
        await b.Speaking.FlushAsync(deadline.Token);
        while (b.Heard < a.AudioSent(origin).Count || a.Heard < b.AudioSent(origin).Count)
        {
            deadline.Token.ThrowIfCancellationRequested();
            await Task.Delay(20, deadline.Token);
            if (Now() > windows[^1].To + 5_000)
            {
                break;
            }
        }

        List<double> quiet = [];
        List<double> busy = [];
        foreach (List<double> sent in new[] { a.AudioSent(origin), b.AudioSent(origin) })
        {
            foreach ((double from, double to, bool on) in windows)
            {
                for (int i = 1; i < sent.Count; i++)
                {
                    if (sent[i - 1] >= from + SettleMilliseconds && sent[i] < to)
                    {
                        (on ? busy : quiet).Add(sent[i] - sent[i - 1]);
                    }
                }
            }
        }

        List<double> machine = [.. lateness
            .Where(sample => windows.Any(window => !window.Video && sample.At >= window.From + SettleMilliseconds && sample.At < window.To))
            .Select(static sample => sample.Late)];
        List<double> machineBusy = [.. lateness
            .Where(sample => windows.Any(window => window.Video && sample.At >= window.From + SettleMilliseconds && sample.At < window.To))
            .Select(static sample => sample.Late)];
        double without = Percentile(quiet, 0.99);
        double with = Percentile(busy, 0.99);
        double allowance = Percentile(machine, 0.99);
        output.WriteLine(
            $"Audio send interval p50/p99/max without video {Percentile(quiet, 0.5):F1}/{without:F1}/{Percentile(quiet, 1):F1} ms " +
            $"over {quiet.Count}, with video {Percentile(busy, 0.5):F1}/{with:F1}/{Percentile(busy, 1):F1} ms over {busy.Count}.");
        output.WriteLine(
            $"A sleeping thread's lateness p99: {allowance:F1} ms without video (the allowance), {Percentile(machineBusy, 0.99):F1} ms with it.");
        output.WriteLine(
            $"Video: {a.Seen / videoSeconds:F1} and {b.Seen / videoSeconds:F1} frames per second decoded at {a.Width}x{a.Height} " +
            $"over {videoSeconds:F0} s. Audio: {a.AudioSent(origin).Count} and {b.AudioSent(origin).Count} packets sent, " +
            $"{b.Heard} and {a.Heard} received.");

        // No audio packet is lost to scheduling.
        Assert.Equal(a.AudioSent(origin).Count, b.Heard);
        Assert.Equal(b.AudioSent(origin).Count, a.Heard);
        Assert.Equal(0, a.Audio.LostRtpPackets);
        Assert.Equal(0, b.Audio.LostRtpPackets);

        // The video ran, both ways, at 720p.
        Assert.Equal((1280, 720), (a.Width, a.Height));
        Assert.Equal((1280, 720), (b.Width, b.Height));
        Assert.True(a.Seen >= LeastFramesPerSecond * videoSeconds, $"{a.Seen} frames in {videoSeconds:F0} s.");
        Assert.True(b.Seen >= LeastFramesPerSecond * videoSeconds, $"{b.Seen} frames in {videoSeconds:F0} s.");

        // Half the packets the windows should hold, at the least: a pacer that stopped would leave no interval to measure.
        int expected = 2 * Cycles * (WindowMilliseconds - SettleMilliseconds) / 20;
        Assert.InRange(quiet.Count, expected / 2, int.MaxValue);
        Assert.InRange(busy.Count, expected / 2, int.MaxValue);
        Assert.True(
            with <= without + BarMilliseconds + allowance,
            $"p99 {with:F1} ms with video, {without:F1} ms without it, and {allowance:F1} ms of the machine's own.");
    }

    private static double Percentile(List<double> samples, double fraction)
    {
        Assert.NotEmpty(samples);
        double[] sorted = [.. samples];
        Array.Sort(sorted);
        return sorted[Math.Clamp((int)Math.Ceiling(fraction * sorted.Length) - 1, 0, sorted.Length - 1)];
    }

    private static Socket Bind()
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { ReceiveBufferSize = 4 << 20 };
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return socket;
    }

    /// <summary>One end of the call: a transport with audio and video, and a pipeline for each.</summary>
    private sealed class Peer : IAsyncDisposable, IAudioFrameViewSink, IOwnedVideoFrameSink
    {
        private const byte Pcmu = 0;

        private readonly TimingPath path;
        private readonly RtpTransport transport;
        private int seen;
        private int width;
        private int height;

        private Peer(RealCodecs codecs, TimingPath path, RtpKeying keying, bool offerer, uint ssrc)
        {
            this.path = path;
            transport = RtpTransport.Create(new RtpTransportOptions
            {
                Path = path,
                Keying = keying,
                Congestion = new RtpCongestionOptions { FixedRate = 10_000_000 },
            });
            RtpSender voice = transport.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Audio, Ssrc = ssrc });
            RtpSender picture = transport.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Video, Ssrc = ssrc + 1 });
            RtpReceiver ear = transport.AddReceiver(new RtpReceiverInit { Kind = RtpMediaKind.Audio });
            RtpReceiver eye = transport.AddReceiver(new RtpReceiverInit { Kind = RtpMediaKind.Video });
            path.AudioSsrc = ssrc;
            RtpVideoMediaMap map = VideoMap(offerer);
            RtpTransportParameters parameters = map.CreateTransportParameters(picture, eye);
            var pcmu = new RtpCodecParameters { PayloadType = Pcmu, MimeType = "audio/PCMU", ClockRate = 8000 };
            transport.Apply(parameters with
            {
                Senders = [.. parameters.Senders, new RtpSenderParameters { Sender = voice, Codec = pcmu }],
                Receivers = [.. parameters.Receivers, new RtpReceiverParameters { Receiver = ear, Codecs = [pcmu] }],
            });
            Audio = AudioPipeline.Start(new AudioPipelineOptions
            {
                Sender = voice,
                Receivers = [ear],
                MediaMap = AudioMap(offerer),
                Codecs = new G711CodecFactory(),
                Scheduling = new AudioSendScheduling { MaxQueuedDuration = TimeSpan.FromMilliseconds(200) },
                InboundAudioSink = this,
            });
            Video = VideoPipeline.Start(new VideoPipelineOptions
            {
                Sender = picture,
                Receiver = eye,
                MediaMap = map,
                Codecs = codecs,
                InboundSink = this,
            });
            RtpSendParameters encoding = picture.GetParameters();
            picture.SetParameters(encoding with { Encodings = [encoding.Encodings[0] with { MaxBitrate = 1_500_000 }] });
        }

        public AudioPipeline Audio { get; }

        public VideoPipeline Video { get; }

        public IClearableAudioSink Speaking => Audio.OutboundAudio!;

        public long Heard => Audio.ReceivedRtpPackets;

        public int Seen => Volatile.Read(ref seen);

        public int Width => Volatile.Read(ref width);

        public int Height => Volatile.Read(ref height);

        public static Peer Start(RealCodecs codecs, Socket socket, IPEndPoint remote, RtpKeying keying, bool offerer, uint ssrc) =>
            new(codecs, new TimingPath(new UdpDatagramPath(socket, remote)), keying, offerer, ssrc);

        /// <summary>Gets when each audio datagram was handed to the path, in milliseconds from <paramref name="origin"/>.</summary>
        public List<double> AudioSent(long origin) => path.Sent(origin);

        /// <summary>Writes audio as fast as the pipeline takes it, which keeps its queue full and its pacer in charge.</summary>
        public async Task SpeakAsync(CancellationToken stop)
        {
            var format = new AudioFormat { SampleRate = 8000, ChannelCount = 1, SampleFormat = AudioSampleFormat.Pcm16 };
            var frame = new AudioFrame { Data = new byte[320], Format = format, SamplesPerChannel = 160 };
            while (!stop.IsCancellationRequested)
            {
                await Speaking.WriteAsync(frame, CancellationToken.None).ConfigureAwait(false);
            }
        }

        public void Show(in VideoFrame frame) => Video.OutboundVideo!.TryWrite(frame);

        public bool TryWrite(in AudioFrameView frame) => true;

        public bool TryWrite(in OwnedVideoFrame frame)
        {
            Volatile.Write(ref width, frame.Frame.Format.Width);
            Volatile.Write(ref height, frame.Frame.Format.Height);
            Interlocked.Increment(ref seen);
            return true;
        }

        public async ValueTask DisposeAsync()
        {
            await Audio.DisposeAsync();
            await Video.DisposeAsync();
            await transport.DisposeAsync();
            await path.DisposeAsync();
        }

        private static RtpVideoMediaMap VideoMap(bool offerer)
        {
            var side = new RtpVideoMediaMapSide
            {
                Codecs =
                [
                    new RtpCodecParameters
                    {
                        PayloadType = Section.Vp8PayloadType,
                        MimeType = "video/VP8",
                        ClockRate = 90000,
                        RtcpFeedback = [RtpRtcpFeedback.PictureLossIndication, RtpRtcpFeedback.Nack],
                    },
                ],
            };
            RtpVideoMediaMapStatus status = RtpVideoMediaMap.TryCreate(
                side,
                side,
                offerer ? RtpVideoNegotiationRole.Offerer : RtpVideoNegotiationRole.Answerer,
                SdpMediaDirection.SendRecv,
                "v",
                1,
                null,
                out RtpVideoMediaMap? map,
                out string? reason);
            Assert.True(status == RtpVideoMediaMapStatus.Success, reason);
            return map!;
        }

        private static RtpAudioMediaMap AudioMap(bool offerer)
        {
            var codec = new SdpRtpMap { PayloadType = Pcmu, EncodingName = "PCMU", ClockRate = 8000 };
            var audio = new SdpMediaOfferOptions { Kind = SdpMediaKind.Audio, Formats = new[] { new SdpMediaFormat { RtpMap = codec } } };
            SdpMediaSection offer = SdpMediaNegotiator.CreateOffer(audio, "RTP/SAVPF");
            Assert.True(SdpMediaNegotiator.TryAnswer(offer, audio, "RTP/SAVPF", SdpAnswerPolicy.Default, AudioSdpFormatRules.Default, out SdpMediaSection answer));
            RtpAudioMediaMapStatus status = RtpAudioMediaMap.TryCreate(
                RtpAudioMediaMapSide.FromSdp(offerer ? offer : answer),
                RtpAudioMediaMapSide.FromSdp(offerer ? answer : offer),
                offerer ? RtpAudioNegotiationRole.Offerer : RtpAudioNegotiationRole.Answerer,
                SdpMediaDirection.SendRecv,
                answer.Mid,
                1,
                null,
                out RtpAudioMediaMap? map);
            Assert.Equal(RtpAudioMediaMapStatus.Success, status);
            return map!;
        }
    }

    /// <summary>A UDP path that notes when each audio datagram of its end is handed to it.</summary>
    private sealed class TimingPath(UdpDatagramPath inner) : IDatagramPath
    {
        private readonly List<long> sent = new(4_096);

        public uint AudioSsrc { get; set; }

        public IPEndPoint LocalEndPoint => inner.LocalEndPoint;

        public IPEndPoint RemoteEndPoint => inner.RemoteEndPoint;

        public PathState State => inner.State;

        public ValueTask<PathStateChange?> ReadStateChangeAsync(CancellationToken cancellationToken = default) =>
            inner.ReadStateChangeAsync(cancellationToken);

        public ValueTask<DatagramReceiveResult> ReceiveAsync(Memory<byte> destination, CancellationToken cancellationToken = default) =>
            inner.ReceiveAsync(destination, cancellationToken);

        public ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
        {
            // An RTP packet's SSRC is clear under SRTP (RFC 3711 section 3.1); RTCP's second byte is 192 to 223 (RFC 5761).
            ReadOnlySpan<byte> packet = payload.Span;
            if (packet.Length >= 12 && packet[1] is < 192 or > 223 && BinaryPrimitives.ReadUInt32BigEndian(packet[8..]) == AudioSsrc)
            {
                lock (sent)
                {
                    sent.Add(Stopwatch.GetTimestamp());
                }
            }

            return inner.SendAsync(payload, cancellationToken);
        }

        public List<double> Sent(long origin)
        {
            lock (sent)
            {
                return [.. sent.Select(at => Stopwatch.GetElapsedTime(origin, at).TotalMilliseconds)];
            }
        }

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}

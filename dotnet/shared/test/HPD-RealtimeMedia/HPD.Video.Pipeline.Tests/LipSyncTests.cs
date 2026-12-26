using System.Buffers.Binary;
using HPD.Audio.Primitives;
using HPD.Audio.Rtp;
using HPD.Calls.Rtp;
using HPD.Media.Rtp;
using HPD.Media.Rtp.Audio;
using HPD.Media.RtpTransport;
using Xunit.Abstractions;

namespace HPD.Video.Pipeline.Tests;

/// <summary>
/// Lip sync as a receiver sees it (design V-S5 sections 5.1 and 10): from the RTCP sender reports alone, each audio packet and
/// each video frame maps to the sender's clock, as a browser computes it, and both stay where they were written.
/// </summary>
public sealed class LipSyncTests(ITestOutputHelper output)
{
    private const uint AudioSsrc = 0x41414141;
    private static readonly RtpCodecParameters Pcmu = new() { PayloadType = 0, MimeType = "audio/PCMU", ClockRate = 8000, Channels = 1 };

    private sealed class Track(int rate)
    {
        private readonly Queue<double> written = new();
        private (double Ntp, uint Rtp)? report;
        private (double Ntp, uint Rtp)? first;

        public double Largest { get; private set; }

        public int Measured { get; private set; }

        public int Reports { get; private set; }

        /// <summary>How far a report ever was from the line through the first, in ticks of the RTP clock.</summary>
        public double LineError { get; private set; }

        public void Wrote(double at) => written.Enqueue(at);

        public void Report(double ntp, uint rtp)
        {
            Reports++;
            report = (ntp, rtp);
            first ??= (ntp, rtp);
            double expected = (ntp - first.Value.Ntp) * rate;
            LineError = Math.Max(LineError, Math.Abs((int)(rtp - first.Value.Rtp - (uint)(long)Math.Round(expected))));
        }

        public void Sent(uint timestamp, double anchor)
        {
            double at = written.Dequeue();
            if (report is { } latest)
            {
                double captured = latest.Ntp + ((int)(timestamp - latest.Rtp) / (double)rate) - anchor;
                Largest = Math.Max(Largest, Math.Abs(captured - at));
                Measured++;
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TenMinutesWithPausesUnderrunsDriftJumpsAndAWallClockStep_StayWithin20Milliseconds(bool scheduled)
    {
        await using SendRig rig = await SendRig.CreateAsync(new RigOptions { Audio = true, AudioCodec = Pcmu });
        await using AudioPipeline audio = AudioPipeline.Start(new AudioPipelineOptions
        {
            Sender = rig.Audio,
            MediaMap = SendMap(),
            Codecs = RtpAudioCodec.Combine([RtpAudioCodec.Pcmu()]),
            Scheduling = scheduled ? new AudioSendScheduling() : null,
            TimeProvider = rig.Time,
        });
        var format = new AudioFormat { SampleFormat = AudioSampleFormat.Pcm16, SampleRate = 8000, ChannelCount = 1 };
        var pcm = new byte[320];

        // The NTP time of the instant the transport's clock started, in seconds since 1900 (RFC 3550 section 4).
        double anchor = (rig.Time.GetUtcNow() - rig.Now - new DateTimeOffset(1900, 1, 1, 0, 0, 0, TimeSpan.Zero)).TotalSeconds;
        var voice = new Track(8000);
        var camera = new Track(90_000);
        int read = rig.Path.Count;
        int frames = rig.Frames.Count;

        void ReadWire()
        {
            for (; read < rig.Path.Count; read++)
            {
                byte[] datagram = rig.Path[read];
                if (datagram[1] is >= 192 and <= 223)
                {
                    for (int at = 0; at + 4 <= datagram.Length; at += (BinaryPrimitives.ReadUInt16BigEndian(datagram.AsSpan(at + 2)) + 1) * 4)
                    {
                        if (datagram[at + 1] == 200)
                        {
                            uint ssrc = BinaryPrimitives.ReadUInt32BigEndian(datagram.AsSpan(at + 4));
                            ulong ntp = BinaryPrimitives.ReadUInt64BigEndian(datagram.AsSpan(at + 8));
                            Track track = ssrc == AudioSsrc ? voice : camera;
                            track.Report((uint)(ntp >> 32) + ((uint)ntp / 4_294_967_296d), BinaryPrimitives.ReadUInt32BigEndian(datagram.AsSpan(at + 16)));
                        }
                    }
                }
                else if (BinaryPrimitives.ReadUInt32BigEndian(datagram.AsSpan(8)) == AudioSsrc)
                {
                    voice.Sent(BinaryPrimitives.ReadUInt32BigEndian(datagram.AsSpan(4)), anchor);
                }
            }
        }

        const double AudioInterval = 0.020 * (1 + 200e-6);      // the audio source's clock is 200 ppm off
        const double VideoInterval = 0.040;
        double start = rig.Now.TotalSeconds;
        double nextAudio = start;
        double nextVideo = start + 0.007;
        double sourceEpoch = 1000;                                // the video source counts from somewhere else, 200 ppm fast
        bool jumpedForward = false, jumpedBack = false, stepped = false;
        while (Math.Min(nextAudio, nextVideo) < start + 600)
        {
            bool isAudio = nextAudio <= nextVideo;
            double at = isAudio ? nextAudio : nextVideo;
            double wait = at - rig.Now.TotalSeconds;
            if (wait > 0)
            {
                rig.Time.Advance(TimeSpan.FromSeconds(wait));
                await rig.PumpAsync();
                ReadWire();
            }

            double elapsed = at - start;
            if (!stepped && elapsed > 240)
            {
                stepped = true;
                rig.Time.StepWallClock(TimeSpan.FromHours(1));
            }

            if (isAudio)
            {
                nextAudio += AudioInterval;

                // A pause of 20 s, and an underrun of 100 ms every 37 s.
                if (elapsed is > 100 and < 120 || elapsed % 37 is > 36.9)
                {
                    continue;
                }

                voice.Wrote(rig.Now.TotalSeconds);
                Assert.True(audio.OutboundAudio!.TryWrite(new AudioFrame { Data = pcm, Format = format, SamplesPerChannel = 160 }));
                await rig.PumpAsync();
                ReadWire();
            }
            else
            {
                nextVideo += VideoInterval;
                if (!jumpedForward && elapsed > 300)
                {
                    (jumpedForward, sourceEpoch) = (true, sourceEpoch + 3600);
                }

                if (!jumpedBack && elapsed > 450)
                {
                    (jumpedBack, sourceEpoch) = (true, sourceEpoch - 5000);
                }

                // The source stops for 5 s, and the sender is paused by the application for 10 s.
                if (elapsed is > 200 and < 205 || elapsed is > 400 and < 410)
                {
                    continue;
                }

                int before = rig.Frames.Count;
                double written = rig.Now.TotalSeconds;
                await rig.WriteAsync(capture: TimeSpan.FromSeconds(sourceEpoch + (elapsed * (1 + 200e-6))));
                ReadWire();
                Assert.True(rig.Frames.Count > before, $"No frame left for the picture written at {elapsed:F3} s.");
                camera.Wrote(written);
                camera.Sent(rig.Frames[before].Timestamp, anchor);
            }

            frames = rig.Frames.Count;
        }

        output.WriteLine($"audio: {voice.Measured} packets, {voice.Reports} reports, largest error {voice.Largest * 1000:F3} ms, report line off by {voice.LineError} ticks");
        output.WriteLine($"video: {camera.Measured} frames, {camera.Reports} reports, largest error {camera.Largest * 1000:F3} ms, report line off by {camera.LineError} ticks");
        Assert.True(frames > 0);
        Assert.True(voice.Measured > 27_000 && camera.Measured > 14_000);
        Assert.True(voice.Reports > 90 && camera.Reports > 90);
        Assert.InRange(voice.Largest, 0, 0.020);
        Assert.InRange(camera.Largest, 0, 0.020);

        // Every report of the video lies on one line, to a tick. The audio's line follows its slots, so it moves by what the
        // source drifted whenever a pause brings the timestamps back to the sender's clock.
        Assert.InRange(camera.LineError, 0, 1);
    }

    // Design section 5.1: a pause over 30 ms is carried in the timestamp, also without scheduling, and the report line does
    // not step for it.
    [Fact]
    public async Task WithoutScheduling_FiveSecondsOfSilenceAreCarriedInTheTimestamp_AndTheReportLineDoesNotStep()
    {
        await using SendRig rig = await SendRig.CreateAsync(new RigOptions { Audio = true, AudioCodec = Pcmu });
        await using AudioPipeline audio = AudioPipeline.Start(new AudioPipelineOptions
        {
            Sender = rig.Audio,
            MediaMap = SendMap(),
            Codecs = RtpAudioCodec.Combine([RtpAudioCodec.Pcmu()]),
            TimeProvider = rig.Time,
        });
        var format = new AudioFormat { SampleFormat = AudioSampleFormat.Pcm16, SampleRate = 8000, ChannelCount = 1 };
        var frame = new AudioFrame { Data = new byte[320], Format = format, SamplesPerChannel = 160 };

        async Task<uint> WriteAsync()
        {
            int before = rig.Path.Count;
            Assert.True(audio.OutboundAudio!.TryWrite(frame));
            await rig.PumpAsync();
            byte[] sent = Enumerable.Range(before, rig.Path.Count - before).Select(i => rig.Path[i])
                .Single(static datagram => datagram[1] is < 192 or > 223);
            return BinaryPrimitives.ReadUInt32BigEndian(sent.AsSpan(4));
        }

        IRtpSenderClock clock = (IRtpSenderClock)audio.OutboundAudio!;
        uint first = await WriteAsync();
        rig.Time.Advance(TimeSpan.FromMilliseconds(20));
        uint second = await WriteAsync();
        long at = rig.Time.GetTimestamp() + (30 * rig.Time.TimestampFrequency);
        Assert.True(clock.TryGetRtpTimestamp(at, out uint before));

        rig.Time.Advance(TimeSpan.FromSeconds(5));
        uint after = await WriteAsync();

        Assert.Equal(160u, second - first);
        Assert.Equal(40_000u, after - second);
        Assert.True(clock.TryGetRtpTimestamp(at, out uint behind));
        Assert.Equal(before, behind);
    }

    private static RtpAudioMediaMap SendMap()
    {
        var side = new RtpAudioMediaMapSide { Codecs = [Pcmu] };
        Assert.Equal(
            RtpAudioMediaMapStatus.Success,
            RtpAudioMediaMap.TryCreate(side, side, RtpAudioNegotiationRole.Offerer, HPD.Media.Sdp.SdpMediaDirection.SendOnly, "0", 1, null, out RtpAudioMediaMap? map));
        return map!;
    }
}

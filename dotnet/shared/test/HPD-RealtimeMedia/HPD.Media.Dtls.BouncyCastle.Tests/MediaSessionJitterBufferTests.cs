#nullable enable

using HPD.Calls.Rtp;
using HPD.Audio.Codecs.Opus;
using HPD.Audio.Primitives;
using HPD.Audio.Rtp;
using HPD.Media.Rtp;
using Xunit.Abstractions;

namespace HPD.Media.Dtls.BouncyCastle.Tests;

/// <summary>
/// The session's jitter buffer over loopback UDP whose sending side delays every RTP packet by a
/// random 0-40 ms and drops a share of them.
/// </summary>
[Collection(RealtimeTimingCollection.Name)]
public sealed class MediaSessionJitterBufferTests(ITestOutputHelper output)
{
    private const int SampleRate = 8000;
    private const int FrameSamples = 160;

    [Fact]
    public async Task Pcmu_OverJitterAndLoss_PlaysEveryFrameInOrderAndConcealsTheLostOnes()
    {
        const int Frames = 250;
        var received = new CollectingFrameSink();
        ImpairedPath? impaired = null;
        await using PlainRtpPair pair = await PlainRtpPair.StartAsync(
            RtpAudioCodec.Pcmu(),
            answerer: options => PlainRtpPair.With(options, jitterBuffer: new RtpJitterBufferOptions(), inboundSink: received),
            wrapOffererPath: path => impaired = new ImpairedPath(path, seed: 20261128, TimeSpan.FromMilliseconds(40), lossRate: 0.02));

        await Tone.StreamAsync(pair.Offerer.OutboundAudio!, 1000, Frames);

        // The buffer plays out up to its delay after the last packet, then idles.
        await Task.Delay(800);
        RtpJitterBufferStatistics stats = pair.Answerer.JitterBufferStatistics!.Value;
        (short[] samples, var frames) = received.Snapshot();
        long declaredLost = stats.ConcealedFrames - stats.Underruns;
        output.WriteLine(
            $"Sent {Frames}, dropped by the relay {impaired!.DroppedRtp}; played {stats.PlayedPackets}, declared lost {declaredLost}, " +
            $"stretched {stats.Underruns}, silence {stats.SilenceFrames}, discarded {stats.DiscardedPackets}, late {stats.LatePackets}, " +
            $"target {stats.TargetDelay.TotalMilliseconds} ms, frames out {frames.Length}.");

        // Every sent frame is played, discarded to shorten the delay, or declared lost and concealed:
        // one playout step per sequence number. A packet lost at the very end has no successor to
        // reveal it, so it may be missing from the count.
        long accounted = stats.PlayedPackets + stats.DiscardedPackets + declaredLost;
        Assert.InRange(accounted, Frames - 2, Frames);
        Assert.Equal(stats.PlayedPackets, frames.Count(frame => frame.Recovery == AudioRecoveryKind.None));
        Assert.All(frames, frame => Assert.Equal(FrameSamples, frame.Length));

        // About the relay's 2% is concealed; late packets add to it.
        Assert.InRange(declaredLost, impaired.DroppedRtp, impaired.DroppedRtp + (Frames / 25));
        Assert.Equal(stats.LatePackets, pair.Answerer.DroppedRtpPackets);

        // The tone region runs from the first frame to the end of the last played packet.
        int lastPlayed = Array.FindLastIndex(frames, frame => frame.Recovery == AudioRecoveryKind.None);
        ReadOnlySpan<short> tone = samples.AsSpan(0, frames[lastPlayed].Start + frames[lastPlayed].Length);
        int longestQuietRun = LongestRun(tone, threshold: 8);
        double snr = ToneSnrDb(tone, SampleRate, 1000);
        output.WriteLine($"Longest near-zero run {longestQuietRun} samples; tone SNR {snr:F1} dB.");
        Assert.True(longestQuietRun <= SampleRate / 1000, $"A {longestQuietRun}-sample near-zero run.");
        Assert.True(snr >= 20, $"Tone SNR {snr:F1} dB.");
    }

    [Fact]
    public async Task Pcmu_FirstFrameAfterTheRemoteStreamRestartsIsADiscontinuity()
    {
        var received = new CollectingFrameSink();
        await using PlainRtpPair pair = await PlainRtpPair.StartAsync(
            RtpAudioCodec.Pcmu(),
            answerer: options => PlainRtpPair.With(options, jitterBuffer: new RtpJitterBufferOptions(), inboundSink: received));

        await Tone.StreamAsync(pair.Offerer.OutboundAudio!, 1000, 20);

        // Past the idle timeout the buffer stops; the next talkspurt restarts it.
        await Task.Delay(800);
        int before = received.FrameCount;
        await Tone.StreamAsync(pair.Offerer.OutboundAudio!, 1000, 20);
        await Task.Delay(300);

        var frames = received.Snapshot().Frames;
        Assert.Equal(AudioFrameFlags.None, frames[0].Flags & AudioFrameFlags.Discontinuity);
        Assert.Equal(AudioFrameFlags.Discontinuity, frames[before].Flags & AudioFrameFlags.Discontinuity);
        Assert.Equal(1, frames.Count(frame => (frame.Flags & AudioFrameFlags.Discontinuity) != 0));
    }

    [Fact]
    public async Task InboundAudio_CopiesTheDiscontinuityFlagIntoTheReaderFrames()
    {
        await using PlainRtpPair pair = await PlainRtpPair.StartAsync(
            RtpAudioCodec.Pcmu(),
            answerer: options => PlainRtpPair.With(options, jitterBuffer: new RtpJitterBufferOptions()));
        IAudioSource inbound = pair.Answerer.InboundAudio!;
        var flags = new List<AudioFrameFlags>();
        using var reading = new CancellationTokenSource();
        Task reader = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    AudioReadResult result = await inbound.ReadAsync(reading.Token);
                    if (!result.HasFrame)
                    {
                        return;
                    }

                    lock (flags)
                    {
                        flags.Add(result.Frame.Flags);
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
        });

        await Tone.StreamAsync(pair.Offerer.OutboundAudio!, 1000, 10);
        await Task.Delay(800);
        await Tone.StreamAsync(pair.Offerer.OutboundAudio!, 1000, 10);
        await Task.Delay(300);
        reading.Cancel();
        await reader;

        lock (flags)
        {
            Assert.Equal(1, flags.Count(flag => (flag & AudioFrameFlags.Discontinuity) != 0));
        }
    }

    [OpusFact]
    public async Task Opus_AtTenPercentLoss_RecoversLostFramesFromForwardErrorCorrection()
    {
        Assert.True(LibOpusCodecProviderFactory.TryCreate(
            new LibOpusOptions { LibraryPath = OpusLibrary.Path }, out LibOpusCodecProviderFactory? opus, out string? error), error);
        using (opus)
        {
            const int Frames = 200;
            var received = new CountingFrameSink();
            ImpairedPath? impaired = null;
            await using PlainRtpPair pair = await PlainRtpPair.StartAsync(
                RtpAudioCodec.Opus(new OpusCodecFactory(opus!)),
                answerer: options => PlainRtpPair.With(options, jitterBuffer: new RtpJitterBufferOptions(), inboundSink: received),
                wrapOffererPath: path => impaired = new ImpairedPath(path, seed: 7, TimeSpan.FromMilliseconds(20), lossRate: 0.10));

            await Tone.StreamAsync(pair.Offerer.OutboundAudio!, 180, Frames, harmonics: true);
            await Task.Delay(800);

            RtpJitterBufferStatistics stats = pair.Answerer.JitterBufferStatistics!.Value;
            output.WriteLine(
                $"Dropped by the relay {impaired!.DroppedRtp}; played {stats.PlayedPackets}, concealed {stats.ConcealedFrames} " +
                $"(stretched {stats.Underruns}), recovered from FEC {stats.FecRecoveredFrames}.");
            Assert.True(impaired.DroppedRtp > 0);
            Assert.True(stats.FecRecoveredFrames > 0, "No frame was recovered from FEC.");
            Assert.True(stats.FecRecoveredFrames <= stats.ConcealedFrames);
        }
    }

    [Fact]
    public async Task JitterBufferStatistics_IsNullWithoutAJitterBuffer()
    {
        await using PlainRtpPair pair = await PlainRtpPair.StartAsync(RtpAudioCodec.Pcmu());
        Assert.Null(pair.Answerer.JitterBufferStatistics);
    }

    private static int LongestRun(ReadOnlySpan<short> samples, int threshold)
    {
        int longest = 0;
        int run = 0;
        foreach (short sample in samples)
        {
            run = Math.Abs((int)sample) < threshold ? run + 1 : 0;
            longest = Math.Max(longest, run);
        }

        return longest;
    }

    /// <summary>Fits a sine of the known frequency by least squares and compares its power with the residual's.</summary>
    private static double ToneSnrDb(ReadOnlySpan<short> samples, int sampleRate, double frequency)
    {
        double ss = 0, cc = 0, sc = 0, xs = 0, xc = 0;
        for (int i = 0; i < samples.Length; i++)
        {
            double s = Math.Sin(2 * Math.PI * frequency * i / sampleRate);
            double c = Math.Cos(2 * Math.PI * frequency * i / sampleRate);
            ss += s * s;
            cc += c * c;
            sc += s * c;
            xs += samples[i] * s;
            xc += samples[i] * c;
        }

        double determinant = (ss * cc) - (sc * sc);
        double a = ((xs * cc) - (xc * sc)) / determinant;
        double b = ((xc * ss) - (xs * sc)) / determinant;
        double signal = 0, noise = 0;
        for (int i = 0; i < samples.Length; i++)
        {
            double fit = (a * Math.Sin(2 * Math.PI * frequency * i / sampleRate)) + (b * Math.Cos(2 * Math.PI * frequency * i / sampleRate));
            signal += fit * fit;
            noise += (samples[i] - fit) * (samples[i] - fit);
        }

        return 10 * Math.Log10(signal / Math.Max(noise, 1e-9));
    }
}

#nullable enable

using System.Diagnostics;
using System.Runtime.InteropServices;
using HPD.Calls.Rtp;
using HPD.Audio.Codecs.Opus;
using HPD.Audio.Primitives;
using HPD.Audio.Rtp;
using HPD.Media.Rtp;
using HPD.Media.TestSupport;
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
        RecordingPath? arrivals = null;

        // Real time: a machine that stalls for longer than the default maximum delay of 200 ms loses packets to it. That limit has
        // its own tests, with arrival times they choose.
        var buffer = new RtpJitterBufferOptions { MaxDelay = TimeSpan.FromSeconds(1) };
        await using PlainRtpPair pair = await PlainRtpPair.StartAsync(
            RtpAudioCodec.Pcmu(),
            answerer: options => PlainRtpPair.With(options, jitterBuffer: buffer, inboundSink: received),
            wrapAnswererPath: path => arrivals = new RecordingPath(path),
            wrapOffererPath: path => impaired = new ImpairedPath(path, seed: 20261128, TimeSpan.FromMilliseconds(40), lossRate: 0.02));

        await using var machine = new StallMonitor();
        await Tone.StreamAsync(pair.Offerer.OutboundAudio!, 1000, Frames);

        // The buffer plays out up to its delay after the last packet, then idles.
        await Task.Delay(800);
        RtpJitterBufferStatistics stats = pair.Answerer.JitterBufferStatistics!.Value;
        (short[] samples, var frames) = received.Snapshot();
        long declaredLost = stats.ConcealedFrames - stats.Underruns;
        output.WriteLine(
            $"Sent {Frames}, dropped by the relay {impaired!.DroppedRtp}; played {stats.PlayedPackets}, declared lost {declaredLost}, " +
            $"stretched {stats.Underruns}, silence {stats.SilenceFrames}, discarded {stats.DiscardedPackets}, late {stats.LatePackets}, stray {stats.StrayPackets}, " +
            $"target {stats.TargetDelay.TotalMilliseconds} ms, frames out {frames.Length}.");

        // Every sent frame is played, discarded to shorten the delay, or declared lost and concealed:
        // one playout step per sequence number. A packet lost at the very end has no successor to
        // reveal it, so it may be missing from the count. Nor has one lost beside a stall of the machine: the
        // silence that filled the stall took its step, so it is no loss to conceal.
        int hidden = LostAtStalls(arrivals!, machine);
        long accounted = stats.PlayedPackets + stats.DiscardedPackets + declaredLost;
        Assert.InRange(accounted, Frames - 2 - hidden, Frames);
        Assert.Equal(stats.PlayedPackets, frames.Count(frame => frame.Recovery == AudioRecoveryKind.None));
        Assert.All(frames, frame => Assert.Equal(FrameSamples, frame.Length));

        // About the relay's 2% is concealed; late packets add to it.
        Assert.InRange(declaredLost, impaired.DroppedRtp - hidden, impaired.DroppedRtp + (Frames / 25));
        Assert.Equal(stats.LatePackets + stats.StrayPackets, pair.Answerer.DroppedRtpPackets);

        // The tone runs from the first frame to the last played packet. Where the machine held the packets back for longer than the
        // buffer's delay there was nothing to play; that is no more than the stalls explain, and nothing without one.
        // The packets held back are played after that silence, and as many are then discarded to take the delay back: the silence
        // is longer by those, and there are none without a stall.
        // One lost packet is concealed by one frame, and the relay never drops three in a row.
        int lastPlayed = Array.FindLastIndex(frames, frame => frame.Recovery == AudioRecoveryKind.None);
        var tone = new List<short>();
        TimeSpan gaps = TimeSpan.Zero;
        for (int from = 0, to; from <= lastPlayed; from = to)
        {
            bool played = frames[from].Recovery == AudioRecoveryKind.None;
            for (to = from + 1; to <= lastPlayed && (frames[to].Recovery == AudioRecoveryKind.None) == played; to++)
            {
            }

            if (!played && to - from >= 3)
            {
                gaps += TimeSpan.FromMilliseconds(20 * (to - from));
                continue;
            }

            tone.AddRange(samples.AsSpan(frames[from].Start, (to - from) * FrameSamples));
        }

        // Whichever saw more: a gap in the arrivals counts from 100 ms, a stall of the machine from 30 ms and by a step of playout more.
        TimeSpan stalled = machine.Total + (machine.Count * TimeSpan.FromMilliseconds(20));
        TimeSpan stalls = StallsIn(arrivals!) is var gapsBetween && gapsBetween > stalled ? gapsBetween : stalled;
        TimeSpan caughtUp = TimeSpan.FromMilliseconds(20 * stats.DiscardedPackets);
        output.WriteLine($"Nothing to play for {gaps.TotalMilliseconds} ms; stalled {stalls.TotalMilliseconds:F0} ms; caught up {caughtUp.TotalMilliseconds} ms; {hidden} lost at a stall; {machine}.");
        Assert.True(caughtUp <= stalls, $"Discarded {caughtUp.TotalMilliseconds} ms, and the arrivals or the machine stalled for {stalls.TotalMilliseconds:F0} ms.");
        Assert.True(
            gaps <= stalls + caughtUp,
            $"Nothing was played for {gaps.TotalMilliseconds} ms; the arrivals or the machine stalled for {stalls.TotalMilliseconds:F0} ms, and {caughtUp.TotalMilliseconds} ms were caught up.");
        int longestQuietRun = LongestRun(CollectionsMarshal.AsSpan(tone), threshold: 8);
        double snr = ToneSnrDb(CollectionsMarshal.AsSpan(tone), SampleRate, 1000);
        output.WriteLine($"Longest near-zero run {longestQuietRun} samples; tone SNR {snr:F1} dB.");
        Assert.True(longestQuietRun <= SampleRate / 1000, $"A {longestQuietRun}-sample near-zero run.");
        Assert.True(snr >= 20, $"Tone SNR {snr:F1} dB.");
    }

    [Fact]
    public async Task Pcmu_FirstFrameAfterTheRemoteStreamRestartsIsADiscontinuity()
    {
        var received = new CollectingFrameSink();
        RecordingPath? arrivals = null;
        await using PlainRtpPair pair = await PlainRtpPair.StartAsync(
            RtpAudioCodec.Pcmu(),
            answerer: options => PlainRtpPair.With(options, jitterBuffer: LongBuffer, inboundSink: received),
            wrapAnswererPath: path => arrivals = new RecordingPath(path));

        await Tone.StreamAsync(pair.Offerer.OutboundAudio!, 1000, 20);

        // Past the idle timeout the buffer stops; the next talkspurt restarts it.
        await Task.Delay(800);
        int before = received.FrameCount;
        await Tone.StreamAsync(pair.Offerer.OutboundAudio!, 1000, 20);
        await Task.Delay(300);

        var frames = received.Snapshot().Frames;
        Assert.Equal(AudioFrameFlags.None, frames[0].Flags & AudioFrameFlags.Discontinuity);
        Assert.Equal(AudioFrameFlags.Discontinuity, frames[before].Flags & AudioFrameFlags.Discontinuity);
        Assert.InRange(frames.Count(frame => (frame.Flags & AudioFrameFlags.Discontinuity) != 0), 1, GapsIn(arrivals!));
    }

    [Fact]
    public async Task InboundAudio_CopiesTheDiscontinuityFlagIntoTheReaderFrames()
    {
        RecordingPath? arrivals = null;
        await using PlainRtpPair pair = await PlainRtpPair.StartAsync(
            RtpAudioCodec.Pcmu(),
            answerer: options => PlainRtpPair.With(options, jitterBuffer: LongBuffer),
            wrapAnswererPath: path => arrivals = new RecordingPath(path));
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
            Assert.InRange(flags.Count(flag => (flag & AudioFrameFlags.Discontinuity) != 0), 1, GapsIn(arrivals!));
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

    /// <summary>
    /// The arrival gaps that neither the 20 ms packets, the relay's 40 ms of delay, nor two losses in a row explain.
    /// </summary>
    private static TimeSpan StallsIn(RecordingPath arrivals)
    {
        long[] at = [.. arrivals.Rtp().Select(static packet => packet.Ticks)];
        return at.Zip(at.Skip(1), Stopwatch.GetElapsedTime)
            .Where(static gap => gap > TimeSpan.FromMilliseconds(100))
            .Aggregate(TimeSpan.Zero, static (sum, gap) => sum + gap);
    }

    /// <summary>The packets lost next to one that came within 100 ms, the relay's and the buffer's delay, of a stall of the machine.</summary>
    private static int LostAtStalls(RecordingPath arrivals, StallMonitor machine)
    {
        var packets = arrivals.Rtp();
        var came = packets.Select(packet => (Sequence: (short)(packet.Sequence - packets[0].Sequence), packet.Ticks)).Order().ToArray();
        long near = Stopwatch.Frequency / 10;
        return came.Zip(came.Skip(1))
            .Where(pair => machine.During(Math.Min(pair.First.Ticks, pair.Second.Ticks) - near, Math.Max(pair.First.Ticks, pair.Second.Ticks) + near) > TimeSpan.Zero)
            .Sum(static pair => pair.Second.Sequence - pair.First.Sequence - 1);
    }

    // Real time: with the default maximum delay of 200 ms a machine that stalls makes the buffer jump ahead, which has its own tests.
    private static RtpJitterBufferOptions LongBuffer => new() { MaxDelay = TimeSpan.FromSeconds(1) };

    /// <summary>
    /// The times the 20 ms packets stopped coming: the pause the test makes, and any the machine adds. Playout may start again
    /// after each, and says so once.
    /// </summary>
    private static int GapsIn(RecordingPath arrivals)
    {
        long[] at = [.. arrivals.Rtp().Select(static packet => packet.Ticks)];
        return at.Zip(at.Skip(1), Stopwatch.GetElapsedTime).Count(static gap => gap > TimeSpan.FromMilliseconds(100));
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

#nullable enable

using HPD.Media.TestSupport;
using System.Buffers.Binary;
using HPD.Audio.Codecs;
using HPD.Audio.Codecs.Opus;
using HPD.Audio.Primitives;
using HPD.Calls.Rtp;
using Xunit.Abstractions;

namespace HPD.Media.Dtls.BouncyCastle.Tests;

/// <summary>
/// Allocation of the Opus path with rate changes (design section 10, V-S2 Q6): the encoding thread applies a new bitrate with one native call and no
/// allocation, so a stream whose rate changes every few frames allocates, per frame, what the same stream allocated before the rate was followed.
/// Measured process-wide, so the collection runs alone; Release only.
/// </summary>
[Collection(AllocationCollection.Name)]
public sealed class AudioPipelineRateAllocationTests(ITestOutputHelper output)
{
    private const int Warmup = 60;
    private const int Measured = 200;
    private const int Windows = 3;

    [ReleaseOnlyFact]
    public async Task OpusWithRateChanges_AllocatesNothingPerFrameBeyondWhatItAllocatedBefore()
    {
        if (OpusLibrary.Path is null)
        {
            output.WriteLine("libopus is not available: the gate has nothing to measure.");
            return;
        }

        Assert.True(LibOpusCodecProviderFactory.TryCreate(new LibOpusOptions { LibraryPath = OpusLibrary.Path }, out LibOpusCodecProviderFactory? libopus, out string? error), error);
        using (libopus)
        {
            var capturing = new CapturingFactory(new OpusCodecFactory(libopus!));
            // The far end pushes what it decodes to a sink that only counts, so the test knows when a frame has been through the whole
            // path. (Read through the channel instead, each decoded frame is a copy of 3,864 bytes: one frame more or less in a
            // window of 200 moved the average by 19 bytes, past the gate.)
            var heard = new CountingFrameSink();
            await using PlainRtpPair pair = await PlainRtpPair.StartAsync(
                RtpAudioCodec.Opus(capturing),
                answerer: options => PlainRtpPair.With(options, inboundSink: heard));
            IClearableAudioSink sink = pair.Offerer.OutboundAudio!;
            IAudioEncoderRateControl rate = capturing.Encoders[0];
            AudioFormat format = sink.PreferredFormat!.Value;
            var frame = new AudioFrame { Data = Noise(format), Format = format, SamplesPerChannel = format.SampleRate / 50 };

            await StreamAsync(sink, frame, Warmup, rate: null);
            SpinUntilHeard(heard, Warmup);

            // Each window ends only once its last frame has arrived, so it holds the work of its own frames and no other. The count is
            // of the whole process, so a window can also hold a one-off allocation of a few KB, which over 200 frames is the size of
            // the gate: steady and changing windows alternate and the smallest of each is compared. What the stream or a rate change
            // allocates is in every window of its kind, a one-off is not.
            long steady = long.MaxValue;
            long changing = long.MaxValue;
            long sent = Warmup;
            for (int window = 0; window < Windows; window++)
            {
                long before = GC.GetTotalAllocatedBytes(precise: true);
                await StreamAsync(sink, frame, Measured, rate: null);
                SpinUntilHeard(heard, sent += Measured);
                steady = Math.Min(steady, GC.GetTotalAllocatedBytes(precise: true) - before);

                before = GC.GetTotalAllocatedBytes(precise: true);
                await StreamAsync(sink, frame, Measured, rate);
                SpinUntilHeard(heard, sent += Measured);
                changing = Math.Min(changing, GC.GetTotalAllocatedBytes(precise: true) - before);
            }

            double perFrameSteady = steady / (double)Measured;
            double perFrameChanging = changing / (double)Measured;
            output.WriteLine($"{steady} bytes over {Measured} frames at a steady rate ({perFrameSteady:F1} per frame); {changing} bytes with the rate changed every 5 frames ({perFrameChanging:F1} per frame).");
            Assert.True(perFrameChanging - perFrameSteady <= 16, $"{perFrameChanging:F1} bytes per frame with rate changes against {perFrameSteady:F1} without.");
        }
    }

    // Sleeping, not awaiting: the wait itself is inside the window that is measured.
    private static void SpinUntilHeard(CountingFrameSink sink, long frames)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (sink.Frames < frames)
        {
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(30), $"{sink.Frames} of {frames} frames arrived.");
            Thread.Sleep(1);
        }
    }

    private static async Task StreamAsync(IAudioSink sink, AudioFrame frame, int frames, IAudioEncoderRateControl? rate)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
        for (int i = 0; i < frames; i++)
        {
            await timer.WaitForNextTickAsync();
            if (rate is not null && i % 5 == 0)
            {
                rate.SetBitrate((i / 5) % 2 == 0 ? 20_000 : 32_000);
            }

            Assert.True(sink.TryWrite(frame));
        }
    }

    private static byte[] Noise(AudioFormat format)
    {
        byte[] pcm = new byte[format.SampleRate / 50 * format.ChannelCount * 2];
        uint state = 0xC0FFEE;
        for (int i = 0; i < pcm.Length / 2; i++)
        {
            state = (state * 1664525) + 1013904223;
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 2), (short)(((int)(state >> 16) - 32768) / 4));
        }

        return pcm;
    }

    /// <summary>Hands the pipeline the real encoder and keeps a reference to it, so the test can set its rate as the allocator's share would.</summary>
    private sealed class CapturingFactory(IAudioCodecFactory inner) : IAudioCodecFactory
    {
        private readonly List<IAudioEncoderRateControl> encoders = [];

        public IReadOnlyList<IAudioEncoderRateControl> Encoders
        {
            get
            {
                lock (encoders)
                {
                    return [.. encoders];
                }
            }
        }

        public bool TryCreateDecoder(in EncodedAudioFormat format, out IAudioDecoder decoder) => inner.TryCreateDecoder(format, out decoder);

        public bool TryCreateEncoder(in AudioFormat inputFormat, in EncodedAudioFormat outputFormat, AudioEncodingOptions encoding, out IAudioEncoder encoder)
        {
            if (!inner.TryCreateEncoder(inputFormat, outputFormat, encoding, out encoder))
            {
                return false;
            }

            if (encoder is IAudioEncoderRateControl control)
            {
                lock (encoders)
                {
                    encoders.Add(control);
                }
            }

            return true;
        }
    }
}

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

    [ReleaseOnlyFact]
    public async Task OpusWithRateChanges_AllocatesNothingPerFrameBeyondWhatItAllocatedBefore()
    {
        if (OpusLibrary.Path is null)
        {
            output.WriteLine("libopus is not available: the gate has nothing to measure.");
            return;
        }

        Assert.True(LibOpusCodecProviderFactory.TryCreate(new LibOpusOptions { LibraryPath = OpusLibrary.Path, Bitrate = 32_000 }, out LibOpusCodecProviderFactory? libopus, out string? error), error);
        using (libopus)
        {
            var capturing = new CapturingFactory(new OpusCodecFactory(libopus!));
            await using PlainRtpPair pair = await PlainRtpPair.StartAsync(RtpAudioCodec.Opus(capturing), wrapOffererPath: path => path);
            IClearableAudioSink sink = pair.Offerer.OutboundAudio!;
            IAudioEncoderRateControl rate = capturing.Encoders[0];
            AudioFormat format = sink.PreferredFormat!.Value;
            var frame = new AudioFrame { Data = Noise(format), Format = format, SamplesPerChannel = format.SampleRate / 50 };

            await StreamAsync(sink, frame, Warmup, rate: null);
            await Task.Delay(100);

            long before = GC.GetTotalAllocatedBytes(precise: true);
            await StreamAsync(sink, frame, Measured, rate: null);
            long steady = GC.GetTotalAllocatedBytes(precise: true) - before;

            await Task.Delay(100);
            before = GC.GetTotalAllocatedBytes(precise: true);
            await StreamAsync(sink, frame, Measured, rate);
            long changing = GC.GetTotalAllocatedBytes(precise: true) - before;

            double perFrameSteady = steady / (double)Measured;
            double perFrameChanging = changing / (double)Measured;
            output.WriteLine($"{steady} bytes over {Measured} frames at a steady rate ({perFrameSteady:F1} per frame); {changing} bytes with the rate changed every 5 frames ({perFrameChanging:F1} per frame).");
            Assert.True(perFrameChanging - perFrameSteady <= 16, $"{perFrameChanging:F1} bytes per frame with rate changes against {perFrameSteady:F1} without.");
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

        public bool TryCreateEncoder(in AudioFormat inputFormat, in EncodedAudioFormat outputFormat, out IAudioEncoder encoder)
        {
            if (!inner.TryCreateEncoder(inputFormat, outputFormat, out encoder))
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

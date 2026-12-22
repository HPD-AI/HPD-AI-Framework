#nullable enable

using HPD.Video.Codecs;
using Xunit.Abstractions;

namespace HPD.Video.RoundTrip.Tests;

/// <summary>The acceptance scenarios of design section 13, the same for each codec and mode.</summary>
internal static class RoundTripScenarios
{
    private const long Target = 500_000;
    private const int OneSecond = 30;

    public static async Task Quality(EncodedVideoFormat format, ITestOutputHelper output)
    {
        await using VideoPipeline pipeline = VideoPipeline.Create(format, Target);
        long bytes = 0;
        int emitted = 0;
        int packets = 0;
        double sum = 0;
        double lowest = double.MaxValue;
        int measured = 0;
        const int Frames = 10 * OneSecond;
        for (int i = 0; i < Frames; i++)
        {
            Step step = pipeline.Send(i);
            if (!step.Emitted)
            {
                continue;
            }

            Assert.Equal(i == 0, step.KeyFrame);
            Assert.Equal(VideoCodecStatus.Success, step.Decoded);
            Assert.True(step.LongestPayload <= VideoPipeline.PayloadCapacity);
            bytes += step.Bytes;
            packets += step.Packets;
            emitted++;
            if (i >= OneSecond)
            {
                double value = Assert.NotNull(step.Psnr);
                sum += value;
                lowest = Math.Min(lowest, value);
                measured++;
            }
        }

        double bitrate = bytes * 8.0 / 10;
        output.WriteLine(
            $"{Name(format)}: {bitrate / 1000:F1} kbit/s of {Target / 1000}, luma PSNR mean {sum / measured:F2} dB, lowest {lowest:F2} dB, " +
            $"{emitted}/{Frames} frames emitted, {packets} packets.");
        Assert.True(lowest >= 30, $"The lowest luma PSNR after the first second was {lowest:F2} dB.");
        Assert.InRange(bitrate, Target * 0.8, Target * 1.2);
        Assert.Equal(0, pipeline.Assembler.Dropped);
    }

    public static async Task RequestedKeyFrame(EncodedVideoFormat format)
    {
        await using VideoPipeline pipeline = VideoPipeline.Create(format);
        int index = 0;
        for (; index < OneSecond; index++)
        {
            pipeline.Send(index);
        }

        for (int round = 0; round < 3; round++)
        {
            pipeline.Encoder.RequestKeyFrame();
            Step step = NextEmitted(pipeline, ref index);
            Assert.True(step.KeyFrame);
            Assert.Equal(VideoCodecStatus.Success, step.Decoded);
            Assert.False(NextEmitted(pipeline, ref index).KeyFrame);
        }
    }

    public static async Task RateChange(EncodedVideoFormat format, ITestOutputHelper output)
    {
        await using VideoPipeline pipeline = VideoPipeline.Create(format, Target);
        int index = 0;
        for (; index < 2 * OneSecond; index++)
        {
            pipeline.Send(index);
        }

        double before = MeanSize(pipeline, ref index, OneSecond);
        pipeline.Encoder.SetRates(VideoEncoderRates.SingleLayer(Target / 4, 30));
        Step cut = NextEmitted(pipeline, ref index);
        int first = cut.Bytes;
        double lower = MeanSize(pipeline, ref index, OneSecond);
        pipeline.Encoder.SetRates(VideoEncoderRates.SingleLayer(Target * 2, 30));
        Step rise = NextEmitted(pipeline, ref index);
        int raised = rise.Bytes;
        double higher = MeanSize(pipeline, ref index, OneSecond);

        output.WriteLine(
            $"{Name(format)}: mean frame {before:F0} B at 500 kbit/s; at 125 kbit/s first {first} B, mean {lower:F0} B; " +
            $"at 1000 kbit/s first {raised} B, mean {higher:F0} B.");
        Assert.False(cut.KeyFrame);
        Assert.False(rise.KeyFrame);
        Assert.True(first < 0.7 * before, $"The first frame after the cut was {first} B against {before:F0} B before it.");
        Assert.True(lower < 0.5 * before);
        Assert.True(raised > 1.3 * lower, $"The first frame after the raise was {raised} B against {lower:F0} B before it.");
        Assert.True(higher > 2 * lower);
    }

    public static async Task ResolutionChange(EncodedVideoFormat format)
    {
        await using VideoPipeline pipeline = VideoPipeline.Create(format);
        int index = 0;
        for (; index < OneSecond; index++)
        {
            pipeline.Send(index);
        }

        foreach ((int width, int height) in new[] { (320, 240), (640, 480) })
        {
            pipeline.Resize(width, height);
            Step step = NextEmitted(pipeline, ref index);
            Assert.True(step.KeyFrame);
            Assert.Equal(width, step.Width);
            Assert.Equal(VideoCodecStatus.Success, step.Decoded);

            // The sink compares the decoded size with the source's.
            Assert.NotNull(step.Psnr);
            Assert.False(NextEmitted(pipeline, ref index).KeyFrame);
        }
    }

    public static void BeyondPeerLimits(EncodedVideoFormat format, VideoEncoderLimits tooSmall, VideoEncoderLimits enough)
    {
        using var pool = new HPD.Video.Primitives.RecyclingVideoFramePool();
        IVideoCodecFactory factory = VideoPipeline.LoadFactory(format, pool, out IDisposable library);
        using (library)
        {
            VideoEncoderConfiguration refused = VideoPipeline.Configuration(format) with { PeerLimits = tooSmall };
            Assert.False(factory.TryCreateEncoder(format, refused, out _, out string? reason));
            Assert.Contains("peer", reason, StringComparison.Ordinal);

            VideoEncoderConfiguration accepted = VideoPipeline.Configuration(format) with { PeerLimits = enough };
            Assert.True(factory.TryCreateEncoder(format, accepted, out IVideoEncoder? encoder, out reason), reason);
            Assert.Equal(VideoCodecStatus.UnsupportedConfiguration, encoder.Configure(refused));
            encoder.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    /// <summary>
    /// Loses one packet of a delta frame, and expects the delta frames after it to need a keyframe until one arrives.
    /// </summary>
    /// <param name="format">The codec.</param>
    /// <param name="losses">
    /// How many losses the decoder may take without noticing. H.264 numbers its reference pictures, so it notices the first. VP8
    /// numbers nothing in its bitstream: libvpx fails only when the stale probabilities make it run out of data, and otherwise
    /// decodes a wrong picture as a success. A receiver finds such a loss from the PictureID and sequence numbers.
    /// </param>
    /// <param name="output">The test's output.</param>
    public static async Task LossInsideAFrame(EncodedVideoFormat format, int losses, ITestOutputHelper output)
    {
        await using VideoPipeline pipeline = VideoPipeline.Create(format);
        int index = 0;
        for (; index < OneSecond; index++)
        {
            pipeline.Send(index);
        }

        int unnoticed = 0;
        while (LoseAPacket(pipeline, ref index) == VideoCodecStatus.Success)
        {
            Assert.True(++unnoticed < losses, $"The decoder took {unnoticed} losses without noticing.");
            pipeline.Encoder.RequestKeyFrame();
            Assert.Equal(VideoCodecStatus.Success, NextEmitted(pipeline, ref index).Decoded);
        }

        for (int i = 0; i < 10; i++)
        {
            Step step = NextEmitted(pipeline, ref index);
            Assert.True(step.Assembled);
            Assert.False(step.KeyFrame);
            Assert.Equal(VideoCodecStatus.NeedsKeyFrame, step.Decoded);
        }

        pipeline.Encoder.RequestKeyFrame();
        Step key = NextEmitted(pipeline, ref index);
        Assert.True(key.KeyFrame);
        Assert.Equal(VideoCodecStatus.Success, key.Decoded);
        double lowest = key.Psnr!.Value;
        for (int i = 0; i < OneSecond; i++)
        {
            Step step = NextEmitted(pipeline, ref index);
            Assert.Equal(VideoCodecStatus.Success, step.Decoded);
            lowest = Math.Min(lowest, step.Psnr!.Value);
        }

        output.WriteLine(
            $"{Name(format)}: {unnoticed} losses unnoticed, then 10 delta frames needed a keyframe; " +
            $"lowest luma PSNR from the recovering keyframe on {lowest:F2} dB.");
        Assert.True(lowest >= 30);
    }

    // Loses a packet of the next delta frame that has several, and returns what the delta frame after it decodes as.
    private static VideoCodecStatus LoseAPacket(VideoPipeline pipeline, ref int index)
    {
        for (int tries = 0; tries < 3 * OneSecond; tries++)
        {
            Step lost = pipeline.Send(index++, losePacket: 0);
            if (lost.Packets > 1)
            {
                Assert.False(lost.KeyFrame);
                Assert.False(lost.Assembled);
                Step next = NextEmitted(pipeline, ref index);
                Assert.True(next.Assembled);
                Assert.False(next.KeyFrame);
                return next.Decoded!.Value;
            }

            if (lost.Emitted)
            {
                // A frame of one packet was lost whole instead; start again from a keyframe.
                pipeline.Encoder.RequestKeyFrame();
                NextEmitted(pipeline, ref index);
            }
        }

        Assert.Fail("No delta frame took two packets.");
        return default;
    }

    public static Step NextEmitted(VideoPipeline pipeline, ref int index)
    {
        for (int tries = 0; tries < OneSecond; tries++)
        {
            Step step = pipeline.Send(index++);
            if (step.Emitted)
            {
                return step;
            }
        }

        Assert.Fail("The encoder emitted nothing for a second.");
        return default;
    }

    private static double MeanSize(VideoPipeline pipeline, ref int index, int frames)
    {
        long bytes = 0;
        for (int i = 0; i < frames; i++)
        {
            bytes += pipeline.Send(index++).Bytes; // A dropped frame counts as nothing sent.
        }

        return (double)bytes / frames;
    }

    public static string Name(EncodedVideoFormat format) =>
        format.H264 is { } h264 ? $"H.264 mode {(int)h264.Mode}" : "VP8";
}

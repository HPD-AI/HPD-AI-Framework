#nullable enable

using HPD.Video.Codecs;
using HPD.Video.Pipeline;
using HPD.Video.Primitives;
using Xunit.Abstractions;

namespace HPD.Video.RoundTrip.Tests;

/// <summary>
/// The round trips of a sending and a receiving <see cref="VideoPipeline"/> over real transports with SRTP, the same for each
/// codec and mode.
/// </summary>
internal static class RoundTripScenarios
{
    private const int Target = 500_000;
    private const int OneSecond = 30;

    private const ushort FirstSequence = 65_500;

    public static async Task Quality(Wire wire, ITestOutputHelper output)
    {
        await using Call call = Call.Start(new Section { Wire = wire });
        // Just below the rollover, so that the call crosses it (RFC 3550 section 5.1).
        call.Sender.SetNextSequenceNumberForTesting(FirstSequence);
        call.Encoding(maxBitrate: Target);
        const int Frames = 10 * OneSecond;
        for (int i = 0; i < Frames; i++)
        {
            call.Frame(i);
        }

        List<EncodedRecord> encoded = call.Codecs.Encoded;
        Assert.InRange(encoded.Count, Frames * 9 / 10, Frames);
        Assert.Equal([encoded[0].Rtp], encoded.Where(static frame => frame.KeyFrame).Select(static frame => frame.Rtp));
        AssertEveryEncodedFrameArrived(call);
        Assert.InRange(call.Sender.LastSequenceNumberForTesting, 0, FirstSequence - 1); // The numbers rolled over on the way.
        Assert.All(call.Delivered, static frame => Assert.Equal((640, 360), (frame.Width, frame.Height)));
        Assert.Equal(0, call.Receiver.Statistics.PictureLossIndicationsSent);

        // The datagrams, SRTP tag included, fit the packet size, so that mode 0 cut its slices to fit.
        Assert.InRange(call.LongestPacket, 1, 1200);

        double[] quality = [.. call.Delivered.Skip(OneSecond).Select(static frame => frame.Psnr)];
        double bitrate = encoded.Sum(static frame => (long)frame.Data.Length) * 8.0 / 10;
        output.WriteLine(
            $"{Name(wire)}: {bitrate / 1000:F1} kbit/s of {Target / 1000}, luma PSNR mean {quality.Average():F2} dB, lowest {quality.Min():F2} dB, " +
            $"{encoded.Count}/{Frames} frames encoded, {call.PacketsSent} packets, longest datagram {call.LongestPacket} B.");
        Assert.True(quality.Min() >= 30, $"The lowest luma PSNR after the first second was {quality.Min():F2} dB.");
        Assert.InRange(bitrate, Target * 0.8, Target * 1.2);
    }

    /// <summary>The application asks the peer, whose picture loss indication the sender serves with its next frame.</summary>
    public static async Task PeersPictureLossIndication(Wire wire)
    {
        await using Call call = Call.Start(new Section { Wire = wire });
        int index = 0;
        for (; index < OneSecond; index++)
        {
            call.Frame(index);
        }

        for (int round = 1; round <= 3; round++)
        {
            // Past the sender's window for an indication that crossed the last keyframe (RFC 4585): 500 ms, or the round trip
            // where that is longer (group video design section 8).
            for (int i = 0; i < 18; i++)
            {
                call.Frame(index++);
            }

            call.Receiving.RequestKeyFrame();
            call.Pump();
            call.Frame(index++);
            Assert.True(call.Codecs.Encoded[^1].KeyFrame);
            Assert.Equal(call.Codecs.Encoded[^1].Rtp, call.Delivered[^1].Rtp);
            call.Frame(index++);
            Assert.False(call.Codecs.Encoded[^1].KeyFrame);
            Assert.Equal(round, call.Receiver.Statistics.PictureLossIndicationsSent);
            Assert.Equal(round, call.Sender.GetStatistics(0).KeyFrameRequestsServed);
        }

        AssertEveryEncodedFrameArrived(call);
    }

    public static async Task RateChange(Wire wire, ITestOutputHelper output)
    {
        // What one frame takes depends on its content too, so the first frame after a change is held against the same frame of a
        // run without that change. The means are over a second.
        (_, int[] kept, _) = await AtRates(wire, Target, Target);
        (int[] before, int[] cut, int[] low) = await AtRates(wire, Target / 4, Target / 4);
        (_, _, int[] raised) = await AtRates(wire, Target / 4, Target * 2);

        output.WriteLine(
            $"{Name(wire)}: mean frame {before.Average():F0} B at 500 kbit/s; at 125 kbit/s first {cut[0]} B ({kept[0]} B without the cut), " +
            $"mean {cut.Average():F0} B; at 1000 kbit/s first {raised[0]} B ({low[0]} B without the raise), mean {raised.Average():F0} B.");
        Assert.True(cut[0] < 0.7 * kept[0], $"The first frame after the cut was {cut[0]} B, and {kept[0]} B without it.");
        Assert.True(cut.Average() < 0.5 * before.Average());
        Assert.True(raised[0] > 1.3 * low[0], $"The first frame after the raise was {raised[0]} B, and {low[0]} B without it.");
        Assert.True(raised.Average() > 2 * cut.Average());
    }

    public static async Task SourceSizeChange(Wire wire)
    {
        await using Call call = Call.Start(new Section { Wire = wire });
        int index = 0;
        for (; index < OneSecond; index++)
        {
            call.Frame(index);
        }

        foreach ((int width, int height) in new[] { (320, 240), (640, 480) })
        {
            call.SourceSize(width, height);
            call.Frame(index++);
            EncodedRecord changed = call.Codecs.Encoded[^1];
            Assert.True(changed.KeyFrame);
            Assert.Equal((width, height), (changed.Width, changed.Height));
            Delivered delivered = call.Delivered[^1];
            Assert.Equal(changed.Rtp, delivered.Rtp);
            Assert.Equal((width, height), (delivered.Width, delivered.Height));
            Assert.True(delivered.Psnr >= 30, $"{delivered.Psnr:F2} dB at {width}x{height}.");
            call.Frame(index++);
            Assert.False(call.Codecs.Encoded[^1].KeyFrame);
        }

        AssertEveryEncodedFrameArrived(call);
    }

    public static async Task ScaleResolutionDownBy(Wire wire)
    {
        await using Call call = Call.Start(new Section { Wire = wire });
        call.Encoding(scaleDownBy: 2);
        int index = 0;
        for (; index < OneSecond; index++)
        {
            call.Frame(index);
        }

        Assert.All(call.Delivered, static frame => Assert.Equal((320, 180), (frame.Width, frame.Height)));
        AssertIsScaled(call, call.Codecs.Encoded[^1], index - 1);

        // And in the middle of the stream, each way, with a keyframe.
        foreach ((double? scale, int width, int height) in new (double?, int, int)[] { (null, 640, 360), (2, 320, 180) })
        {
            call.Encoding(scaleDownBy: scale);
            call.Frame(index++);
            Assert.True(call.Codecs.Encoded[^1].KeyFrame);
            Assert.Equal((width, height), (call.Delivered[^1].Width, call.Delivered[^1].Height));
        }

        Assert.All(call.Delivered, static frame => Assert.True(frame.Psnr >= 30, $"{frame.Psnr:F2} dB."));
        AssertEveryEncodedFrameArrived(call);
    }

    /// <summary>With the extension the rotation travels beside the pixels; without it the pixels are turned (RFC 7742 section 4).</summary>
    public static async Task Rotation(Wire wire, bool extension)
    {
        await using Call call = Call.Start(new Section { Wire = wire, Orientation = extension });
        call.Rotation = VideoRotation.Clockwise90;
        int index = 0;
        for (; index < OneSecond; index++)
        {
            call.Frame(index);
        }

        (int width, int height) = extension ? (640, 360) : (360, 640);
        VideoRotation told = extension ? VideoRotation.Clockwise90 : VideoRotation.None;
        Assert.All(call.Delivered, frame => Assert.Equal((width, height, told), (frame.Width, frame.Height, frame.Rotation)));
        AssertGivenPixels(call, index - 1, extension ? VideoRotation.None : VideoRotation.Clockwise90);

        // Upright again: with the extension only the value changes, without it the size does.
        call.Rotation = VideoRotation.None;
        call.Frame(index++);
        Assert.Equal(!extension, call.Codecs.Encoded[^1].KeyFrame);
        Assert.Equal((640, 360, VideoRotation.None), (call.Delivered[^1].Width, call.Delivered[^1].Height, call.Delivered[^1].Rotation));
        AssertGivenPixels(call, index - 1, VideoRotation.None);

        Assert.All(call.Delivered, static frame => Assert.True(frame.Psnr >= 30, $"{frame.Psnr:F2} dB."));
        AssertEveryEncodedFrameArrived(call);
    }

    /// <summary>A lost packet is repaired by NACK and RTX (RFC 4588): every frame arrives, in order, and no keyframe is asked for.</summary>
    public static async Task LossRepaired(Wire wire, ITestOutputHelper output)
    {
        await using Call call = Call.Start(new Section { Wire = wire });
        int index = 0;
        for (; index < OneSecond; index++)
        {
            call.Frame(index);
        }

        LoseOneMediaPacket(call);
        for (; index < 3 * OneSecond; index++)
        {
            call.Frame(index);
        }

        call.Run(500);
        output.WriteLine($"{Name(wire)}: {call.Lost} packet lost, {call.RepairsSent} repairs sent.");
        Assert.Equal(1, call.Lost);
        Assert.True(call.RepairsSent >= 1);
        Assert.Equal(0, call.Receiver.Statistics.PictureLossIndicationsSent);
        Assert.Single(call.Codecs.Encoded, static frame => frame.KeyFrame);
        AssertEveryEncodedFrameArrived(call);
        Assert.All(call.Delivered, static frame => Assert.True(frame.Psnr >= 30, $"{frame.Psnr:F2} dB."));
    }

    /// <summary>Random loss of media and repairs: nearly everything arrives, and never a wrong picture.</summary>
    public static async Task RandomLoss(Wire wire, ITestOutputHelper output)
    {
        await using Call call = Call.Start(new Section { Wire = wire });
        var random = new Random(7);
        call.Lose = _ => random.NextDouble() < 0.05;
        int index = 0;
        for (; index < 10 * OneSecond; index++)
        {
            call.Frame(index);
        }

        call.Lose = null;
        for (; index < 11 * OneSecond; index++)
        {
            call.Frame(index);
        }

        double lowest = call.Delivered.Min(static frame => frame.Psnr);
        output.WriteLine(
            $"{Name(wire)}: {call.Lost} of {call.PacketsSent} packets lost, {call.Delivered.Count} of {call.Codecs.Encoded.Count} frames delivered, " +
            $"{call.Receiver.Statistics.PictureLossIndicationsSent} PLIs, lowest luma PSNR {lowest:F2} dB.");
        Assert.True(call.Lost >= 10);
        Assert.InRange(call.Delivered.Count, call.Codecs.Encoded.Count * 95 / 100, call.Codecs.Encoded.Count);
        Assert.True(lowest >= 30);
        Assert.Equal(call.Codecs.Encoded[^1].Rtp, call.Delivered[^1].Rtp);
    }

    /// <summary>
    /// A loss that nothing repairs, without NACK or with every repair lost as well: nothing after it reaches the decoder, the
    /// pipeline asks, and the keyframe brings the picture back.
    /// </summary>
    public static async Task LossUnrepaired(Wire wire, bool nack, ITestOutputHelper output)
    {
        await using Call call = Call.Start(new Section { Wire = wire, Nack = nack, Rtx = nack });
        int index = 0;
        for (; index < OneSecond; index++)
        {
            call.Frame(index);
        }

        // The packet, and whatever repair of it is sent.
        ushort lost = 0;
        bool armed = true;
        call.Lose = packet =>
        {
            if (armed && packet.PayloadType == call.Section.PayloadType)
            {
                armed = false;
                lost = packet.Sequence;
                return true;
            }

            return packet.PayloadType == call.Section.RtxPayloadType;
        };
        for (; index < 3 * OneSecond; index++)
        {
            call.Frame(index);
        }

        List<EncodedRecord> encoded = call.Codecs.Encoded;
        int gap = OneSecond;
        int recovered = encoded.FindIndex(gap + 1, static frame => frame.KeyFrame);
        Assert.True(recovered > gap, "No keyframe followed the loss.");

        // From the lost frame to the recovering keyframe the decoder is given nothing.
        HashSet<uint> broken = [.. encoded.Skip(gap).Take(recovered - gap).Select(static frame => frame.Rtp)];
        Assert.DoesNotContain(call.Codecs.Decodes, frame => broken.Contains(frame.Rtp));
        Assert.All(call.Codecs.Decodes, static frame => Assert.Equal(VideoCodecStatus.Success, frame.Status));
        Assert.DoesNotContain(call.Delivered, frame => broken.Contains(frame.Rtp));
        Assert.Equal(
            encoded.Skip(recovered).Select(static frame => frame.Rtp),
            call.Delivered.Select(static frame => frame.Rtp).SkipWhile(rtp => rtp != encoded[recovered].Rtp));
        Delivered first = call.Delivered.Single(frame => frame.Rtp == encoded[recovered].Rtp);
        Assert.True(first.Discontinuity);
        Assert.All(call.Delivered, static frame => Assert.True(frame.Psnr >= 30, $"{frame.Psnr:F2} dB."));
        Assert.InRange(call.Receiver.Statistics.PictureLossIndicationsSent, 1, 3);
        if (nack)
        {
            Assert.True(call.RepairsSent >= 1, $"Packet {lost} was never resent.");
        }

        output.WriteLine(
            $"{Name(wire)} {(nack ? "with every repair lost" : "without NACK")}: recovered {recovered - gap} frames after the lost one, " +
            $"{call.Receiver.Statistics.PictureLossIndicationsSent} PLI.");
        Assert.InRange(recovered - gap, 1, OneSecond);
    }

    /// <summary>The first keyframe is lost whole: no delta frame reaches the decoder before the keyframe that is asked for.</summary>
    public static async Task FirstKeyFrameLost(Wire wire)
    {
        await using Call call = Call.Start(new Section { Wire = wire, Nack = false, Rtx = false });
        call.Lose = packet => packet.Timestamp == call.Codecs.Encoded[0].Rtp;
        int index = 0;
        for (; index < 2 * OneSecond; index++)
        {
            call.Frame(index);
        }

        Assert.True(call.Lost >= 1);
        Assert.NotEmpty(call.Codecs.Decodes);
        Assert.True(call.Codecs.Decodes[0].KeyFrame, "A delta frame was decoded before any keyframe.");
        Assert.All(call.Codecs.Decodes, static frame => Assert.Equal(VideoCodecStatus.Success, frame.Status));
        Assert.True(call.Receiver.Statistics.PictureLossIndicationsSent >= 1);
        Assert.Equal(call.Codecs.Encoded[^1].Rtp, call.Delivered[^1].Rtp);
        Assert.All(call.Delivered, static frame => Assert.True(frame.Psnr >= 30, $"{frame.Psnr:F2} dB."));
    }

    /// <summary>The sender keeps to what the receiving side declared (RFC 7741 section 6.1, RFC 6184 section 8.1).</summary>
    public static async Task PeersLimits(Wire wire, ITestOutputHelper output)
    {
        (string fmtp, int macroblocks) = wire == Wire.Vp8 ? ("max-fs=300;max-fr=30", 300) : ("profile-level-id=42e00d", 396);
        await using Call call = Call.Start(new Section { Wire = wire, ReceiverFmtp = fmtp });
        for (int i = 0; i < OneSecond; i++)
        {
            call.Frame(i);
        }

        Delivered last = call.Delivered[^1];
        output.WriteLine($"{Name(wire)}: {last.Width}x{last.Height} under a limit of {macroblocks} macroblocks.");
        Assert.All(call.Delivered, frame =>
        {
            Assert.InRange((frame.Width + 15) / 16 * ((frame.Height + 15) / 16), macroblocks / 2, macroblocks);
            Assert.True(frame.Psnr >= 30, $"{frame.Psnr:F2} dB.");
        });
        AssertEveryEncodedFrameArrived(call);
    }

    /// <summary>A renegotiation from VP8 to H.264, taken with <see cref="VideoPipeline.Update"/> in the middle of the stream.</summary>
    public static async Task Vp8ToH264(Wire h264)
    {
        Call call = Call.Start(new Section { Wire = Wire.Vp8 }, also: h264);
        await using (call)
        {
            int index = 0;
            for (; index < OneSecond; index++)
            {
                call.Frame(index);
            }

            int vp8 = call.Codecs.Encoded.Count;
            call.Renegotiate(new Section { Wire = h264 });
            for (; index < 2 * OneSecond; index++)
            {
                call.Frame(index);
            }

            List<EncodedRecord> encoded = call.Codecs.Encoded;
            Assert.All(encoded.Take(vp8), static frame => Assert.Equal(VideoEncoding.Vp8, frame.Encoding));
            Assert.All(encoded.Skip(vp8), static frame => Assert.Equal(VideoEncoding.H264, frame.Encoding));
            Assert.InRange(encoded.Count - vp8, OneSecond - 2, OneSecond);
            Assert.True(encoded[vp8].KeyFrame);
            AssertEveryEncodedFrameArrived(call);
            Delivered first = call.Delivered[vp8];
            Assert.Equal((VideoEncoding.H264, true), (first.Encoding, first.Discontinuity));
            Assert.Single(call.Delivered, static frame => frame.Discontinuity);
            Assert.All(call.Delivered, static frame => Assert.True(frame.Psnr >= 30, $"{frame.Psnr:F2} dB."));
            Assert.Equal((2, 2), (call.Codecs.EncodersCreated, call.Codecs.DecodersCreated));
            Assert.Equal((1, 1), (call.Codecs.EncodersDisposed, call.Codecs.DecodersDisposed));
        }

        Assert.Equal((2, 2), (call.Codecs.EncodersDisposed, call.Codecs.DecodersDisposed));
    }

    /// <summary>A codec refuses a configuration beyond the limits it is given, and takes one within them.</summary>
    public static async Task CodecRefusesBeyondPeerLimits(EncodedVideoFormat format, VideoEncoderLimits tooSmall, VideoEncoderLimits enough)
    {
        using var codecs = new RealCodecs(format.Encoding == VideoEncoding.Vp8, format.Encoding == VideoEncoding.H264);
        var configuration = new VideoEncoderConfiguration
        {
            Format = format,
            Width = 640,
            Height = 360,
            MaxFrameRate = 30,
            MaxEncodedUnitSize = format.H264 is { Mode: H264PacketizationMode.SingleNal } ? 1172 : null,
        };
        Assert.False(codecs.TryCreateEncoder(format, configuration with { PeerLimits = tooSmall }, out _, out string? reason));
        Assert.Contains("peer", reason, StringComparison.Ordinal);
        Assert.True(codecs.TryCreateEncoder(format, configuration with { PeerLimits = enough }, out IVideoEncoder? encoder, out reason), reason);
        Assert.Equal(VideoCodecStatus.UnsupportedConfiguration, encoder.Configure(configuration with { PeerLimits = tooSmall }));
        await encoder.DisposeAsync();
    }

    public static string Name(Wire wire) => wire == Wire.Vp8 ? "VP8" : wire == Wire.H264Mode0 ? "H.264 mode 0" : "H.264 mode 1";

    /// <summary>
    /// Every frame the encoder made was decoded and delivered, once and in order, and the decoder was given what the encoder
    /// made: the same bytes for VP8, the same NAL units for H.264 (RFC 6184 section 5 carries the units, not the start codes).
    /// </summary>
    private static void AssertEveryEncodedFrameArrived(Call call)
    {
        List<EncodedRecord> encoded = call.Codecs.Encoded;
        Assert.Equal(encoded.Select(static frame => frame.Rtp), call.Delivered.Select(static frame => frame.Rtp));
        Assert.Equal(encoded.Count, call.Codecs.Decodes.Count);
        for (int i = 0; i < encoded.Count; i++)
        {
            (EncodedRecord made, DecodedRecord given) = (encoded[i], call.Codecs.Decodes[i]);
            Assert.Equal(VideoCodecStatus.Success, given.Status);
            Assert.Equal((made.Rtp, made.KeyFrame), (given.Rtp, given.KeyFrame));
            if (made.Encoding == VideoEncoding.Vp8)
            {
                Assert.True(made.Data.AsSpan().SequenceEqual(given.Data), $"Frame {i} changed on the way.");
            }
            else
            {
                Assert.Equal(Units(made.Data), Units(given.Data));
            }
        }
    }

    // The NAL units of an Annex B stream, each without its start code.
    private static string[] Units(byte[] data)
    {
        var units = new List<string>();
        int start = -1;
        for (int i = 0; i + 2 < data.Length; i++)
        {
            if (data[i] != 0 || data[i + 1] != 0 || data[i + 2] != 1)
            {
                continue;
            }

            if (start >= 0)
            {
                units.Add(Convert.ToHexString(data.AsSpan(start, i - start)).TrimEnd('0'));
            }

            start = i + 3;
            i += 2;
        }

        Assert.True(start >= 0, "No start code.");
        units.Add(Convert.ToHexString(data.AsSpan(start)).TrimEnd('0'));
        return [.. units];
    }

    // The mean size of the frames encoded over a stretch, where a dropped frame counts as nothing, and the size of the first.
    // Two seconds to settle, then the frame sizes of one second at Target and of one at each of the other two rates.
    private static async Task<(int[] Before, int[] Second, int[] Third)> AtRates(Wire wire, int second, int third)
    {
        // Neither size nor frame rate gives way: what is measured is the encoder.
        await using Call call = Call.Start(new Section { Wire = wire }, degradation: VideoDegradationPreference.MaintainBoth);
        int index = 0;
        Sizes(Target, 2 * OneSecond);
        int[] before = Sizes(Target, OneSecond);
        int[] after = Sizes(second, OneSecond);
        int[] last = Sizes(third, OneSecond);
        Assert.Single(call.Codecs.Encoded, static frame => frame.KeyFrame);
        AssertEveryEncodedFrameArrived(call);
        return (before, after, last);

        int[] Sizes(int rate, int frames)
        {
            call.Encoding(maxBitrate: rate);
            int from = call.Codecs.Encoded.Count;
            for (int i = 0; i < frames; i++)
            {
                call.Frame(index++);
            }

            Assert.True(call.Codecs.Encoded.Count > from, "Nothing was encoded.");
            return [.. call.Codecs.Encoded.Skip(from).Select(static frame => frame.Data.Length)];
        }
    }

    private static void LoseOneMediaPacket(Call call)
    {
        bool armed = true;
        call.Lose = packet =>
        {
            bool lose = armed && packet.PayloadType == call.Section.PayloadType;
            armed &= !lose;
            return lose;
        };
    }

    private static void AssertIsScaled(Call call, EncodedRecord made, int index)
    {
        var format = new VideoFrameFormat { PixelFormat = VideoPixelFormat.I420, Width = made.InputWidth, Height = made.InputHeight };
        VideoFrame scaled = VideoFrame.CreateContiguous(format, new byte[format.ByteLength]);
        VideoFrameTransform.Scale(new VideoFrameView(call.Picture(index)), scaled);
        Assert.True(scaled.Y.Data.Span[..made.InputLuma.Length].SequenceEqual(made.InputLuma), "The encoder was not given the scaled source.");
    }

    private static void AssertGivenPixels(Call call, int index, VideoRotation turned)
    {
        EncodedRecord made = call.Codecs.Encoded[^1];
        var format = new VideoFrameFormat { PixelFormat = VideoPixelFormat.I420, Width = made.InputWidth, Height = made.InputHeight };
        VideoFrame expected = VideoFrame.CreateContiguous(format, new byte[format.ByteLength]);
        VideoFrame source = call.Picture(index);
        if (turned == VideoRotation.None)
        {
            VideoFrameTransform.Scale(new VideoFrameView(source), expected);
        }
        else
        {
            VideoFrameTransform.Rotate(new VideoFrameView(source), turned, expected);
        }

        Assert.True(expected.Y.Data.Span[..made.InputLuma.Length].SequenceEqual(made.InputLuma), "The encoder was not given the expected pixels.");
    }
}

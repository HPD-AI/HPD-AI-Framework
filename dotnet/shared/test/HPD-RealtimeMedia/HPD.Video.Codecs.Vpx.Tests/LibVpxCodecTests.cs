#nullable enable

using HPD.Video.Primitives;

namespace HPD.Video.Codecs.Vpx.Tests;

public sealed class LibVpxCodecTests
{
    [LibVpxFact]
    public async Task APattern_RoundTrips_AtTheTargetRate()
    {
        using LibVpxProviderFactory providers = Load();
        Assert.StartsWith("libvpx v1.17", providers.Implementation, StringComparison.Ordinal);
        await using Vp8Encoder encoder = Encoder(providers, Video.Configuration(), 500_000);
        await using IVideoDecoder decoder = Decoder(providers);
        var encoded = new EncodedSink();
        using var decoded = new OwnedSink();
        VideoFrame frame = Video.Frame(640, 360);

        for (int i = 0; i < 90; i++)
        {
            Video.Draw(frame, i);
            Assert.Equal(VideoCodecStatus.Success, encoder.Encode(frame, encoded));
            Assert.Equal(VideoCodecStatus.Success, decoder.Decode(encoded.Last, decoded));
            Assert.Equal(i == 0, encoded.Last.IsKeyFrame);
            if (i >= 30)
            {
                Assert.True(Psnr(frame, decoded.Last) >= 30, $"frame {i}: {Psnr(frame, decoded.Last)} dB");
            }
        }

        Assert.Equal((90, 0), (decoded.Count, encoded.Drops));
    }

    [LibVpxTheory]
    [InlineData(VideoScalabilityMode.L1T2)]
    [InlineData(VideoScalabilityMode.L1T3)]
    public async Task UpperTemporalLayers_MayBeLeftOut_AndWhatStaysDecodesToTheSamePictures(VideoScalabilityMode mode)
    {
        using LibVpxProviderFactory providers = Load();
        await using Vp8Encoder encoder = Encoder(providers, Video.Configuration() with { ScalabilityMode = mode }, 600_000);
        var encoded = new EncodedSink();
        VideoFrame frame = Video.Frame(640, 360);
        var frames = new List<(VideoLayerIds Layers, EncodedVideoFrame Frame)>();
        var bytes = new long[3];
        for (int i = 0; i < 180; i++)
        {
            Video.Draw(frame, i, noise: 6);
            if (i == 90)
            {
                encoder.RequestKeyFrame();
            }

            int before = encoded.Count;
            Assert.Equal(VideoCodecStatus.Success, encoder.Encode(frame, encoded));
            if (encoded.Count > before)
            {
                frames.Add((encoded.Last.Layers, Copy(encoded.Last, encoded.Last.Data.ToArray())));
                bytes[encoded.Last.Layers.TemporalId] += encoded.Last.Data.Length;
            }
        }

        int top = mode == VideoScalabilityMode.L1T2 ? 1 : 2;
        Assert.Equal(top, frames.Max(static one => one.Layers.TemporalId));

        // What a receiver of every layer sees, by frame.
        Dictionary<int, byte[]> all = await PicturesAsync(static _ => true);
        Assert.Equal(frames.Count, all.Count);
        for (int kept = 0; kept < top; kept++)
        {
            Dictionary<int, byte[]> some = await PicturesAsync(one => frames[one].Layers.TemporalId <= kept);
            Assert.All(some, one => Assert.True(one.Value.AsSpan().SequenceEqual(all[one.Key]), $"picture {one.Key} differs with layers up to {kept}"));
        }

        // Down to the base in the middle, and up again at a frame that says it may be gone up at.
        bool up = true;
        Dictionary<int, byte[]> switched = await PicturesAsync(one =>
        {
            byte layer = frames[one].Layers.TemporalId;
            up = one is < 30 or > 50 && (up || one < 30 || (layer == top && frames[one].Layers.LayerSync));
            return layer == 0 || up;
        });
        Assert.All(switched, one => Assert.True(one.Value.AsSpan().SequenceEqual(all[one.Key]), $"picture {one.Key} differs after going up again"));

        // The base has the most for each of its frames.
        Assert.True(bytes[0] / (double)bytes.Sum() > 0.35, $"the layers have {string.Join(", ", bytes)} bytes");

        async Task<Dictionary<int, byte[]>> PicturesAsync(Func<int, bool> keep)
        {
            await using IVideoDecoder decoder = Decoder(providers);
            using var decoded = new OwnedSink();
            var pictures = new Dictionary<int, byte[]>();
            for (int i = 0; i < frames.Count; i++)
            {
                if (keep(i))
                {
                    Assert.Equal(VideoCodecStatus.Success, decoder.Decode(frames[i].Frame, decoded));
                    pictures.Add(i, Luma(decoded.Last));
                }
            }

            return pictures;
        }
    }

    [LibVpxFact]
    public async Task AKeyFrame_ComesOnRequest()
    {
        using LibVpxProviderFactory providers = Load();
        await using Vp8Encoder encoder = Encoder(providers, Video.Configuration(), 500_000);
        var encoded = new EncodedSink();
        VideoFrame frame = Video.Frame(640, 360);

        for (int i = 0; i < 12; i++)
        {
            Video.Draw(frame, i);
            if (i == 6)
            {
                encoder.RequestKeyFrame();
            }

            encoder.Encode(frame, encoded);
            Assert.Equal(i is 0 or 6, encoded.Last.IsKeyFrame);
        }
    }

    [LibVpxFact]
    public async Task AKeyFrameInterval_MakesPeriodicKeyFrames()
    {
        using LibVpxProviderFactory providers = Load();
        await using Vp8Encoder encoder = Encoder(providers, Video.Configuration() with { KeyFrameInterval = 10 }, 500_000);
        var encoded = new EncodedSink();
        VideoFrame frame = Video.Frame(640, 360);
        int keys = 0;

        for (int i = 0; i < 40; i++)
        {
            Video.Draw(frame, i);
            encoder.Encode(frame, encoded);
            keys += encoded.Last.IsKeyFrame ? 1 : 0;
        }

        Assert.InRange(keys, 3, 5);
    }

    [LibVpxFact]
    public async Task ARateChange_ChangesTheOutputRate()
    {
        using LibVpxProviderFactory providers = Load();
        await using Vp8Encoder encoder = Encoder(providers, Video.Configuration(), 1_500_000);
        var encoded = new EncodedSink();
        VideoFrame frame = Video.Frame(640, 360);

        long high = EncodedBytes(encoder, encoded, frame, 0, 60);
        encoder.SetRates(new VideoEncoderRates(300_000, 30));
        EncodedBytes(encoder, encoded, frame, 60, 30);
        long low = EncodedBytes(encoder, encoded, frame, 90, 60);

        // Two seconds each.
        Assert.InRange(high * 4, 900_000, 1_900_000);
        Assert.InRange(low * 4, 150_000, 450_000);

        // A lower frame rate is applied too.
        encoder.SetRates(new VideoEncoderRates(300_000, 10));
        Assert.Equal(VideoCodecStatus.Success, encoder.Encode(frame, encoded));
    }

    [LibVpxFact]
    public async Task ARateFarBelowTheContent_DropsFrames_AndSaysSo()
    {
        using LibVpxProviderFactory providers = Load();
        await using Vp8Encoder encoder = Encoder(providers, Video.Configuration(), 30_000);
        var encoded = new EncodedSink();
        VideoFrame frame = Video.Frame(640, 360, timestamp: 1234);

        EncodedBytes(encoder, encoded, frame, 0, 90);

        Assert.True(encoded.Drops > 0);
        Assert.Equal(1234u, encoded.LastDropped);
        Assert.Equal(90, encoded.Drops + encoded.Count);
    }

    [LibVpxFact]
    public async Task ANewSize_ReinitialisesWithAKeyFrame_AndTheDecoderFollows()
    {
        using LibVpxProviderFactory providers = Load();
        await using Vp8Encoder encoder = Encoder(providers, Video.Configuration(320, 180), 300_000);
        await using IVideoDecoder decoder = Decoder(providers);
        var encoded = new EncodedSink();
        var decoded = new BorrowingSink();

        foreach ((int width, int height) in new[] { (320, 180), (640, 360), (321, 181), (176, 144), (1, 1) })
        {
            Assert.Equal(VideoCodecStatus.Success, encoder.Configure(Video.Configuration(width, height)));
            VideoFrame frame = Video.Frame(width, height);
            for (int i = 0; i < 3; i++)
            {
                Video.Draw(frame, i);
                Assert.Equal(VideoCodecStatus.Success, encoder.Encode(frame, encoded));
                Assert.Equal(i == 0, encoded.Last.IsKeyFrame);
                Assert.Equal(VideoCodecStatus.Success, decoder.Decode(encoded.Last, decoded));
                Assert.Equal((width, height), (decoded.Format.Width, decoded.Format.Height));
            }
        }
    }

    // Detail and Text select the screen tunings; with Text every encoder control is sent with its non-default value.
    [LibVpxFact]
    public async Task Nv12_PaddedStrides_AndScreenContent_RoundTrip()
    {
        using LibVpxProviderFactory providers = Load();
        foreach ((VideoPixelFormat pixels, VideoContentHint hint) in new[]
        {
            (VideoPixelFormat.Nv12, VideoContentHint.Motion),
            (VideoPixelFormat.I420, VideoContentHint.Detail),
            (VideoPixelFormat.Nv12, VideoContentHint.Text),
        })
        {
            await using Vp8Encoder encoder = Encoder(providers, Video.Configuration(321, 181) with { ContentHint = hint }, 800_000);
            await using IVideoDecoder decoder = Decoder(providers);
            var encoded = new EncodedSink();
            using var decoded = new OwnedSink();
            VideoFrame frame = Video.Frame(321, 181, pixels);
            for (int i = 0; i < 10; i++)
            {
                Video.Draw(frame, i);
                Assert.Equal(VideoCodecStatus.Success, encoder.Encode(frame, encoded));
                Assert.Equal(VideoCodecStatus.Success, decoder.Decode(encoded.Last, decoded));
            }

            Assert.True(Psnr(frame, decoded.Last) >= 30);
            AssertChroma(decoded.Last);
        }
    }

    [LibVpxFact]
    public async Task AVPlaneWithItsOwnStride_IsEncodedCorrectly()
    {
        using LibVpxProviderFactory providers = Load();
        await using Vp8Encoder encoder = Encoder(providers, Video.Configuration(320, 180), 500_000);
        await using IVideoDecoder decoder = Decoder(providers);
        var encoded = new EncodedSink();
        using var decoded = new OwnedSink();
        VideoFrame tight = Video.Frame(320, 180);
        var frame = new VideoFrame
        {
            Format = tight.Format,
            Y = tight.Y,
            U = tight.U,
            V = new VideoPlane { Data = new byte[200 * 90], Stride = 200 },
        };
        Video.Draw(frame, 0);

        Assert.Equal(VideoCodecStatus.Success, encoder.Encode(frame, encoded));
        Assert.Equal(VideoCodecStatus.Success, decoder.Decode(encoded.Last, decoded));

        AssertChroma(decoded.Last);
    }

    [LibVpxFact]
    public async Task ADeltaBeforeAKeyFrame_AndACorruptedFrame_NeedAKeyFrameUntilOneDecodes()
    {
        using LibVpxProviderFactory providers = Load();
        await using Vp8Encoder encoder = Encoder(providers, Video.Configuration(), 500_000);
        await using IVideoDecoder decoder = Decoder(providers);
        var encoded = new EncodedSink();
        var decoded = new BorrowingSink();
        VideoFrame frame = Video.Frame(640, 360);
        int index = 0;

        EncodedVideoFrame Next()
        {
            Video.Draw(frame, index++);
            encoder.Encode(frame, encoded);
            return encoded.Last;
        }

        EncodedVideoFrame key = Next();
        byte[] keyBytes = key.Data.ToArray();
        Assert.Equal(VideoCodecStatus.NeedsKeyFrame, decoder.Decode(Next(), decoded));
        Assert.Equal(VideoCodecStatus.Success, decoder.Decode(Copy(key, keyBytes), decoded));

        EncodedVideoFrame delta = Next();
        Assert.Equal(VideoCodecStatus.NeedsKeyFrame, decoder.Decode(Copy(delta, delta.Data.Span[..5].ToArray()), decoded));
        Assert.Equal(VideoCodecStatus.NeedsKeyFrame, decoder.Decode(Next(), decoded));
        Assert.Equal(VideoCodecStatus.NeedsKeyFrame, decoder.Decode(Next(), decoded));

        encoder.RequestKeyFrame();
        Assert.Equal(VideoCodecStatus.Success, decoder.Decode(Next(), decoded));
        Assert.Equal(VideoCodecStatus.Success, decoder.Decode(Next(), decoded));

        // A keyframe that is only a frame tag fails too, and the decoder recovers from it.
        Assert.Equal(VideoCodecStatus.NeedsKeyFrame, decoder.Decode(Copy(key, keyBytes[..3]), decoded));
        Assert.Equal(VideoCodecStatus.NeedsKeyFrame, decoder.Decode(Next(), decoded));
        Assert.Equal(VideoCodecStatus.Success, decoder.Decode(Copy(key, keyBytes), decoded));
    }

    // A 4K stream against a limit set below it, then within the default: libvpx's own header is what the decoder read.
    [LibVpxFact]
    public async Task AFourKKeyFrame_IsRefusedByASmallerLimit_AndDecodedByTheDefault()
    {
        using LibVpxProviderFactory providers = Load();
        await using Vp8Encoder encoder = Encoder(providers, Video.Configuration(3840, 2160), 4_000_000);
        var encoded = new EncodedSink();
        var decoded = new BorrowingSink();
        VideoFrame frame = Video.Frame(3840, 2160);
        Video.Draw(frame, 0);
        Assert.Equal(VideoCodecStatus.Success, encoder.Encode(frame, encoded));

        var limited = new VpxCodecFactory(providers, new VpxCodecOptions { MaxDecodeWidth = 1280, MaxDecodeHeight = 720, MaxDecodePixels = 1280 * 720 });
        Assert.True(limited.TryCreateDecoder(Video.Vp8, out IVideoDecoder? small, out _));
        await using (small)
        {
            Assert.Equal(VideoCodecStatus.UnsupportedFormat, small.Decode(encoded.Last, decoded));
            Assert.Equal(0, decoded.Count);
        }

        await using IVideoDecoder decoder = Decoder(providers);
        Assert.Equal(VideoCodecStatus.Success, decoder.Decode(encoded.Last, decoded));
        Assert.Equal((3840, 2160), (decoded.Format.Width, decoded.Format.Height));
    }

    [LibVpxFact]
    public async Task SteadyState_AllocatesNoManagedMemoryPerFrame()
    {
        using LibVpxProviderFactory providers = Load();
        var pool = new RecyclingVideoFramePool();
        pool.Reserve(new VideoFrameFormat { PixelFormat = VideoPixelFormat.I420, Width = 640, Height = 360 }, 2);
        var options = new VpxCodecOptions { FramePool = pool };
        await using Vp8Encoder encoder = Encoder(providers, Video.Configuration(), 500_000);
        Assert.True(new VpxCodecFactory(providers, options).TryCreateDecoder(Video.Vp8, out IVideoDecoder? decoder, out _));
        await using IVideoDecoder owned = decoder;
        var encoded = new EncodedSink();
        using var decoded = new OwnedSink();
        VideoFrame[] frames = Enumerable.Range(0, 30).Select(i =>
        {
            VideoFrame frame = Video.Frame(640, 360);
            Video.Draw(frame, i);
            return frame;
        }).ToArray();

        // Counted rather than asserted frame by frame: an assertion allocates.
        int Run(int count)
        {
            int failures = 0;
            for (int i = 0; i < count; i++)
            {
                if (encoder.Encode(frames[i % frames.Length], encoded) != VideoCodecStatus.Success ||
                    owned.Decode(encoded.Last, decoded) != VideoCodecStatus.Success)
                {
                    failures++;
                }
            }

            return failures;
        }

        Assert.Equal(0, Run(120));
        long before = GC.GetAllocatedBytesForCurrentThread();
        int failed = Run(120);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal((0, 0L), (failed, allocated));
    }

    private static byte[] Luma(in VideoFrame frame)
    {
        var view = new VideoFrameView(frame);
        byte[] luma = new byte[frame.Format.Width * frame.Format.Height];
        for (int y = 0; y < frame.Format.Height; y++)
        {
            view.Y.Slice(y * view.StrideY, frame.Format.Width).CopyTo(luma.AsSpan(y * frame.Format.Width));
        }

        return luma;
    }

    private static LibVpxProviderFactory Load()
    {
        var options = new LibVpxOptions { LibraryPath = LibVpxFactAttribute.LibraryPath };
        Assert.True(LibVpxProviderFactory.TryCreate(options, out LibVpxProviderFactory? factory, out string? error), error);
        return factory;
    }

    private static Vp8Encoder Encoder(IVp8ProviderFactory providers, VideoEncoderConfiguration configuration, long bitrate)
    {
        var encoder = new Vp8Encoder(providers);
        encoder.SetRates(new VideoEncoderRates(bitrate, configuration.MaxFrameRate));
        Assert.Equal(VideoCodecStatus.Success, encoder.Configure(configuration, out string? reason));
        Assert.Null(reason);
        return encoder;
    }

    private static IVideoDecoder Decoder(IVp8ProviderFactory providers)
    {
        Assert.True(new VpxCodecFactory(providers).TryCreateDecoder(Video.Vp8, out IVideoDecoder? decoder, out string? reason), reason);
        return decoder;
    }

    private static long EncodedBytes(Vp8Encoder encoder, EncodedSink sink, in VideoFrame frame, int first, int count)
    {
        long before = sink.Bytes;
        for (int i = first; i < first + count; i++)
        {
            Video.Draw(frame, i, noise: 12);
            Assert.Equal(VideoCodecStatus.Success, encoder.Encode(frame, sink));
        }

        return sink.Bytes - before;
    }

    private static EncodedVideoFrame Copy(in EncodedVideoFrame frame, byte[] data) => new()
    {
        Format = frame.Format,
        Data = data,
        IsKeyFrame = (data[0] & 1) == 0,
        Width = frame.Width,
        Height = frame.Height,
    };

    private static double Psnr(in VideoFrame expected, in VideoFrame actual) => Video.Psnr(
        expected.Y.Data.Span, expected.Y.Stride, actual.Y.Data.Span, actual.Y.Stride, actual.Format.Width, actual.Format.Height);

    // The pattern's chroma, read back: it catches swapped or misaligned chroma planes.
    private static void AssertChroma(in VideoFrame decoded)
    {
        VideoFrame expected = Video.Frame(decoded.Format.Width, decoded.Format.Height);
        Video.Draw(expected, 0);
        int width = decoded.Format.ChromaWidth;
        int height = decoded.Format.ChromaHeight;
        double u = Video.Psnr(expected.U.Data.Span, expected.U.Stride, decoded.U.Data.Span, decoded.U.Stride, width, height);
        double v = Video.Psnr(expected.V.Data.Span, expected.V.Stride, decoded.V.Data.Span, decoded.V.Stride, width, height);
        Assert.True(u >= 30 && v >= 30, $"U {u} dB, V {v} dB");
    }
}

#nullable enable

using HPD.Video.Primitives;
using Xunit.Abstractions;

namespace HPD.Video.Codecs.OpenH264.Tests;

public sealed class NativeTests : IDisposable
{
    private readonly ITestOutputHelper output;
    private readonly OpenH264CodecFactory? factory;

    public NativeTests(ITestOutputHelper output)
    {
        this.output = output;
        if (TestData.LibraryPath is { Length: > 0 } path)
        {
            Assert.True(OpenH264CodecFactory.TryCreate(new OpenH264Options { LibraryPath = path }, out factory, out string? error), error);
        }
    }

    public void Dispose() => factory?.Dispose();

    private IVideoEncoder Encoder(in VideoEncoderConfiguration configuration)
    {
        Assert.True(factory!.TryCreateEncoder(configuration.Format, configuration, out IVideoEncoder? encoder, out string? reason), reason);
        return encoder;
    }

    private IVideoDecoder Decoder()
    {
        Assert.True(factory!.TryCreateDecoder(TestData.Format(), out IVideoDecoder? decoder, out string? reason), reason);
        return decoder;
    }

    private static List<byte[]> Nals(byte[] data)
    {
        var nals = new List<byte[]>();
        foreach (ReadOnlySpan<byte> nal in H264Nal.EnumerateAnnexB(data))
        {
            nals.Add(nal.ToArray());
        }

        return nals;
    }

    private static H264Sps Sps(byte[] accessUnit)
    {
        byte[] unit = Nals(accessUnit).First(nal => H264NalHeader.Parse(nal[0]).Type == H264NalUnitType.Sps);
        Assert.True(H264Sps.TryParse(unit, out H264Sps sps));
        return sps;
    }

    private static List<(EncodedVideoFrame Frame, byte[] Data)> Encode(IVideoEncoder encoder, int count, int first = 0, int width = 640, int height = 360)
    {
        var sink = new CapturingSink();
        for (int i = first; i < first + count; i++)
        {
            Assert.Equal(VideoCodecStatus.Success, encoder.Encode(TestData.Pattern(width, height, i), sink));
        }

        return sink.Frames;
    }

    private static EncodedVideoFrame Received((EncodedVideoFrame Frame, byte[] Data) encoded) =>
        TestData.Encoded(encoded.Data, encoded.Frame.IsKeyFrame, encoded.Frame.Format);

    [OpenH264Theory]
    [InlineData(H264PacketizationMode.SingleNal)]
    [InlineData(H264PacketizationMode.NonInterleaved)]
    public void EncodesAndDecodes(H264PacketizationMode mode)
    {
        using var library = new LibraryProbe();
        Assert.StartsWith("OpenH264 2.", library.Implementation);
        IVideoEncoder encoder = Encoder(TestData.Configuration(mode: mode));
        IVideoDecoder decoder = Decoder();
        encoder.SetRates(VideoEncoderRates.SingleLayer(800_000, 30));
        using var decoded = new KeepingFrameSink();
        var sink = new CapturingSink();
        int largestNal = 0;
        int mostSlices = 0;
        double worst = 100;
        for (int i = 0; i < 90; i++)
        {
            VideoFrame source = TestData.Pattern(640, 360, i);
            Assert.Equal(VideoCodecStatus.Success, encoder.Encode(source, sink));
            if (sink.Frames.Count == 0)
            {
                continue;
            }

            (EncodedVideoFrame frame, byte[] data) = sink.Frames[^1];
            sink.Frames.Clear();
            List<byte[]> nals = Nals(data);
            largestNal = Math.Max(largestNal, nals.Max(nal => nal.Length));
            mostSlices = Math.Max(mostSlices, nals.Count(nal => H264NalHeader.Parse(nal[0]).Type is H264NalUnitType.Slice or H264NalUnitType.Idr));
            Assert.Equal(VideoCodecStatus.Success, decoder.Decode(Received((frame, data)), decoded));
            VideoFrame picture = decoded.Frames[^1].Frame;
            Assert.Equal((640, 360), (picture.Format.Width, picture.Format.Height));
            if (i >= 30)
            {
                worst = Math.Min(worst, TestData.LumaPsnr(source, picture));
            }

            decoded.Dispose();
        }

        output.WriteLine($"{mode}: largest NAL {largestNal}, most slices {mostSlices}, worst PSNR {worst:F1} dB, dropped {sink.Dropped.Count}");
        Assert.True(worst >= 30, $"PSNR {worst}");
        if (mode == H264PacketizationMode.SingleNal)
        {
            Assert.True(largestNal <= OpenH264Options.DefaultMaxSliceSize, $"NAL of {largestNal}");
            Assert.True(mostSlices > 1);
        }
        else
        {
            Assert.Equal(1, mostSlices);
        }
    }

    [OpenH264Theory]
    [InlineData(401, 1)]
    [InlineData(700, 1)]
    [InlineData(700, 4)]
    public void Mode0_SlicesStayUnderTheLimit(int limit, int threads)
    {
        using var library = new LibraryProbe(new OpenH264Options { LibraryPath = TestData.LibraryPath, MaxSliceSize = limit });
        IVideoEncoder encoder = library.Encoder(TestData.Configuration(mode: H264PacketizationMode.SingleNal) with { Threads = threads });
        encoder.SetRates(VideoEncoderRates.SingleLayer(2_000_000, 30));
        int largest = Encode(encoder, 10).SelectMany(frame => Nals(frame.Data)).Max(nal => nal.Length);
        output.WriteLine($"limit {limit}: largest NAL {largest}");
        Assert.True(largest <= limit);
    }

    [OpenH264Fact]
    public void EveryIdrHasItsParameterSets_AndTheSpsSaysConstrainedBaselineAtTheSize()
    {
        IVideoEncoder encoder = Encoder(TestData.Configuration());
        var frames = Encode(encoder, 3);
        encoder.RequestKeyFrame();
        frames.AddRange(Encode(encoder, 3, 3));

        Assert.Equal([true, false, false, true, false, false], frames.Select(f => f.Frame.IsKeyFrame));
        foreach (var (frame, data) in frames.Where(f => f.Frame.IsKeyFrame))
        {
            Assert.Equal(
                [H264NalUnitType.Sps, H264NalUnitType.Pps, H264NalUnitType.Idr],
                Nals(data).Select(nal => H264NalHeader.Parse(nal[0]).Type));
            H264Sps sps = Sps(data);
            Assert.Equal(H264Profile.ConstrainedBaseline, sps.Profile);
            Assert.Equal((0x42, 0xC0), (sps.ProfileIdc, sps.ProfileIop & 0xC0));
            Assert.Equal((640, 360), (sps.Width, sps.Height));
            output.WriteLine($"SPS {sps.ProfileIdc:x2}{sps.ProfileIop:x2}{sps.LevelIdc:x2}");
        }
    }

    [OpenH264Theory]
    [InlineData(H264Level.Level3_1, 1280, 720)]
    [InlineData(H264Level.Level3_1, 320, 180)]
    [InlineData(H264Level.Level4_1, 640, 360)]
    [InlineData(H264Level.Level1b, 176, 144)]
    public void WithoutAsymmetryTheSpsCarriesTheNegotiatedLevel(H264Level level, int width, int height)
    {
        IVideoEncoder encoder = Encoder(TestData.Configuration(width, height, level == H264Level.Level1b ? 15 : 30, level: level, asymmetry: false));
        encoder.SetRates(VideoEncoderRates.SingleLayer(50_000_000, 30));
        var frames = Encode(encoder, 2, 0, width, height);
        H264Sps sps = Sps(frames[0].Data);
        output.WriteLine($"negotiated {level}: SPS {sps.ProfileIdc:x2}{sps.ProfileIop:x2}{sps.LevelIdc:x2}");

        // OpenH264 raises a level its stream needs more than. It counts level 1b below level 1, so a small stream under 1b
        // says level 1, which is within 1b.
        Assert.Equal(level == H264Level.Level1b ? H264Level.Level1 : level, sps.Level);
    }

    [OpenH264Fact]
    public void AConfigurationBeyondTheLevelIsRefused()
    {
        VideoEncoderConfiguration configuration = TestData.Configuration(1280, 720, level: H264Level.Level3, asymmetry: false);
        Assert.False(factory!.TryCreateEncoder(configuration.Format, configuration, out _, out string? reason));
        Assert.Contains("Level3", reason);
    }

    [OpenH264Fact]
    public void ADeltaBeforeTheIdrNeedsAKeyFrameAndStaysSo()
    {
        var frames = Encode(Encoder(TestData.Configuration()), 4);
        IVideoDecoder decoder = Decoder();
        var sink = new CountingSink();
        IVideoFrameSink pictures = sink;
        Assert.Equal(VideoCodecStatus.NeedsKeyFrame, decoder.Decode(Received(frames[1]), pictures));
        Assert.Equal(VideoCodecStatus.NeedsKeyFrame, decoder.Decode(Received(frames[2]), pictures));
        Assert.Equal(VideoCodecStatus.Success, decoder.Decode(Received(frames[0]), pictures));
        Assert.Equal(VideoCodecStatus.Success, decoder.Decode(Received(frames[1]), pictures));
        Assert.Equal(2, sink.Decoded);
    }

    [OpenH264Fact]
    public void TheNativeDecoderReportsAMissingParameterSet()
    {
        var frames = Encode(Encoder(TestData.Configuration()), 2);
        Assert.True(LibOpenH264ProviderFactory.TryCreate(new OpenH264Options { LibraryPath = TestData.LibraryPath }, out var library, out _));
        using (library)
        {
            Assert.True(library.TryCreateDecoderProvider(out IOpenH264DecoderProvider? provider, out _));
            using (provider)
            {
                OpenH264DecodingState state = provider.Decode(frames[1].Data, out OpenH264Picture picture);
                Assert.True(state.HasFlag(OpenH264DecodingState.NoParamSets), state.ToString());
                Assert.False(picture.HasPicture);
            }
        }
    }

    [OpenH264Theory]
    [InlineData(1)]
    [InlineData(3)]
    public void ALostFrameOrSliceNeedsAKeyFrameAndTheNextOneRecovers(int lost)
    {
        IVideoEncoder encoder = Encoder(TestData.Configuration(mode: H264PacketizationMode.SingleNal));
        encoder.SetRates(VideoEncoderRates.SingleLayer(1_500_000, 30));
        var frames = Encode(encoder, 8);
        IVideoDecoder decoder = Decoder();
        var sink = new CountingSink();
        IVideoFrameSink pictures = sink;
        for (int i = 0; i < lost; i++)
        {
            Assert.Equal(VideoCodecStatus.Success, decoder.Decode(Received(frames[i]), pictures));
        }

        // Frame `lost` never arrives.
        VideoCodecStatus status = decoder.Decode(Received(frames[lost + 1]), pictures);
        output.WriteLine($"after losing frame {lost}: {status}");
        Assert.Equal(VideoCodecStatus.NeedsKeyFrame, status);
        Assert.Equal(VideoCodecStatus.NeedsKeyFrame, decoder.Decode(Received(frames[lost + 2]), pictures));

        encoder.RequestKeyFrame();
        var recovery = Encode(encoder, 2, 8);
        Assert.Equal(VideoCodecStatus.Success, decoder.Decode(Received(recovery[0]), pictures));
        Assert.Equal(VideoCodecStatus.Success, decoder.Decode(Received(recovery[1]), pictures));
        Assert.Equal(lost + 2, sink.Decoded);
    }

    [OpenH264Fact]
    public void ADamagedUnitDoesNotBreakTheDecoder()
    {
        var frames = Encode(Encoder(TestData.Configuration()), 3);
        IVideoDecoder decoder = Decoder();
        var sink = new CountingSink();
        IVideoFrameSink pictures = sink;
        var random = new Random(5);
        for (int i = 0; i < 200; i++)
        {
            byte[] damaged = (byte[])frames[i % 3].Data.Clone();
            for (int k = 0; k < 8; k++)
            {
                damaged[random.Next(5, damaged.Length)] = (byte)random.Next(256);
            }

            VideoCodecStatus status = decoder.Decode(TestData.Encoded(damaged.AsMemory(0, random.Next(1, damaged.Length)), key: true), pictures);
            Assert.True(
                status is VideoCodecStatus.Success or VideoCodecStatus.NeedsKeyFrame or VideoCodecStatus.InvalidInput
                    or VideoCodecStatus.UnsupportedFormat,
                status.ToString());
        }

        Assert.Equal(VideoCodecStatus.Success, decoder.Decode(Received(frames[0]), pictures));
        Assert.Equal(VideoCodecStatus.Success, decoder.Decode(Received(frames[1]), pictures));
    }

    [OpenH264Fact]
    public void ARateChangeTakesEffect()
    {
        IVideoEncoder encoder = Encoder(TestData.Configuration());
        encoder.SetRates(VideoEncoderRates.SingleLayer(1_500_000, 30));
        var random = new Random(1);
        var sink = new CapturingSink();
        int BytesOver(int first, int count)
        {
            sink.Frames.Clear();
            for (int i = first; i < first + count; i++)
            {
                VideoFrame frame = TestData.Pattern(640, 360, i);
                Span<byte> y = frame.Y.Data.Span;
                for (int p = 0; p < y.Length; p += 3)
                {
                    y[p] = (byte)(y[p] + random.Next(24));
                }

                Assert.Equal(VideoCodecStatus.Success, encoder.Encode(frame, sink));
            }

            return sink.Frames.Sum(f => f.Data.Length);
        }

        BytesOver(0, 60);
        int high = BytesOver(60, 90);
        encoder.SetRates(VideoEncoderRates.SingleLayer(200_000, 30));
        BytesOver(150, 60);
        int low = BytesOver(210, 90);
        output.WriteLine($"3 s at 1.5 Mbit/s: {high} bytes; at 200 kbit/s: {low} bytes, {sink.Dropped.Count} dropped");
        Assert.True(low < high / 3, $"{high} then {low}");
    }

    [OpenH264Fact]
    public void AResolutionChangeStartsWithAKeyFrameAtTheNewSize()
    {
        IVideoEncoder encoder = Encoder(TestData.Configuration());
        Encode(encoder, 2);
        Assert.Equal(VideoCodecStatus.Success, encoder.Configure(TestData.Configuration(320, 180)));
        var frames = Encode(encoder, 1, 2, 320, 180);
        Assert.True(frames[0].Frame.IsKeyFrame);
        Assert.Equal((320, 180), (Sps(frames[0].Data).Width, Sps(frames[0].Data).Height));
    }

    [OpenH264Fact]
    public void PaddedStridesAndScreenContentAndKeyFrameIntervalWork()
    {
        VideoEncoderConfiguration configuration = TestData.Configuration() with { ContentHint = VideoContentHint.Text, KeyFrameInterval = 4 };
        IVideoEncoder encoder = Encoder(configuration);
        var sink = new CapturingSink();
        for (int i = 0; i < 9; i++)
        {
            VideoFrame tight = TestData.Pattern(640, 360, i);
            var y = new byte[700 * 360];
            for (int row = 0; row < 360; row++)
            {
                tight.Y.Data.Span.Slice(row * 640, 640).CopyTo(y.AsSpan(row * 700));
            }

            var padded = new VideoFrame
            {
                Format = tight.Format,
                Y = new VideoPlane { Data = y, Stride = 700 },
                U = tight.U,
                V = tight.V,
                CaptureTime = tight.CaptureTime,
            };
            Assert.Equal(VideoCodecStatus.Success, encoder.Encode(padded, sink));
        }

        Assert.True(sink.Frames.Count(f => f.Frame.IsKeyFrame) >= 2);
        Assert.All(sink.Frames.Where(f => f.Frame.IsKeyFrame), f => Assert.True(f.Frame.CodecInfo.H264 is { HasSps: true, HasPps: true }));
    }

    [OpenH264Fact]
    public void EncodeAndDecodeAllocateNothingAfterWarmup()
    {
        IVideoEncoder encoder = Encoder(TestData.Configuration());
        IVideoDecoder decoder = Decoder();
        encoder.SetRates(VideoEncoderRates.SingleLayer(600_000, 30));
        VideoFrame[] sources = [.. Enumerable.Range(0, 8).Select(i => TestData.Pattern(640, 360, i))];
        var loop = new Loop(decoder);
        for (int i = 0; i < 120; i++)
        {
            Encode(encoder, sources[i % 8], loop);
        }

        int warm = loop.Decoded;
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 300; i++)
        {
            if (i % 100 == 0)
            {
                encoder.RequestKeyFrame();
            }

            Encode(encoder, sources[i % 8], loop);
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.True(loop.Decoded > warm);

        static void Encode(IVideoEncoder encoder, in VideoFrame frame, Loop loop)
        {
            var untimed = new VideoFrame { Format = frame.Format, Y = frame.Y, U = frame.U, V = frame.V };
            if (encoder.Encode(untimed, loop) != VideoCodecStatus.Success || loop.Failed)
            {
                Assert.Fail("The loop failed.");
            }
        }
    }

    // Decodes each encoded frame as it is written, without copying.
    private sealed class Loop(IVideoDecoder decoder) : IEncodedVideoFrameSink, IOwnedVideoFrameSink
    {
        public int Decoded { get; private set; }

        public bool Failed { get; private set; }

        public bool TryWrite(in EncodedVideoFrame frame)
        {
            Failed |= decoder.Decode(frame, this) != VideoCodecStatus.Success;
            return true;
        }

        public void FrameDropped(uint rtpTimestamp)
        {
        }

        public bool TryWrite(in OwnedVideoFrame frame)
        {
            Decoded++;
            frame.Dispose();
            return true;
        }
    }

    [OpenH264Fact]
    public void AStreamBeyondTheConfiguredDecodeLimitIsRefused()
    {
        var options = new OpenH264Options { LibraryPath = TestData.LibraryPath, MaxDecodeWidth = 320, MaxDecodeHeight = 240 };
        Assert.True(OpenH264CodecFactory.TryCreate(options, out OpenH264CodecFactory? limited, out string? error), error);
        using (limited)
        {
            Assert.True(limited.TryCreateDecoder(TestData.Format(), out IVideoDecoder? decoder, out _));
            var sink = new CountingSink();
            IVideoFrameSink pictures = sink;
            var large = Encode(Encoder(TestData.Configuration()), 2);
            var small = Encode(Encoder(TestData.Configuration(320, 180)), 2, 0, 320, 180);

            Assert.Equal(VideoCodecStatus.UnsupportedFormat, decoder.Decode(Received(large[0]), pictures));
            Assert.Equal(VideoCodecStatus.NeedsKeyFrame, decoder.Decode(Received(large[1]), pictures));
            Assert.Equal(VideoCodecStatus.Success, decoder.Decode(Received(small[0]), pictures));
            Assert.Equal(VideoCodecStatus.Success, decoder.Decode(Received(small[1]), pictures));
            Assert.Equal(2, sink.Decoded);
        }
    }

    [OpenH264Fact]
    public void ALibraryThatIsNotOpenH264IsRefused()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        Assert.False(OpenH264CodecFactory.TryCreate(new OpenH264Options { LibraryPath = "libc.so.6" }, out _, out string? error));
        Assert.Contains("not OpenH264", error);
    }

    private sealed class LibraryProbe : IDisposable
    {
        private readonly OpenH264CodecFactory codecs;

        public LibraryProbe(OpenH264Options? options = null)
        {
            options ??= new OpenH264Options { LibraryPath = TestData.LibraryPath };
            Assert.True(LibOpenH264ProviderFactory.TryCreate(options, out var library, out string? error), error);
            Implementation = library.Implementation;
            library.Dispose();
            Assert.True(OpenH264CodecFactory.TryCreate(options, out var created, out error), error);
            codecs = created;
        }

        public string Implementation { get; }

        public IVideoEncoder Encoder(VideoEncoderConfiguration configuration)
        {
            Assert.True(codecs.TryCreateEncoder(configuration.Format, configuration, out IVideoEncoder? encoder, out string? reason), reason);
            return encoder;
        }

        public void Dispose() => codecs.Dispose();
    }
}

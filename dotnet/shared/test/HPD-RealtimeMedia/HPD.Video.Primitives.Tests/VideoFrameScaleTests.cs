#nullable enable

using HPD.Video.Primitives;
using static HPD.Video.Primitives.Tests.TestPictures;

namespace HPD.Video.Primitives.Tests;

public sealed class VideoFrameScaleTests
{
    private static readonly VideoPixelFormat[] PixelFormats = [VideoPixelFormat.I420, VideoPixelFormat.Nv12];

    [Fact]
    public void RandomSizesAndStrides_BothPathsGiveTheAreaAverage()
    {
        var random = new Random(4);
        for (int round = 0; round < 600; round++)
        {
            int width = random.Next(1, 80);
            int height = random.Next(1, 40);
            VideoFrame source = Create(Format(PixelFormats[random.Next(2)], width, height), random, maxPadding: 7);
            bool sameSize = round % 5 == 0;
            VideoFrameFormat format = Format(
                PixelFormats[random.Next(2)],
                sameSize ? width : random.Next(1, 80),
                sameSize ? height : random.Next(1, 40));

            AssertScales(source, format, random);
        }
    }

    [Theory]
    [InlineData(1280, 720, 960, 540)]
    [InlineData(640, 480, 320, 240)]
    [InlineData(321, 181, 643, 363)]
    [InlineData(1921, 1081, 7, 5)]
    [InlineData(3, 2, 640, 360)]
    public void LargeAndUnevenRatios_BothPathsGiveTheAreaAverage(int width, int height, int toWidth, int toHeight)
    {
        var random = new Random(5);
        foreach (VideoPixelFormat from in PixelFormats)
        {
            VideoFrame source = Create(Format(from, width, height), random, maxPadding: 3);
            foreach (VideoPixelFormat to in PixelFormats)
            {
                AssertScales(source, Format(to, toWidth, toHeight), random, compareWithReference: width * height < 100_000);
            }
        }
    }

    [Fact]
    public void ASumPast32Bits_IsAveragedExactly()
    {
        // 4099 and 4093 are prime, so nothing reduces: the one sample's sum is 254 · 16.7 million.
        var random = new Random(6);
        VideoFrame source = Create(Format(VideoPixelFormat.I420, 4099, 4093), random, fill: 254);
        VideoFrame destination = Create(Format(VideoPixelFormat.I420, 1, 1), random);

        VideoFrameTransform.Scale(new VideoFrameView(source), destination);

        Assert.Equal(254, destination.Y.Data.Span[0]);
    }

    [Theory]
    [InlineData(new byte[] { 10, 20, 30, 40 }, new byte[] { 15, 35 })] // Halving averages pairs.
    [InlineData(new byte[] { 0, 1 }, new byte[] { 1 })]                // Half rounds up.
    [InlineData(new byte[] { 0, 90, 180 }, new byte[] { 30, 150 })]    // 1.5 samples each: (0·2 + 90)/3 and (90 + 180·2)/3.
    [InlineData(new byte[] { 0, 90 }, new byte[] { 0, 45, 90 })]       // Enlarging by 1.5 blends only the sample on the edge.
    [InlineData(new byte[] { 7, 200 }, new byte[] { 7, 7, 200, 200 })] // Enlarging by a whole factor repeats.
    [InlineData(new byte[] { 3, 9, 27 }, new byte[] { 3, 9, 27 })]     // The same size copies.
    public void KnownRows(byte[] from, byte[] to)
    {
        var random = new Random(7);
        VideoFrame source = Create(Format(VideoPixelFormat.I420, from.Length, 1), random);
        from.CopyTo(source.Y.Data.Span);
        VideoFrame destination = Create(Format(VideoPixelFormat.I420, to.Length, 1), random);

        VideoFrameTransform.Scale(new VideoFrameView(source), destination);

        Assert.Equal(to, Samples(destination, 0));
    }

    [Fact]
    public void SameSize_ConvertsNv12AndI420BothWays()
    {
        var random = new Random(8);
        VideoFrame source = Create(Format(VideoPixelFormat.Nv12, 35, 3), random);
        VideoFrame planar = Create(Format(VideoPixelFormat.I420, 35, 3), random);
        VideoFrame back = Create(Format(VideoPixelFormat.Nv12, 35, 3), random);

        VideoFrameTransform.Scale(new VideoFrameView(source), planar);
        VideoFrameTransform.Scale(new VideoFrameView(planar), back);

        Assert.Equal(source.Y.Data.ToArray(), back.Y.Data.ToArray());
        Assert.Equal(source.U.Data.ToArray(), back.U.Data.ToArray());
        Assert.Equal(source.U.Data.Span[2], planar.U.Data.Span[1]);
        Assert.Equal(source.U.Data.Span[3], planar.V.Data.Span[1]);
    }

    [Fact]
    public void InvalidFrames_AreRefused()
    {
        var random = new Random(9);
        VideoFrame good = Create(Format(VideoPixelFormat.I420, 4, 4), random);
        VideoFrame broken = good with { Y = good.Y with { Stride = 3 } };

        Assert.Throws<ArgumentException>("source", () => VideoFrameTransform.Scale(new VideoFrameView(broken), good));
        Assert.Throws<ArgumentException>("destination", () => VideoFrameTransform.Scale(new VideoFrameView(good), broken));
    }

    [Fact]
    public void Scaling_AllocatesNothing()
    {
        var random = new Random(10);
        VideoFrame nv12 = Create(Format(VideoPixelFormat.Nv12, 320, 180), random);
        VideoFrame i420 = Create(Format(VideoPixelFormat.I420, 240, 135), random);
        VideoFrame converted = Create(Format(VideoPixelFormat.I420, 320, 180), random);

        void Run()
        {
            VideoFrameTransform.Scale(new VideoFrameView(nv12), i420);
            VideoFrameTransform.Scale(new VideoFrameView(i420), nv12);
            VideoFrameTransform.Scale(new VideoFrameView(nv12), converted);
        }

        for (int i = 0; i < 100; i++)
        {
            Run();
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++)
        {
            Run();
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    private static void AssertScales(in VideoFrame source, VideoFrameFormat format, Random random, bool compareWithReference = true)
    {
        VideoFrame vectorized = Create(format, random, maxPadding: 7);
        VideoFrame scalar = Create(format, random, maxPadding: 7);

        VideoFrameTransform.Scale(new VideoFrameView(source), vectorized, vectorize: true);
        VideoFrameTransform.Scale(new VideoFrameView(source), scalar, vectorize: false);

        AssertPaddingUntouched(vectorized);
        AssertPaddingUntouched(scalar);
        for (int component = 0; component < 3; component++)
        {
            byte[] actual = Samples(vectorized, component);
            Assert.Equal(actual, Samples(scalar, component));
            if (compareWithReference)
            {
                bool luma = component == 0;
                Assert.Equal(
                    AreaAverage(
                        Samples(source, component),
                        luma ? source.Format.Width : source.Format.ChromaWidth,
                        luma ? source.Format.Height : source.Format.ChromaHeight,
                        luma ? format.Width : format.ChromaWidth,
                        luma ? format.Height : format.ChromaHeight),
                    actual);
            }
        }
    }

    // The definition, taken literally: in units of 1/D, weigh every source sample by the length it shares with the destination sample.
    private static byte[] AreaAverage(byte[] source, int width, int height, int toWidth, int toHeight)
    {
        static long Shared(long s, long d, long sources, long destinations) =>
            Math.Max(0, Math.Min((s + 1) * destinations, (d + 1) * sources) - Math.Max(s * destinations, d * sources));

        var result = new byte[toWidth * toHeight];
        long total = (long)width * height;
        for (int y = 0; y < toHeight; y++)
        {
            int top = (int)((long)y * height / toHeight);
            int bottom = (int)((((long)y + 1) * height - 1) / toHeight);
            for (int x = 0; x < toWidth; x++)
            {
                int left = (int)((long)x * width / toWidth);
                int right = (int)((((long)x + 1) * width - 1) / toWidth);
                long sum = 0;
                for (int row = top; row <= bottom; row++)
                {
                    for (int column = left; column <= right; column++)
                    {
                        sum += source[(row * width) + column] * Shared(row, y, height, toHeight) * Shared(column, x, width, toWidth);
                    }
                }

                result[(y * toWidth) + x] = (byte)((sum + (total / 2)) / total);
            }
        }

        return result;
    }
}

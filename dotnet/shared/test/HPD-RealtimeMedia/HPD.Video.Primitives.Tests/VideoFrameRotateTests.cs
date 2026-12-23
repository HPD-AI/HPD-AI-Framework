#nullable enable

using HPD.Video.Primitives;
using static HPD.Video.Primitives.Tests.TestPictures;

namespace HPD.Video.Primitives.Tests;

public sealed class VideoFrameRotateTests
{
    // A 4x4 picture, its U plane 2x2:
    //    1  2  3  4        U  1 2     V  5 6
    //    5  6  7  8           3 4        7 8
    //    9 10 11 12
    //   13 14 15 16
    [Theory]
    [InlineData(VideoRotation.None, new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16 }, new byte[] { 1, 2, 3, 4 }, new byte[] { 5, 6, 7, 8 })]
    [InlineData(VideoRotation.Clockwise90, new byte[] { 13, 9, 5, 1, 14, 10, 6, 2, 15, 11, 7, 3, 16, 12, 8, 4 }, new byte[] { 3, 1, 4, 2 }, new byte[] { 7, 5, 8, 6 })]
    [InlineData(VideoRotation.Clockwise180, new byte[] { 16, 15, 14, 13, 12, 11, 10, 9, 8, 7, 6, 5, 4, 3, 2, 1 }, new byte[] { 4, 3, 2, 1 }, new byte[] { 8, 7, 6, 5 })]
    [InlineData(VideoRotation.Clockwise270, new byte[] { 4, 8, 12, 16, 3, 7, 11, 15, 2, 6, 10, 14, 1, 5, 9, 13 }, new byte[] { 2, 4, 1, 3 }, new byte[] { 6, 8, 5, 7 })]
    public void AHandWrittenPicture_TurnsClockwise(VideoRotation rotation, byte[] y, byte[] u, byte[] v)
    {
        foreach (VideoPixelFormat pixelFormat in new[] { VideoPixelFormat.I420, VideoPixelFormat.Nv12 })
        {
            var random = new Random(1);
            VideoFrame source = Create(Format(pixelFormat, 4, 4), random, maxPadding: 3);
            for (int row = 0; row < 4; row++)
            {
                for (int column = 0; column < 4; column++)
                {
                    source.Y.Data.Span[(row * source.Y.Stride) + column] = (byte)((row * 4) + column + 1);
                }
            }

            for (int row = 0; row < 2; row++)
            {
                for (int column = 0; column < 2; column++)
                {
                    byte sample = (byte)((row * 2) + column + 1);
                    if (pixelFormat == VideoPixelFormat.I420)
                    {
                        source.U.Data.Span[(row * source.U.Stride) + column] = sample;
                        source.V.Data.Span[(row * source.V.Stride) + column] = (byte)(sample + 4);
                    }
                    else
                    {
                        source.UV.Data.Span[(row * source.UV.Stride) + (2 * column)] = sample;
                        source.UV.Data.Span[(row * source.UV.Stride) + (2 * column) + 1] = (byte)(sample + 4);
                    }
                }
            }

            VideoFrame destination = Create(Format(pixelFormat, 4, 4), random, maxPadding: 3);

            VideoFrameTransform.Rotate(new VideoFrameView(source), rotation, destination);

            Assert.Equal(y, Samples(destination, 0));
            Assert.Equal(u, Samples(destination, 1));
            Assert.Equal(v, Samples(destination, 2));
            AssertPaddingUntouched(destination);
        }
    }

    [Fact]
    public void RandomSizesAndStrides_EveryPlaneTurnsAsAPictureOfItsOwnSize()
    {
        var random = new Random(2);
        VideoRotation[] rotations = [VideoRotation.None, VideoRotation.Clockwise90, VideoRotation.Clockwise180, VideoRotation.Clockwise270];
        for (int round = 0; round < 400; round++)
        {
            VideoPixelFormat pixelFormat = round % 2 == 0 ? VideoPixelFormat.I420 : VideoPixelFormat.Nv12;
            VideoRotation rotation = rotations[random.Next(4)];
            int width = random.Next(1, 100);
            int height = random.Next(1, 100);
            bool quarter = rotation is VideoRotation.Clockwise90 or VideoRotation.Clockwise270;
            VideoFrame source = Create(Format(pixelFormat, width, height), random, maxPadding: 5);
            VideoFrame destination = Create(Format(pixelFormat, quarter ? height : width, quarter ? width : height), random, maxPadding: 5);

            VideoFrameTransform.Rotate(new VideoFrameView(source), rotation, destination);

            AssertPaddingUntouched(destination);
            for (int component = 0; component < 3; component++)
            {
                int w = component == 0 ? width : source.Format.ChromaWidth;
                int h = component == 0 ? height : source.Format.ChromaHeight;
                Assert.Equal(Turned(Samples(source, component), w, h, rotation), Samples(destination, component));
            }
        }
    }

    [Fact]
    public void ADestinationThatDoesNotFit_IsRefused()
    {
        var random = new Random(3);
        VideoFrame source = Create(Format(VideoPixelFormat.I420, 4, 2), random);
        VideoFrame upright = Create(Format(VideoPixelFormat.I420, 4, 2), random);
        VideoFrame onItsSide = Create(Format(VideoPixelFormat.I420, 2, 4), random);
        VideoFrame nv12 = Create(Format(VideoPixelFormat.Nv12, 4, 2), random);

        Assert.Throws<ArgumentException>(() => VideoFrameTransform.Rotate(new VideoFrameView(source), VideoRotation.Clockwise90, upright));
        Assert.Throws<ArgumentException>(() => VideoFrameTransform.Rotate(new VideoFrameView(source), VideoRotation.Clockwise180, onItsSide));
        Assert.Throws<ArgumentException>(() => VideoFrameTransform.Rotate(new VideoFrameView(source), VideoRotation.None, nv12));
        Assert.Throws<ArgumentOutOfRangeException>(() => VideoFrameTransform.Rotate(new VideoFrameView(source), (VideoRotation)45, upright));
    }

    [Fact]
    public void Rotating_AllocatesNothing()
    {
        var random = new Random(4);
        VideoFrame i420 = Create(Format(VideoPixelFormat.I420, 320, 180), random);
        VideoFrame i420Side = Create(Format(VideoPixelFormat.I420, 180, 320), random);
        VideoFrame nv12 = Create(Format(VideoPixelFormat.Nv12, 320, 180), random);
        VideoFrame nv12Turned = Create(Format(VideoPixelFormat.Nv12, 320, 180), random);

        void Run()
        {
            VideoFrameTransform.Rotate(new VideoFrameView(i420), VideoRotation.Clockwise90, i420Side);
            VideoFrameTransform.Rotate(new VideoFrameView(nv12), VideoRotation.Clockwise180, nv12Turned);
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

    // One quarter turn clockwise makes the first column, read upwards, the first row.
    private static byte[] Turned(byte[] samples, int width, int height, VideoRotation rotation)
    {
        for (int turn = 0; turn < (int)rotation / 90; turn++)
        {
            var next = new byte[samples.Length];
            for (int y = 0; y < width; y++)
            {
                for (int x = 0; x < height; x++)
                {
                    next[(y * height) + x] = samples[((height - 1 - x) * width) + y];
                }
            }

            samples = next;
            (width, height) = (height, width);
        }

        return samples;
    }
}

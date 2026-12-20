using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer.Tests;

/// <summary>The baseline JPEG encoder; set HPD_JPEG_OUT to write samples for an external decoder check.</summary>
public class JpegTests
{
    private static RawFrame Gradient(int w, int h)
    {
        var px = new byte[w * h * 4];
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                var i = (y * w + x) * 4;
                px[i] = (byte)(x * 255 / Math.Max(1, w - 1)); px[i + 1] = (byte)(y * 255 / Math.Max(1, h - 1)); px[i + 2] = (byte)((x + y) % 256); px[i + 3] = 255;
            }
        return new RawFrame(w, h, px);
    }

    [Fact]
    public void Encodes_a_well_formed_stream_that_shrinks_with_quality()
    {
        var f = Gradient(37, 21); // not a multiple of 8: edge blocks repeat the last pixel
        var hi = Jpeg.Encode(f, 85);
        var lo = Jpeg.Encode(f, 40);
        hi[..2].Should().Equal(0xFF, 0xD8);
        hi[^2..].Should().Equal(0xFF, 0xD9);
        lo.Length.Should().BeLessThan(hi.Length);
        if (System.Environment.GetEnvironmentVariable("HPD_JPEG_OUT") is { } dir)
        {
            File.WriteAllBytes(Path.Combine(dir, "q85.jpg"), hi);
            File.WriteAllBytes(Path.Combine(dir, "q40.jpg"), lo);
            File.WriteAllBytes(Path.Combine(dir, "q85.raw"), f.Bgra);
        }
    }
}

public class ImageBudgetTests
{
    [Fact]
    public void A_noisy_frame_over_the_png_budget_falls_to_jpeg_within_budget()
    {
        var rng = new Random(7);
        var px = new byte[1366 * 768 * 4];
        rng.NextBytes(px);
        var (image, media, bytes) = CaptureCore.Encode(new RawFrame(1366, 768, px));
        media.Should().Be("image/jpeg");
        ((bytes.Length + 2) / 3 * 4).Should().BeLessThanOrEqualTo(CaptureCore.ImageBudgetBase64);
        image.Width.Should().BeLessThanOrEqualTo(1366);
    }

    [Fact]
    public void A_flat_frame_stays_png()
    {
        var px = new byte[800 * 600 * 4];
        Array.Fill(px, (byte)200);
        CaptureCore.Encode(new RawFrame(800, 600, px)).MediaType.Should().Be("image/png");
    }
}

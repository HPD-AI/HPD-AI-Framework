#nullable enable

namespace HPD.Video.Codecs.Tests;

public sealed class VideoLayersTests
{
    [Fact]
    public void Rates_NameTheirLayers()
    {
        var one = new VideoEncoderRates(500_000, 30);
        Assert.Equal((1, 1, 500_000L, 500_000L, 0L), (one.SpatialLayers, one.TemporalLayers, one.TotalBitrate, one[0, 0], one[0, 1]));

        var table = new VideoEncoderRates([1, 2, 3, 4], 2, 15);
        Assert.Equal((2, 2, 10L), (table.SpatialLayers, table.TemporalLayers, table.TotalBitrate));
        Assert.Equal((1L, 2L, 3L, 4L, 0L), (table[0, 0], table[0, 1], table[1, 0], table[1, 1], table[2, 0]));
        Assert.Equal(table, new VideoEncoderRates([1, 2, 3, 4], 2, 30).WithFrameRate(15));
        Assert.NotEqual(table, new VideoEncoderRates([1, 2, 4, 3], 2, 15));
        Assert.NotEqual(new VideoEncoderRates([1, 2, 3, 4], 1 + 1, 15), new VideoEncoderRates([1, 2], 2, 15));
        Assert.Equal((0, 0L), (default(VideoEncoderRates).SpatialLayers, default(VideoEncoderRates).TotalBitrate));
    }

    [Fact]
    public void Rates_RefuseATableThatIsNone()
    {
        Assert.Throws<ArgumentException>(() => new VideoEncoderRates([], 1, 30));
        Assert.Throws<ArgumentException>(() => new VideoEncoderRates([1, 2, 3], 2, 30));
        Assert.Throws<ArgumentException>(() => new VideoEncoderRates([1, 2, 3, 4], 1, 30));
        Assert.Throws<ArgumentOutOfRangeException>(() => new VideoEncoderRates([1, 2, 3, 4], 4, 30));
        Assert.Throws<ArgumentOutOfRangeException>(() => new VideoEncoderRates(1, 30)[3, 0]);
        Assert.Throws<ArgumentOutOfRangeException>(() => new VideoEncoderRates(1, 30)[0, -1]);
    }

    [Theory]
    [InlineData(VideoScalabilityMode.L1T1, new[] { 1_000_003L })]
    [InlineData(VideoScalabilityMode.L1T2, new[] { 600_003L, 400_000L })]
    [InlineData(VideoScalabilityMode.L1T3, new[] { 400_003L, 200_000L, 400_000L })]
    public void Divide_LosesNothing(VideoScalabilityMode mode, long[] expected) =>
        Assert.Equal(new VideoEncoderRates(expected, expected.Length, 30), VideoEncoderRates.Divide(mode, 1_000_003, 30));

    [Theory]
    [InlineData(VideoScalabilityMode.L1T1, "0:- 0:1 0:1 0:1 0:1")]
    [InlineData(VideoScalabilityMode.L1T2, "0:- 1s:1 0:2 1s:1 0:2 1s:1")]
    [InlineData(VideoScalabilityMode.L1T3, "0:- 2s:1 1s:2 2:1 0:4 2s:1 1s:2 2:1 0:4")]
    public void ThePattern_NamesLayersAndReferences(VideoScalabilityMode mode, string expected)
    {
        var pattern = new VideoTemporalPattern(mode);
        int count = expected.Split(' ').Length;
        Assert.Equal(expected, string.Join(' ', Enumerable.Range(0, count).Select(_ => Step(pattern, keyFrame: false))));
    }

    [Fact]
    public void ThePattern_StartsAnewAtAKeyFrame_AlsoAtOneNobodyAskedFor()
    {
        var pattern = new VideoTemporalPattern(VideoScalabilityMode.L1T3);
        Assert.Equal("0:- 2s:1", $"{Step(pattern, false)} {Step(pattern, false)}");
        Assert.Equal("0:- 2s:1 1s:2", $"{Step(pattern, true)} {Step(pattern, false)} {Step(pattern, false)}");

        // The encoder made one where a delta frame was planned.
        Assert.False(pattern.Next(keyFrame: false).ReplacesBase);
        pattern.Encoded(isKeyFrame: true);
        Assert.Equal("2s:1 1s:2 2:1 0:4", $"{Step(pattern, false)} {Step(pattern, false)} {Step(pattern, false)} {Step(pattern, false)}");
    }

    // Whatever upper layers are left out, and whenever they come back at a frame that says so, each frame has what it refers to.
    [Fact]
    public void ThePattern_KeepsEveryReference_ForEveryChoiceOfLayers()
    {
        var random = new Random(7);
        foreach (VideoScalabilityMode mode in Enum.GetValues<VideoScalabilityMode>())
        {
            var pattern = new VideoTemporalPattern(mode);
            var kept = new List<bool>();
            int current = 0;
            int target = 0;
            for (int i = 0; i < 5_000; i++)
            {
                VideoTemporalStep step = pattern.Next(keyFrame: i == 0 || random.Next(200) == 0);
                bool key = step.Dependencies.ReferenceCount == 0;
                pattern.Encoded(key);
                target = random.Next(20) == 0 ? random.Next(pattern.Layers) : target;
                current = key ? target : Math.Min(current, target);
                int layer = step.Layers.TemporalId;
                current = layer > current && layer <= target && step.Layers.LayerSync ? layer : current;
                bool keep = layer <= current;
                for (int r = 0; keep && r < step.Dependencies.ReferenceCount; r++)
                {
                    Assert.True(kept[i - step.Dependencies.GetReference(r)], $"{mode}, frame {i} of layer {layer}");
                }

                Assert.True(!step.IsDroppable || layer == pattern.Layers - 1);
                kept.Add(keep);
            }
        }
    }

    [Fact]
    public void Dependencies_HoldUpToFourDistances()
    {
        var some = new VideoFrameDependencies(3, 1, 65_535, 3);
        Assert.Equal((3, 3, 1, 65_535, 3), (some.TemporalLayers, some.ReferenceCount, some.GetReference(0), some.GetReference(1), some.GetReference(2)));
        Assert.Throws<ArgumentOutOfRangeException>(() => some.GetReference(3));
        Assert.Throws<ArgumentOutOfRangeException>(() => new VideoFrameDependencies(1, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new VideoFrameDependencies(1, 1, 2, 3, 4, 5));
        Assert.Throws<ArgumentOutOfRangeException>(() => new VideoFrameDependencies(4));
    }

    private static string Step(VideoTemporalPattern pattern, bool keyFrame)
    {
        VideoTemporalStep step = pattern.Next(keyFrame);
        VideoFrameDependencies on = step.Dependencies;
        pattern.Encoded(on.ReferenceCount == 0);
        string references = on.ReferenceCount == 0 ? "-" : string.Join(',', Enumerable.Range(0, on.ReferenceCount).Select(i => on.GetReference(i)));
        return $"{step.Layers.TemporalId}{(step.Layers.LayerSync ? "s" : "")}:{references}";
    }
}

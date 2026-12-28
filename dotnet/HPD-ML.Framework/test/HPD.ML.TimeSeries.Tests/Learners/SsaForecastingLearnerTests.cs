namespace HPD.ML.TimeSeries.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;

public class SsaForecastingLearnerTests
{
    [Fact]
    public void Fit_ReturnsModel()
    {
        var data = TestHelper.SineData(50, period: 12);
        var learner = new SsaForecastingLearner(options: new SsaForecastOptions
        {
            WindowSize = 8, Horizon = 3
        });
        var model = learner.Fit(new LearnerInput(data));
        Assert.NotNull(model);
        Assert.IsType<SsaModelParameters>(model.Parameters);
    }

    [Fact]
    public void Fit_TransformOutputsForecasts()
    {
        var data = TestHelper.SineData(50, period: 12);
        var learner = new SsaForecastingLearner(options: new SsaForecastOptions
        {
            WindowSize = 4, Horizon = 3
        });
        var model = learner.Fit(new LearnerInput(data));
        var output = model.Transform.Apply(TestHelper.SineData(20, period: 12));
        Assert.NotNull(output.Schema.FindByName("Forecast"));
        var forecasts = TestHelper.CollectFloatArray(output, "Forecast");
        Assert.All(forecasts, f => Assert.Equal(3, f.Length));
    }

    [Fact]
    public void Fit_ConfidenceIntervals_LowerLessThanUpper()
    {
        var data = TestHelper.SineData(50, period: 12);
        var learner = new SsaForecastingLearner(options: new SsaForecastOptions
        {
            WindowSize = 4, Horizon = 3, ConfidenceLevel = 0.95f
        });
        var model = learner.Fit(new LearnerInput(data));
        var output = model.Transform.Apply(TestHelper.SineData(20, period: 12));
        var forecasts = TestHelper.CollectFloatArray(output, "Forecast");
        var lowers = TestHelper.CollectFloatArray(output, "LowerBound");
        var uppers = TestHelper.CollectFloatArray(output, "UpperBound");

        // Check post-buffering rows only
        for (int r = 4; r < forecasts.Count; r++)
        {
            for (int h = 0; h < 3; h++)
            {
                Assert.True(lowers[r][h] <= forecasts[r][h] + 1e-5f,
                    $"Row {r}, h={h}: lower {lowers[r][h]} > forecast {forecasts[r][h]}");
                Assert.True(forecasts[r][h] <= uppers[r][h] + 1e-5f,
                    $"Row {r}, h={h}: forecast {forecasts[r][h]} > upper {uppers[r][h]}");
            }
        }
    }

    [Fact]
    public void Fit_ConfidenceIntervals_WidenWithHorizon()
    {
        var data = TestHelper.SineData(50, period: 12);
        var learner = new SsaForecastingLearner(options: new SsaForecastOptions
        {
            WindowSize = 4, Horizon = 5, ConfidenceLevel = 0.95f
        });
        var model = learner.Fit(new LearnerInput(data));
        var output = model.Transform.Apply(TestHelper.SineData(20, period: 12));
        var lowers = TestHelper.CollectFloatArray(output, "LowerBound");
        var uppers = TestHelper.CollectFloatArray(output, "UpperBound");

        // Check a post-buffering row
        int row = 10;
        float width0 = uppers[row][0] - lowers[row][0];
        float width4 = uppers[row][4] - lowers[row][4];
        Assert.True(width4 >= width0 - 1e-5f,
            $"Width at h=4 ({width4}) should be >= width at h=0 ({width0})");
    }

    private static float[] Series(double size, int seed)
    {
        var random = new Random(seed);
        return [.. Enumerable.Range(0, 2000)
            .Select(i => (float)(size * (10 + Math.Sin(i / 4.0) + 0.3 * (random.NextDouble() - 0.5))))];
    }

    private static (List<float[]> Lower, List<float[]> Upper) Ranges(double size, float confidence, int rank, int seen)
    {
        var model = new SsaForecastingLearner(options: new()
        {
            WindowSize = 8, Horizon = 5, ConfidenceLevel = confidence, Rank = rank
        }).Fit(new LearnerInput(InMemoryDataHandle.FromColumns(("Value", Series(size, 1)))));
        var output = model.Transform.Apply(InMemoryDataHandle.FromColumns(("Value", Series(size, seen))));
        return (TestHelper.CollectFloatArray(output, "LowerBound"), TestHelper.CollectFloatArray(output, "UpperBound"));
    }

    private static float[] Widths(double size, float confidence = 0.95f)
    {
        var (lower, upper) = Ranges(size, confidence, rank: 3, seen: 1);
        return [.. upper[^1].Zip(lower[^1], (u, l) => u - l)];
    }

    [Fact]
    public void Ranges_FollowTheSizeOfTheError()
    {
        var small = Widths(1);

        Assert.InRange(Widths(1000)[0] / small[0], 900, 1100);
        Assert.All(small.Zip(small.Skip(1)), pair => Assert.True(pair.Second >= pair.First));
    }

    /// <summary>On values that the model did not see, about as many fall in the range as it says will.</summary>
    [Theory]
    [InlineData(0)] // chosen by the learner, which fits this series worse, and says so with a wider range
    [InlineData(3)]
    public void Ranges_HoldTheNextValue_AsOftenAsAsked(int rank)
    {
        var (lower, upper) = Ranges(1, 0.95f, rank, seen: 2);
        var values = Series(1, 2);

        int inside = Enumerable.Range(7, values.Length - 8)
            .Count(row => values[row + 1] >= lower[row][0] && values[row + 1] <= upper[row][0]);

        Assert.InRange(inside / (double)(values.Length - 8), 0.90, 1.0);
    }

    [Theory]
    [InlineData(0.5f, 0.6745)]
    [InlineData(0.8f, 1.2816)]
    [InlineData(0.975f, 2.2414)]
    [InlineData(0.999f, 3.2905)]
    public void Ranges_FollowTheConfidenceAsked(float confidence, double z)
        => Assert.Equal(z / 1.959964, Widths(1, confidence)[0] / (double)Widths(1)[0], 3);

    [Theory]
    [InlineData(0f)]
    [InlineData(1f)]
    public void AConfidenceThatIsNone_IsRefused(float confidence)
        => Assert.Throws<ArgumentOutOfRangeException>(() => Widths(1, confidence));

    [Fact]
    public void Fit_BufferingPhase_EmptyForecasts()
    {
        var data = TestHelper.SineData(50, period: 12);
        var learner = new SsaForecastingLearner(options: new SsaForecastOptions
        {
            WindowSize = 8, Horizon = 3
        });
        var model = learner.Fit(new LearnerInput(data));
        var output = model.Transform.Apply(TestHelper.SineData(10, period: 12));
        var forecasts = TestHelper.CollectFloatArray(output, "Forecast");
        // First 7 rows (windowSize-1) should have all-zero forecasts
        for (int r = 0; r < 7; r++)
            Assert.All(forecasts[r], f => Assert.Equal(0f, f));
    }

    [Fact]
    public void Fit_ForecastsAreFinite()
    {
        var data = TestHelper.SineData(50, period: 12);
        var learner = new SsaForecastingLearner(options: new SsaForecastOptions
        {
            WindowSize = 4, Horizon = 3
        });
        var model = learner.Fit(new LearnerInput(data));
        var output = model.Transform.Apply(TestHelper.SineData(20, period: 12));
        var forecasts = TestHelper.CollectFloatArray(output, "Forecast");
        Assert.All(forecasts, f => Assert.All(f, v => Assert.True(float.IsFinite(v))));
    }

    [Fact]
    public void Progress_Completes()
    {
        var data = TestHelper.SineData(50);
        var learner = new SsaForecastingLearner(options: new SsaForecastOptions { WindowSize = 4 });
        var observer = new Observer<ProgressEvent>(_ => { });
        learner.Progress.Subscribe(observer);
        learner.Fit(new LearnerInput(data));
        Assert.True(observer.Completed);
    }
}

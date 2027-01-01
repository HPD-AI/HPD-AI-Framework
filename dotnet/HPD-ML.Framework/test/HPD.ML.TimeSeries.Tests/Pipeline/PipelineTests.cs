namespace HPD.ML.TimeSeries.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;

public class PipelineTests
{
    [Fact]
    public void SsaSpike_TrainAndPredict()
    {
        var trainData = TestHelper.SineData(50, period: 12);
        var testData = TestHelper.SineData(20, period: 12, seed: 99);

        var learner = new SsaAnomalyLearner(options: new SsaAnomalyOptions { WindowSize = 4 });
        var model = learner.Fit(new LearnerInput(trainData));
        var predictions = model.Transform.Apply(testData);

        Assert.Equal(20, TestHelper.CountRows(predictions));
        var scores = TestHelper.CollectFloat(predictions, "RawScore");
        Assert.All(scores, s => Assert.True(float.IsFinite(s)));
        var alerts = TestHelper.CollectBool(predictions, "Alert");
        Assert.NotNull(alerts);
    }

    [Fact]
    public void SsaForecast_TrainAndPredict()
    {
        var trainData = TestHelper.SineData(50, period: 12);
        var testData = TestHelper.SineData(20, period: 12, seed: 99);

        var learner = new SsaForecastingLearner(options: new SsaForecastOptions
        {
            WindowSize = 4, Horizon = 3
        });
        var model = learner.Fit(new LearnerInput(trainData));
        var predictions = model.Transform.Apply(testData);

        Assert.Equal(20, TestHelper.CountRows(predictions));
        var forecasts = TestHelper.CollectFloatArray(predictions, "Forecast");
        Assert.All(forecasts, f =>
        {
            Assert.Equal(3, f.Length);
            Assert.All(f, v => Assert.True(float.IsFinite(v)));
        });
    }

    [Fact]
    public void IidSpike_DirectApply()
    {
        var data = TestHelper.SineData(30, period: 6);
        var detector = new IidSpikeDetector();
        var output = detector.Apply(data);

        Assert.Equal(30, TestHelper.CountRows(output));
        var pValues = TestHelper.CollectFloat(output, "PValue");
        Assert.All(pValues, p => Assert.True(float.IsFinite(p)));
    }

    [Fact]
    public void SpectralResidual_DirectApply()
    {
        var data = TestHelper.SineData(128, period: 16);
        var detector = new SpectralResidualDetector(windowSize: 64);
        var output = detector.Apply(data);

        Assert.Equal(128, TestHelper.CountRows(output));
        var scores = TestHelper.CollectFloat(output, "RawScore");
        Assert.All(scores, s => Assert.True(float.IsFinite(s)));
        var magnitudes = TestHelper.CollectFloat(output, "Magnitude");
        Assert.All(magnitudes, m => Assert.True(float.IsFinite(m)));
    }

    [Fact]
    public void StateGoesOn_FromBatchToBatch_AndEachPassStartsAfresh()
    {
        var data = TestHelper.SineData(10_000, period: 12);
        var detector = new IidSpikeDetector(scoreWindowSize: 50);
        var output = detector.Apply(data);
        var whole = TestHelper.CollectFloat(output, "PValue");
        var state = detector.InitializeState();
        var oneByOne = new List<float>();
        using var table = data.ToTable();
        foreach (var batch in table.Batches)
            for (int row = 0; row < batch.Rows; row += 1000)
            {
                using var part = batch.Slice(row, Math.Min(1000, batch.Rows - row));
                (state, var answers) = detector.Process(state, part);
                using (answers)
                    oneByOne.AddRange(answers.ReadSingles("PValue"));
            }

        Assert.Equal(oneByOne, whole);
        Assert.Equal(whole, TestHelper.CollectFloat(output, "PValue"));
    }

    [Fact]
    public void AMissingReading_IsRefused_AndNamed()
    {
        using var data = Table.From(("Value", new float?[] { 1, null, 3 }));

        var error = Assert.Throws<InvalidOperationException>(
            () => TestHelper.CollectFloat(new IidSpikeDetector().Apply(data), "RawScore"));

        Assert.Contains("Row 1 of 'Value' has no value", error.Message);
    }

    [Fact]
    public void ReadingsOfAnyNumberType_AreScored()
    {
        using var data = Table.From(("Value", new[] { 1.0, 2.0, 3.0 }));

        var output = new IidSpikeDetector().Apply(data);

        Assert.Equal([1f, 2f, 3f], TestHelper.CollectFloat(output, "RawScore"));
    }
}

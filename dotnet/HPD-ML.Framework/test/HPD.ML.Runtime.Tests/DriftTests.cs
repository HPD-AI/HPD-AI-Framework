namespace HPD.ML.Runtime.Tests;

using System.Diagnostics.Metrics;
using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.Regression;
using HPD.ML.Transforms;

public class DriftTests : ModelFiles
{
    private static float[] Between(float low, float high)
        => [.. Enumerable.Range(0, 200).Select(i => low + (high - low) * i / 199f)];

    private string Trained(string name = "model")
    {
        var data = InMemoryDataHandle.FromColumns(
            ("Size", Between(0, 20)), ("Price", Between(0, 40)));
        var learner = ITransform.Concatenate("Features", "Size") | ILearner.OrdinaryLeastSquares("Price");
        return Saved(learner.Fit(data), name);
    }

    [Fact]
    public async Task WhatIsAsked_IsComparedWithTraining_InputsAndAnswers()
    {
        await using var models = new ModelRuntime();
        var info = await models.LoadAsync("price", Trained());
        var price = models["price"];

        await price.PredictAsync(Sizes(Between(0, 20)));
        var usual = price.Drift();
        await price.PredictAsync(Sizes(Between(60, 80)));
        var shifted = price.Drift();

        Assert.False(usual.Drifted);
        Assert.Equal(info.Version, usual.Version);
        Assert.Contains(usual.Columns, c => !c.Output && c.Column == "Size" && c.Rows == 200);
        Assert.Contains(shifted.Columns, c => !c.Output && c.Column == "Size" && c.State == DriftState.Drifted);
        Assert.Contains(shifted.Columns, c => c.Output && c.State == DriftState.Drifted);
    }

    [Fact]
    public void AModelMeasuresDrift_WithoutARuntime()
    {
        var model = new HPD.ML.Serialization.Zip.ZipSerializer().Load(new LoadRequest(
            new HPD.ML.Serialization.Zip.ZipFormat(), new System.Buffers.ReadOnlySequence<byte>(File.ReadAllBytes(Trained()))));

        var usual = model.MeasureDrift(Sizes(Between(0, 20)));
        var shifted = model.MeasureDrift(Sizes(Between(60, 80)));

        Assert.False(usual.Drifted);
        Assert.Contains(usual.Columns, c => c.Output && c.State == DriftState.Steady);
        Assert.Contains(shifted.Columns, c => c.Output && c.State == DriftState.Drifted);
    }

    [Fact]
    public async Task OldRows_LeaveTheWindow_AndANewModelStartsOver()
    {
        var clock = new ModelRuntimeTests.Clock();
        await using var models = new ModelRuntime(new() { DriftWindow = TimeSpan.FromHours(12), Time = clock });
        await models.LoadAsync("price", Trained());
        long Rows() => models["price"].Drift().Columns.First(c => c.Column == "Size").Rows;

        await models["price"].PredictAsync(Sizes(Between(0, 20)));
        clock.Advance(TimeSpan.FromHours(6));
        await models["price"].PredictAsync(Sizes(1, 2, 3));
        Assert.Equal(203, Rows());
        clock.Advance(TimeSpan.FromHours(7));
        Assert.Equal(3, Rows());
        clock.Advance(TimeSpan.FromHours(12));
        Assert.Equal(0, Rows());

        await models["price"].PredictAsync(Sizes(1, 2, 3));
        await models.LoadAsync("price", Trained("again"));
        Assert.Equal(0, Rows());
    }

    [Fact]
    public async Task Distances_GoToMetrics_AndCountingCanBeOff()
    {
        await using var models = new ModelRuntime();
        await models.LoadAsync("price", Trained());
        await models["price"].PredictAsync(Sizes(Between(60, 80)));

        var seen = new List<(string Column, double Distance)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter == models.Meter && instrument.Name == "hpd.ml.drift")
                l.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<double>((_, value, tags, _) =>
        {
            foreach (var tag in tags)
                if (tag.Key == "column")
                    seen.Add(((string)tag.Value!, value));
        });
        listener.Start();
        listener.RecordObservableInstruments();

        Assert.Contains(seen, m => m.Column == "Size" && m.Distance > 0.5);

        await using var quiet = new ModelRuntime(new() { DriftWindow = null });
        await quiet.LoadAsync("price", Trained("quiet"));
        await quiet["price"].PredictAsync(Sizes(1));
        Assert.Empty(quiet["price"].Drift().Columns);
    }
}

namespace HPD.ML.EndToEnd.Tests;

using System.Globalization;
using HPD.ML.Abstractions;
using HPD.ML.AnomalyDetection;
using HPD.ML.Core;
using HPD.ML.DataSources;
using HPD.ML.Evaluation;
using HPD.ML.Serialization.Zip;
using HPD.ML.Transforms;

/// <summary>Odd payments in a file, found without labels, and measured with them.</summary>
public sealed class AnomalyJourneyTests : IDisposable
{
    private readonly List<string> _files = [];

    public void Dispose() => _files.ForEach(File.Delete);

    /// <summary>One payment in 50 is a fraud: a large amount, at night. One amount in 40 is missing.</summary>
    private IDataHandle Payments(int seed)
    {
        var random = new Random(seed);
        var lines = Enumerable.Range(0, 2000).Select(i =>
        {
            bool fraud = i % 50 == 9;
            double amount = fraud ? 900 + 600 * random.NextDouble() : 20 + 180 * random.NextDouble();
            double hour = fraud ? 4 * random.NextDouble() : 8 + 12 * random.NextDouble();
            string written = i % 40 == 5 ? "" : amount.ToString("F2", CultureInfo.InvariantCulture);
            return string.Create(CultureInfo.InvariantCulture, $"{written},{hour:F2},{(random.Next(2) == 0 ? "card" : "transfer")},{fraud}");
        });
        string path = Path.GetTempFileName();
        _files.Add(path);
        File.WriteAllLines(path, lines.Prepend("Amount,Hour,Kind,IsFraud"));
        return CsvDataHandle.Create(path);
    }

    private static readonly ILearner Pipeline = ILearner.ReplaceMissing("Amount", ReplacementStrategy.Median)
        | ILearner.OneHotEncode("Kind")
        | ITransform.Concatenate("Features", "Amount", "Hour", "Kind")
        | ILearner.IsolationForest(options: new() { ExpectedShare = 0.02, Seed = 1 });

    [Fact]
    public void Frauds_AreFoundInAnotherFile_AlsoAfterLoading()
    {
        var model = Pipeline.Fit(Payments(seed: 1));
        using var file = new MemoryStream();
        new ZipSerializer().Save(model, SaveContent.All, new ZipFormat(), file);
        file.Position = 0;
        var loaded = new ZipSerializer().Load(new ZipFormat(), file);

        var test = Payments(seed: 2);
        var scored = model.Apply(test);
        var metrics = scored.BinaryMetrics("IsFraud", probabilityColumn: null);

        Assert.InRange(metrics.AUC, 0.99, 1);
        Assert.InRange(metrics.F1Score, 0.85, 1);
        Assert.Equal(TestData.Column<float>(scored, "Score"), TestData.Column<float>(loaded.Apply(test), "Score"));
        Assert.Equal(TestData.Column<bool>(scored, "PredictedLabel"), TestData.Column<bool>(loaded.Apply(test), "PredictedLabel"));

        var one = loaded.PredictOne(("Amount", 1400.0), ("Hour", 2.5), ("Kind", "card"));
        Assert.True(one.GetValue<bool>("PredictedLabel"));
    }

    [Fact]
    public void CrossValidation_Measures()
    {
        var result = CrossValidator.Evaluate(
            Payments(seed: 3), Pipeline, ITransform.BinaryClassificationMetrics("IsFraud", probabilityColumn: null), folds: 4, seed: 1);
        Assert.All(result.Folds, fold => Assert.InRange(TestData.Column<double>(fold.Metrics, "AUC").Single(), 0.98, 1));
    }

    [Fact]
    public void AGapInTheFeatures_SaysWhatToDo()
    {
        var forgotten = ITransform.Concatenate("Features", "Amount", "Hour") | ILearner.IsolationForest();
        var error = Assert.Throws<InvalidOperationException>(() => forgotten.Fit(Payments(seed: 1)));
        Assert.Contains("Row 5: Column 'Features' has a missing value", error.Message);
        Assert.Contains("ILearner.ReplaceMissing", error.Message);
    }
}

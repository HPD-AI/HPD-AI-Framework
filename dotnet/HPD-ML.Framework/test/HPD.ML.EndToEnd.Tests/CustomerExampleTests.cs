namespace HPD.ML.EndToEnd.Tests;

using HPD.ML.Abstractions;
using HPD.ML.BinaryClassification;
using HPD.ML.Core;
using HPD.ML.DataSources;
using HPD.ML.Evaluation;
using HPD.ML.Serialization.Zip;
using HPD.ML.Transforms;

/// <summary>
/// The example that the pipeline was designed around: will a customer leave? It must stay as short as this.
/// </summary>
public sealed class CustomerExampleTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory();

    public void Dispose() => _directory.Delete(recursive: true);

    [Fact]
    public void TrainEvaluateSaveLoadAndPredict_FromACsvFile()
    {
        string trainCsv = WriteCsv("train.csv", rows: 600, seed: 1);
        string testCsv = WriteCsv("test.csv", rows: 300, seed: 2);
        string modelZip = Path.Combine(_directory.FullName, "model.zip");

        var train = IDataHandle.LoadCsv(trainCsv);
        var test = IDataHandle.LoadCsv(testCsv);

        var model = (ILearner.MinMaxNormalize("Age")
                | ILearner.MinMaxNormalize("Income")
                | ILearner.OneHotEncode("City")
                | ITransform.Concatenate("Features", "Age", "Income", "City")
                | ILearner.LogisticRegression("Left"))
            .Fit(train);

        var accuracy = model.Apply(test).BinaryMetrics("Left").Accuracy;

        model.Save(modelZip);
        var loaded = IModel.Load(modelZip);
        var leaver = loaded.PredictOne(("Age", 75f), ("Income", 25_000f), ("City", "Oslo")).Batches[0];
        var stayer = loaded.PredictOne(("Age", 20f), ("Income", 110_000f), ("City", "Paris")).Batches[0];

        Assert.InRange(accuracy, 0.9, 1);
        Assert.Equal(accuracy, loaded.Apply(test).BinaryMetrics("Left").Accuracy);
        Assert.True(leaver.Column<bool>("PredictedLabel")[0]);
        Assert.False(stayer.Column<bool>("PredictedLabel")[0]);
    }

    [Fact]
    public void AMisspelledColumn_FailsBeforeTraining_AndIsNamed()
    {
        var train = IDataHandle.LoadCsv(WriteCsv("train.csv", rows: 20, seed: 1));

        var error = Assert.Throws<InvalidOperationException>(() => (ILearner.MinMaxNormalize("Age")
                | ITransform.Concatenate("Features", "Age", "Incme")
                | ILearner.LogisticRegression("Left"))
            .Fit(train));

        Assert.Contains("step 2", error.Message);
        Assert.Contains("'Incme' is missing", error.Message);
    }

    /// <summary>The operands have their own class here, not ILearner or ITransform.</summary>
    [Fact]
    public void StepsMadeWithNew_AreJoinedToo()
    {
        var data = IDataHandle.LoadCsv(WriteCsv("train.csv", rows: 20, seed: 1));

        ILearner learnerFirst = new MinMaxNormalizeLearner("Age") | new ColumnCopyTransform("Age", "Copy");
        ILearner transformFirst = new ColumnCopyTransform("Age", "Copy") | new MinMaxNormalizeLearner("Age");
        ILearner learners = new MinMaxNormalizeLearner("Age") | new MinMaxNormalizeLearner("Income");
        ITransform transforms = new ColumnCopyTransform("Age", "Copy") | new ColumnRenameTransform("Copy", "Years");

        Assert.All([learnerFirst, transformFirst, learners],
            l => Assert.Equal(2, Assert.IsType<ComposedTransform>(l.Fit(data).Transform).Transforms.Count));
        Assert.NotNull(transforms.GetOutputSchema(data.Schema).Find("Years"));
    }

    /// <summary>Older, poorer customers leave, and customers in Oslo more often. The first decimal income comes late.</summary>
    private string WriteCsv(string name, int rows, int seed)
    {
        string[] cities = ["Paris", "Rome", "Oslo"];
        var random = new Random(seed);
        var lines = new List<string> { "Age,Income,City,Left" };
        for (int i = 0; i < rows; i++)
        {
            int age = random.Next(18, 80);
            double income = random.Next(20_000, 120_000) + (i > 150 ? 0.5 : 0);
            string city = cities[random.Next(3)];
            bool left = age / 80.0 - income / 120_000 + (city == "Oslo" ? 0.4 : 0) + 0.05 * random.NextDouble() > 0.2;
            lines.Add(FormattableString.Invariant($"{age},{income},{city},{left}"));
        }
        string path = Path.Combine(_directory.FullName, name);
        File.WriteAllLines(path, lines);
        return path;
    }
}

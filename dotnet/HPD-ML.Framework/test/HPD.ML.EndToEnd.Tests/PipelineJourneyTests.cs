namespace HPD.ML.EndToEnd.Tests;

using HPD.ML.Abstractions;
using HPD.ML.AnomalyDetection;
using HPD.ML.BinaryClassification;
using HPD.ML.Clustering;
using HPD.ML.Core;
using HPD.ML.DataSources;
using HPD.ML.Evaluation;
using HPD.ML.MulticlassClassification;
using HPD.ML.Regression;
using HPD.ML.Serialization.Zip;
using HPD.ML.Transforms;

/// <summary>Raw columns to predictions through one pipeline, starting from a CSV file.</summary>
public sealed class PipelineJourneyTests : IDisposable
{
    private readonly List<string> _files = [];

    public void Dispose() => _files.ForEach(File.Delete);

    /// <summary>Age and Income are whole numbers, so their columns are int and are normalized in place.</summary>
    private IDataHandle Csv(int rows, int seed)
    {
        string[] cities = ["Paris", "Rome", "Oslo"];
        var random = new Random(seed);
        var lines = new List<string> { "Age,Income,City,Left,Spend,Plan" };
        for (int i = 0; i < rows; i++)
        {
            int age = random.Next(18, 80), income = random.Next(20_000, 120_000);
            string city = cities[random.Next(3)];
            double risk = age / 80.0 - income / 120_000.0 + (city == "Oslo" ? 0.4 : 0);
            lines.Add(FormattableString.Invariant(
                $"{age},{income},{city},{(risk + 0.3 * random.NextDouble() > 0.4 ? "True" : "False")},{income * 0.1 + age},{(income < 50_000 ? 0 : age < 50 ? 1 : 2)}"));
        }
        string path = Path.GetTempFileName();
        _files.Add(path);
        File.WriteAllLines(path, lines);
        var data = CsvDataHandle.Create(path);
        Assert.Equal(typeof(int), data.Schema.FindByName("Age")!.Type.ClrType);
        return data;
    }

    private static ILearner Pipeline(ILearner last)
        => ILearner.MinMaxNormalize("Age")
        | ILearner.MeanVarianceNormalize("Income")
        | ILearner.OneHotEncode("City")
        | ITransform.Concatenate("Features", "Age", "Income", "City")
        | last;

    private static ILearner Last(string name) => name switch
    {
        "LogisticRegression" => ILearner.LogisticRegression("Left"),
        "Svm" => new LinearSvmLearner("Left", options: new() { Seed = 1 }),
        "Perceptron" => new AveragedPerceptronLearner("Left"),
        "Sdca" => new SdcaLearner("Left", options: new() { Seed = 1 }),
        "MulticlassLogisticRegression" => ILearner.MulticlassLogisticRegression("Plan"),
        "NaiveBayes" => ILearner.NaiveBayes("Plan"),
        "Regression" => new OrdinaryLeastSquaresLearner("Spend"),
        "KMeans" => new KMeansLearner(options: new() { NumberOfClusters = 3, Seed = 1 }),
        "Dbscan" => ILearner.Dbscan(0.25),
        "IsolationForest" => ILearner.IsolationForest(options: new() { ExpectedShare = 0.1, Seed = 1 }),
        _ => throw new ArgumentOutOfRangeException(nameof(name))
    };

    public static TheoryData<string> LastSteps
        => ["LogisticRegression", "Svm", "Perceptron", "Sdca", "MulticlassLogisticRegression", "NaiveBayes", "Regression", "KMeans", "Dbscan", "IsolationForest"];

    [Theory]
    [MemberData(nameof(LastSteps))]
    public async Task Pipeline_EqualsTheHandComposedVersion_BitForBit(string last)
    {
        IDataHandle train = Csv(300, seed: 1), validation = Csv(100, seed: 2), test = Csv(100, seed: 3);

        var age = ILearner.MinMaxNormalize("Age").Fit(new LearnerInput(train));
        var step1 = age.Transform.Apply(train);
        var income = ILearner.MeanVarianceNormalize("Income").Fit(new LearnerInput(step1));
        var step2 = income.Transform.Apply(step1);
        var city = ILearner.OneHotEncode("City").Fit(new LearnerInput(step2));
        var join = ITransform.Concatenate("Features", "Age", "Income", "City");
        var features = TransformComposer.Compose(age.Transform, income.Transform, city.Transform, join);
        var predictor = Last(last).Fit(new LearnerInput(features.Apply(train), features.Apply(validation)));
        var byHand = Rows(TransformComposer.Compose(features, predictor.Transform).Apply(test));

        var input = new LearnerInput(train, validation);
        Assert.Equal(byHand, Rows(Pipeline(Last(last)).Fit(input).Apply(test)));
        Assert.Equal(byHand, Rows((await Pipeline(Last(last)).FitAsync(input)).Apply(test)));
    }

    [Fact]
    public void Pipeline_LearnsFromACsvFile()
    {
        var model = Pipeline(ILearner.LogisticRegression("Left")).Fit(Csv(400, seed: 1));
        var metrics = ITransform.BinaryClassificationMetrics("Left").Apply(model.Apply(Csv(200, seed: 2)));
        Assert.InRange(TestData.Column<double>(metrics, "AUC").Single(), 0.9, 1);
    }

    [Theory]
    [InlineData("MulticlassLogisticRegression", 0.95)]
    [InlineData("NaiveBayes", 0.8)]
    public void Pipeline_LearnsSeveralClassesFromACsvFile(string last, double accuracy)
    {
        var model = Pipeline(Last(last)).Fit(Csv(1000, seed: 1));
        var metrics = ITransform.MulticlassMetrics("Plan").Apply(model.Apply(Csv(500, seed: 2)));
        Assert.InRange(TestData.Column<double>(metrics, "MicroAccuracy").Single(), accuracy, 1);
        Assert.InRange(TestData.Column<double>(metrics, "LogLossReduction").Single(), 0.5, 1);
    }

    [Theory]
    [MemberData(nameof(LastSteps))]
    public void PredictOne_EqualsTheBatchResult_WithoutLabels(string last)
    {
        var model = Pipeline(Last(last)).Fit(Csv(300, seed: 1));
        var test = Csv(25, seed: 3);
        string[] outputs = last switch
        {
            "Regression" => ["Score"],
            "Dbscan" => ["PredictedLabel"],
            "KMeans" or "IsolationForest" or "MulticlassLogisticRegression" or "NaiveBayes" => ["PredictedLabel", "Score"],
            _ => ["PredictedLabel", "Score", "Probability"]
        };
        var batch = Rows(model.Apply(test), outputs);

        using var cursor = test.GetCursor(["Age", "Income", "City"]);
        foreach (string expected in batch)
        {
            cursor.MoveNext();
            var predicted = model.PredictOne(
                ("Age", cursor.Current.GetValue<int>("Age")),
                ("Income", cursor.Current.GetValue<int>("Income")),
                ("City", cursor.Current.GetValue<string>("City")));
            Assert.Equal(expected, Row(predicted, outputs));
        }
    }

    /// <summary>The label may even be converted in place by a step, and is still not needed to predict.</summary>
    [Fact]
    public void PredictOne_NeedsNoLabel_WhenAStepConvertsIt()
    {
        var data = InMemoryDataHandle.FromColumns(
            ("X", new[] { 1f, 2f, 3f, 4f }), ("Answer", new[] { "no", "no", "yes", "yes" }));
        var model = (ITransform.ValueToKey("Answer", new Dictionary<string, int> { ["no"] = 0, ["yes"] = 1 })
            | new ColumnRenameTransform("Answer", "Label")
            | ILearner.LogisticRegression("Label", "X", new() { L2Regularization = 0f })).Fit(data);

        Assert.False(model.PredictOne(("X", 1f)).GetValue<bool>("PredictedLabel"));
        Assert.True(model.PredictOne(("X", 4f)).GetValue<bool>("PredictedLabel"));
    }

    [Fact]
    public void SaveAndLoad_GivesTheSamePredictions()
    {
        var model = (ILearner.ReplaceMissing("Age") | Pipeline(ILearner.LogisticRegression("Left"))).Fit(Csv(300, seed: 1));
        var test = Csv(100, seed: 2);

        using var file = new MemoryStream();
        new ZipSerializer().Save(model, SaveContent.All, new ZipFormat(), file);
        file.Position = 0;
        var loaded = new ZipSerializer().Load(new ZipFormat(), file);

        Assert.Equal(Rows(model.Apply(test)), Rows(loaded.Apply(test)));
        var original = (PipelineParameters)model.Parameters;
        var copy = Assert.IsType<PipelineParameters>(loaded.Parameters);
        Assert.Equal(5, copy.Learners.Count);
        Assert.Equal(Learned(original.Learners[1]), Learned(copy.Learners[1]));
        Assert.Equal(Learned(original.Learners[2]), Learned(copy.Learners[2]));
        Assert.Equal(((LinearModelParameters)original.Learners[4]).Weights, ((LinearModelParameters)copy.Learners[4]).Weights);
    }

    [Fact]
    public void CrossValidation_FitsThePreprocessingOnEachFoldsTrainingDataAlone()
    {
        // Every tenth row is an outlier of its own size, so each fold's training data has its own mean.
        var data = InMemoryDataHandle.FromColumns(
            ("X", Enumerable.Range(0, 100).Select(i => i % 10 == 0 ? i * 1000f : i).ToArray()),
            ("Label", Enumerable.Range(0, 100).Select(i => i % 2 == 0).ToArray()));
        var pipeline = ILearner.MeanVarianceNormalize("X") | ILearner.LogisticRegression("Label", "X");

        var result = CrossValidator.Evaluate(data, pipeline, ITransform.BinaryClassificationMetrics(), folds: 5, seed: 7);

        var splits = data.Folds(5, seed: 7);
        var used = result.Folds.Select(f => ((PipelineParameters)f.Model.Parameters).Learners[0]).Select(Learned).ToList();
        Assert.Equal(splits.Select(s => Learned(ILearner.MeanVarianceNormalize("X").Fit(s.Train).Parameters)), used);
        Assert.Equal(5, used.Distinct().Count());
        Assert.DoesNotContain(Learned(ILearner.MeanVarianceNormalize("X").Fit(data).Parameters), used);
    }

    [Fact]
    public void ValidationData_DoesNotChangeThePreprocessing_ButReachesTheLastLearner()
    {
        var train = Csv(300, seed: 1);
        var pipeline = Pipeline(new LinearSvmLearner("Left", options: new() { Seed = 1 }));

        var without = pipeline.Fit(train);
        var with = pipeline.Fit(train, validation: Csv(100, seed: 2));

        var a = ((PipelineParameters)without.Parameters).Learners;
        var b = ((PipelineParameters)with.Parameters).Learners;
        Assert.Equal(Learned(a[0]), Learned(b[0]));
        Assert.Equal(Learned(a[1]), Learned(b[1]));
        Assert.Equal(((OneHotParameters)a[2]).KeyMapping, ((OneHotParameters)b[2]).KeyMapping);
        // An SVM is calibrated only if it gets validation data.
        Assert.IsType<LinearScoringTransform>(((ComposedTransform)without.Transform).Transforms[^1]);
        Assert.IsType<ComposedTransform>(((ComposedTransform)with.Transform).Transforms[^1]);
    }

    /// <summary>A one-hot column is a vector declared by its element type. Each of these copies the rows.</summary>
    [Fact]
    public void AOneHotColumn_CanBeCachedSplitShuffledAndCrossValidated()
    {
        var data = TestData.Categorical(60, seed: 1);
        var encoded = ILearner.OneHotEncode("Colour", outputColumn: "Features").Fit(data).Apply(data);
        var expected = Rows(encoded);

        Assert.Equal(expected, Rows(encoded.Materialize()));
        Assert.Equal(expected, Rows(new CachedDataHandle(encoded)));
        Assert.Equal(expected.Order(), Rows(new ShuffledDataHandle(encoded, seed: 1)).Order());
        var (train, test) = encoded.Split(seed: 1);
        Assert.Equal(expected.Order(), Rows(train.Materialize()).Concat(Rows(test.Materialize())).Order());

        var learner = ILearner.LogisticRegression(options: new() { L2Regularization = 0f });
        var folds = CrossValidator.Evaluate(encoded, learner, ITransform.BinaryClassificationMetrics(), folds: 3, seed: 1).Folds;
        Assert.All(folds, f => Assert.Equal(1.0, TestData.Column<double>(f.Metrics, "Accuracy").Single()));
    }

    /// <summary>What a normalizer learned from a scalar column.</summary>
    private static (double, double) Learned(ILearnedParameters parameters) => parameters switch
    {
        NormalizationParameters p => (Assert.Single(p.Min), Assert.Single(p.Max)),
        MeanVarianceParameters p => (Assert.Single(p.Mean), Assert.Single(p.StdDev)),
        _ => throw new ArgumentException(parameters.GetType().Name)
    };

    private static List<string> Rows(IDataHandle data, string[]? names = null)
    {
        names ??= [.. data.Schema.Columns.Select(c => c.Name)];
        var rows = new List<string>();
        using var cursor = data.GetCursor(names);
        while (cursor.MoveNext())
            rows.Add(Row(cursor.Current, names));
        return rows;
    }

    /// <summary>Exact text: .NET writes floating point so that it reads back to the same bits.</summary>
    private static string Row(IRow row, string[] names)
        => string.Join("|", names.Select(name => row.GetValue<object>(name) switch
        {
            Array a => $"{a.GetType().Name}[{string.Join(",", a.Cast<object>())}]",
            var value => $"{value.GetType().Name}:{value}"
        }));
}

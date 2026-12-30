namespace HPD.ML.Serialization.Zip.Tests;

using System.IO.Compression;
using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.LightGBM;
using HPD.ML.LightGBM.Tests;
using HPD.ML.Transforms;

/// <summary>Models trained with the real LightGBM library, and how their trees are stored.</summary>
public class LightGbmRoundTripTests
{
    public static TheoryData<LightGbmObjective, BoostingType> Cases()
    {
        var cases = new TheoryData<LightGbmObjective, BoostingType>();
        foreach (var objective in Enum.GetValues<LightGbmObjective>())
            foreach (var boosting in Enum.GetValues<BoostingType>())
                cases.Add(objective, boosting);
        return cases;
    }

    /// <summary>Two features, of which the first has missing values and the second zeros.</summary>
    private static IDataHandle Table(LightGbmObjective objective, int seed)
    {
        var random = new Random(seed);
        float[][] features = [.. Enumerable.Range(0, 200).Select(_ => new[]
        {
            random.Next(4) == 0 ? float.NaN : random.NextSingle() * 3,
            random.Next(3) == 0 ? 0 : random.NextSingle() - 0.5f
        })];
        return InMemoryDataHandle.FromColumns(
            ("Inputs", features),
            ("Target", features.Select(x => MathF.Floor((float.IsNaN(x[0]) ? 1 : x[0]) + (x[1] == 0 ? 0.5f : 0)) is var y
                && objective == LightGbmObjective.Binary ? Math.Min(y, 1) : y).ToArray()),
            ("GroupId", Enumerable.Range(0, features.Length).Select(i => i / 10).ToArray()));
    }

    [NativeTheory]
    [MemberData(nameof(Cases))]
    public void TrainedModel_GivesTheSameOutput(LightGbmObjective objective, BoostingType boosting)
    {
        bool forest = boosting == BoostingType.RandomForest;
        var model = new LightGbmLearner("Target", "Inputs", new LightGbmOptions
        {
            Objective = objective, Boosting = boosting, NumberOfIterations = 8, MinDataInLeaf = 5, NumberOfThreads = 1,
            NumberOfClasses = objective == LightGbmObjective.Multiclass ? 4 : null,
            BaggingFraction = forest ? 0.7 : 1, BaggingFrequency = forest ? 1 : 0
        }).Fit(new LearnerInput(Table(objective, seed: 1)));
        var parameters = Assert.IsType<TreeEnsembleParameters>(model.Parameters);
        Assert.Contains(parameters.Ensemble.Trees, t => t.NumLeaves > 1);

        var loaded = RoundTrip.SaveAndLoad(model);

        RoundTrip.AssertSame(model, loaded, Table(objective, seed: 2));
        Assert.Equal(parameters.FeatureImportance, ((TreeEnsembleParameters)loaded.Parameters).FeatureImportance);
    }

    [Fact]
    public void Trees_AreStoredOnce_AndSharedAfterLoading()
    {
        var model = Models.Trees(TreeEnsembleScoringTransform.OutputMode.Regression, 1);
        Assert.Same(model.Parameters, ((TreeEnsembleScoringTransform)model.Transform).Parameters);

        using var stream = new MemoryStream();
        new ZipSerializer().Save(model, SaveContent.All, new ZipFormat(), stream);
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true))
        {
            var components = archive.Entries.Where(e => e.FullName != "manifest.json").Select(e => e.Length).Order().ToList();
            Assert.Equal(2, components.Count);
            Assert.True(components[0] < 50, $"The transform takes {components[0]} bytes.");
        }

        stream.Position = 0;
        var loaded = new ZipSerializer().Load(new ZipFormat(), stream);
        Assert.Same(loaded.Parameters, Assert.IsType<TreeEnsembleScoringTransform>(loaded.Transform).Parameters);
    }

    /// <summary>What the trees decide with, beyond the values that the hand-made models use.</summary>
    [Fact]
    public void MissingValueRoutesAndAveraging_AreKept()
    {
        var routes = Enum.GetValues<MissingValueRoute>();
        var trees = routes.Select(r => new RegressionTree(2, [0], [-1], [~0], [~1], [false], [null], [r], [1, 2])).ToList();
        var parameters = new TreeEnsembleParameters(new TreeEnsemble(trees, 0, 1, averagesTrees: true));
        var loaded = (TreeEnsembleParameters)RoundTrip.SaveAndLoad(new Model(
            new TreeEnsembleScoringTransform(parameters, "Inputs", TreeEnsembleScoringTransform.OutputMode.LogLinkRegression),
            parameters, new Schema([new Column("Inputs", FieldType.Vector<float>(1))]))).Parameters;

        Assert.True(loaded.Ensemble.AveragesTrees);
        Assert.Equal(routes, loaded.Ensemble.Trees.Select(t => Assert.Single(t.MissingValues)));
    }

    /// <summary>The example of the package's README. City is a category, and Importance is not needed to predict.</summary>
    [NativeFact]
    public void PipelineWithACategoryAndWeights_PredictsTheSameAfterLoading()
    {
        string[] names = ["Paris", "Rome", "Oslo", "a city the pipeline does not know"];
        var random = new Random(1);
        var rows = Enumerable.Range(0, 600).Select(_ => (Age: random.Next(18, 80), Income: random.Next(20, 120), City: names[random.Next(4)])).ToArray();
        var data = InMemoryDataHandle.FromColumns(
            ("Age", rows.Select(r => r.Age).ToArray()),
            ("Income", rows.Select(r => r.Income).ToArray()),
            ("City", rows.Select(r => r.City).ToArray()),
            ("Importance", rows.Select(r => 1f + r.Age % 2).ToArray()),
            ("Left", rows.Select(r => r.City == "Rome" ? r.Age > 30 : r.Age > 60).ToArray()));

        var cities = new Dictionary<string, int> { ["Paris"] = 0, ["Rome"] = 1, ["Oslo"] = 2 };
        var learner = ITransform.ValueToKey("City", cities)
            | ITransform.Concatenate("Features", "Age", "Income", "City")
            | ILearner.LightGbmBinaryClassification("Left", options: new LightGbmOptions
            {
                WeightColumn = "Importance",
                CategoricalFeatureIndices = [2] // City
            });
        var model = learner.Fit(data);
        using var file = new MemoryStream();
        new ZipSerializer().Save(model, SaveContent.All, new ZipFormat(), file);
        file.Position = 0;
        var loaded = new ZipSerializer().Load(new ZipFormat(), file);

        foreach (var m in new[] { model, loaded })
        {
            Assert.True(m.PredictOne(("Age", 45), ("Income", 50), ("City", "Rome")).GetValue<bool>("PredictedLabel"));
            Assert.False(m.PredictOne(("Age", 45), ("Income", 50), ("City", "Oslo")).GetValue<bool>("PredictedLabel"));
        }
        (string, object)[] unknown = [("Age", 45), ("Income", 50), ("City", "Lima")];
        Assert.Equal(model.PredictOne(unknown).GetValue<float>("Score"), loaded.PredictOne(unknown).GetValue<float>("Score"));
    }
}

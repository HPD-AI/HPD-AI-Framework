namespace HPD.ML.Evaluation.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;

public class PermutationFeatureImportanceTests
{
    /// <summary>Model that uses F1 as score (ignores F2).</summary>
    private sealed class F1OnlyModel : IModel
    {
        public ITransform Transform { get; } = new F1ScoreTransform();
        public ILearnedParameters Parameters { get; } = new EmptyParams();
        public ModelContract? Contract => null;
    }

    private sealed class EmptyParams : ILearnedParameters;

    private sealed class F1ScoreTransform : ITransform
    {
        public TransformProperties Properties => new();

        public ISchema GetOutputSchema(ISchema inputSchema)
            => inputSchema.MergeHorizontal(
                new SchemaBuilder().AddColumn<double>("Score").Build(),
                ConflictPolicy.LastWriterWins);

        public IDataHandle Apply(IDataHandle input)
        {
            var labels = new List<double>();
            var f1Vals = new List<double>();

            using var cursor = input.GetCursor(["Label", "F1"]);
            while (cursor.MoveNext())
            {
                labels.Add(cursor.Current.GetValue<double>("Label"));
                f1Vals.Add(cursor.Current.GetValue<double>("F1"));
            }

            return InMemoryDataHandle.FromColumns(
                ("Label", labels.ToArray()),
                ("Score", f1Vals.ToArray()));
        }
    }

    private static IDataHandle MakeData()
    {
        var rng = new Random(42);
        int n = 20;
        var labels = new double[n];
        var f1 = new double[n];
        var f2 = new double[n];

        for (int i = 0; i < n; i++)
        {
            f1[i] = rng.NextDouble() * 10;
            f2[i] = rng.NextDouble() * 100; // noise
            labels[i] = f1[i]; // label = f1 exactly
        }

        return TestHelper.Data(
            ("Label", labels),
            ("F1", f1),
            ("F2", f2));
    }

    [Fact]
    public void Compute_ReturnsOneRowPerFeature()
    {
        var data = MakeData();
        var result = PermutationFeatureImportance.Compute(
            new F1OnlyModel(), data,
            new RegressionMetricsTransform(),
            "RSquared", ["F1", "F2"],
            permutations: 2, seed: 42);

        Assert.Equal(2, TestHelper.CountRows(result));
    }

    [Fact]
    public void Compute_OutputHasCorrectSchema()
    {
        var data = MakeData();
        var result = PermutationFeatureImportance.Compute(
            new F1OnlyModel(), data,
            new RegressionMetricsTransform(),
            "RSquared", ["F1"],
            permutations: 1, seed: 42);

        Assert.NotNull(result.Schema.FindByName("FeatureName"));
        Assert.NotNull(result.Schema.FindByName("Importance"));
        Assert.NotNull(result.Schema.FindByName("ImportanceStdDev"));
    }

    [Fact]
    public void Compute_ImportantFeature_HasHigherDrop()
    {
        var data = MakeData();
        var result = PermutationFeatureImportance.Compute(
            new F1OnlyModel(), data,
            new RegressionMetricsTransform(),
            "RSquared", ["F1", "F2"],
            permutations: 3, seed: 42);

        var names = TestHelper.CollectString(result, "FeatureName");
        var drops = TestHelper.CollectDouble(result, "Importance");

        int f1Idx = names.IndexOf("F1");
        int f2Idx = names.IndexOf("F2");

        Assert.True(drops[f1Idx] > drops[f2Idx],
            $"F1 drop ({drops[f1Idx]}) should be > F2 drop ({drops[f2Idx]})");
    }

    [Fact]
    public void Compute_ForAnError_ImportantFeatureIsPositiveToo()
    {
        var result = PermutationFeatureImportance.Compute(
            new F1OnlyModel(), MakeData(), new RegressionMetricsTransform(), "RMSE", ["F1", "F2"], permutations: 3, seed: 42);

        var importances = TestHelper.CollectDouble(result, "Importance");
        // The model is exact, so what is lost is the whole error with F1 shuffled: some units of F1, which goes to 10.
        Assert.InRange(importances[0], 1, 10);
        Assert.Equal(0, importances[1]);
    }

    [Fact]
    public void Compute_GoalTurnsTheSign()
    {
        double Importance(MetricGoal? goal) => TestHelper.CollectDouble(PermutationFeatureImportance.Compute(
            new F1OnlyModel(), MakeData(), new RegressionMetricsTransform(), "RMSE", ["F1"], seed: 42, goal: goal), "Importance")[0];

        Assert.Equal(Importance(null), Importance(MetricGoal.Minimize));
        Assert.Equal(-Importance(null), Importance(MetricGoal.Maximize));
    }

    [Fact]
    public void Compute_WhatIsNotThere_IsAnError()
    {
        IDataHandle Compute(string metric, string column, int permutations = 1, CancellationToken ct = default)
            => PermutationFeatureImportance.Compute(
                new F1OnlyModel(), MakeData(), new RegressionMetricsTransform(), metric, [column], permutations, ct: ct);

        Assert.Contains("no metric 'Rmse'", Assert.Throws<ArgumentException>(() => Compute("Rmse", "F1")).Message);
        Assert.Contains("no column 'F3'", Assert.Throws<ArgumentException>(() => Compute("RMSE", "F3")).Message);
        Assert.Throws<ArgumentOutOfRangeException>(() => Compute("RMSE", "F1", permutations: 0));
        Assert.Throws<OperationCanceledException>(() => Compute("RMSE", "F1", ct: new CancellationToken(canceled: true)));
    }

    [Fact]
    public void Compute_DeterministicWithSeed()
    {
        var data = MakeData();

        var r1 = PermutationFeatureImportance.Compute(
            new F1OnlyModel(), data,
            new RegressionMetricsTransform(),
            "RSquared", ["F1"],
            permutations: 3, seed: 42);

        var r2 = PermutationFeatureImportance.Compute(
            new F1OnlyModel(), data,
            new RegressionMetricsTransform(),
            "RSquared", ["F1"],
            permutations: 3, seed: 42);

        var d1 = TestHelper.CollectDouble(r1, "Importance");
        var d2 = TestHelper.CollectDouble(r2, "Importance");

        Assert.Equal(d1[0], d2[0], 1e-10);
    }

    [Fact]
    public void Compute_SinglePermutation_StdDevZero()
    {
        var data = MakeData();
        var result = PermutationFeatureImportance.Compute(
            new F1OnlyModel(), data,
            new RegressionMetricsTransform(),
            "RSquared", ["F1"],
            permutations: 1, seed: 42);

        var stddevs = TestHelper.CollectDouble(result, "ImportanceStdDev");
        Assert.Equal(0.0, stddevs[0], 1e-10);
    }
}

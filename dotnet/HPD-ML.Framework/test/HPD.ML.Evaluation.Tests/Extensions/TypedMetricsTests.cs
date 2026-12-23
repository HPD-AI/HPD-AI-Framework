namespace HPD.ML.Evaluation.Tests;

using System.Reflection;
using HPD.ML.Abstractions;

public class TypedMetricsTests
{
    private static readonly IDataHandle Binary = TestHelper.BinaryData(
        new[] { true, true, true, false, false, true, false }, [0.9, 0.7, 0.4, 0.6, 0.1, 0.8, 0.45]);

    private static readonly IDataHandle Multiclass = TestHelper.MulticlassData([0, 1, 2, 0], [0, 1, 1, 0],
        [[0.7f, 0.2f, 0.1f], [0.1f, 0.8f, 0.1f], [0.2f, 0.5f, 0.3f], [0.6f, 0.3f, 0.1f]]);

    private static readonly IDataHandle Regression = TestHelper.RegressionData([1, 2, 3, 4, 5], [1.5, 1.8, 3.3, 3.9, 6]);

    private static readonly IDataHandle Clustering = TestHelper.Data(
        ("Label", new[] { 0, 0, 1, 1, 0 }), ("PredictedLabel", new[] { 0, 0, 1, 1, 1 }),
        ("Score", new float[][] { [1, 5], [2, 6], [7, 3], [8, 1], [4, 2] }),
        ("Features", new float[][] { [0, 0], [0, 1], [5, 5], [6, 5], [4, 4] }));

    private static readonly IDataHandle Ranking = TestHelper.RankingData(
        ["a", "a", "a", "b", "b", "b"], [2, 0, 1, 0, 1, 3], [0.5, 0.9, 0.1, 0.8, 0.3, 0.6]);

    /// <summary>Every metric transform, with its typed counterpart on the same data and settings.</summary>
    private static readonly (ITransform Transform, IDataHandle Data, object Typed)[] Pairs =
    [
        (ITransform.BinaryClassificationMetrics(), Binary, Binary.BinaryMetrics()),
        (ITransform.MulticlassMetrics(), Multiclass, Multiclass.MulticlassMetrics()),
        (ITransform.RegressionMetrics(featureCount: 1), Regression, Regression.RegressionMetrics(featureCount: 1)),
        (ITransform.ClusteringMetrics(), Clustering, Clustering.ClusteringMetrics()),
        (ITransform.RankingMetrics(), Ranking, Ranking.RankingMetrics()),
    ];

    public static TheoryData<Type> MetricTransforms => [.. typeof(EvaluationExtensions).Assembly.GetTypes()
        .Where(t => t.IsAssignableTo(typeof(ITransform)) && t.Name.EndsWith("MetricsTransform"))];

    [Theory]
    [MemberData(nameof(MetricTransforms))]
    public void EveryMetricColumn_HasAPropertyWithItsValue(Type transformType)
    {
        var (transform, data, typed) = Assert.Single(Pairs, p => p.Transform.GetType() == transformType);
        var metrics = transform.Apply(data);
        var columns = metrics.Schema.Columns.Select(c => c.Name).ToList();
        Assert.Equal(transform.GetOutputSchema(data.Schema).Columns.Select(c => c.Name), columns);

        foreach (var column in columns)
        {
            // Ranking has a column per truncation level, such as NDCG@5.
            var parts = column.Split('@');
            var property = typed.GetType().GetProperty(parts[0]);
            Assert.True(property is not null, $"{typed.GetType().Name} has no property for metric column '{column}'.");

            var value = property.GetValue(typed)!;
            Assert.Equal(TestHelper.ReadMetric(metrics, column),
                parts.Length == 1 ? value : ((IReadOnlyDictionary<int, double>)value)[int.Parse(parts[1])]);
        }

        Assert.Equal(columns.Select(c => c.Split('@')[0]).Distinct().Order(),
            typed.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance).Select(p => p.Name).Order());
    }

    [Fact]
    public void Binary_PassesEveryArgument()
    {
        var renamed = TestHelper.Data(("L", new[] { true, false, true }), ("P", new[] { 0.9, 0.6, 0.3 }),
            ("S", new[] { 3.0, 2.0, 1.0 }), ("D", new[] { true, false, true }));

        Assert.Equal(1.0, renamed.BinaryMetrics("L", "P", "S", "D").Accuracy);
        Assert.Equal(0.5, renamed.BinaryMetrics("L", "P", "S", "D").AUC);
        Assert.Equal(2 / 3.0, renamed.BinaryMetrics("L", "P", "S", threshold: 0.7).Accuracy);
        Assert.Throws<ArgumentOutOfRangeException>(() => renamed.BinaryMetrics("L", "P", "S", threshold: 2));
    }

    [Fact]
    public void Multiclass_PassesEveryArgument()
    {
        var renamed = TestHelper.Data(("L", new[] { 0, 1 }), ("D", new[] { 0, 0 }), ("S", new float[][] { [1, 0], [0.5f, 0.5f] }));
        var metrics = renamed.MulticlassMetrics("L", "D", "S");

        Assert.Equal(0.5, metrics.MicroAccuracy);
        Assert.True(metrics.LogLoss > 0); // zero without scores
    }

    [Fact]
    public void Regression_PassesEveryArgument()
    {
        var renamed = TestHelper.Data(("L", new[] { 1.0, 2, 3, 4 }), ("S", new[] { 1.0, 2, 3, 5 }));

        Assert.Equal(0.25, renamed.RegressionMetrics("L", "S").MAE);
        Assert.NotEqual(renamed.RegressionMetrics("L", "S").AdjustedRSquared,
            renamed.RegressionMetrics("L", "S", featureCount: 2).AdjustedRSquared);
    }

    [Fact]
    public void Clustering_PassesEveryArgument()
    {
        var renamed = TestHelper.Data(("L", new[] { 0, 1 }), ("D", new[] { 0, 1 }),
            ("S", new float[][] { [1, 9], [9, 3] }), ("F", new float[][] { [0], [10] }));
        var metrics = renamed.ClusteringMetrics("L", "D", "S", "F");

        Assert.Equal(1.0, metrics.NormalizedMutualInformation, 10);
        Assert.Equal(2.0, metrics.AverageDistance);
        var spread = TestHelper.Data(("Label", new[] { 0, 0, 1, 1 }), ("PredictedLabel", new[] { 0, 0, 1, 1 }),
            ("F", new float[][] { [0], [1], [10], [11] }));
        Assert.True(spread.ClusteringMetrics(featuresColumn: "F").DaviesBouldinIndex > 0); // zero without features
    }

    [Fact]
    public void Ranking_PassesEveryArgument()
    {
        var renamed = TestHelper.Data(("G", new[] { 1, 1, 2 }), ("L", new[] { 0.0, 1, 1 }), ("S", new[] { 2.0, 1, 1 }));
        var metrics = renamed.RankingMetrics("L", "S", "G", [1, 2]);

        Assert.Equal([1, 2], metrics.NDCG.Keys.Order());
        Assert.Equal([1, 2], metrics.DCG.Keys.Order());
        Assert.Equal(0.5, metrics.NDCG[1]); // only the second group has its best row first
    }
}

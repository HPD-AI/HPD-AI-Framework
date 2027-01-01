namespace HPD.ML.Evaluation.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;

public class ClusteringMetricsTransformTests
{
    [Fact]
    public void Apply_PerfectClustering_NMI_One()
    {
        var data = TestHelper.Data(
            ("Label", new int[] { 0, 0, 1, 1 }),
            ("PredictedLabel", new int[] { 0, 0, 1, 1 }),
            ("Score", new float[][] { [0f], [0f], [0f], [0f] }),
            ("Features", new float[][] { [0f, 0f], [1f, 0f], [10f, 0f], [11f, 0f] }));

        var transform = new ClusteringMetricsTransform();
        var metrics = transform.Apply(data);

        Assert.Equal(1.0, TestHelper.ReadMetric(metrics, "NormalizedMutualInformation"), 1e-10);
    }

    [Fact]
    public void Apply_RandomClustering_LowNMI()
    {
        var data = TestHelper.Data(
            ("Label", new int[] { 0, 0, 1, 1 }),
            ("PredictedLabel", new int[] { 0, 1, 0, 1 }),
            ("Score", new float[][] { [0f], [0f], [0f], [0f] }),
            ("Features", new float[][] { [0f, 0f], [1f, 0f], [10f, 0f], [11f, 0f] }));

        var transform = new ClusteringMetricsTransform();
        var metrics = transform.Apply(data);

        Assert.True(TestHelper.ReadMetric(metrics, "NormalizedMutualInformation") < 1.0);
    }

    [Fact]
    public void Apply_WithScoreArray_ComputesAvgDistance()
    {
        var data = TestHelper.Data(
            ("Label", new int[] { 0, 1 }),
            ("PredictedLabel", new int[] { 0, 1 }),
            ("Score", new float[][] { [1.0f, 5.0f], [2.0f, 3.0f] }),
            ("Features", new float[][] { [0f, 0f], [10f, 0f] }));

        var transform = new ClusteringMetricsTransform();
        var metrics = transform.Apply(data);

        // Min distances: 1.0 and 2.0 → avg = 1.5
        Assert.Equal(1.5, TestHelper.ReadMetric(metrics, "AverageDistance"), 1e-10);
    }

    [Fact]
    public void Apply_WithFeatures_ComputesDBI()
    {
        // Two tight, well-separated clusters
        var data = TestHelper.Data(
            ("Label", new int[] { 0, 0, 0, 1, 1, 1 }),
            ("PredictedLabel", new int[] { 0, 0, 0, 1, 1, 1 }),
            ("Score", new float[][] { [0f], [0f], [0f], [0f], [0f], [0f] }),
            ("Features", new float[][] {
                [0f, 0f], [0.1f, 0f], [-0.1f, 0f],
                [100f, 0f], [100.1f, 0f], [99.9f, 0f] }));

        var transform = new ClusteringMetricsTransform();
        var metrics = transform.Apply(data);

        double dbi = TestHelper.ReadMetric(metrics, "DaviesBouldinIndex");
        Assert.True(dbi > 0, "DBI should be > 0");
        Assert.True(double.IsFinite(dbi));
    }

    [Fact]
    public void Apply_DBI_WellSeparated_LowValue()
    {
        // Very tight clusters, very far apart → DBI should be small
        var data = TestHelper.Data(
            ("Label", new int[] { 0, 0, 1, 1 }),
            ("PredictedLabel", new int[] { 0, 0, 1, 1 }),
            ("Score", new float[][] { [0f], [0f], [0f], [0f] }),
            ("Features", new float[][] {
                [0f, 0f], [0.001f, 0f],
                [1000f, 0f], [1000.001f, 0f] }));

        var transform = new ClusteringMetricsTransform();
        var metrics = transform.Apply(data);

        double dbi = TestHelper.ReadMetric(metrics, "DaviesBouldinIndex");
        Assert.True(dbi < 0.01, $"DBI should be very small for well-separated clusters, got {dbi}");
    }

    [Fact]
    public void ComputeNmi_IdenticalPartitions_ReturnsOne()
    {
        double nmi = ClusteringMetricsTransform.ComputeNmi([0, 0, 1, 1], [0, 0, 1, 1]);
        Assert.Equal(1.0, nmi, 1e-10);
    }

    [Fact]
    public void ComputeNmi_IndependentPartitions_ReturnsLow()
    {
        double nmi = ClusteringMetricsTransform.ComputeNmi(
            [0, 0, 1, 1], [0, 1, 0, 1]);
        Assert.True(nmi <= 0.5, $"NMI should be low for independent partitions, got {nmi}");
    }

    [Fact]
    public void GetOutputSchema_HasAllColumns()
    {
        var transform = new ClusteringMetricsTransform();
        var schema = transform.GetOutputSchema(
            new DataSchema(new DataField("dummy", DataType.Float32)));

        foreach (var name in new[] { "NormalizedMutualInformation", "AverageDistance", "DaviesBouldinIndex" })
            Assert.NotNull(schema.Find(name));
    }

    private static readonly float[][] TwoPairsAndOneFarAway = [[0, 0], [0, 1], [10, 0], [10, 1], [500, 500]];

    private static Table Clusters(uint[] clusters, bool told)
    {
        var schema = new DataSchema(
            new("Label", DataType.Int32),
            new("Features", DataType.Vector(DataType.Float32, 2)),
            new("PredictedLabel", DataType.UInt32, told ? AnnotationSet.Empty.With("role:NoiseLabel", 0) : AnnotationSet.Empty));
        return Table.From(schema, [new ColumnBatch(schema,
        [
            ColumnData.From<int>([1, 1, 2, 2, 0]), ColumnData.FromArray(TwoPairsAndOneFarAway), ColumnData.From<uint>(clusters)
        ])]);
    }

    [Fact]
    public void Noise_IsNotACluster_IfTheModelOrTheCallerSaysSo()
    {
        uint[] clusters = [1, 1, 2, 2, 0];

        // Each pair is 0.5 from its middle, and the middles are 10 apart.
        Assert.Equal(0.1, Clusters(clusters, told: true).ClusteringMetrics().DaviesBouldinIndex, 1e-9);
        Assert.Equal(0.1, Clusters(clusters, told: false).ClusteringMetrics(noiseLabel: 0).DaviesBouldinIndex, 1e-9);
        // Without a word, zero is a cluster like any other.
        Assert.NotEqual(0.1, Clusters(clusters, told: false).ClusteringMetrics().DaviesBouldinIndex, 1e-3);
        // Noise that is one of the known groups is a right answer.
        Assert.Equal(1, Clusters(clusters, told: true).ClusteringMetrics().NormalizedMutualInformation, 1e-9);
    }

    [Fact]
    public void WhatCannotBeMeasured_IsNaN()
    {
        Assert.Equal(double.NaN, Clusters([1, 1, 2, 2, 0], told: true).ClusteringMetrics().AverageDistance);
        Assert.Equal(double.NaN, Clusters([1, 1, 1, 1, 0], told: true).ClusteringMetrics().DaviesBouldinIndex);
        Assert.Equal(double.NaN, Clusters([0, 0, 0, 0, 0], told: true).ClusteringMetrics().DaviesBouldinIndex);
        Assert.Equal(double.NaN, Clusters([1, 1, 2, 2, 0], told: true).ClusteringMetrics(featuresColumn: "None").DaviesBouldinIndex);
    }

    [Fact]
    public void AModelWithDistances_IsMeasuredAsBefore()
    {
        var one = TestHelper.Data(("Label", new[] { 0, 1 }), ("PredictedLabel", new[] { 1u, 1u }),
            ("Score", new float[][] { [1], [2] }), ("Features", new float[][] { [0], [3] })).ClusteringMetrics();
        Assert.Equal((1.5, 0.0), (one.AverageDistance, one.DaviesBouldinIndex));
    }
}

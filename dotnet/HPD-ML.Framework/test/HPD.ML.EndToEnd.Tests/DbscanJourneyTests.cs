namespace HPD.ML.EndToEnd.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Clustering;
using HPD.ML.Core;
using HPD.ML.Evaluation;
using HPD.ML.Serialization.Zip;
using HPD.ML.Transforms;

public class DbscanJourneyTests
{
    /// <summary>A ring around a full disc, which KMeans cannot tell apart, and 5% of the rows far away. The second feature has another unit.</summary>
    private static IDataHandle Ring(int seed)
    {
        var random = new Random(seed);
        var labels = Enumerable.Range(0, 2000).Select(i => i % 20 == 0 ? 0 : 1 + i % 2).ToArray();
        var features = Array.ConvertAll(labels, label =>
        {
            double angle = 2 * Math.PI * random.NextDouble();
            double from = label switch { 0 => 10, 1 => 0, _ => 4 }, size = label switch { 0 => 5, 1 => 1.5, _ => 0.4 };
            double far = from + size * random.NextDouble();
            return new[] { (float)(far * Math.Cos(angle)), (float)(1000 * far * Math.Sin(angle)) };
        });
        return InMemoryDataHandle.FromColumns(("Features", features), ("Label", labels));
    }

    [Fact]
    public void ARingAroundADisc_IsFound_AndMeasured_AlsoAfterLoading()
    {
        var data = Ring(1);
        var normalize = ILearner.MeanVarianceNormalize("Features");
        double radius = normalize.Fit(data).Apply(data).NeighborDistances()[(int)(0.95 * 2000) - 1];
        ILearner Pipeline(ILearner last) => ILearner.MeanVarianceNormalize("Features") | last;
        var model = Pipeline(ILearner.Dbscan(radius)).Fit(data);

        var found = (DbscanParameters)((PipelineParameters)model.Parameters).Learners[1];
        Assert.InRange(found.NoiseRowCount, 50, 110);

        var test = Ring(2);
        var scored = model.Apply(test);
        var metrics = scored.ClusteringMetrics();
        Assert.InRange(metrics.NormalizedMutualInformation, 0.9, 1);
        Assert.Equal(double.NaN, metrics.AverageDistance);
        Assert.True(metrics.DaviesBouldinIndex > 0);
        var threeMiddles = Pipeline(ILearner.KMeans(options: new() { NumberOfClusters = 3, Seed = 1 })).Fit(data).Apply(test).ClusteringMetrics();
        Assert.True(threeMiddles.NormalizedMutualInformation < 0.7);
        Assert.True(threeMiddles.AverageDistance > 0);

        using var file = new MemoryStream();
        new ZipSerializer().Save(model, SaveContent.All, new ZipFormat(), file);
        file.Position = 0;
        var loaded = new ZipSerializer().Load(new ZipFormat(), file);
        Assert.Equal(TestData.Column<uint>(scored, "PredictedLabel"), TestData.Column<uint>(loaded.Apply(test), "PredictedLabel"));
    }

    /// <summary>The example in the README of the package.</summary>
    [Fact]
    public void TheReadmeExample_Works()
    {
        var trips = InMemoryDataHandle.FromColumns(("Features", new float[][]
        {
            [1.0f, 1.0f], [1.2f, 1.1f], [0.9f, 1.2f], [1.1f, 0.8f], [1.3f, 1.3f],
            [5.0f, 4.0f], [5.2f, 4.1f], [5.1f, 3.8f], [4.8f, 4.2f], [5.3f, 3.9f],
            [9.0f, 0.5f]
        }));

        var model = ILearner.Dbscan(radius: 0.5, options: new DbscanOptions { MinimumNeighbors = 4 }).Fit(trips);
        var result = model.Apply(trips);

        Assert.Equal([1u, 1u, 1u, 1u, 1u, 2u, 2u, 2u, 2u, 2u, 0u], TestData.Column<uint>(result, "PredictedLabel"));
        var found = (DbscanParameters)model.Parameters;
        Assert.Equal((2, 1), (found.ClusterCount, found.NoiseRowCount));
        Assert.Equal(1u, model.PredictOne(("Features", new float[] { 1.1f, 1.4f })).GetValue<uint>("PredictedLabel"));

        double[] distances = trips.NeighborDistances(minimumNeighbors: 4);
        Assert.Equal(0.5, distances[(int)(0.9 * distances.Length)], 0.01);

        var data = trips;
        var kMeans = (ILearner.MeanVarianceNormalize("Features")
            | ILearner.KMeans("Features", new KMeansOptions { NumberOfClusters = 3, Seed = 1 }))
            .Fit(data);
        Assert.Equal(3, TestData.Column<uint>(kMeans.Apply(data), "PredictedLabel").Distinct().Count());
    }
}

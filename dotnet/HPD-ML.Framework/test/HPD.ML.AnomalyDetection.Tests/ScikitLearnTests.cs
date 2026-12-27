namespace HPD.ML.AnomalyDetection.Tests;

using HPD.ML.Evaluation;

/// <summary>
/// The random numbers differ from scikit-learn's, so the results are compared for many trees and as a whole.
/// </summary>
public class ScikitLearnTests
{
    private static readonly double[] Roots = [.. new[] { 2, 3, 5, 7, 11, 13 }.Select(p => Math.Sqrt(p))];

    // Numbers that look random and that Python computes too.
    private static double Even(int row, int column) => (row + 1) * Roots[column] - Math.Floor((row + 1) * Roots[column]);
    private static double Normal(int row, int column)
        => Math.Sqrt(-2 * Math.Log(Even(row, 2 * column) + 1e-9)) * Math.Cos(2 * Math.PI * Even(row, 2 * column + 1));

    /// <summary>One cloud, and every twentieth row four times as far from its middle.</summary>
    private static (double[], bool) Far(int i)
    {
        double by = i % 20 == 7 ? 4 : 1;
        return ([by * Normal(i, 0), by * Normal(i, 1)], by > 1);
    }

    /// <summary>Two clouds, and every twenty-fifth row between them.</summary>
    private static (double[], bool) Groups(int i)
    {
        bool odd = i % 25 == 3;
        double middle = odd ? 0 : i % 2 == 0 ? 8 : -8;
        return ([middle + Normal(i, 0), middle + Normal(i, 1)], odd);
    }

    /// <summary>A cloud, a constant, three whole numbers, a large range, and another cloud.</summary>
    private static (double[], bool) Mixed(int i)
    {
        bool odd = i % 30 == 11;
        return ([Normal(i, 0), 5, Math.Floor(3 * Even(i, 2)), 1000 * Even(i, 3) + (odd ? 1500 : 0), Normal(i, 2) * (odd ? 3 : 1)], odd);
    }

    /// <summary>
    /// For 300 rows, from scikit-learn 1.10.0: the mean of -IsolationForest(n_estimators=1000, random_state=k)
    /// .fit(X).score_samples(X) for k = 0 to 4, of every 13th row; roc_auc_score of that mean; and the range of the AUC
    /// that 20 forests of 100 trees have.
    /// </summary>
    public static TheoryData<string, double, double, double, double[]> Cases => new()
    {
        { "far", 0.9963, 0.9932, 0.9979, [
            0.4007, 0.4149, 0.4082, 0.3843, 0.3728, 0.3926, 0.3866, 0.4175, 0.3833, 0.3738, 0.4036, 0.3842,
            0.5871, 0.4046, 0.3892, 0.4865, 0.4432, 0.3893, 0.4119, 0.6336, 0.4732, 0.4059, 0.3753, 0.4028] },
        { "groups", 0.9809, 0.9742, 0.9864, [
            0.4380, 0.4660, 0.4512, 0.4285, 0.4160, 0.4457, 0.6178, 0.4760, 0.4298, 0.4147, 0.4594, 0.4276,
            0.6465, 0.4657, 0.4349, 0.5581, 0.5038, 0.4334, 0.4812, 0.4371, 0.5388, 0.4529, 0.4198, 0.4556] },
        { "mixed", 0.9955, 0.9821, 0.9976, [
            0.4544, 0.4969, 0.4105, 0.4128, 0.4182, 0.4092, 0.4954, 0.4569, 0.4637, 0.4658, 0.4598, 0.4679,
            0.5617, 0.4593, 0.4484, 0.5044, 0.5119, 0.6824, 0.4567, 0.4347, 0.5007, 0.4621, 0.4231, 0.4488] },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void ScoresAndAuc_AreThoseOfScikitLearn(string name, double auc, double least, double greatest, double[] expected)
    {
        var rows = Enumerable.Range(0, 300).Select(i => name switch { "far" => Far(i), "groups" => Groups(i), _ => Mixed(i) }).ToList();
        var data = TestHelper.Data(
            ("Features", rows.Select(r => Array.ConvertAll(r.Item1, v => (float)v)).ToArray()),
            ("IsOdd", rows.Select(r => r.Item2).ToArray()));
        double Auc(IsolationForestOptions options)
            => data.Fit(options).Transform.Apply(data).BinaryMetrics("IsOdd", probabilityColumn: null).AUC;

        var many = new IsolationForestOptions { NumberOfTrees = 5000, Seed = 1 };
        var scores = data.Fit(many).Scores(data).Where((_, i) => i % 13 == 0).Select(s => (double)s).ToArray();

        Assert.True(Correlation(expected, scores) > 0.999, $"The correlation is {Correlation(expected, scores)}.");
        // Not closer, because scikit-learn estimates the harmonic numbers. See IsolationTree.AveragePathLength.
        Assert.All(expected.Zip(scores), pair => Assert.Equal(pair.First, pair.Second, 0.01));
        Assert.Equal(auc, Auc(many), 0.002);
        for (int seed = 0; seed < 10; seed++)
            Assert.InRange(Auc(new() { Seed = seed }), least - 0.005, Math.Min(1, greatest + 0.005));
    }

    private static double Correlation(double[] a, double[] b)
    {
        double meanA = a.Average(), meanB = b.Average();
        return a.Zip(b).Sum(p => (p.First - meanA) * (p.Second - meanB))
            / Math.Sqrt(a.Sum(v => (v - meanA) * (v - meanA)) * b.Sum(v => (v - meanB) * (v - meanB)));
    }
}

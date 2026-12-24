namespace HPD.ML.Clustering.Tests;

using HPD.ML.Abstractions;

public class DbscanScikitLearnTests
{
    private static readonly double[] Roots = [.. new[] { 2, 3, 5, 7, 11, 13 }.Select(p => Math.Sqrt(p))];

    // Numbers that look random and that Python computes too.
    private static double Even(int row, int column) => (row + 1) * Roots[column] - Math.Floor((row + 1) * Roots[column]);

    /// <summary>Two crescents that reach into each other, and every tenth row anywhere.</summary>
    private static double[] Moons(int i)
    {
        if (i % 10 == 3)
            return [4 * Even(i, 0) - 1.5, 2.5 * Even(i, 1) - 1];
        double angle = Math.PI * Even(i, 0), away = .12 * (Even(i, 1) - .5);
        return i % 2 == 0
            ? [Math.Cos(angle) + away, Math.Sin(angle) + away]
            : [1 - Math.Cos(angle) + away, .5 - Math.Sin(angle) + away];
    }

    /// <summary>Whole numbers, so that many rows are equal, and many exactly one radius apart.</summary>
    private static double[] Grid(int i) => [Math.Floor(12 * Even(i, 0)), Math.Floor(12 * Even(i, 1))];

    /// <summary>Three groups with 12 features, and every eighth row wide of its group.</summary>
    private static double[] Groups(int i)
    {
        double Middle(int feature) => feature % 3 == i % 3 ? 6 : 0;
        return [
            .. Enumerable.Range(0, 6).Select(f => Middle(f) + 4 * Even(i, f) * (i % 8 == 5 ? 3 : 1)),
            .. Enumerable.Range(0, 6).Select(f => Middle(f) + 4 * (Even(i, f) + Even(i, (f + 1) % 6)) / 2)];
    }

    /// <summary>
    /// From scikit-learn 1.10.0, DBSCAN(eps, min_samples).fit(X) with X in float32. One character per row: the number of
    /// the cluster of a core point, a letter for a border point, and a dot for noise.
    /// </summary>
    public static TheoryData<string, double, int, string> Cases => new()
    {
        { "moons", 0.2, 6,
            "121.1212121212121212121.121212121.121212121.1212121212121212121.1212121212121212" +
            "121.121212121.121212121.121212121.1212121211121212121.1212121211121212121.121212" +
            "121.121212121a1212121211121212121.121b121212121212121.121212121.121212121.121212" },
        { "grid", 1, 4,
            "....................bcd..e1bcd..e............................bcd..ea............" +
            ".....................a234..5a." },
        { "grid", 1.4142135623730951, 5,
            "1234312153..121531.1234.121acaea2a12353121234a12153..121531.1234.1211b153aa12353" +
            "121234a121" },
        { "groups", 4, 6,
            "12312.1231231.3123123.2312312.1231231.3123123.2312312.1231231.3123123.2312312.12" +
            "31231.3123123.2312312.1231231.3123123.2312312.1231231.3123123.2312312.1b31231.31" +
            "23123.2312312.1231231.3123123.2312312.1231231.3123123.2312312.1231231.3123123.23" },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void CorePointsAndNoise_AreThoseOfScikitLearn(string name, double radius, int minimumNeighbors, string expected)
    {
        var rows = Enumerable.Range(0, expected.Length)
            .Select(i => name switch { "moons" => Moons(i), "grid" => Grid(i), _ => Groups(i) })
            .Select(row => Array.ConvertAll(row, v => (float)v)).ToArray();
        var data = TestHelper.Data(("Features", rows));

        var model = ILearner.Dbscan(radius, options: new() { MinimumNeighbors = minimumNeighbors }).Fit(new LearnerInput(data));

        var found = TestHelper.CollectUInt(model.Transform.Apply(data), "PredictedLabel");
        Assert.Equal(expected.Select(c => c == '.'), found.Select(cluster => cluster == 0));

        var parameters = (DbscanParameters)model.Parameters;
        var cores = Enumerable.Range(0, rows.Length).Where(i => char.IsDigit(expected[i])).ToList();
        Assert.Equal(cores.SelectMany(i => rows[i]), parameters.CorePoints.ToArray());
        Assert.Equal(cores.Select(i => found[i]), parameters.CoreClusters.ToArray());

        // The same clusters, but perhaps with other numbers.
        var pairs = cores.Select(i => (expected[i], found[i])).Distinct().ToList();
        Assert.Equal(expected.Where(char.IsDigit).Distinct().Count(), pairs.Count);
        Assert.Equal(parameters.ClusterCount, pairs.Select(p => p.Item2).Distinct().Count());
        Assert.Equal(pairs.Count, parameters.ClusterCount);
    }
}

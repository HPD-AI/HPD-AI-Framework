namespace HPD.ML.MulticlassClassification.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>Data for the tests, and what a user reads from a result.</summary>
internal static class Samples
{
    // Made in Python: classes i % 3 around (0, 0, 1), (1, 0.5, 0) and (0.5, 1.5, -0.5), with normal noise of
    // numpy.random.default_rng(5), rounded to quarters so that float holds them exactly.
    public static readonly float[][] X =
    [
        [-0.75f, -1.25f, 0.75f], [1.5f, 1.75f, 0f], [-0f, 0.75f, 0.25f], [1.75f, 0.25f, -0.25f], [0f, 2f, 0.25f], [-1.25f, 1.5f, -1.75f],
        [-0.75f, -0.5f, 0.25f], [1.5f, 0.5f, -0.5f], [1f, 2.25f, -2.25f], [-0.25f, -1f, 0.75f], [-0.25f, 0.5f, -0f], [0.25f, 0.5f, -1f],
        [-1f, -1.25f, 1.25f], [-0f, 1.75f, 0.75f], [-1.5f, 1.75f, -1.5f], [0f, 0f, -1f], [0.75f, 0.25f, 1f], [-0.75f, 2.25f, -1.5f],
        [-0.25f, -0.75f, 2.5f], [1.5f, 3f, 0.75f], [1.25f, 2.25f, -1f], [-0f, 1.25f, 0.5f], [1.25f, 0.5f, 0.5f], [0.25f, 1.25f, -0.25f]
    ];

    public static readonly int[] Y = [.. Enumerable.Range(0, X.Length).Select(i => i % 3)];

    /// <summary>Three rows to ask about.</summary>
    public static readonly float[][] Asked = [[0f, 0f, 0f], [2f, -1f, 0.5f], [-1f, 3f, 1f]];

    public static InMemoryDataHandle Rows(Array features, Array labels)
        => InMemoryDataHandle.FromColumns(("Features", features), ("Label", labels));

    public static IDataHandle Asking(Array features) => InMemoryDataHandle.FromColumns(("Features", features));

    public static InMemoryDataHandle Of(int[] classes)
        => Rows(X.Where((_, i) => classes.Contains(Y[i])).ToArray(), Y.Where(classes.Contains).ToArray());

    /// <summary>Many rows of overlapping classes.</summary>
    public static InMemoryDataHandle Many(int rows, int features, int classes, int seed = 1)
    {
        var random = new Random(seed);
        var x = new float[rows][];
        var y = new int[rows];
        for (int i = 0; i < rows; i++)
        {
            y[i] = random.Next(classes);
            x[i] = [.. Enumerable.Range(0, features).Select(f => random.NextSingle() * 2 + (f % classes == y[i] ? 0.5f : 0))];
        }
        return Rows(x, y);
    }

    public static List<T> Column<T>(IDataHandle data, string name)
    {
        var values = new List<T>();
        using var cursor = data.GetCursor([name]);
        while (cursor.MoveNext())
            values.Add(cursor.Current.GetValue<T>(name));
        return values;
    }

    public static float[] Probabilities(IModel model, Array asked) => [.. Column<float[]>(model.Apply(Asking(asked)), "Score").SelectMany(p => p)];

    public static void Near(double[] expected, IEnumerable<double> actual, double tolerance)
    {
        double[] numbers = [.. actual];
        Assert.Equal(expected.Length, numbers.Length);
        for (int i = 0; i < expected.Length; i++)
            Assert.True(Math.Abs(expected[i] - numbers[i]) <= tolerance, $"Number {i} is {numbers[i]}, but {expected[i]} was expected.");
    }

    public static void Near(double[] expected, IEnumerable<float> actual, double tolerance) => Near(expected, actual.Select(v => (double)v), tolerance);
}

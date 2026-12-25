namespace HPD.ML.Recommendation.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;

internal static class TestHelper
{
    public static IDataHandle Data(params (string Name, Array Values)[] columns) => InMemoryDataHandle.FromColumns(columns);

    public static T[] Column<T>(IDataHandle data, string name)
    {
        var values = new List<T>();
        using var cursor = data.GetCursor([name]);
        while (cursor.MoveNext())
            values.Add(cursor.Current.GetValue<T>(name));
        return [.. values];
    }

    public static float[] Scores(this IModel model, IDataHandle data) => Column<float>(model.Apply(data), "Score");

    public static double Normal(this Random random)
        => Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Cos(2 * Math.PI * random.NextDouble());

    /// <summary>
    /// Some of the ratings that users and items with a few hidden tastes would give, with noise. Each row is a pair of its own.
    /// </summary>
    public static (int[] Users, int[] Items, float[] Ratings) Planted(
        int users, int items, int rank, double noise, double share, int seed)
    {
        var random = new Random(seed);
        double[][] Factors(int count) => [.. Enumerable.Range(0, count).Select(_ => Enumerable.Range(0, rank).Select(_ => random.Normal()).ToArray())];
        double[] Biases(int count) => [.. Enumerable.Range(0, count).Select(_ => 0.5 * random.Normal())];
        double[][] p = Factors(users), q = Factors(items);
        double[] b = Biases(users), c = Biases(items);
        var rows = new List<(int, int, float)>();
        for (int u = 0; u < users; u++)
            for (int i = 0; i < items; i++)
            {
                double rating = 3 + b[u] + c[i] + p[u].Zip(q[i], (x, y) => x * y).Sum() + noise * random.Normal();
                if (random.NextDouble() < share)
                    rows.Add((u, i, (float)rating));
            }
        var shuffled = rows.ToArray();
        random.Shuffle(shuffled);
        return ([.. shuffled.Select(r => r.Item1)], [.. shuffled.Select(r => r.Item2)], [.. shuffled.Select(r => r.Item3)]);
    }

    public static IDataHandle Table((int[] Users, int[] Items, float[] Ratings) rows, Range? part = null)
        => Data(("User", rows.Users[part ?? ..]), ("Item", rows.Items[part ?? ..]), ("Stars", rows.Ratings[part ?? ..]));
}

namespace HPD.ML.EndToEnd.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>Seeded synthetic data, and the reads a user does on a scored result.</summary>
internal static class TestData
{
    /// <summary>
    /// Two uniform [0, scale] features in one vector column; the label is a + b > scale.
    /// A positive <paramref name="labelNoise"/> blurs that boundary with logistic noise.
    /// </summary>
    public static IDataHandle Numeric(int rows, int seed, float scale = 1f, double labelNoise = 0)
    {
        var random = new Random(seed);
        var features = new float[rows][];
        var labels = new bool[rows];
        for (int i = 0; i < rows; i++)
        {
            double a = random.NextDouble(), b = random.NextDouble();
            double u = 0.001 + 0.998 * random.NextDouble();
            features[i] = [(float)a * scale, (float)b * scale];
            labels[i] = a + b + labelNoise * Math.Log(u / (1 - u)) > 1;
        }
        return InMemoryDataHandle.FromColumns(("Features", features), ("Label", labels));
    }

    /// <summary>One text column; the label is true for "red" and "green", false for "blue".</summary>
    public static IDataHandle Categorical(int rows, int seed)
    {
        string[] names = ["red", "green", "blue"];
        var random = new Random(seed);
        var colours = new string[rows];
        for (int i = 0; i < rows; i++)
            colours[i] = names[random.Next(names.Length)];
        return InMemoryDataHandle.FromColumns(
            ("Colour", colours),
            ("Label", colours.Select(c => c != "blue").ToArray()));
    }

    public static List<T> Column<T>(IDataHandle data, string name)
    {
        var values = new List<T>();
        using var cursor = data.GetCursor([name]);
        while (cursor.MoveNext())
            values.Add(cursor.Current.GetValue<T>(name));
        return values;
    }

    /// <summary>Share of rows whose PredictedLabel equals Label.</summary>
    public static double Accuracy(IDataHandle scored)
    {
        var predicted = Column<bool>(scored, "PredictedLabel");
        var actual = Column<bool>(scored, "Label");
        return predicted.Zip(actual).Count(p => p.First == p.Second) / (double)actual.Count;
    }
}

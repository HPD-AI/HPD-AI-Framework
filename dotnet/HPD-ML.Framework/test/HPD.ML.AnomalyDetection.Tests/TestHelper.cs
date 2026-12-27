namespace HPD.ML.AnomalyDetection.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;

internal static class TestHelper
{
    public static IDataHandle Data(params (string Name, Array Values)[] columns) => InMemoryDataHandle.FromColumns(columns);

    public static IDataHandle Table(params float[][] rows) => Data(("Features", rows));

    /// <summary>Gaussian rows, all from the same place.</summary>
    public static float[][] Cloud(int rows, int features, int seed)
    {
        var random = new Random(seed);
        return [.. Enumerable.Range(0, rows).Select(_ => Enumerable.Range(0, features)
            .Select(_ => (float)(Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Cos(2 * Math.PI * random.NextDouble()))).ToArray())];
    }

    public static IModel Fit(this IDataHandle data, IsolationForestOptions? options = null, string column = "Features")
        => new IsolationForestLearner(column, options).Fit(new LearnerInput(data));

    public static IsolationForestParameters Forest(this IModel model) => (IsolationForestParameters)model.Parameters;

    public static float[] Scores(this IModel model, IDataHandle data) => Column<float>(model.Transform.Apply(data), "Score");

    public static bool[] Odd(this IModel model, IDataHandle data) => Column<bool>(model.Transform.Apply(data), "PredictedLabel");

    public static T[] Column<T>(IDataHandle data, string name)
    {
        var values = new List<T>();
        using var cursor = data.GetCursor([name]);
        while (cursor.MoveNext())
            values.Add(cursor.Current.GetValue<T>(name));
        return [.. values];
    }

    public static void AssertSame(IsolationTree expected, IsolationTree actual)
    {
        Assert.Equal(expected.SplitFeatures, actual.SplitFeatures);
        Assert.Equal(expected.Thresholds, actual.Thresholds);
        Assert.Equal(expected.LeftChildren, actual.LeftChildren);
        Assert.Equal(expected.RowCounts, actual.RowCounts);
    }
}

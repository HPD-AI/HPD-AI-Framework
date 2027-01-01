namespace HPD.ML.Evaluation.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.Tests.Shared;

internal static class TestHelper
{
    public static IDataHandle Data(params (string Name, Array Values)[] columns)
        => Table.From((ReadOnlySpan<(string, Array)>)columns);

    public static double ReadMetric(IDataHandle metrics, string name) => metrics.Values<double>(name)[0];

    public static string ReadString(IDataHandle data, string column, int row = 0) => data.Values<string>(column)[row];

    public static int ReadInt(IDataHandle data, string column, int row = 0) => data.Values<int>(column)[row];

    public static int CountRows(IDataHandle data) => data.ReadValues(data.Schema[0].Name).Length;

    public static List<double> CollectDouble(IDataHandle data, string column) => [.. data.ReadDoubles(column)];

    public static List<string> CollectString(IDataHandle data, string column) => data.Values<string>(column);

    /// <summary>
    /// Creates binary model output from probabilities: Score is the logit and
    /// PredictedLabel is the decision at 0.5, as the built-in models emit them.
    /// </summary>
    public static IDataHandle BinaryData(Array labels, double[] probabilities)
        => Data(
            ("Label", labels),
            ("Score", probabilities.Select(p => Math.Log(p / (1 - p))).ToArray()),
            ("Probability", probabilities),
            ("PredictedLabel", probabilities.Select(p => p >= 0.5).ToArray()));

    /// <summary>Creates a regression dataset.</summary>
    public static IDataHandle RegressionData(double[] labels, double[] scores)
        => Data(("Label", labels), ("Score", scores));

    /// <summary>Creates a multiclass dataset with int labels and predictions.</summary>
    public static IDataHandle MulticlassData(int[] labels, int[] predicted, float[][]? scores = null)
    {
        if (scores is not null)
            return Data(("Label", labels), ("PredictedLabel", predicted), ("Score", scores));
        return Data(("Label", labels), ("PredictedLabel", predicted), ("Score", new float[labels.Length][]));
    }

    /// <summary>Creates ranking data with groups.</summary>
    public static IDataHandle RankingData(string[] groups, double[] labels, double[] scores)
        => Data(("GroupId", groups), ("Label", labels), ("Score", scores));
}

namespace HPD.ML.Regression;

using HPD.ML.Abstractions;

/// <summary>
/// Shared helper that extracts regression training data into typed arrays.
/// Handles both float[] vector features and scalar float features.
/// Labels are any numeric column.
/// </summary>
internal static class RegressionDataLoader
{
    public static (List<double[]> Features, List<double> Labels, int FeatureCount) Load(
        IDataHandle data, string featureColumn, string labelColumn, CancellationToken ct)
    {
        var features = new List<double[]>();
        var labels = new List<double>();
        int featureCount = 0;

        using var cursor = data.GetCursor([featureColumn, labelColumn]);
        while (cursor.MoveNext())
        {
            ct.ThrowIfCancellationRequested();
            var row = cursor.Current;
            labels.Add(row.GetValue<double>(labelColumn));

            if (row.TryGetValue<float[]>(featureColumn, out var vector))
            {
                featureCount = vector.Length;
                var d = new double[vector.Length];
                for (int i = 0; i < vector.Length; i++)
                    d[i] = vector[i];
                features.Add(d);
            }
            else
            {
                featureCount = 1;
                var scalar = row.GetValue<float>(featureColumn);
                features.Add([scalar]);
            }
        }

        return (features, labels, featureCount);
    }
}

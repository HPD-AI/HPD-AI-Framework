namespace HPD.ML.BinaryClassification;

using System.Runtime.InteropServices;
using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// Shared helper for loading training data from IDataHandle into arrays
/// suitable for linear learner optimization loops.
/// </summary>
internal static class TrainingDataLoader
{
    public static (List<double[]> Features, List<bool> Labels, int FeatureCount) Load(
        IDataHandle data, string featureColumn, string labelColumn, CancellationToken ct)
    {
        var features = new List<double[]>();
        var labels = new List<bool>();
        int featureCount = 0;

        using var cursor = data.GetCursor([featureColumn, labelColumn]);
        while (cursor.MoveNext())
        {
            ct.ThrowIfCancellationRequested();
            var row = cursor.Current;
            labels.Add(YesNo.Read(row, labels.Count, labelColumn));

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

        YesNo.CheckBothKinds(CollectionsMarshal.AsSpan(labels), labelColumn);
        return (features, labels, featureCount);
    }
}

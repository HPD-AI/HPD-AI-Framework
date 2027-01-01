namespace HPD.ML.Evaluation;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// Computes regression metrics: MAE, MSE, RMSE, R², Adjusted R².
/// </summary>
public sealed class RegressionMetricsTransform : ITransform, IRedrawable
{
    private readonly string _labelColumn;
    private readonly string _scoreColumn;
    private readonly int? _featureCount;

    public RegressionMetricsTransform(
        string labelColumn = "Label",
        string scoreColumn = "Score",
        int? featureCount = null)
    {
        _labelColumn = labelColumn;
        _scoreColumn = scoreColumn;
        _featureCount = featureCount;
    }

    public TransformProperties Properties => new() { PreservesRowCount = false };

    private static readonly DataField[] Added =
    [
        new("MAE", DataType.Float64),
        new("MSE", DataType.Float64),
        new("RMSE", DataType.Float64),
        new("RSquared", DataType.Float64),
        new("AdjustedRSquared", DataType.Float64)
    ];

    public DataSchema GetOutputSchema(DataSchema inputSchema) => new(Added);

    private (List<double> Labels, List<double> Scores) Read(IDataHandle input)
    {
        var labels = new List<double>();
        var scores = new List<double>();

        foreach (var batch in input.Batches(new() { Columns = [.. new[] { _labelColumn, _scoreColumn }.Distinct()] }))
            using (batch)
            {
                labels.AddRange(batch.ReadDoubles(_labelColumn));
                scores.AddRange(batch.ReadDoubles(_scoreColumn));
            }

        return (labels, scores);
    }

    public IDataHandle Apply(IDataHandle input)
    {
        var (labels, scores) = Read(input);

        int n = labels.Count;
        if (n == 0)
            return Table.From(
                ("MAE", new double[] { 0 }), ("MSE", new double[] { 0 }),
                ("RMSE", new double[] { 0 }), ("RSquared", new double[] { 0 }),
                ("AdjustedRSquared", new double[] { 0 }));

        double sumAbsError = 0, sumSqError = 0;
        double meanLabel = labels.Average();
        double sumSqTotal = 0;

        for (int i = 0; i < n; i++)
        {
            double error = labels[i] - scores[i];
            sumAbsError += Math.Abs(error);
            sumSqError += error * error;
            sumSqTotal += (labels[i] - meanLabel) * (labels[i] - meanLabel);
        }

        double mae = sumAbsError / n;
        double mse = sumSqError / n;
        double rmse = Math.Sqrt(mse);
        double rSquared = sumSqTotal > 0 ? 1.0 - sumSqError / sumSqTotal : 0;
        double adjustedRSquared = _featureCount.HasValue && n > _featureCount.Value + 1
            ? Adjusted(rSquared, n, _featureCount.Value)
            : rSquared;

        return Table.From(
            ("MAE", new[] { mae }),
            ("MSE", new[] { mse }),
            ("RMSE", new[] { rmse }),
            ("RSquared", new[] { rSquared }),
            ("AdjustedRSquared", new[] { adjustedRSquared }));
    }

    private static double Adjusted(double rSquared, long n, int features)
        => 1.0 - (1.0 - rSquared) * (n - 1.0) / (n - features - 1.0);

    RedrawnMetric IRedrawable.Prepare(IDataHandle predictions, string metric)
    {
        var (labels, scores) = Read(predictions);
        double[] y = [.. labels], predicted = [.. scores];
        // Worked out once. A row that is not drawn has a count of 0 and adds nothing, so no row is skipped.
        double[] absolutes = new double[y.Length], squares = new double[y.Length];
        for (int i = 0; i < y.Length; i++)
        {
            double error = y[i] - predicted[i];
            absolutes[i] = Math.Abs(error);
            squares[i] = error * error;
        }

        return new RedrawnBy(y.Length, counts =>
        {
            long n = 0;
            double sum = 0, absolute = 0, squared = 0;
            for (int i = 0; i < y.Length; i++)
            {
                int count = counts[i];
                n += count;
                sum += count * y[i];
                absolute += count * absolutes[i];
                squared += count * squares[i];
            }

            switch (metric)
            {
                case "MAE": return absolute / n;
                case "MSE": return squared / n;
                case "RMSE": return Math.Sqrt(squared / n);
                case "RSquared" or "AdjustedRSquared":
                    // Labels that are all the same leave nothing to explain.
                    double low = double.PositiveInfinity, high = double.NegativeInfinity;
                    for (int i = 0; i < y.Length; i++)
                        if (counts[i] > 0)
                        {
                            low = Math.Min(low, y[i]);
                            high = Math.Max(high, y[i]);
                        }
                    if (!(high > low))
                        return double.NaN;
                    double mean = sum / n, total = 0;
                    for (int i = 0; i < y.Length; i++)
                        total += counts[i] * ((y[i] - mean) * (y[i] - mean));
                    double rSquared = 1.0 - squared / total;
                    return metric == "AdjustedRSquared" && _featureCount is { } features && n > features + 1
                        ? Adjusted(rSquared, n, features)
                        : rSquared;
                default: throw new ArgumentException($"There is no metric '{metric}'.", nameof(metric));
            }
        });
    }
}

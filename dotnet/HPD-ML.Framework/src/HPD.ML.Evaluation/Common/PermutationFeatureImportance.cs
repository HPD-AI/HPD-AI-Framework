namespace HPD.ML.Evaluation;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// Tells which columns a model relies on: shuffles one column at a time, and measures how much worse a metric gets.
/// </summary>
public static class PermutationFeatureImportance
{
    /// <summary>
    /// One row for each column, to dispose, with "FeatureName", "Importance" and "ImportanceStdDev". The importance is how much worse
    /// the metric gets on average, in its own units. So higher is more important, for an error such as "RMSE" too. It is
    /// about 0 for a column that the model does not need, and can be a little below. It is NaN if the metric is.
    /// </summary>
    /// <param name="model">The model, with the steps that prepare the columns.</param>
    /// <param name="data">Rows with labels, best ones that the model was not trained on.</param>
    /// <param name="metricsTransform">Computes the metrics, such as <c>ITransform.RegressionMetrics("Price")</c>.</param>
    /// <param name="metricName">A column of the metrics.</param>
    /// <param name="featureColumns">The columns to shuffle. A vector is shuffled as a whole.</param>
    /// <param name="permutations">How often each column is shuffled. More gives a steadier answer and takes longer.</param>
    /// <param name="seed">The same seed gives the same answer.</param>
    /// <param name="goal">Which way the metric is better. Only needed for one that is not from this library.</param>
    /// <param name="ct">Stops between two shuffles.</param>
    /// <exception cref="ArgumentException">
    /// There is no such metric or column, or it is not known which way the metric is better.
    /// </exception>
    public static Table Compute(
        IModel model,
        IDataHandle data,
        ITransform metricsTransform,
        string metricName,
        IReadOnlyList<string> featureColumns,
        int permutations = 5,
        int? seed = null,
        MetricGoal? goal = null,
        CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(permutations, 1);
        foreach (var column in featureColumns)
            if (data.Schema.Find(column) is null)
                throw new ArgumentException(
                    $"There is no column '{column}' to shuffle. The data has: {string.Join(", ", data.Schema.Fields.Select(c => c.Name))}.",
                    nameof(featureColumns));

        ct.ThrowIfCancellationRequested();
        using var rows = data.ToTable(ct: ct);
        double baselineScore = MetricHelpers.Measure(metricsTransform, model.Transform.Apply(rows), metricName);
        double worse = MetricGoals.Of(metricName, goal) == MetricGoal.Minimize ? 1 : -1;

        var featureNames = new List<string>();
        var importances = new List<double>();
        var stdDevs = new List<double>();

        foreach (var featureCol in featureColumns)
        {
            var losses = new List<double>();

            for (int p = 0; p < permutations; p++)
            {
                ct.ThrowIfCancellationRequested();
                int permSeed = seed.HasValue ? seed.Value + p : Random.Shared.Next();

                using var shuffled = Shuffled(rows, featureCol, permSeed);
                double score = MetricHelpers.Measure(metricsTransform, model.Transform.Apply(shuffled), metricName);
                losses.Add(worse * (score - baselineScore));
            }

            featureNames.Add(featureCol);
            double mean = losses.Average();
            importances.Add(mean);
            stdDevs.Add(losses.Count > 1
                ? Math.Sqrt(losses.Average(d => (d - mean) * (d - mean)))
                : 0);
        }

        return Table.From(
            ("FeatureName", featureNames.ToArray()),
            ("Importance", importances.ToArray()),
            ("ImportanceStdDev", stdDevs.ToArray()));
    }

    /// <summary>The rows with the values of one column moved among them; the other columns are shared.</summary>
    internal static Table Shuffled(Table data, string column, int seed)
    {
        var order = new long[data.RowCount!.Value];
        for (int i = 0; i < order.Length; i++)
            order[i] = i;
        new Random(seed).Shuffle(order);

        int shuffled = data.Schema.IndexOf(column);
        using var alone = data.Select(column).ToTable();
        using var moved = order.Length == 0 ? null : alone.Gather(order);
        var batches = new ColumnBatch[data.Batches.Count];
        int start = 0;
        for (int b = 0; b < batches.Length; b++)
        {
            var source = data.Batches[b];
            var columns = new ColumnData[data.Schema.Count];
            for (int c = 0; c < columns.Length; c++)
                columns[c] = c == shuffled ? moved![0].Slice(start, source.Rows) : source[c].Retain();
            batches[b] = new(data.Schema, columns, source.Rows, b, source.Sources);
            start += source.Rows;
        }
        return Table.From(data.Schema, batches);
    }
}

namespace HPD.ML.Evaluation;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// Cross-validation as a composition: split → fit → evaluate → aggregate.
/// Not a special API — just a helper that uses data.FoldsFor + ILearner + metrics transforms.
/// </summary>
public static class CrossValidator
{
    /// <summary>Trains and measures the learner once for each fold.</summary>
    /// <param name="by">
    /// How the folds are split. Default: at random, or by the learner's groups if it has some, such as the searches of
    /// a ranker. With <see cref="SplitBy.Time"/> each fold trains on the rows before its test rows only.
    /// </param>
    /// <exception cref="InvalidOperationException">
    /// The data cannot be split as asked, or <paramref name="by"/> would put a group of the learner on both sides.
    /// </exception>
    public static CrossValidationResult Evaluate(
        IDataHandle data,
        ILearner learner,
        ITransform metricsTransform,
        int folds = 5,
        SplitBy? by = null,
        int? seed = null,
        ITransform? featurePipeline = null,
        CancellationToken ct = default)
    {
        // The steps before the learner may rename the column of its groups.
        var splits = data.FoldsFor(featurePipeline is null ? learner : featurePipeline | learner, folds, by, seed);
        var foldResults = new List<CrossValidationFold>(folds);

        for (int f = 0; f < folds; f++)
        {
            ct.ThrowIfCancellationRequested();
            var (trainFold, testFold) = splits[f];

            if (featurePipeline is not null)
            {
                trainFold = featurePipeline.Apply(trainFold);
                testFold = featurePipeline.Apply(testFold);
            }

            var model = learner.Fit(new LearnerInput(trainFold), ct);
            var predictions = model.Transform.Apply(testFold);
            var metrics = metricsTransform.Apply(predictions);

            foldResults.Add(new CrossValidationFold(f, model, metrics));
        }

        var aggregate = AggregateFoldMetrics(foldResults);
        return new CrossValidationResult(foldResults, aggregate);
    }

    /// <summary>Does it in the background, on the thread pool.</summary>
    public static Task<CrossValidationResult> EvaluateAsync(
        IDataHandle data,
        ILearner learner,
        ITransform metricsTransform,
        int folds = 5,
        SplitBy? by = null,
        int? seed = null,
        ITransform? featurePipeline = null,
        CancellationToken ct = default)
        => Task.Run(() => Evaluate(data, learner, metricsTransform, folds, by, seed, featurePipeline, ct), ct);

    private static IDataHandle AggregateFoldMetrics(List<CrossValidationFold> folds)
    {
        if (folds.Count == 0)
            return InMemoryDataHandle.FromColumns(
                ("Metric", Array.Empty<string>()),
                ("Mean", Array.Empty<double>()),
                ("StdDev", Array.Empty<double>()));

        var firstMetrics = folds[0].Metrics;
        var metricNames = firstMetrics.Schema.Columns.Select(c => c.Name).ToList();

        var metricValues = new Dictionary<string, List<double>>();
        foreach (var name in metricNames)
            metricValues[name] = [];

        foreach (var fold in folds)
        {
            using var cursor = fold.Metrics.GetCursor(metricNames);
            if (cursor.MoveNext())
            {
                foreach (var name in metricNames)
                {
                    if (cursor.Current.TryGetValue<double>(name, out var val))
                        metricValues[name].Add(val);
                }
            }
        }

        var aggMetricNames = new List<string>();
        var aggMeans = new List<double>();
        var aggStdDevs = new List<double>();

        foreach (var name in metricNames)
        {
            var vals = metricValues[name];
            if (vals.Count == 0) continue;

            double mean = vals.Average();
            double variance = vals.Average(v => (v - mean) * (v - mean));
            double stdDev = Math.Sqrt(variance);

            aggMetricNames.Add(name);
            aggMeans.Add(mean);
            aggStdDevs.Add(stdDev);
        }

        return InMemoryDataHandle.FromColumns(
            ("Metric", aggMetricNames.ToArray()),
            ("Mean", aggMeans.ToArray()),
            ("StdDev", aggStdDevs.ToArray()));
    }
}

public sealed record CrossValidationFold(int FoldIndex, IModel Model, IDataHandle Metrics);

public sealed record CrossValidationResult(
    IReadOnlyList<CrossValidationFold> Folds,
    IDataHandle AggregateMetrics)
{
    /// <summary>
    /// The model of the fold with the best value of a metric: the lowest for an error such as "RMSE" or "LogLoss", and
    /// the highest for one such as "Accuracy". Folds where the metric is NaN are left out, and of equal ones the first
    /// wins. The model has seen only the training rows of its fold.
    /// </summary>
    /// <param name="metricName">A column of the metrics.</param>
    /// <param name="goal">Which way is better. Only needed for a metric that is not from this library.</param>
    /// <exception cref="ArgumentException">There is no such metric, or it is not known which way it is better.</exception>
    /// <exception cref="InvalidOperationException">The metric is NaN in every fold.</exception>
    public IModel BestModel(string metricName, MetricGoal? goal = null)
    {
        IModel? best = null;
        double bestValue = double.NaN;
        foreach (var fold in Folds)
        {
            double value = MetricHelpers.ReadMetric(fold.Metrics, metricName);
            goal = MetricGoals.Of(metricName, goal);
            if (double.IsNaN(value))
                continue;
            if (best is null || (goal == MetricGoal.Minimize ? value < bestValue : value > bestValue))
                (best, bestValue) = (fold.Model, value);
        }
        return best ?? throw new InvalidOperationException(
            $"'{metricName}' is NaN in every fold, so no model is the best by it. Choose another metric.");
    }
}

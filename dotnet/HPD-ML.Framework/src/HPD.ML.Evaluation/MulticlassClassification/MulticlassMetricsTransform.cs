namespace HPD.ML.Evaluation;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// Computes multiclass classification metrics including micro/macro accuracy and log-loss.
/// Classes are numbered from 0, and place i of the score vector is the probability of class i, whichever classes the
/// measured rows have. Without a score vector in any row, LogLoss and LogLossReduction are NaN.
/// </summary>
public sealed class MulticlassMetricsTransform : ITransform, IRedrawable
{
    private readonly string _labelColumn;
    private readonly string _predictedLabelColumn;
    private readonly string _scoreColumn;

    public MulticlassMetricsTransform(
        string labelColumn = "Label",
        string predictedLabelColumn = "PredictedLabel",
        string scoreColumn = "Score")
    {
        _labelColumn = labelColumn;
        _predictedLabelColumn = predictedLabelColumn;
        _scoreColumn = scoreColumn;
    }

    public TransformProperties Properties => new() { PreservesRowCount = false };

    private static readonly DataField[] Added =
    [
        new("MicroAccuracy", DataType.Float64),
        new("MacroAccuracy", DataType.Float64),
        new("LogLoss", DataType.Float64),
        new("LogLossReduction", DataType.Float64)
    ];

    public DataSchema GetOutputSchema(DataSchema inputSchema) => new(Added);

    private (List<int> Labels, List<int> Predictions, List<float[]?> Scores) Read(IDataHandle input)
    {
        var labels = new List<int>();
        var predictions = new List<int>();
        var scoreVectors = new List<float[]?>();

        foreach (var batch in input.Batches(new() { Columns = [.. new[] { _labelColumn, _predictedLabelColumn, _scoreColumn }.Distinct()] }))
            using (batch)
            {
                labels.AddRange(MetricHelpers.ReadClasses(batch, _labelColumn));
                predictions.AddRange(MetricHelpers.ReadClasses(batch, _predictedLabelColumn));

                var scores = batch[_scoreColumn];
                for (int row = 0; row < batch.Rows; row++)
                    scoreVectors.Add(scores.GetValue(row) as float[]);
            }

        return (labels, predictions, scoreVectors);
    }

    public IDataHandle Apply(IDataHandle input)
    {
        var (labels, predictions, scoreVectors) = Read(input);

        int n = labels.Count;
        if (n == 0)
            return Table.From(
                ("MicroAccuracy", new double[] { 0 }), ("MacroAccuracy", new double[] { 0 }),
                ("LogLoss", new[] { double.NaN }), ("LogLossReduction", new[] { double.NaN }));

        int correct = 0;
        var classLabels = labels.Union(predictions).Distinct().Order().ToList();
        var perClassCorrect = new Dictionary<int, int>();
        var perClassTotal = new Dictionary<int, int>();

        foreach (var c in classLabels)
        {
            perClassCorrect[c] = 0;
            perClassTotal[c] = 0;
        }

        for (int i = 0; i < n; i++)
        {
            perClassTotal[labels[i]]++;
            if (labels[i] == predictions[i])
            {
                correct++;
                perClassCorrect[labels[i]]++;
            }
        }

        double microAccuracy = (double)correct / n;
        double macroAccuracy = classLabels.Count > 0
            ? classLabels.Average(c => perClassTotal[c] > 0
                ? (double)perClassCorrect[c] / perClassTotal[c]
                : 0)
            : 0;

        // Compute log-loss from score vectors if available
        double logLoss = ComputeLogLoss(labels, scoreVectors);
        double baselineLogLoss = ComputeBaselineLogLoss(labels, classLabels);
        double logLossReduction = double.IsNaN(logLoss) ? double.NaN
            : baselineLogLoss > 0 ? 1.0 - logLoss / baselineLogLoss : 0;

        return Table.From(
            ("MicroAccuracy", new[] { microAccuracy }),
            ("MacroAccuracy", new[] { macroAccuracy }),
            ("LogLoss", new[] { logLoss }),
            ("LogLossReduction", new[] { logLossReduction }));
    }

    private double ComputeLogLoss(List<int> labels, List<float[]?> scoreVectors)
    {
        if (scoreVectors.All(s => s is null))
            return double.NaN;

        double total = 0;
        for (int i = 0; i < labels.Count; i++)
            total += Loss(labels, scoreVectors, i);

        return total / labels.Count;
    }

    private double Loss(List<int> labels, List<float[]?> scoreVectors, int row)
    {
        if (scoreVectors[row] is not { } probabilities)
            throw new InvalidOperationException(
                $"Row {row} of '{_scoreColumn}' has no list of probabilities, but other rows do. LogLoss needs one for every row.");

        // A class that the model does not know is one that it gives no chance. Leaving the row out would hide a mistake.
        int label = labels[row];
        float probability = label >= 0 && label < probabilities.Length ? probabilities[label] : 0;
        double p = Math.Clamp(probability, 1e-15f, 1 - 1e-15f);
        return -Math.Log(p);
    }

    private static double ComputeBaselineLogLoss(List<int> labels, List<int> classLabels)
    {
        int n = labels.Count;
        double loss = 0;
        foreach (var c in classLabels)
        {
            double p = (double)labels.Count(l => l == c) / n;
            if (p > 0) loss -= p * Math.Log(p);
        }
        return loss;
    }

    RedrawnMetric IRedrawable.Prepare(IDataHandle predictions, string metric)
    {
        var (labels, predicted, scoreVectors) = Read(predictions);
        int[] classes = [.. labels.Union(predicted).Order()];
        var number = classes.Index().ToDictionary(c => c.Item, c => c.Index);
        int[] actual = [.. labels.Select(c => number[c])], guess = [.. predicted.Select(c => number[c])];
        double[]? losses = null;
        if (metric is "LogLoss" or "LogLossReduction" && !scoreVectors.All(s => s is null))
            losses = [.. Enumerable.Range(0, labels.Count).Select(row => Loss(labels, scoreVectors, row))];

        return new RedrawnBy(actual.Length, counts =>
        {
            // For each class: rows of it, rows of it that were found, and rows that were said to be of it.
            var total = new long[classes.Length];
            var found = new long[classes.Length];
            var said = new long[classes.Length];
            long n = 0, correct = 0;
            double loss = 0;
            for (int i = 0; i < actual.Length; i++)
            {
                int count = counts[i];
                n += count;
                total[actual[i]] += count;
                said[guess[i]] += count;
                if (actual[i] == guess[i])
                {
                    correct += count;
                    found[actual[i]] += count;
                }
                if (losses is not null)
                    loss += count * losses[i];
            }

            switch (metric)
            {
                case "MicroAccuracy": return (double)correct / n;
                case "MacroAccuracy":
                    double sum = 0;
                    int present = 0;
                    for (int c = 0; c < total.Length; c++)
                        if (total[c] > 0 || said[c] > 0)
                        {
                            present++;
                            sum += total[c] > 0 ? (double)found[c] / total[c] : 0;
                        }
                    return sum / present;
                case "LogLoss": return losses is null ? double.NaN : loss / n;
                case "LogLossReduction":
                    double baseline = 0;
                    foreach (long rows in total)
                        if (rows > 0)
                            baseline -= (double)rows / n * Math.Log((double)rows / n);
                    return losses is null || baseline <= 0 ? double.NaN : 1.0 - loss / n / baseline;
                default: throw new ArgumentException($"There is no metric '{metric}'.", nameof(metric));
            }
        });
    }
}

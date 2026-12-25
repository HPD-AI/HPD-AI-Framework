namespace HPD.ML.Evaluation;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// Computes multiclass classification metrics including micro/macro accuracy and log-loss.
/// Classes are numbered from 0, and place i of the score vector is the probability of class i, whichever classes the
/// measured rows have. Without a score vector in any row, LogLoss and LogLossReduction are NaN.
/// </summary>
public sealed class MulticlassMetricsTransform : ITransform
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

    public ISchema GetOutputSchema(ISchema inputSchema)
    {
        return new SchemaBuilder()
            .AddColumn<double>("MicroAccuracy")
            .AddColumn<double>("MacroAccuracy")
            .AddColumn<double>("LogLoss")
            .AddColumn<double>("LogLossReduction")
            .Build();
    }

    public IDataHandle Apply(IDataHandle input)
    {
        var labels = new List<int>();
        var predictions = new List<int>();
        var scoreVectors = new List<float[]?>();

        using var cursor = input.GetCursor([_labelColumn, _predictedLabelColumn, _scoreColumn]);
        while (cursor.MoveNext())
        {
            labels.Add(cursor.Current.GetValue<int>(_labelColumn));
            predictions.Add(cursor.Current.GetValue<int>(_predictedLabelColumn));

            scoreVectors.Add(cursor.Current.TryGetValue<float[]>(_scoreColumn, out var scores) ? scores : null);
        }

        int n = labels.Count;
        if (n == 0)
            return InMemoryDataHandle.FromColumns(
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

        return InMemoryDataHandle.FromColumns(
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
        {
            if (scoreVectors[i] is not { } probabilities)
                throw new InvalidOperationException(
                    $"Row {i} of '{_scoreColumn}' has no list of probabilities, but other rows do. LogLoss needs one for every row.");

            // A class that the model does not know is one that it gives no chance. Leaving the row out would hide a mistake.
            int label = labels[i];
            float probability = label >= 0 && label < probabilities.Length ? probabilities[label] : 0;
            double p = Math.Clamp(probability, 1e-15f, 1 - 1e-15f);
            total += -Math.Log(p);
        }

        return total / labels.Count;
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
}

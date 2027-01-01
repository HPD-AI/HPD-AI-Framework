namespace HPD.ML.Evaluation;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// Computes binary classification metrics from the columns a binary model emits.
/// Output is a single-row DataHandle with metric columns.
/// </summary>
/// <remarks>
/// Each input column has one role:
/// <list type="bullet">
/// <item>Score (any real number, such as a logit or margin) ranks rows for AUC and nothing else.</item>
/// <item>Probability (0 to 1) drives LogLoss and LogLossReduction.</item>
/// <item>PredictedLabel (the model's decision) drives accuracy, F1, precision and recall. When a
/// threshold is given, those metrics use <c>Probability &gt;= threshold</c> and PredictedLabel is not read.</item>
/// </list>
/// A missing column, or a probability that is NaN or outside [0, 1], throws
/// <see cref="InvalidOperationException"/>. No column stands in for another. A model that gives no probability, such
/// as one that finds odd rows, needs <c>probabilityColumn: null</c>: LogLoss and LogLossReduction are then NaN.
/// Label and PredictedLabel are true or false, or 1 or 0. Any other value is an error that names the row.
/// Empty input yields zero for every metric, single-class input yields an AUC of 0.5, and a
/// precision or recall with a zero denominator is 0.
/// </remarks>
public sealed class BinaryClassificationMetricsTransform : ITransform, IRedrawable
{
    private readonly string _labelColumn;
    private readonly string? _probabilityColumn;
    private readonly string _scoreColumn;
    private readonly string _predictedLabelColumn;
    private readonly double? _threshold;

    /// <param name="labelColumn">True label.</param>
    /// <param name="probabilityColumn">Probability of the positive class, in [0, 1]. Null if the model gives none.</param>
    /// <param name="scoreColumn">Ranking score; higher means more likely positive.</param>
    /// <param name="predictedLabelColumn">The model's decision. Not read when <paramref name="threshold"/> is set.</param>
    /// <param name="threshold">
    /// Null evaluates the model's own decisions. A value in [0, 1] evaluates the decisions
    /// <c>probability &gt;= threshold</c> instead.
    /// </param>
    public BinaryClassificationMetricsTransform(
        string labelColumn = "Label",
        string? probabilityColumn = "Probability",
        string scoreColumn = "Score",
        string predictedLabelColumn = "PredictedLabel",
        double? threshold = null)
    {
        if (threshold is not (null or (>= 0 and <= 1)))
            throw new ArgumentOutOfRangeException(nameof(threshold), threshold,
                "The threshold applies to a probability and must be between 0 and 1.");
        if (threshold is not null && probabilityColumn is null)
            throw new ArgumentException("The threshold applies to a probability, so it needs a probability column.", nameof(threshold));

        _labelColumn = labelColumn;
        _probabilityColumn = probabilityColumn;
        _scoreColumn = scoreColumn;
        _predictedLabelColumn = predictedLabelColumn;
        _threshold = threshold;
    }

    public TransformProperties Properties => new() { PreservesRowCount = false };

    private static readonly DataField[] Added =
    [
        new("AUC", DataType.Float64),
        new("Accuracy", DataType.Float64),
        new("F1Score", DataType.Float64),
        new("Precision", DataType.Float64),
        new("Recall", DataType.Float64),
        new("LogLoss", DataType.Float64),
        new("LogLossReduction", DataType.Float64),
        new("PositivePrecision", DataType.Float64),
        new("PositiveRecall", DataType.Float64),
        new("NegativePrecision", DataType.Float64),
        new("NegativeRecall", DataType.Float64)
    ];

    public DataSchema GetOutputSchema(DataSchema inputSchema) => new(Added);

    private (List<bool> Labels, List<double> Scores, List<double> Probabilities, List<bool> Predictions) Read(IDataHandle input)
    {
        List<string> columns = [_labelColumn, _scoreColumn];
        if (_probabilityColumn is not null)
            columns.Add(_probabilityColumn);
        if (_threshold is null)
            columns.Add(_predictedLabelColumn);
        foreach (var column in columns)
        {
            if (input.Schema.Find(column) is null)
                throw new InvalidOperationException(
                    $"Binary classification metrics require column '{column}', which the input does not have." +
                    (column == _probabilityColumn ? " If the model gives no probability, pass probabilityColumn: null." : ""));
        }

        var labels = new List<bool>();
        var scores = new List<double>();
        var probabilities = new List<double>();
        var predictions = new List<bool>();

        foreach (var batch in input.Batches(new() { Columns = [.. columns.Distinct()] }))
            using (batch)
            {
                labels.AddRange(batch.ReadYesNo(_labelColumn));
                scores.AddRange(batch.ReadDoubles(_scoreColumn));

                var given = _probabilityColumn is null ? null : batch.ReadDoubles(_probabilityColumn);
                var decided = _threshold is null ? batch.ReadYesNo(_predictedLabelColumn) : null;
                for (int row = 0; row < batch.Rows; row++)
                {
                    double probability = given?[row] ?? double.NaN;
                    if (given is not null && probability is not (>= 0 and <= 1))
                        throw new InvalidOperationException(FormattableString.Invariant(
                            $"Column '{_probabilityColumn}' must hold probabilities between 0 and 1, but row {batch.Sources[row].Row} is {probability}."));
                    probabilities.Add(probability);
                    predictions.Add(_threshold is { } threshold ? probability >= threshold : decided![row]);
                }
            }

        return (labels, scores, probabilities, predictions);
    }

    public IDataHandle Apply(IDataHandle input)
    {
        var (labels, scores, probabilities, predictions) = Read(input);
        int n = labels.Count;
        if (n == 0)
            return EmptyResult();

        int tp = 0, fp = 0, tn = 0, fn = 0;
        double logLoss = 0;

        for (int i = 0; i < n; i++)
        {
            bool predicted = predictions[i];
            bool actual = labels[i];

            if (predicted && actual) tp++;
            else if (predicted && !actual) fp++;
            else if (!predicted && actual) fn++;
            else tn++;

            logLoss += Loss(actual, probabilities[i]);
        }
        logLoss /= n;

        double accuracy = (double)(tp + tn) / n;
        double precision = tp + fp > 0 ? (double)tp / (tp + fp) : 0;
        double recall = tp + fn > 0 ? (double)tp / (tp + fn) : 0;
        double f1 = precision + recall > 0 ? 2 * precision * recall / (precision + recall) : 0;
        double negPrecision = tn + fn > 0 ? (double)tn / (tn + fn) : 0;
        double negRecall = tn + fp > 0 ? (double)tn / (tn + fp) : 0;
        double auc = ComputeAuc(labels, scores);
        double baselineLogLoss = ComputeBaselineLogLoss(labels);
        double logLossReduction = baselineLogLoss > 0 ? 1.0 - logLoss / baselineLogLoss : 0;

        return Table.From(
            ("AUC", new[] { auc }),
            ("Accuracy", new[] { accuracy }),
            ("F1Score", new[] { f1 }),
            ("Precision", new[] { precision }),
            ("Recall", new[] { recall }),
            ("LogLoss", new[] { logLoss }),
            ("LogLossReduction", new[] { logLossReduction }),
            ("PositivePrecision", new[] { precision }),
            ("PositiveRecall", new[] { recall }),
            ("NegativePrecision", new[] { negPrecision }),
            ("NegativeRecall", new[] { negRecall }));
    }

    // Keeps the loss finite for a confident wrong prediction of exactly 0 or 1.
    private static double Loss(bool actual, double probability)
    {
        double p = Math.Clamp(probability, 1e-15, 1 - 1e-15);
        return actual ? -Math.Log(p) : -Math.Log(1 - p);
    }

    RedrawnMetric IRedrawable.Prepare(IDataHandle predictions, string metric)
    {
        var (labels, scores, probabilities, predicted) = Read(predictions);
        if (metric == "AUC")
            return new RedrawnAuc(labels, scores);

        // For each row 2 if the label is yes, plus 1 if the model says yes.
        var cells = new byte[labels.Count];
        var losses = new double[labels.Count];
        for (int i = 0; i < cells.Length; i++)
        {
            cells[i] = (byte)((labels[i] ? 2 : 0) + (predicted[i] ? 1 : 0));
            losses[i] = Loss(labels[i], probabilities[i]);
        }

        return new RedrawnBy(cells.Length, counts =>
        {
            Span<long> table = stackalloc long[4];
            double logLoss = 0;
            for (int i = 0; i < cells.Length; i++)
            {
                table[cells[i]] += counts[i];
                logLoss += counts[i] * losses[i];
            }
            long tn = table[0], fp = table[1], fn = table[2], tp = table[3], n = tn + fp + fn + tp;
            long yes = tp + fn, no = tn + fp;
            logLoss /= n;

            double precision = tp + fp > 0 ? (double)tp / (tp + fp) : double.NaN;
            double recall = yes > 0 ? (double)tp / yes : double.NaN;
            switch (metric)
            {
                case "Accuracy": return (double)(tp + tn) / n;
                case "Precision" or "PositivePrecision": return precision;
                case "Recall" or "PositiveRecall": return recall;
                case "NegativePrecision": return tn + fn > 0 ? (double)tn / (tn + fn) : double.NaN;
                case "NegativeRecall": return no > 0 ? (double)tn / no : double.NaN;
                case "LogLoss": return logLoss;
                case "LogLossReduction":
                    if (yes == 0 || no == 0)
                        return double.NaN;
                    double rate = Math.Clamp((double)yes / n, 1e-15, 1 - 1e-15);
                    return 1.0 - logLoss / -(rate * Math.Log(rate) + (1 - rate) * Math.Log(1 - rate));
                case "F1Score":
                    if (tp + fp + fn == 0)
                        return double.NaN;
                    double p = tp + fp > 0 ? precision : 0, r = yes > 0 ? recall : 0;
                    return p + r > 0 ? 2 * p * r / (p + r) : 0;
                default: throw new ArgumentException($"There is no metric '{metric}'.", nameof(metric));
            }
        });
    }

    /// <summary>AUC of redrawn rows: the rows are put in the order of their scores once, and each redraw is one pass.</summary>
    private sealed class RedrawnAuc : RedrawnMetric
    {
        private const byte Positive = 1, LastOfScore = 2;

        private readonly int[] _order;
        private readonly byte[] _flags;
        // Rows whose score is NaN are in no pair, but count among the positives or negatives, as in ComputeAuc.
        private readonly (int Row, bool Positive)[] _unordered;

        public RedrawnAuc(List<bool> labels, List<double> scores) : base(labels.Count)
        {
            _order = [.. Enumerable.Range(0, labels.Count).Where(i => !double.IsNaN(scores[i]))];
            var keys = Array.ConvertAll(_order, i => scores[i]);
            keys.AsSpan().Sort(_order.AsSpan());
            _flags = new byte[_order.Length];
            for (int i = 0; i < _order.Length; i++)
                _flags[i] = (byte)((labels[_order[i]] ? Positive : 0) | (i + 1 == keys.Length || keys[i + 1] != keys[i] ? LastOfScore : 0));
            _unordered = [.. Enumerable.Range(0, labels.Count).Where(i => double.IsNaN(scores[i])).Select(i => (i, labels[i]))];
        }

        public override double Compute(int[] counts)
        {
            long halves = 0, positives = 0, negatives = 0, positivesHere = 0, negativesHere = 0;
            for (int i = 0; i < _order.Length; i++)
            {
                int count = counts[_order[i]], flags = _flags[i];
                int positive = count * (flags & Positive);
                positivesHere += positive;
                negativesHere += count - positive;
                if ((flags & LastOfScore) != 0)
                {
                    halves += positivesHere * (2 * negatives + negativesHere);
                    positives += positivesHere;
                    negatives += negativesHere;
                    positivesHere = negativesHere = 0;
                }
            }
            foreach (var (row, positive) in _unordered)
                if (positive) positives += counts[row];
                else negatives += counts[row];

            return positives == 0 || negatives == 0 ? double.NaN : halves / (2.0 * positives * negatives);
        }
    }

    private IDataHandle EmptyResult()
    {
        return Table.From(
            ("AUC", new double[] { 0 }),
            ("Accuracy", new double[] { 0 }),
            ("F1Score", new double[] { 0 }),
            ("Precision", new double[] { 0 }),
            ("Recall", new double[] { 0 }),
            ("LogLoss", new double[] { 0 }),
            ("LogLossReduction", new double[] { 0 }),
            ("PositivePrecision", new double[] { 0 }),
            ("PositiveRecall", new double[] { 0 }),
            ("NegativePrecision", new double[] { 0 }),
            ("NegativeRecall", new double[] { 0 }));
    }

    /// <summary>
    /// The share of (positive, negative) pairs in which the positive scores higher, where a tie counts half.
    /// A pair with a NaN score counts nothing.
    /// </summary>
    internal static double ComputeAuc(List<bool> labels, List<double> scores)
    {
        int positives = labels.Count(l => l);
        int negatives = labels.Count - positives;

        if (positives == 0 || negatives == 0) return 0.5;

        double[] Sorted(bool label)
            => [.. scores.Where((score, i) => labels[i] == label && !double.IsNaN(score)).Order()];
        double[] positiveScores = Sorted(true), negativeScores = Sorted(false);

        // Counted in halves, so that the sum is exact: a win adds 2 and a tie adds 1.
        long halves = 0;
        int below = 0, atOrBelow = 0; // negatives that score below, and at most, the current positive
        foreach (double score in positiveScores)
        {
            while (below < negativeScores.Length && negativeScores[below] < score) below++;
            while (atOrBelow < negativeScores.Length && negativeScores[atOrBelow] <= score) atOrBelow++;
            halves += below + (long)atOrBelow;
        }

        return halves / (2.0 * positives * negatives);
    }

    private static double ComputeBaselineLogLoss(List<bool> labels)
    {
        double posRate = (double)labels.Count(l => l) / labels.Count;
        posRate = Math.Clamp(posRate, 1e-15, 1 - 1e-15);
        return -(posRate * Math.Log(posRate) + (1 - posRate) * Math.Log(1 - posRate));
    }
}

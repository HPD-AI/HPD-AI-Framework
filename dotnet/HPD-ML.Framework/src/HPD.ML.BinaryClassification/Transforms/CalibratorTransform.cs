namespace HPD.ML.BinaryClassification;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// Platt scaling: learns sigmoid parameters A, B to map raw scores to calibrated probabilities.
/// P(y=1|score) = 1 / (1 + exp(A*score + B))
/// A is negative when positives score higher. PredictedLabel, if present, is recomputed as
/// Probability >= threshold.
/// Used by SVM and Perceptron which don't produce calibrated outputs natively.
/// </summary>
public sealed class CalibratorTransform : ITransform, IRequiresColumns
{
    private readonly double _a;
    private readonly double _b;
    private readonly string _scoreColumn;
    private readonly double _threshold;

    public double A => _a;
    public double B => _b;
    public string ScoreColumn => _scoreColumn;
    public double Threshold => _threshold;

    public CalibratorTransform(double a, double b, string scoreColumn = "Score", double threshold = 0.5)
    {
        _a = a;
        _b = b;
        _scoreColumn = scoreColumn;
        _threshold = threshold;
    }

    public TransformProperties Properties => new() { PreservesRowCount = true, RowsIndependent = true };

    IEnumerable<ColumnRequirement> IRequiresColumns.RequiredColumns
        => [new(_scoreColumn, ColumnKind.Number) { UsesUp = false }];

    public DataSchema GetOutputSchema(DataSchema inputSchema) => inputSchema;

    public IDataHandle Apply(IDataHandle input)
    {
        bool gives = input.Schema.Find("Probability") is not null, decides = input.Schema.Find("PredictedLabel") is not null;
        DataField[] changed =
        [
            .. gives ? [new DataField("Probability", DataType.Float32)] : Array.Empty<DataField>(),
            .. decides ? [new DataField("PredictedLabel", DataType.Bool)] : Array.Empty<DataField>()
        ];
        if (changed.Length == 0)
            return input;

        return input.Compute(changed, [_scoreColumn], batch =>
        {
            var scores = batch.ReadSingles(_scoreColumn);
            var probabilities = new float[scores.Length];
            var labels = new bool[scores.Length];
            for (int row = 0; row < scores.Length; row++)
            {
                probabilities[row] = (float)(1.0 / (1.0 + Math.Exp(_a * scores[row] + _b)));
                labels[row] = probabilities[row] >= _threshold;
            }
            var columns = new List<ColumnData>(2);
            if (gives)
                columns.Add(ColumnData.From<float>(probabilities));
            if (decides)
                columns.Add(ColumnData.From<bool>(labels));
            return [.. columns];
        });
    }

    /// <summary>
    /// Fit Platt scaling parameters from scores and labels, using Newton's method with backtracking
    /// (Lin, Lin &amp; Weng 2007). With no rows, the plain sigmoid is kept.
    /// With a single class, or constant scores, A is 0 and every row gets the same probability.
    /// </summary>
    public static CalibratorTransform Fit(IDataHandle scoredData, string labelColumn = "Label")
    {
        // Every step of Newton's method visits all scores again, which costs far more to compute than to keep.
        using var room = new AllRows("Calibration");
        var scoreList = new List<double>();
        var labelList = new List<bool>();
        foreach (var batch in scoredData.Batches(new() { Columns = [.. new[] { "Score", labelColumn }.Distinct()] }, default))
            using (batch)
            {
                room.Add(batch.Rows * 2L * (sizeof(double) + sizeof(bool)));
                scoreList.AddRange(Array.ConvertAll(batch.ReadSingles("Score"), score => (double)score));
                labelList.AddRange(batch.ReadYesNo(labelColumn));
            }
        double[] scores = [.. scoreList];
        bool[] labels = [.. labelList];

        int n = scores.Length;
        if (n == 0)
            return new CalibratorTransform(-1, 0);

        int nPos = labels.Count(l => l);
        int nNeg = n - nPos;

        // Target probabilities with Bayesian correction
        double hiTarget = (nPos + 1.0) / (nPos + 2.0);
        double loTarget = 1.0 / (nNeg + 2.0);

        // Map scores to [-1, 1] so that the Hessian's conditioning does not depend on their scale.
        double min = scores.Min(), max = scores.Max();
        double center = (min + max) / 2;
        double halfRange = max > min ? (max - min) / 2 : 1.0;
        for (int i = 0; i < n; i++)
            scores[i] = (scores[i] - center) / halfRange;

        // Negative log-likelihood, a convex function of (a, b)
        double Loss(double a, double b)
        {
            double loss = 0;
            for (int i = 0; i < n; i++)
            {
                double target = labels[i] ? hiTarget : loTarget;
                double z = a * scores[i] + b;
                loss += Math.Max(z, 0) - (1.0 - target) * z + Math.Log(1.0 + Math.Exp(-Math.Abs(z)));
            }
            return loss;
        }

        double a = 0, b = Math.Log((nNeg + 1.0) / (nPos + 1.0));
        double current = Loss(a, b);

        for (int iter = 0; iter < 100; iter++)
        {
            // The ridge keeps the Hessian positive definite when it is singular.
            double dA = 0, dB = 0, d2A = 1e-12, d2B = 1e-12, d2AB = 0;

            for (int i = 0; i < n; i++)
            {
                double target = labels[i] ? hiTarget : loTarget;
                double p = 1.0 / (1.0 + Math.Exp(a * scores[i] + b));
                double d = target - p; // p falls as a·s + b rises, so ∂loss/∂(a·s + b) = target - p

                dA += scores[i] * d;
                dB += d;
                double pq = p * (1 - p);
                d2A += scores[i] * scores[i] * pq;
                d2B += pq;
                d2AB += scores[i] * pq;
            }

            if (Math.Max(Math.Abs(dA), Math.Abs(dB)) < 1e-9 * n) break;

            double det = d2A * d2B - d2AB * d2AB;
            double stepA = -(d2B * dA - d2AB * dB) / det;
            double stepB = -(d2A * dB - d2AB * dA) / det;
            double slope = dA * stepA + dB * stepB;

            // Halve the step until the loss falls enough
            double size = 1.0, next = Loss(a + stepA, b + stepB);
            while (!(next <= current + 1e-4 * size * slope) && size > 1e-10)
            {
                size /= 2;
                next = Loss(a + size * stepA, b + size * stepB);
            }
            if (!(next < current)) break; // no further progress at this precision

            a += size * stepA;
            b += size * stepB;
            current = next;
        }

        return new CalibratorTransform(a / halfRange, b - a * center / halfRange);
    }
}

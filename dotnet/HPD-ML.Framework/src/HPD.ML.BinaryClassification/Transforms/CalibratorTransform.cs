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
    /// Where the scores do not fit the memory budget, they are read again for every step, with the same result.
    /// </summary>
    public static CalibratorTransform Fit(IDataHandle scoredData, string labelColumn = "Label")
    {
        using var rows = ScoredRows.Read(scoredData, labelColumn);
        int n = rows.Count;
        if (n == 0)
            return new CalibratorTransform(-1, 0);

        int nPos = rows.Positives;
        int nNeg = n - nPos;

        // Target probabilities with Bayesian correction
        double hiTarget = (nPos + 1.0) / (nPos + 2.0);
        double loTarget = 1.0 / (nNeg + 2.0);

        // Map scores to [-1, 1] so that the Hessian's conditioning does not depend on their scale.
        double min = rows.Min, max = rows.Max;
        double center = (min + max) / 2;
        double halfRange = max > min ? (max - min) / 2 : 1.0;
        rows.Scale(center, halfRange);

        // Negative log-likelihood, a convex function of (a, b)
        double Loss(double a, double b)
        {
            double loss = 0;
            foreach (var (scores, labels, count) in rows.Blocks())
                loss = AddLoss(loss, scores.AsSpan(0, count), labels, a, b, hiTarget, loTarget);
            return loss;
        }

        double a = 0, b = Math.Log((nNeg + 1.0) / (nPos + 1.0));
        double current = Loss(a, b);

        for (int iter = 0; iter < 100; iter++)
        {
            // The ridge keeps the Hessian positive definite when it is singular.
            var sums = new Slopes { D2A = 1e-12, D2B = 1e-12 };
            foreach (var (scores, labels, count) in rows.Blocks())
                sums.Add(scores.AsSpan(0, count), labels, a, b, hiTarget, loTarget);
            (double dA, double dB, double d2A, double d2B, double d2AB) = (sums.DA, sums.DB, sums.D2A, sums.D2B, sums.D2AB);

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

    // The sums are in methods of their own, so that their loops are as fast as over one array, whatever reads the rows.
    private static double AddLoss(
        double loss, ReadOnlySpan<double> scores, bool[] labels, double a, double b, double hiTarget, double loTarget)
    {
        for (int i = 0; i < scores.Length; i++)
        {
            double target = labels[i] ? hiTarget : loTarget;
            double z = a * scores[i] + b;
            loss += Math.Max(z, 0) - (1.0 - target) * z + Math.Log(1.0 + Math.Exp(-Math.Abs(z)));
        }
        return loss;
    }

    /// <summary>The first and second derivatives of the loss.</summary>
    private struct Slopes
    {
        public double DA, DB, D2A, D2B, D2AB;

        public void Add(ReadOnlySpan<double> scores, bool[] labels, double a, double b, double hiTarget, double loTarget)
        {
            double dA = DA, dB = DB, d2A = D2A, d2B = D2B, d2AB = D2AB;
            for (int i = 0; i < scores.Length; i++)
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
            (DA, DB, D2A, D2B, D2AB) = (dA, dB, d2A, d2B, d2AB);
        }
    }

    /// <summary>
    /// Scores and labels, each score as <see cref="Scale"/> says. They are held where they fit the memory budget, since
    /// every step of Newton's method visits them all again, which costs far more to compute than to keep.
    /// </summary>
    private sealed class ScoredRows : IDisposable
    {
        private readonly string _label;
        private MemoryReservation? _room;
        private TrainingPasses? _passes;
        private double[]? _scores;
        private bool[]? _labels;
        private double _center, _halfRange = 1;

        private ScoredRows(string label) => _label = label;

        public int Count { get; private set; }
        public int Positives { get; private set; }
        public double Min { get; private set; } = double.PositiveInfinity;
        public double Max { get; private set; } = double.NegativeInfinity;

        public static ScoredRows Read(IDataHandle data, string label)
        {
            var rows = new ScoredRows(label);
            try
            {
                rows.First(data);
                return rows;
            }
            catch
            {
                rows.Dispose();
                throw;
            }
        }

        private void First(IDataHandle data)
        {
            var pool = BatchPool.Shared;
            _room = pool.Reserve();
            List<double>? scores = [];
            List<bool>? labels = [];
            long count = 0;
            _passes = TrainingPasses.Read(data, [.. new[] { "Score", _label }.Distinct()], batch =>
            {
                var some = batch.ReadSingles("Score");
                var yes = batch.ReadYesNo(_label);
                count += batch.Rows;
                for (int i = 0; i < some.Length; i++)
                {
                    // As the minimum and maximum of all of them would be: NaN is the smallest.
                    double score = some[i];
                    if (score < Min || double.IsNaN(score))
                        Min = double.IsNaN(Min) ? Min : score;
                    if (score > Max)
                        Max = score;
                    if (yes[i])
                        Positives++;
                }
                if (scores is null)
                    return;
                long bytes = batch.Rows * 2L * (sizeof(double) + sizeof(bool));
                if (count <= Array.MaxLength && _room.Bytes + bytes <= AllRows.Most(pool) && _room.TryGrow(bytes))
                {
                    scores.AddRange(Array.ConvertAll(some, s => (double)s));
                    labels!.AddRange(yes);
                }
                else
                {
                    (scores, labels) = (null, null);
                    _room.Dispose();
                }
            }, pool: pool);
            if (count > int.MaxValue)
                throw new InvalidOperationException($"There are more than {int.MaxValue:N0} rows. Calibrate on a part of the rows.");
            Count = (int)count;
            if (scores is null)
                return;
            (_scores, _labels) = ([.. scores], [.. labels!]);
            _passes.Dispose();
            _passes = null;
        }

        /// <summary>From now on, each score less <paramref name="center"/>, divided by <paramref name="halfRange"/>.</summary>
        public void Scale(double center, double halfRange)
        {
            (_center, _halfRange) = (center, halfRange);
            for (int i = 0; i < _scores?.Length; i++)
                _scores[i] = (_scores[i] - center) / halfRange;
        }

        /// <summary>All rows in their order: in one block where they are held.</summary>
        public IEnumerable<(double[] Scores, bool[] Labels, int Count)> Blocks()
        {
            if (_scores is not null)
            {
                yield return (_scores, _labels!, Count);
                yield break;
            }
            var reader = _passes!.Stored(4096);
            try
            {
                var scores = new double[4096];
                while (true)
                {
                    bool[] labels;
                    int count;
                    using (var batch = reader.NextAsync().AsTask().GetAwaiter().GetResult())
                    {
                        if (batch is null)
                            break;
                        var some = batch.ReadSingles("Score");
                        labels = batch.ReadYesNo(_label);
                        count = batch.Rows;
                        for (int i = 0; i < count; i++)
                            scores[i] = (some[i] - _center) / _halfRange;
                    }
                    yield return (scores, labels, count);
                }
            }
            finally
            {
                reader.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
        }

        public void Dispose()
        {
            _passes?.Dispose();
            _room?.Dispose();
        }
    }
}

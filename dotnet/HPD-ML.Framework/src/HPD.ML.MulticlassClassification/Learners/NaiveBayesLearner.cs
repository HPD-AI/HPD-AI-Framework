namespace HPD.ML.MulticlassClassification;

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// Gaussian naive Bayes. It learns the mean and the variance of each feature in each class, in one pass over the rows,
/// and takes the features as normally distributed and independent of each other.
/// </summary>
public sealed class NaiveBayesLearner : ILearner, IRequiresColumns
{
    private readonly string _labelColumn;
    private readonly string _featureColumn;
    private readonly NaiveBayesOptions _options;
    private readonly ProgressSubject _progress = new();

    /// <exception cref="ArgumentException">An option cannot be used.</exception>
    public NaiveBayesLearner(
        string labelColumn = "Label",
        string featureColumn = "Features",
        NaiveBayesOptions? options = null)
    {
        _labelColumn = labelColumn;
        _featureColumn = featureColumn;
        _options = options ?? new();

        OptionCheck.Classes(_options.NumberOfClasses);
        OptionCheck.AtLeastZero(_options.VarianceSmoothing, nameof(_options.VarianceSmoothing));
    }

    /// <summary>Tells only when training is complete, because there is just one pass.</summary>
    public IObservable<ProgressEvent> Progress => _progress;

    IEnumerable<ColumnRequirement> IRequiresColumns.RequiredColumns
        => [new(_featureColumn, ColumnKind.Features), new(_labelColumn, ColumnKind.Number)];

    /// <summary>The size of Score is only known before training if NumberOfClasses is set.</summary>
    public ISchema GetOutputSchema(ISchema inputSchema)
        => ClassScoringTransform.OutputSchema(inputSchema, _options.NumberOfClasses);

    public IModel Fit(LearnerInput input) => Fit(input, CancellationToken.None);

    private IModel Fit(LearnerInput input, CancellationToken ct)
    {
        input.RefuseInitialModel(this);
        input.RefuseLabelNamedLikeOutput(this, _labelColumn);

        void CheckCancelled()
        {
            ct.ThrowIfCancellationRequested();
            input.Environment?.CancellationToken.ThrowIfCancellationRequested();
        }
        var rows = ClassRows.Load(input.TrainData, _featureColumn, _labelColumn, _options.NumberOfClasses, CheckCancelled);
        int features = rows.FeatureCount;
        var inClasses = Measure(rows, CheckCancelled);

        // The rows of all classes together say how large a variance is in this data.
        var together = new Spread(1, features);
        for (int c = 0; c < rows.Seen.Length; c++)
            together.Add(0, inClasses, c);
        double largest = together.Squares.Max() / rows.Count;
        // If no feature ever changes, any variance leaves just the share of each class, which is all there is to know.
        double smoothing = largest > 0 ? _options.VarianceSmoothing * largest : 1;

        double[] means = new double[checked(rows.ClassCount * features)], variances = new double[means.Length];
        var shares = new double[rows.ClassCount];
        Array.Fill(variances, 1); // for classes without rows
        for (int i = 0; i < rows.Seen.Length; i++)
        {
            int c = rows.Seen[i];
            shares[c] = inClasses.Counts[i] / (double)rows.Count;
            for (int f = 0; f < features; f++)
            {
                double variance = inClasses.Squares[i * features + f] / inClasses.Counts[i] + smoothing;
                if (!double.IsFinite(1 / variance))
                    throw new InvalidOperationException(
                        $"In class {c}, {(features > 1 ? $"position {f} of '{_featureColumn}'" : $"'{_featureColumn}'")} always has the same value, so any other would be impossible. " +
                        $"Set VarianceSmoothing above 0, such as {NaiveBayesOptions.UsualSmoothing.ToString(System.Globalization.CultureInfo.InvariantCulture)}, or leave this feature out.");
                means[c * features + f] = inClasses.Means[i * features + f];
                variances[c * features + f] = variance;
            }
        }

        var parameters = new NaiveBayesParameters(means, variances, shares);
        _progress.OnCompleted();
        return new Model(new ClassScoringTransform(parameters, _featureColumn), parameters);
    }

    public Task<IModel> FitAsync(LearnerInput input, CancellationToken ct = default)
        => Task.Run(() => Fit(input, ct), ct);

    private static Spread Measure(ClassRows rows, Action checkCancelled)
    {
        int classes = rows.Seen.Length;
        var (blocks, size) = rows.InBlocks(checked(2 * classes * rows.FeatureCount));
        var parts = new Spread[blocks];
        ComputedColumns.InBlocks(blocks, b =>
        {
            checkCancelled();
            parts[b] = new Spread(classes, rows.FeatureCount);
            parts[b].Add(rows, b * size, Math.Min(rows.Count, (b + 1) * size));
        });
        for (int b = 1; b < blocks; b++)
            for (int c = 0; c < classes; c++)
                parts[0].Add(c, parts[b], c);
        return parts[0];
    }

    /// <summary>
    /// For each class, how many rows there are, and for each feature the mean and the sum of the squared distances from
    /// it. The mean moves with every row (Welford), so that large numbers that differ little stay exact.
    /// </summary>
    private sealed class Spread(int classes, int features)
    {
        public long[] Counts { get; } = new long[classes];
        public double[] Means { get; } = new double[classes * features];
        public double[] Squares { get; } = new double[classes * features];

        // Optimized from the start, because most programs train once.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public void Add(ClassRows rows, int first, int end)
        {
            var row = new double[features];
            var fours = MemoryMarshal.Cast<double, Vector256<double>>(row.AsSpan());
            for (int i = first; i < end; i++)
            {
                Features.Widen(rows[i], row);
                int c = rows.ClassOf[i];
                double share = 1.0 / ++Counts[c];
                var means = Means.AsSpan(c * features, features);
                var squares = Squares.AsSpan(c * features, features);
                var fourMeans = MemoryMarshal.Cast<double, Vector256<double>>(means);
                var fourSquares = MemoryMarshal.Cast<double, Vector256<double>>(squares);
                for (int f = 0; f < fours.Length; f++)
                {
                    var away = fours[f] - fourMeans[f];
                    var mean = fourMeans[f] + away * share;
                    fourMeans[f] = mean;
                    fourSquares[f] += away * (fours[f] - mean);
                }
                for (int f = fours.Length * 4; f < row.Length; f++)
                {
                    double away = row[f] - means[f];
                    means[f] += away * share;
                    squares[f] += away * (row[f] - means[f]);
                }
            }
        }

        /// <summary>Adds the rows of a class of another to a class of this one.</summary>
        public void Add(int to, Spread other, int from)
        {
            long before = Counts[to], added = other.Counts[from];
            if (added == 0)
                return;
            Counts[to] = before + added;
            double share = added / (double)Counts[to];
            for (int f = 0; f < features; f++)
            {
                int here = to * features + f, there = from * features + f;
                double away = other.Means[there] - Means[here];
                Means[here] += away * share;
                Squares[here] += other.Squares[there] + away * away * before * share;
            }
        }
    }
}

public sealed record NaiveBayesOptions
{
    internal const double UsualSmoothing = 1e-9;

    /// <summary>
    /// How many classes there are, numbered from 0. Without it, it is the largest label plus 1, and every class must
    /// have rows. Set it if a class may have none: its probability is then always 0.
    /// </summary>
    public int? NumberOfClasses { get; init; }

    /// <summary>
    /// Added to every variance, as a part of the largest variance of any feature, so that a feature that never changes
    /// within a class does not rule out every other value. The same as var_smoothing of scikit-learn.
    /// </summary>
    public double VarianceSmoothing { get; init; } = UsualSmoothing;
}

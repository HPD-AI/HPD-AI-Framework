namespace HPD.ML.BinaryClassification;

using System.Runtime.CompilerServices;
using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// Stochastic Dual Coordinate Ascent for binary classification.
///
/// Minimizes P(w, b) = (1/n) Σ log(1 + exp(-yᵢ(w·xᵢ + b))) + (λ/2)(‖w‖² + b²), with yᵢ = ±1.
/// The bias is the weight of a constant feature of 1, so it is regularized like any other weight.
///
/// The dual is D(α) = (1/n) Σ H(αᵢ) - (λ/2)(‖w‖² + b²), where αᵢ ∈ [0, 1], H is the binary entropy
/// and (w, b) = (1/(λn)) Σ αᵢyᵢ(xᵢ, 1). Each step maximizes D exactly over one αᵢ.
///
/// Unlike L-BFGS, SDCA doesn't need to hold the full gradient in memory —
/// it updates one dual variable at a time, making it efficient for large datasets.
/// </summary>
public sealed class SdcaLearner : IFoldAware, IRequiresColumns
{
    string? IFoldAware.ClassColumn(DataSchema inputSchema) => _labelColumn;

    private readonly string _labelColumn;
    private readonly string _featureColumn;
    private readonly SdcaOptions _options;
    private readonly ProgressSubject _progress = new();

    public SdcaLearner(
        string labelColumn = "Label",
        string featureColumn = "Features",
        SdcaOptions? options = null)
    {
        _labelColumn = labelColumn;
        _featureColumn = featureColumn;
        _options = options ?? new SdcaOptions();
    }

    public IObservable<ProgressEvent> Progress => _progress;

    public bool LearnsFromLabels => true;

    int IFoldAware.MostFoldsAtOnce => int.MaxValue;

    IEnumerable<ColumnRequirement> IRequiresColumns.RequiredColumns
        => [new(_featureColumn, ColumnKind.Features), new(_labelColumn, ColumnKind.Number)];

    public DataSchema GetOutputSchema(DataSchema inputSchema)
        => new LinearScoringTransform(
                new LinearModelParameters([0.0], 0.0),
                _featureColumn)
            .GetOutputSchema(inputSchema);

    // Optimized from the start: most programs train once, and the loop is inside a try.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public IModel Fit(LearnerInput input, CancellationToken ct = default)
    {
        input.RefuseInitialModel(this);
        input.RefuseLabelNamedLikeOutput(this, _labelColumn);

        // A dual variable, a curvature and a place in the order for each row.
        using var rows = TrainingDataLoader.Load(
            input.TrainData, _featureColumn, _labelColumn, ct, bytesPerRow: 2 * sizeof(double) + sizeof(int));
        int n = rows.Count, featureCount = rows.Width;
        double lambda = _options.L2Regularization;
        // The primal weights are α/(λn): without regularization there is no dual to ascend.
        if (!(lambda > 0))
            throw new ArgumentOutOfRangeException(
                nameof(SdcaOptions.L2Regularization), lambda, "SDCA requires L2Regularization > 0.");
        double scaling = 1.0 / (lambda * n);

        // Initialize primal (w) and dual (alpha) variables
        var w = new double[featureCount];
        var bias = 0.0;
        var alpha = new double[n]; // dual variables, in [0, 1]

        // Curvature of the quadratic term in each coordinate: ‖(xᵢ, 1)‖² / (λn)
        var curvature = new double[n];
        foreach (var block in rows.InOrder())
            for (int i = 0; i < block.Count; i++)
                curvature[block.First + i] = scaling * (1.0 + LinearLoss.SquaredLength(block[i]));

        double Score(ReadOnlySpan<float> x)
        {
            double score = bias;
            for (int j = 0; j < featureCount; j++)
                score += w[j] * x[j];
            return score;
        }

        var rng = _options.Seed.HasValue ? new Random(_options.Seed.Value) : Random.Shared;

        for (int epoch = 0; epoch < _options.NumberOfIterations; epoch++)
        {
            foreach (var chunk in rows.Shuffled(rng))
            for (int k = 0; k < chunk.Count; k++)
            {
                ct.ThrowIfCancellationRequested();
                int slot = chunk.Slots[k], i = chunk.Ordinals[k];
                var x = chunk.Row(slot);
                double y = chunk.Labels[slot] ? 1.0 : -1.0;

                double newAlpha = MaximizeDual(y * Score(x), alpha[i], curvature[i]);
                double step = (newAlpha - alpha[i]) * y * scaling;
                alpha[i] = newAlpha;

                // Keep (w, b) = (1/(λn)) Σ αᵢyᵢ(xᵢ, 1)
                for (int j = 0; j < featureCount; j++)
                    w[j] += step * x[j];
                bias += step;
            }

            // Duality gap P(w, b) - D(α). It bounds how far the objective is from its minimum.
            // Because (w, b) is derived from α, it splits into one non-negative term per row.
            double epochLoss = 0, gap = 0;
            foreach (var block in rows.InOrder())
                for (int i = 0; i < block.Count; i++)
                {
                    double margin = (block.Label(i) ? 1.0 : -1.0) * Score(block[i]);
                    double loss = LogLoss(margin);
                    epochLoss += loss;
                    gap += loss - Entropy(alpha[block.First + i]) + alpha[block.First + i] * margin;
                }

            _progress.OnNext(new ProgressEvent
            {
                Epoch = epoch,
                MetricValue = epochLoss / n,
                MetricName = "LogLoss"
            });

            if (gap / n < _options.ConvergenceTolerance)
                break;
        }

        var parameters = new LinearModelParameters(w, bias);
        var transform = new LinearScoringTransform(parameters, _featureColumn);
        _progress.OnCompleted();

        return new Model(transform, parameters, input.TrainData.Schema);
    }

    /// <summary>
    /// Returns the α that maximizes H(α) - (α - current)·margin - (α - current)²·curvature/2.
    /// Setting the derivative to zero and substituting α = 1/(1 + exp(u)), where u is the margin
    /// after the update, gives u - margin - curvature·(α(u) - current) = 0. The left side increases
    /// in u with slope ≥ 1, so there is one root, which a bracket holds. Newton's method alone can
    /// jump to and fro across the sigmoid for hundreds of steps when the curvature is large, without
    /// leaving the bracket, so a Newton step is taken only while it at least halves the step before
    /// the last one. Otherwise the bracket is halved.
    /// </summary>
    internal static double MaximizeDual(double margin, double current, double curvature)
    {
        double lo = margin - curvature * current;
        double hi = margin + curvature * (1.0 - current);
        double u = Math.Clamp(margin, lo, hi);
        double last = hi - lo, beforeLast = last;

        // Halving the bracket alone takes about 1100 steps from the widest finite one.
        for (int iter = 0; iter < 2200; iter++)
        {
            double a = 1.0 / (1.0 + Math.Exp(u));
            double g = u - margin - curvature * (a - current);
            if (g > 0) hi = u; else lo = u;

            double next = u - g / (1.0 + curvature * a * (1.0 - a));
            if (!(next >= lo && next <= hi) || Math.Abs(next - u) > 0.5 * beforeLast)
                next = 0.5 * (lo + hi);

            beforeLast = last;
            last = Math.Abs(next - u);
            u = next;
            if (last <= 1e-12 * (1.0 + Math.Abs(u)))
                break;
        }

        return 1.0 / (1.0 + Math.Exp(u));
    }

    /// <summary>log(1 + exp(-margin)) without overflow.</summary>
    private static double LogLoss(double margin)
        => Math.Max(-margin, 0) + Math.Log(1.0 + Math.Exp(-Math.Abs(margin)));

    private static double Entropy(double a)
        => a is <= 0 or >= 1 ? 0 : -a * Math.Log(a) - (1.0 - a) * Math.Log(1.0 - a);
}

public sealed record SdcaOptions
{
    /// <summary>λ in the objective. Must be positive.</summary>
    public double L2Regularization { get; init; } = 1e-4;
    /// <summary>
    /// The most passes over the data. Small data sets need hundreds or more; large ones usually meet
    /// <see cref="ConvergenceTolerance"/> after a few.
    /// </summary>
    public int NumberOfIterations { get; init; } = 1000;
    /// <summary>Training stops once the duality gap, an upper bound on P(w, b) - min P, is below this.</summary>
    public double ConvergenceTolerance { get; init; } = 1e-4;
    public int? Seed { get; init; }
}

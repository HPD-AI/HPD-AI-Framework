namespace HPD.ML.Regression;

using HPD.ML.Abstractions;
using HPD.ML.BinaryClassification;
using HPD.ML.Core;

public sealed record PoissonRegressionOptions
{
    public float L1Regularization { get; init; } = 0f;

    /// <summary>
    /// L2 penalty strength relative to the sum of the per-row losses: training minimizes
    /// Σ (exp(w·x + b) - y·(w·x + b)) + ½·L2·|w|². Equivalent to scikit-learn PoissonRegressor with alpha = L2 / n.
    /// The penalty's influence therefore fades as rows are added. The bias is not penalized. 0 disables it.
    /// </summary>
    public float L2Regularization { get; init; } = 1f;

    public int MemorySize { get; init; } = 20;
    public double OptimizationTolerance { get; init; } = 1e-7;
    public int MaxIterations { get; init; } = 100;
}

/// <summary>
/// Poisson regression via L-BFGS with analytic gradients.
/// Model: E[y] = exp(w·x + b), trained by minimizing Poisson negative log-likelihood.
/// Useful for count data (insurance claims, event rates, healthcare).
/// </summary>
public sealed class PoissonRegressionLearner : IFoldAware, IRequiresColumns
{
    private readonly string _labelColumn;
    private readonly string _featureColumn;
    private readonly PoissonRegressionOptions _options;
    private readonly ProgressSubject _progress = new();

    public PoissonRegressionLearner(
        string labelColumn = "Label",
        string featureColumn = "Features",
        PoissonRegressionOptions? options = null)
    {
        _labelColumn = labelColumn;
        _featureColumn = featureColumn;
        _options = options ?? new PoissonRegressionOptions();
    }

    public IObservable<ProgressEvent> Progress => _progress;

    public bool LearnsFromLabels => true;

    int IFoldAware.MostFoldsAtOnce => int.MaxValue;

    IEnumerable<ColumnRequirement> IRequiresColumns.RequiredColumns
        => [new(_featureColumn, ColumnKind.Features), new(_labelColumn, ColumnKind.Number)];

    public DataSchema GetOutputSchema(DataSchema inputSchema)
        => inputSchema.With(new DataField("Score", DataType.Float32));

    public IModel Fit(LearnerInput input, CancellationToken ct = default)
    {
        input.RefuseInitialModel(this);
        input.RefuseLabelNamedLikeOutput(this, _labelColumn);

        // Validate: Poisson requires non-negative labels
        using var rows = RegressionDataLoader.Load(input.TrainData, _featureColumn, _labelColumn, ct, block =>
        {
            for (int i = 0; i < block.Count; i++)
                if (block.Label(i) < 0)
                    throw new ArgumentException(
                        $"Poisson regression requires non-negative labels. Found {block.Label(i)} at row {block.First + i}.");
        });
        int n = rows.Count;
        int d = rows.Width;

        var loss = LinearLoss.Of(rows, (label, score) =>
        {
            var rate = Math.Exp(Math.Clamp(score, -50.0, 50.0));
            return (rate - label * score, rate - label);
        }, ct);

        var optimizer = new LbfgsOptimizer(
            memorySize: _options.MemorySize,
            tolerance: _options.OptimizationTolerance,
            maxIterations: _options.MaxIterations,
            l1Regularization: _options.L1Regularization,
            l2Regularization: _options.L2Regularization);

        var initial = new double[d + 1];
        var optimized = optimizer.Minimize(loss.At, initial, n, _progress);

        var weights = optimized[..d];
        var bias = optimized[d];

        var parameters = new LinearModelParameters(weights, bias);
        // Poisson: scoring applies exp() to the linear score
        var transform = new RegressionScoringTransform(parameters, _featureColumn, applyExp: true);

        _progress.OnCompleted();
        return new Model(transform, parameters, input.TrainData.Schema);
    }
}

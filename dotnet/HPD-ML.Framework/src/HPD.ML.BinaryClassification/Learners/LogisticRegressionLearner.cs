namespace HPD.ML.BinaryClassification;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// Logistic regression via L-BFGS optimization.
///
/// Objective: (-Σ[y·log(σ(w·x+b)) + (1-y)·log(1-σ(w·x+b))] + ½·L2·|w|²) / n
///
/// L-BFGS uses analytic gradients and gradient history to approximate the inverse Hessian.
/// </summary>
public sealed class LogisticRegressionLearner : IFoldAware, IRequiresColumns
{
    string? IFoldAware.ClassColumn(DataSchema inputSchema) => _labelColumn;

    private readonly string _labelColumn;
    private readonly string _featureColumn;
    private readonly LogisticRegressionOptions _options;
    private readonly ProgressSubject _progress = new();

    public LogisticRegressionLearner(
        string labelColumn = "Label",
        string featureColumn = "Features",
        LogisticRegressionOptions? options = null)
    {
        _labelColumn = labelColumn;
        _featureColumn = featureColumn;
        _options = options ?? new LogisticRegressionOptions();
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

    public IModel Fit(LearnerInput input, CancellationToken ct = default)
    {
        input.RefuseInitialModel(this);
        input.RefuseLabelNamedLikeOutput(this, _labelColumn);

        var (features, labels, featureCount) = TrainingDataLoader.Load(
            input.TrainData, _featureColumn, _labelColumn, ct);
        int n = features.Rows;

        var loss = new LinearLoss(features, (row, logit) =>
        {
            // Log(1 + Exp(x)) and the sigmoid need only Exp(-|x|), which is never too large.
            double small = Math.Exp(-Math.Abs(logit)), probability = logit >= 0 ? 1 / (1 + small) : small / (1 + small);
            bool wrong = labels[row] == (logit < 0);
            return (Math.Log(1 + small) + (wrong ? Math.Abs(logit) : 0), probability - (labels[row] ? 1 : 0));
        }, ct);

        var initial = new double[featureCount + 1];

        var optimizer = new LbfgsOptimizer(
            memorySize: _options.MemorySize,
            tolerance: _options.OptimizationTolerance,
            maxIterations: _options.MaxIterations,
            l1Regularization: _options.L1Regularization,
            l2Regularization: _options.L2Regularization);

        var optimized = optimizer.Minimize(loss.At, initial, n, _progress);
        var weights = optimized[..featureCount];
        var bias = optimized[featureCount];

        var parameters = new LinearModelParameters(weights, bias);
        var transform = new LinearScoringTransform(parameters, _featureColumn);
        _progress.OnCompleted();

        return new Model(transform, parameters, input.TrainData.Schema);
    }
}

public sealed record LogisticRegressionOptions
{
    public float L1Regularization { get; init; } = 0f;

    /// <summary>
    /// L2 penalty strength relative to the sum of the per-row losses: training minimizes
    /// Σ logloss + ½·L2·|w|². Equivalent to scikit-learn with C = 1 / L2.
    /// The penalty's influence therefore fades as rows are added. The bias is not penalized. 0 disables it.
    /// </summary>
    public float L2Regularization { get; init; } = 1f;

    public int MemorySize { get; init; } = 20;
    public double OptimizationTolerance { get; init; } = 1e-7;
    public int MaxIterations { get; init; } = 100;
}

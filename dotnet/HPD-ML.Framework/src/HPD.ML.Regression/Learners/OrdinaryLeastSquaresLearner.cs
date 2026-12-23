namespace HPD.ML.Regression;

using HPD.ML.Abstractions;
using HPD.ML.BinaryClassification;
using HPD.ML.Core;

public sealed record OlsOptions
{
    public float L1Regularization { get; init; } = 0f;

    /// <summary>
    /// L2 penalty strength relative to the sum of the per-row losses: training minimizes
    /// Σ ½(w·x + b - y)² + ½·L2·|w|². Equivalent to scikit-learn Ridge with alpha = L2.
    /// The penalty's influence therefore fades as rows are added. The bias is not penalized. 0 disables it.
    /// </summary>
    public float L2Regularization { get; init; } = 1f;

    public int MemorySize { get; init; } = 20;
    public double OptimizationTolerance { get; init; } = 1e-7;
    public int MaxIterations { get; init; } = 100;
}

/// <summary>
/// Ordinary Least Squares regression via L-BFGS with analytic gradients.
/// Minimizes (Σ ½(w·x + b - y)² + ½·L2·|w|²) / n.
/// </summary>
public sealed class OrdinaryLeastSquaresLearner : ILearner, IRequiresColumns
{
    private readonly string _labelColumn;
    private readonly string _featureColumn;
    private readonly OlsOptions _options;
    private readonly ProgressSubject _progress = new();

    public OrdinaryLeastSquaresLearner(
        string labelColumn = "Label",
        string featureColumn = "Features",
        OlsOptions? options = null)
    {
        _labelColumn = labelColumn;
        _featureColumn = featureColumn;
        _options = options ?? new OlsOptions();
    }

    public IObservable<ProgressEvent> Progress => _progress;

    IEnumerable<ColumnRequirement> IRequiresColumns.RequiredColumns
        => [new(_featureColumn, ColumnKind.Features), new(_labelColumn, ColumnKind.Number)];

    public ISchema GetOutputSchema(ISchema inputSchema)
    {
        var columns = inputSchema.Columns.ToList();
        columns.Add(new Column("Score", FieldType.Scalar<float>()));
        return new Schema(columns, inputSchema.Level);
    }

    public IModel Fit(LearnerInput input)
    {
        input.RefuseInitialModel(this);
        input.RefuseLabelNamedLikeOutput(this, _labelColumn);

        var (features, labels, featureCount) = RegressionDataLoader.Load(
            input.TrainData, _featureColumn, _labelColumn);
        int n = features.Count;
        int d = featureCount;

        (double Loss, double[] Gradient) MeanLoss(double[] parameters)
        {
            var totalLoss = 0.0;
            var gradient = new double[d + 1];

            for (int i = 0; i < n; i++)
            {
                var score = parameters[d];
                for (int j = 0; j < d; j++)
                    score += parameters[j] * features[i][j];

                var diff = score - labels[i];
                totalLoss += diff * diff;
                for (int j = 0; j < d; j++)
                    gradient[j] += diff * features[i][j];
                gradient[d] += diff;
            }

            for (int i = 0; i < gradient.Length; i++)
                gradient[i] /= n;

            return (totalLoss / (2.0 * n), gradient);
        }

        var optimizer = new LbfgsOptimizer(
            memorySize: _options.MemorySize,
            tolerance: _options.OptimizationTolerance,
            maxIterations: _options.MaxIterations,
            l1Regularization: _options.L1Regularization,
            l2Regularization: _options.L2Regularization);

        var initial = new double[d + 1];
        var optimized = optimizer.Minimize(MeanLoss, initial, n, _progress);

        var weights = optimized[..d];
        var bias = optimized[d];

        var parameters = new LinearModelParameters(weights, bias);
        var transform = new RegressionScoringTransform(parameters, _featureColumn);

        _progress.OnCompleted();
        return new Model(transform, parameters);
    }

    public Task<IModel> FitAsync(LearnerInput input, CancellationToken ct = default)
        => Task.Run(() => Fit(input), ct);
}

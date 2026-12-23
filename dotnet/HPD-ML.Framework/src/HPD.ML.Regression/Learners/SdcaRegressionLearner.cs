namespace HPD.ML.Regression;

using HPD.ML.Abstractions;
using HPD.ML.BinaryClassification;
using HPD.ML.Core;

public sealed record SdcaRegressionOptions
{
    /// <summary>λ in the objective. Must be positive.</summary>
    public double L2Regularization { get; init; } = 1e-4;
    /// <summary>
    /// The most passes over the data. Small data sets need hundreds; large ones usually meet
    /// <see cref="ConvergenceTolerance"/> after a few.
    /// </summary>
    public int NumberOfIterations { get; init; } = 1000;
    /// <summary>Training stops once P(w, b) is proven to be within this fraction of itself from its minimum.</summary>
    public double ConvergenceTolerance { get; init; } = 1e-4;
    public int? Seed { get; init; }
}

/// <summary>
/// Stochastic Dual Coordinate Ascent for regression with squared loss.
///
/// Minimizes P(w, b) = (1/2n) Σ (yᵢ - w·xᵢ - b)² + (λ/2)(‖w‖² + b²).
/// The bias is the weight of a constant feature of 1, so it is regularized like any other weight.
///
/// The dual is D(α) = (1/n) Σ (αᵢyᵢ - αᵢ²/2) - (λ/2)(‖w‖² + b²), where (w, b) = (1/(λn)) Σ αᵢ(xᵢ, 1).
/// Each step maximizes D exactly over one αᵢ:
/// Δαᵢ = (yᵢ - w·xᵢ - b - αᵢ) / (1 + ‖(xᵢ, 1)‖²/(λn)).
/// </summary>
public sealed class SdcaRegressionLearner : ILearner, IRequiresColumns
{
    private readonly string _labelColumn;
    private readonly string _featureColumn;
    private readonly SdcaRegressionOptions _options;
    private readonly ProgressSubject _progress = new();

    public SdcaRegressionLearner(
        string labelColumn = "Label",
        string featureColumn = "Features",
        SdcaRegressionOptions? options = null)
    {
        _labelColumn = labelColumn;
        _featureColumn = featureColumn;
        _options = options ?? new SdcaRegressionOptions();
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

        var (features, labels, dim) = RegressionDataLoader.Load(
            input.TrainData, _featureColumn, _labelColumn);
        int n = features.Count;

        double lambda = _options.L2Regularization;
        // The primal weights are α/(λn): without regularization there is no dual to ascend.
        if (!(lambda > 0))
            throw new ArgumentOutOfRangeException(
                nameof(SdcaRegressionOptions.L2Regularization), lambda, "SDCA requires L2Regularization > 0.");
        double scaling = 1.0 / (lambda * n);
        var rng = _options.Seed.HasValue ? new Random(_options.Seed.Value) : Random.Shared;

        // Initialize dual variables and primal weights
        double[] alpha = new double[n];
        double[] weights = new double[dim];
        double bias = 0;

        // Curvature of D in each coordinate: 1 + ‖(xᵢ, 1)‖² / (λn)
        double[] curvature = new double[n];
        for (int i = 0; i < n; i++)
            curvature[i] = 1.0 + scaling * (1.0 + features[i].Sum(v => v * v));

        double Residual(int i)
        {
            double score = bias;
            for (int j = 0; j < dim; j++)
                score += weights[j] * features[i][j];
            return labels[i] - score;
        }

        for (int iter = 0; iter < _options.NumberOfIterations; iter++)
        {
            int[] perm = Enumerable.Range(0, n).ToArray();
            rng.Shuffle(perm);

            foreach (int i in perm)
            {
                double deltaAlpha = (Residual(i) - alpha[i]) / curvature[i];
                alpha[i] += deltaAlpha;

                // Keep (w, b) = (1/(λn)) Σ αᵢ(xᵢ, 1)
                double step = deltaAlpha * scaling;
                for (int j = 0; j < dim; j++)
                    weights[j] += step * features[i][j];
                bias += step;
            }

            // Because (w, b) is derived from α, the duality gap P(w, b) - D(α) is (1/2n) Σ (residualᵢ - αᵢ)².
            // It bounds how far the objective is from its minimum.
            double loss = 0, gap = 0;
            for (int i = 0; i < n; i++)
            {
                double residual = Residual(i);
                loss += residual * residual;
                gap += (residual - alpha[i]) * (residual - alpha[i]);
            }
            loss = loss / (2 * n) + lambda / 2 * (weights.Sum(w => w * w) + bias * bias);
            gap /= 2 * n;

            _progress.OnNext(new ProgressEvent
            {
                Epoch = iter,
                MetricValue = loss,
                MetricName = "SquaredLoss"
            });

            if (gap <= _options.ConvergenceTolerance * loss)
                break;
        }

        var parameters = new LinearModelParameters(weights, bias);
        var transform = new RegressionScoringTransform(parameters, _featureColumn);

        _progress.OnCompleted();
        return new Model(transform, parameters);
    }

    public Task<IModel> FitAsync(LearnerInput input, CancellationToken ct = default)
        => Task.Run(() => Fit(input), ct);
}

namespace HPD.ML.Regression;

using HPD.ML.Abstractions;
using HPD.ML.BinaryClassification;
using HPD.ML.Core;

public sealed record OnlineGradientDescentOptions
{
    public double LearningRate { get; init; } = 0.1;
    public double L2Regularization { get; init; } = 0;
    public int NumberOfIterations { get; init; } = 1;
    public bool AverageWeights { get; init; } = true;
    public bool DecreaseLearningRate { get; init; } = false;
}

/// <summary>
/// Online gradient descent for regression with squared loss.
/// Processes one sample at a time, supports weight averaging and warm-start: an InitialModel may come from
/// any linear regression trained on the same features, but not from Poisson, whose score is an exponential.
/// </summary>
public sealed class OnlineGradientDescentLearner : IContinuableLearner, IRequiresColumns
{
    private readonly string _labelColumn;
    private readonly string _featureColumn;
    private readonly OnlineGradientDescentOptions _options;
    private readonly ProgressSubject _progress = new();

    public OnlineGradientDescentLearner(
        string labelColumn = "Label",
        string featureColumn = "Features",
        OnlineGradientDescentOptions? options = null)
    {
        _labelColumn = labelColumn;
        _featureColumn = featureColumn;
        _options = options ?? new OnlineGradientDescentOptions();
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

    public IModel Fit(LearnerInput input, CancellationToken ct = default)
    {
        input.RefuseLabelNamedLikeOutput(this, _labelColumn);
        var initial = InitialLinearModel.Get<RegressionScoringTransform>(
            input, this, "a linear regression (and not Poisson)", scoring => !scoring.AppliesExp);
        var (features, labels, featureCount) = RegressionDataLoader.Load(
            input.TrainData, _featureColumn, _labelColumn, ct);
        InitialLinearModel.CheckFeatureCount(initial, featureCount, _featureColumn);
        int n = features.Count;

        // Initialize from initial model if provided
        double[] weights = new double[featureCount];
        double bias = 0;
        if (initial is not null)
        {
            for (int j = 0; j < featureCount; j++)
                weights[j] = initial.Weights[j];
            bias = initial.Bias;
        }

        // Averaged weights accumulators
        double[] avgWeights = new double[featureCount];
        double avgBias = 0;
        long totalSamples = 0;

        for (int pass = 0; pass < _options.NumberOfIterations; pass++)
        {
            double passLoss = 0;

            for (int i = 0; i < n; i++)
            {
                ct.ThrowIfCancellationRequested();
                // Learning rate with optional decay
                double lr = _options.DecreaseLearningRate
                    ? _options.LearningRate / (1.0 + pass * n + i)
                    : _options.LearningRate;

                // Predict
                double score = bias;
                for (int j = 0; j < featureCount; j++)
                    score += weights[j] * features[i][j];

                // Gradient of squared loss: (score - label)
                double grad = score - labels[i];
                passLoss += 0.5 * grad * grad;

                // Update: w -= lr * (grad * x + λw)
                for (int j = 0; j < featureCount; j++)
                    weights[j] -= lr * (grad * features[i][j] + _options.L2Regularization * weights[j]);
                bias -= lr * grad;

                // Accumulate for averaging
                if (_options.AverageWeights)
                {
                    totalSamples++;
                    for (int j = 0; j < featureCount; j++)
                        avgWeights[j] += weights[j];
                    avgBias += bias;
                }
            }

            _progress.OnNext(new ProgressEvent
            {
                Epoch = pass,
                MetricValue = passLoss / Math.Max(n, 1),
                MetricName = "SquaredLoss"
            });
        }

        // Build model
        double[] finalWeights;
        double finalBias;
        if (_options.AverageWeights && totalSamples > 0)
        {
            finalWeights = avgWeights.Select(w => w / totalSamples).ToArray();
            finalBias = avgBias / totalSamples;
        }
        else
        {
            finalWeights = weights;
            finalBias = bias;
        }

        var parameters = new LinearModelParameters(finalWeights, finalBias);
        var transform = new RegressionScoringTransform(parameters, _featureColumn);

        _progress.OnCompleted();
        return new Model(transform, parameters, input.TrainData.Schema);
    }
}

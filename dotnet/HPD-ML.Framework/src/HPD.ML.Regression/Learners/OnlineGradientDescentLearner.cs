namespace HPD.ML.Regression;

using System.Runtime.CompilerServices;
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
public sealed class OnlineGradientDescentLearner : IContinuableLearner, IFoldAware, IRequiresColumns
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

    public bool LearnsFromLabels => true;

    int IFoldAware.MostFoldsAtOnce => int.MaxValue;

    IEnumerable<ColumnRequirement> IRequiresColumns.RequiredColumns
        => [new(_featureColumn, ColumnKind.Features), new(_labelColumn, ColumnKind.Number)];

    public DataSchema GetOutputSchema(DataSchema inputSchema)
        => inputSchema.With(new DataField("Score", DataType.Float32));

    // Optimized from the start: most programs train once, and the loop is inside a try.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public IModel Fit(LearnerInput input, CancellationToken ct = default)
    {
        input.RefuseLabelNamedLikeOutput(this, _labelColumn);
        var initial = InitialLinearModel.Get<RegressionScoringTransform>(
            input, this, "a linear regression (and not Poisson)", scoring => !scoring.AppliesExp);
        using var rows = RegressionDataLoader.Load(input.TrainData, _featureColumn, _labelColumn, ct);
        int n = rows.Count, featureCount = rows.Width;
        InitialLinearModel.CheckFeatureCount(initial, featureCount, _featureColumn);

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

            foreach (var block in rows.InOrder())
            for (int k = 0; k < block.Count; k++)
            {
                ct.ThrowIfCancellationRequested();
                long i = block.First + k;
                // Learning rate with optional decay
                double lr = _options.DecreaseLearningRate
                    ? _options.LearningRate / (1.0 + pass * n + i)
                    : _options.LearningRate;

                // Predict
                var x = block[k];
                double score = bias;
                for (int j = 0; j < featureCount; j++)
                    score += weights[j] * x[j];

                // Gradient of squared loss: (score - label)
                double grad = score - block.Label(k);
                passLoss += 0.5 * grad * grad;

                // Update: w -= lr * (grad * x + λw)
                for (int j = 0; j < featureCount; j++)
                    weights[j] -= lr * (grad * x[j] + _options.L2Regularization * weights[j]);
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

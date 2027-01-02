namespace HPD.ML.BinaryClassification;

using System.Runtime.CompilerServices;
using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// Online averaged perceptron.
///
/// Updates weights when a prediction is wrong, averages weights across all iterations.
/// The averaged weights generalize better than the final weights (voted perceptron theory).
///
/// Supports online learning via InitialModel — resume training on new data. The model may come from any
/// linear classifier trained on the same features; any other one is an error.
/// </summary>
public sealed class AveragedPerceptronLearner : IContinuableLearner, IFoldAware, IRequiresColumns
{
    string? IFoldAware.ClassColumn(DataSchema inputSchema) => _labelColumn;

    private readonly string _labelColumn;
    private readonly string _featureColumn;
    private readonly AveragedPerceptronOptions _options;
    private readonly ProgressSubject _progress = new();

    public AveragedPerceptronLearner(
        string labelColumn = "Label",
        string featureColumn = "Features",
        AveragedPerceptronOptions? options = null)
    {
        _labelColumn = labelColumn;
        _featureColumn = featureColumn;
        _options = options ?? new AveragedPerceptronOptions();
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
        input.RefuseLabelNamedLikeOutput(this, _labelColumn);
        var initial = InitialLinearModel.Get<LinearScoringTransform>(input, this, "a linear classifier");
        using var rows = TrainingDataLoader.Load(input.TrainData, _featureColumn, _labelColumn, ct);
        int n = rows.Count, featureCount = rows.Width;
        InitialLinearModel.CheckFeatureCount(initial, featureCount, _featureColumn);

        // Initialize from InitialModel if provided (online learning)
        double[] w, avgW;
        double bias, avgBias;
        int t = 0;

        if (initial is not null)
        {
            w = new double[featureCount];
            for (int i = 0; i < featureCount; i++)
                w[i] = initial.Weights[i];
            bias = initial.Bias;
        }
        else
        {
            w = new double[featureCount];
            bias = 0;
        }

        avgW = new double[featureCount];
        Array.Copy(w, avgW, featureCount);
        avgBias = bias;

        for (int epoch = 0; epoch < _options.NumberOfIterations; epoch++)
        {
            int errors = 0;

            foreach (var block in rows.InOrder())
            for (int i = 0; i < block.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                t++;
                var x = block[i];
                double y = block.Label(i) ? 1.0 : -1.0;

                // Predict
                double wx = bias;
                for (int j = 0; j < featureCount; j++)
                    wx += w[j] * x[j];

                double prediction = wx >= 0 ? 1.0 : -1.0;

                // Update on error (or margin violation for hinge loss)
                double lr = _options.DecreaseLearningRate
                    ? _options.LearningRate / (1.0 + t * 0.001)
                    : _options.LearningRate;

                if (y * wx < 1.0) // hinge loss margin
                {
                    for (int j = 0; j < featureCount; j++)
                        w[j] += lr * y * x[j];
                    bias += lr * y;

                    if (prediction != y) errors++;
                }

                // L2 regularization
                if (_options.L2Regularization > 0)
                {
                    double decay = 1.0 - lr * _options.L2Regularization;
                    for (int j = 0; j < featureCount; j++)
                        w[j] *= decay;
                }

                // Running average
                double alpha = 1.0 / t;
                for (int j = 0; j < featureCount; j++)
                    avgW[j] = avgW[j] * (1 - alpha) + w[j] * alpha;
                avgBias = avgBias * (1 - alpha) + bias * alpha;
            }

            double errorRate = (double)errors / n;
            _progress.OnNext(new ProgressEvent
            {
                Epoch = epoch,
                MetricValue = errorRate,
                MetricName = "ErrorRate"
            });
        }

        // Use averaged weights for final model
        var parameters = new LinearModelParameters(avgW, avgBias);

        // Perceptron outputs uncalibrated scores — add Platt scaling if validation data available
        ITransform transform = new LinearScoringTransform(parameters, _featureColumn);

        if (input.ValidationData is not null)
        {
            ct.ThrowIfCancellationRequested();
            var scored = transform.Apply(input.ValidationData);
            var calibrator = CalibratorTransform.Fit(scored, _labelColumn);
            transform = TransformComposer.Compose(transform, calibrator);
        }

        _progress.OnCompleted();
        return new Model(transform, parameters, input.TrainData.Schema);
    }
}

public sealed record AveragedPerceptronOptions
{
    public double LearningRate { get; init; } = 1.0;
    public bool DecreaseLearningRate { get; init; } = false;
    public double L2Regularization { get; init; } = 0;
    public int NumberOfIterations { get; init; } = 10;
}

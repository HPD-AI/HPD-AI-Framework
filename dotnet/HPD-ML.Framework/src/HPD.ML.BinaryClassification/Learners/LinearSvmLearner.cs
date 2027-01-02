namespace HPD.ML.BinaryClassification;

using System.Runtime.CompilerServices;
using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// Linear SVM via PEGASOS (Primal Estimated sub-GrAdient SOlver for SVM).
///
/// Minimizes: (λ/2)||w||² + (1/n)Σmax(0, 1 - y(w·x + b))
///
/// PEGASOS alternates between SGD steps on the hinge loss
/// and projection to the L2 ball of radius 1/√λ.
/// </summary>
public sealed class LinearSvmLearner : IFoldAware, IRequiresColumns
{
    string? IFoldAware.ClassColumn(DataSchema inputSchema) => _labelColumn;

    private readonly string _labelColumn;
    private readonly string _featureColumn;
    private readonly LinearSvmOptions _options;
    private readonly ProgressSubject _progress = new();

    public LinearSvmLearner(
        string labelColumn = "Label",
        string featureColumn = "Features",
        LinearSvmOptions? options = null)
    {
        _labelColumn = labelColumn;
        _featureColumn = featureColumn;
        _options = options ?? new LinearSvmOptions();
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

        using var rows = TrainingDataLoader.Load(input.TrainData, _featureColumn, _labelColumn, ct, bytesPerRow: sizeof(int));
        int n = rows.Count, featureCount = rows.Width;

        var w = new double[featureCount];
        var bias = 0.0;
        double lambda = _options.Lambda;

        var rng = _options.Seed.HasValue ? new Random(_options.Seed.Value) : Random.Shared;
        int t = 0;

        for (int epoch = 0; epoch < _options.NumberOfIterations; epoch++)
        {
            double epochLoss = 0;

            foreach (var chunk in rows.Shuffled(rng))
            for (int k = 0; k < chunk.Count; k++)
            {
                ct.ThrowIfCancellationRequested();
                t++;
                double eta = 1.0 / (lambda * t); // learning rate = 1/(λt)
                int i = chunk.Slots[k];
                var x = chunk.Row(i);
                double y = chunk.Labels[i] ? 1.0 : -1.0;

                // Compute w·x + b
                double wx = bias;
                for (int j = 0; j < featureCount; j++)
                    wx += w[j] * x[j];

                double margin = y * wx;

                // Hinge loss subgradient
                if (margin < 1.0)
                {
                    for (int j = 0; j < featureCount; j++)
                        w[j] = (1.0 - eta * lambda) * w[j] + eta * y * x[j];
                    if (!_options.NoBias)
                        bias += eta * y;
                    epochLoss += 1.0 - margin;
                }
                else
                {
                    // Only regularization update
                    for (int j = 0; j < featureCount; j++)
                        w[j] *= (1.0 - eta * lambda);
                }

                // PEGASOS projection: ||w|| ≤ 1/√λ
                if (_options.PerformProjection)
                {
                    double norm = 0;
                    for (int j = 0; j < featureCount; j++)
                        norm += w[j] * w[j];
                    norm = Math.Sqrt(norm);

                    double maxNorm = 1.0 / Math.Sqrt(lambda);
                    if (norm > maxNorm)
                    {
                        double scale = maxNorm / norm;
                        for (int j = 0; j < featureCount; j++)
                            w[j] *= scale;
                    }
                }
            }

            _progress.OnNext(new ProgressEvent
            {
                Epoch = epoch,
                MetricValue = epochLoss / n,
                MetricName = "HingeLoss"
            });
        }

        var parameters = new LinearModelParameters(w, bias);

        // SVM outputs uncalibrated scores — add Platt scaling if validation data available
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

public sealed record LinearSvmOptions
{
    public double Lambda { get; init; } = 0.001;
    public int NumberOfIterations { get; init; } = 10;
    public bool PerformProjection { get; init; } = true;
    public bool NoBias { get; init; } = false;
    public int? Seed { get; init; }
}

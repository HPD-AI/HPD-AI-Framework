namespace HPD.ML.MulticlassClassification;

using HPD.ML.Abstractions;
using HPD.ML.BinaryClassification;
using HPD.ML.Core;

/// <summary>
/// Logistic regression for several classes (softmax), with the L-BFGS optimizer.
///
/// Objective: (-Σ log(probability of the right class) + ½·L2·|w|²) / n
/// </summary>
public sealed class MulticlassLogisticRegressionLearner : ILearner, IRequiresColumns
{
    private readonly string _labelColumn;
    private readonly string _featureColumn;
    private readonly MulticlassLogisticRegressionOptions _options;
    private readonly ProgressSubject _progress = new();

    /// <exception cref="ArgumentException">An option cannot be used.</exception>
    public MulticlassLogisticRegressionLearner(
        string labelColumn = "Label",
        string featureColumn = "Features",
        MulticlassLogisticRegressionOptions? options = null)
    {
        _labelColumn = labelColumn;
        _featureColumn = featureColumn;
        _options = options ?? new();

        OptionCheck.Classes(_options.NumberOfClasses);
        OptionCheck.AtLeastZero(_options.L1Regularization, nameof(_options.L1Regularization));
        OptionCheck.AtLeastZero(_options.L2Regularization, nameof(_options.L2Regularization));
        OptionCheck.AtLeastZero(_options.OptimizationTolerance, nameof(_options.OptimizationTolerance));
        OptionCheck.AtLeastOne(_options.MemorySize, nameof(_options.MemorySize));
        OptionCheck.AtLeastOne(_options.MaxIterations, nameof(_options.MaxIterations));
    }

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
        var loss = new SoftmaxLoss(rows, CheckCancelled);

        // Two classes share the work: each gets half of the weight w that LogisticRegression would give to one, and so
        // half of the penalty |w|². With this the two learners, and scikit-learn, agree.
        double share = rows.Seen.Length == 2 ? 0.5 : 1;
        var optimizer = new LbfgsOptimizer(
            _options.MemorySize, _options.OptimizationTolerance, _options.MaxIterations,
            _options.L1Regularization * share, _options.L2Regularization / share, biasCount: rows.Seen.Length);
        var optimized = optimizer.Minimize(loss.At, new double[loss.ParameterCount], rows.Count, _progress);

        // The best bias of a class without rows is negative infinity: it never happens.
        int features = rows.FeatureCount;
        var weights = new double[checked(rows.ClassCount * features)];
        var biases = new double[rows.ClassCount];
        Array.Fill(biases, double.NegativeInfinity);
        for (int i = 0; i < rows.Seen.Length; i++)
        {
            optimized.AsSpan(i * features, features).CopyTo(weights.AsSpan(rows.Seen[i] * features));
            biases[rows.Seen[i]] = optimized[rows.Seen.Length * features + i];
        }

        var parameters = new MulticlassLinearParameters(weights, biases);
        _progress.OnCompleted();
        return new Model(new ClassScoringTransform(parameters, _featureColumn), parameters);
    }

    public Task<IModel> FitAsync(LearnerInput input, CancellationToken ct = default)
        => Task.Run(() => Fit(input, ct), ct);
}

public sealed record MulticlassLogisticRegressionOptions
{
    /// <summary>
    /// How many classes there are, numbered from 0. Without it, it is the largest label plus 1, and every class must
    /// have rows. Set it if a class may have none: its probability is then always 0.
    /// </summary>
    public int? NumberOfClasses { get; init; }

    /// <summary>After training, every weight and bias is moved this much towards 0, as in LogisticRegression. 0 disables it.</summary>
    public float L1Regularization { get; init; } = 0f;

    /// <summary>
    /// L2 penalty strength relative to the sum of the per-row losses: training minimizes Σ logloss + ½·L2·|w|².
    /// Equivalent to scikit-learn with C = 1 / L2. Its influence fades as rows are added. A bias is not penalized. 0
    /// disables it.
    /// </summary>
    public float L2Regularization { get; init; } = 1f;

    /// <summary>How many earlier steps the optimizer remembers.</summary>
    public int MemorySize { get; init; } = 20;

    /// <summary>Training ends when the slope of the mean loss is smaller than this.</summary>
    public double OptimizationTolerance { get; init; } = 1e-7;

    /// <summary>Training ends after this many steps at the latest. Features of very different size need many more.</summary>
    public int MaxIterations { get; init; } = 100;
}

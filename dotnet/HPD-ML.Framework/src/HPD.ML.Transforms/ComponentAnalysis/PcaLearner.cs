namespace HPD.ML.Transforms;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// How many components a PCA keeps. Set <see cref="Components"/> or <see cref="VarianceToKeep"/>, or neither, which keeps
/// 95 % of the variance.
/// </summary>
public sealed record PcaOptions
{
    /// <summary>This many components, at most as many as there are values in a row and as there are rows.</summary>
    public int? Components { get; init; }

    /// <summary>
    /// As few components as together keep at least this share of how much the rows vary: more than 0, up to 1.
    /// How many that are is known only after fitting.
    /// </summary>
    public double? VarianceToKeep { get; init; }

    /// <summary>
    /// Scales every component to a variance of 1, so that all count the same for the next step, as K-Means or a support
    /// vector machine may need. It hides which components are the important ones.
    /// </summary>
    public bool Whiten { get; init; }
}

/// <summary>
/// Principal component analysis: finds the directions in which the rows vary most, so that a few numbers can stand for
/// many that move together. See <see cref="PcaSolver"/> for how they are found. The result does not depend on chance.
/// </summary>
public sealed class PcaLearner : ILearner, IRequiresColumns
{
    private const double UsualVarianceToKeep = 0.95;

    private readonly string _columnName;
    private readonly string? _outputColumnName;
    private readonly PcaOptions _options;
    private readonly ProgressSubject _progress = new();

    public PcaLearner(string columnName = "Features", PcaOptions? options = null, string? outputColumnName = null)
    {
        _columnName = columnName;
        _outputColumnName = outputColumnName;
        _options = options ?? new PcaOptions();

        if (_options is { Components: not null, VarianceToKeep: not null })
            throw new ArgumentException(
                $"Set {nameof(PcaOptions.Components)} or {nameof(PcaOptions.VarianceToKeep)}, not both: each decides how many components are kept.", nameof(options));
        if (_options.Components < 1)
            throw new ArgumentException($"{nameof(PcaOptions.Components)} is {_options.Components}, but at least 1 is needed.", nameof(options));
        if (_options.VarianceToKeep is { } share && !(share > 0 && share <= 1))
            throw new ArgumentException(FormattableString.Invariant(
                $"{nameof(PcaOptions.VarianceToKeep)} is {share}, but it is a share: more than 0 and at most 1, such as 0.95."), nameof(options));
    }

    public IObservable<ProgressEvent> Progress => _progress;

    public bool LearnsFromLabels => false;

    IEnumerable<ColumnRequirement> IRequiresColumns.RequiredColumns => [new(_columnName, ColumnKind.Features)];

    /// <summary>Without <see cref="PcaOptions.Components"/>, a vector whose length is not known yet.</summary>
    public DataSchema GetOutputSchema(DataSchema inputSchema)
        => PcaTransform.GetOutputSchema(inputSchema, _columnName, _outputColumnName, _options.Components);

    public IModel Fit(LearnerInput input, CancellationToken ct = default)
    {
        IModel model;
        try
        {
            model = Train(input, ct);
        }
        catch (Exception error)
        {
            _progress.OnError(error);
            throw;
        }
        _progress.OnCompleted();
        return model;
    }

    private Model Train(LearnerInput input, CancellationToken ct)
    {
        input.RefuseInitialModel(this);
        GetOutputSchema(input.TrainData.Schema); // fails if the column is absent or too short

        using var training = TrainingRows<byte>.Read(
            input.TrainData, _columnName, null, null, null, ct, MissingNumbers.NaN);
        var rows = new FeatureRows(_columnName, training);
        if (rows.Count < 2)
            throw new InvalidOperationException(
                $"PCA cannot learn from column '{_columnName}': the training data has {(rows.Count == 0 ? "no rows" : "one row")}, and at least 2 are needed.");
        if (rows.Length == 0)
            throw new InvalidOperationException($"PCA cannot learn from column '{_columnName}': the first row has no values.");
        if (_options.Components is { } count)
        {
            if (count > rows.Length)
                throw new InvalidOperationException(PcaTransform.TooMany(_columnName, count, $"{rows.Length} values in a row"));
            if (count > rows.Count)
                throw new InvalidOperationException(PcaTransform.TooMany(_columnName, count, $"{rows.Count} rows"));
        }

        var parameters = new PcaSolver(rows, _progress.OnNext, ct)
            .Solve(_options.Components, _options.VarianceToKeep ?? UsualVarianceToKeep);
        return new Model(new PcaTransform(_columnName, parameters, _options.Whiten, _outputColumnName), parameters, input.TrainData.Schema);
    }
}

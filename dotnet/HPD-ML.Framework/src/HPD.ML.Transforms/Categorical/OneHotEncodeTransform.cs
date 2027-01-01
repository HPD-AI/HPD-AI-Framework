namespace HPD.ML.Transforms;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// Encodes a categorical column as indicator (one-hot) vectors.
/// A missing value is the same category as the empty text. Unknown values map to all-zeros.
/// </summary>
public sealed class OneHotEncodeTransform : ITransform, IRequiresColumns
{
    private readonly string _columnName;
    private readonly string _outputColumnName;
    private readonly Dictionary<string, int> _keyMapping;
    private readonly int _categoryCount;

    public string ColumnName => _columnName;
    public string OutputColumnName => _outputColumnName;
    public IReadOnlyDictionary<string, int> KeyMapping => _keyMapping;

    public OneHotEncodeTransform(
        string columnName,
        IReadOnlyDictionary<string, int> keyMapping,
        string? outputColumnName = null)
    {
        _columnName = columnName;
        _outputColumnName = outputColumnName ?? columnName;
        _keyMapping = Owned.Copy(keyMapping);
        _categoryCount = keyMapping.Count;
    }

    public TransformProperties Properties => new() { PreservesRowCount = true, RowsIndependent = true };

    IEnumerable<ColumnRequirement> IRequiresColumns.RequiredColumns
        => [new(_columnName) { Values = [.. _keyMapping.OrderBy(k => k.Value).Select(k => k.Key)] }];

    public DataSchema GetOutputSchema(DataSchema inputSchema) => ColumnSteps.Last(inputSchema, Output);

    // Before fitting, the number of categories is not known.
    private DataField Output => new(
        _outputColumnName,
        _categoryCount > 0 ? DataType.Vector(DataType.Float32, _categoryCount) : DataType.List(DataType.Float32),
        AnnotationSet.Empty.With("role:KeyValues", _keyMapping.OrderBy(kv => kv.Value).Select(kv => kv.Key).ToArray()));

    public IDataHandle Apply(IDataHandle input)
    {
        var output = Output;
        return ColumnSteps.ComputeLast(input, output, [_columnName], batch =>
        {
            var column = batch[_columnName];
            var vectors = new float[batch.Rows * _categoryCount];
            for (int row = 0; row < batch.Rows; row++)
                if (Category(_keyMapping, column, row) is >= 0 and var category)
                    vectors[row * _categoryCount + category] = 1f;
            return ColumnSteps.Floats(output.Type, vectors, null, batch.Rows, _categoryCount);
        });
    }

    /// <summary>The row's category, or -1 if the mapping has none for it.</summary>
    internal static int Category(Dictionary<string, int> mapping, ColumnData column, int row)
        => column.IsMissing(row) ? mapping.GetValueOrDefault("", -1) : ColumnSteps.Key(mapping, column, row);
}

/// <summary>
/// Fits a OneHotEncodeTransform by scanning for unique values.
/// </summary>
public sealed class OneHotEncodeLearner : ILearner, IRequiresColumns
{
    private readonly string _columnName;
    private readonly string? _outputColumnName;
    private readonly int _maxCategories;

    public OneHotEncodeLearner(
        string columnName,
        int maxCategories = 1000,
        string? outputColumnName = null)
    {
        _columnName = columnName;
        _maxCategories = maxCategories;
        _outputColumnName = outputColumnName;
    }

    public IObservable<ProgressEvent> Progress => new ProgressSubject();

    IEnumerable<ColumnRequirement> IRequiresColumns.RequiredColumns
        => [new(_columnName)];

    public DataSchema GetOutputSchema(DataSchema inputSchema)
        => new OneHotEncodeTransform(_columnName, new Dictionary<string, int>(), _outputColumnName)
            .GetOutputSchema(inputSchema);

    public IModel Fit(LearnerInput input, CancellationToken ct = default)
    {
        input.RefuseInitialModel(this);

        var mapping = new Dictionary<string, int>();
        foreach (var batch in input.TrainData.Batches(new() { Columns = [_columnName] }, ct))
            using (batch)
            {
                var column = batch[_columnName];
                for (int row = 0; row < batch.Rows; row++)
                    if (OneHotEncodeTransform.Category(mapping, column, row) < 0 && mapping.Count < _maxCategories)
                        mapping[column.GetValue(row)?.ToString() ?? ""] = mapping.Count;
            }

        var transform = new OneHotEncodeTransform(_columnName, mapping, _outputColumnName);
        return new Model(transform, new OneHotParameters(mapping), input.TrainData.Schema);
    }
}

public sealed record OneHotParameters(
    IReadOnlyDictionary<string, int> KeyMapping) : ILearnedParameters;

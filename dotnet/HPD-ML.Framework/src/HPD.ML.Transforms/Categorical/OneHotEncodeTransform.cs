namespace HPD.ML.Transforms;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// Encodes a categorical column as indicator (one-hot) vectors.
/// Unknown values map to all-zeros.
/// </summary>
public sealed class OneHotEncodeTransform : ITransform, IRequiresColumns
{
    private readonly string _columnName;
    private readonly string _outputColumnName;
    private readonly IReadOnlyDictionary<string, int> _keyMapping;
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

    public ISchema GetOutputSchema(ISchema inputSchema)
    {
        var columns = inputSchema.Columns
            .Where(c => c.Name != _columnName || _outputColumnName != _columnName)
            .ToList();

        var vectorCol = new Column(
            _outputColumnName,
            FieldType.Vector<float>(_categoryCount),
            AnnotationSet.Empty.With("role:KeyValues",
                _keyMapping.OrderBy(kv => kv.Value).Select(kv => kv.Key).ToArray()));

        columns.Add(vectorCol);
        return new Schema(columns, inputSchema.Level);
    }

    public IDataHandle Apply(IDataHandle input)
        => new ColumnsDataHandle(input, this.OutputSchemaFor(input.Schema), ComputedColumns.One(_outputColumnName, _columnName, row =>
        {
            var vector = new float[_categoryCount];
            if (_keyMapping.TryGetValue(row.GetValue<object>(_columnName)?.ToString() ?? "", out int category))
                vector[category] = 1f;
            return vector;
        }));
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

    public ISchema GetOutputSchema(ISchema inputSchema)
        => new OneHotEncodeTransform(_columnName, new Dictionary<string, int>(), _outputColumnName)
            .GetOutputSchema(inputSchema);

    public IModel Fit(LearnerInput input, CancellationToken ct = default)
    {
        input.RefuseInitialModel(this);

        var mapping = new Dictionary<string, int>();
        using var cursor = input.TrainData.GetCursor([_columnName]);
        while (cursor.MoveNext())
        {
            ct.ThrowIfCancellationRequested();
            var val = cursor.Current.GetValue<object>(_columnName)?.ToString() ?? "";
            if (!mapping.ContainsKey(val) && mapping.Count < _maxCategories)
                mapping[val] = mapping.Count;
        }

        var transform = new OneHotEncodeTransform(_columnName, mapping, _outputColumnName);
        return new Model(transform, new OneHotParameters(mapping), input.TrainData.Schema);
    }
}

public sealed record OneHotParameters(
    IReadOnlyDictionary<string, int> KeyMapping) : ILearnedParameters;

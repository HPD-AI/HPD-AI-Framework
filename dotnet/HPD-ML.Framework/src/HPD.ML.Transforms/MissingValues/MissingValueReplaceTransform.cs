namespace HPD.ML.Transforms;

using System.Numerics;
using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// Replaces missing/NaN/null values with a replacement value.
/// </summary>
public sealed class MissingValueReplaceTransform : ITransform, IRequiresColumns
{
    private readonly string _columnName;
    private readonly ReplacementValue _replacement;

    public string ColumnName => _columnName;
    public ReplacementValue Replacement => _replacement;

    public MissingValueReplaceTransform(string columnName, ReplacementValue replacement)
    {
        _columnName = columnName;
        _replacement = replacement;
    }

    public TransformProperties Properties => new() { PreservesRowCount = true, RowsIndependent = true };

    IEnumerable<ColumnRequirement> IRequiresColumns.RequiredColumns
        => [new(_columnName)];

    public ISchema GetOutputSchema(ISchema inputSchema)
    {
        // The column is made anew, as its values are not those that came in.
        var column = inputSchema.FindByName(_columnName);
        return column is null
            ? inputSchema
            : inputSchema.MergeHorizontal(
                new Schema([new Column(column.Name, column.Type, column.Annotations)]), ConflictPolicy.LastWriterWins);
    }

    public IDataHandle Apply(IDataHandle input)
    {
        // The learner always gives a float. In a column of doubles it is stored as one, like the values around it.
        var type = input.Schema.FindByName(_columnName)?.Type;
        var value = type is { IsVector: false } && type.ClrType == typeof(double) && _replacement.Value is float number
            ? (double)number
            : _replacement.Value;
        return new ColumnsDataHandle(input, input.Schema, (type?.IsVector, value) switch
        {
            (false, float f) when type!.ClrType == typeof(float) => Numbers(f),
            (false, double d) when type!.ClrType == typeof(double) => Numbers(d),
            _ => ComputedColumns.One(_columnName, _columnName, row => Replaced(row, value))
        });
    }

    private object? Replaced(IRow row, object value)
        => LateValue.Of(row, _columnName) is var stored && IsMissing(stored) ? value : stored;

    /// <summary>The same for a column of plain numbers.</summary>
    private ComputedColumns Numbers<T>(T value) where T : struct, IFloatingPoint<T>
        => ComputedColumns.One(_columnName, _columnName, row
            => row.TryGetValue<T>(_columnName, out var stored)
                ? T.IsNaN(stored) ? value : stored
                : IsMissing(row.GetValue<object>(_columnName)) ? value : row.GetValue<T>(_columnName));

    internal static bool IsMissing(object? value)
        => value is null
            || (value is float f && float.IsNaN(f))
            || (value is double d && double.IsNaN(d))
            || (value is string s && string.IsNullOrWhiteSpace(s));
}

/// <summary>
/// Replacement value for missing data.
/// </summary>
public sealed record ReplacementValue(object Value)
{
    public static ReplacementValue Constant(object value) => new(value);
    public static ReplacementValue Zero => new(0f);
}

/// <summary>
/// Fits a MissingValueReplaceTransform by computing mean/median/mode.
/// </summary>
public sealed class MissingValueReplaceLearner : ILearner, IRequiresColumns
{
    private readonly string _columnName;
    private readonly ReplacementStrategy _strategy;

    public MissingValueReplaceLearner(string columnName, ReplacementStrategy strategy = ReplacementStrategy.Mean)
    {
        _columnName = columnName;
        _strategy = strategy;
    }

    public IObservable<ProgressEvent> Progress => new ProgressSubject();
    IEnumerable<ColumnRequirement> IRequiresColumns.RequiredColumns
        => [new(_columnName, ColumnKind.Number)];

    public ISchema GetOutputSchema(ISchema inputSchema) => inputSchema;

    public IModel Fit(LearnerInput input, CancellationToken ct = default)
    {
        input.RefuseInitialModel(this);

        var values = new List<float>();
        using var cursor = input.TrainData.GetCursor([_columnName]);
        while (cursor.MoveNext())
        {
            ct.ThrowIfCancellationRequested();
            var val = cursor.Current.GetValue<object>(_columnName);
            if (val is float f && !float.IsNaN(f)) values.Add(f);
            else if (val is double d && !double.IsNaN(d)) values.Add((float)d);
            else if (val is int i) values.Add(i);
        }

        float replacement = _strategy switch
        {
            ReplacementStrategy.Mean => values.Count > 0 ? values.Average() : 0f,
            ReplacementStrategy.Median => values.Count > 0 ? Median(values) : 0f,
            ReplacementStrategy.Mode => values.Count > 0 ? Mode(values) : 0f,
            _ => 0f
        };

        var transform = new MissingValueReplaceTransform(_columnName, ReplacementValue.Constant(replacement));
        return new Model(transform, new MissingValueParameters(replacement), input.TrainData.Schema);
    }

    private static float Median(List<float> vals)
    {
        vals.Sort();
        int mid = vals.Count / 2;
        return vals.Count % 2 == 0
            ? (vals[mid - 1] + vals[mid]) / 2f
            : vals[mid];
    }

    private static float Mode(List<float> vals)
        => vals.GroupBy(v => v).OrderByDescending(g => g.Count()).First().Key;
}

public enum ReplacementStrategy { Mean, Median, Mode }
public sealed record MissingValueParameters(float Replacement) : ILearnedParameters;

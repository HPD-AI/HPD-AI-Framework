namespace HPD.ML.Transforms;

using System.Numerics;
using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// Replaces missing values, NaN and empty texts with a replacement value. A column of whole numbers, or of yes and
/// no, that gets a fraction becomes a column of doubles.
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

    public DataSchema GetOutputSchema(DataSchema inputSchema)
        // The column is made anew, as its values are not those that came in.
        => inputSchema.Find(_columnName) is { } column
            ? ColumnSteps.OutputSchema(inputSchema, _columnName, null, OutputType(column.Type))
            : inputSchema;

    private DataType OutputType(DataType type)
        => type.Kind is >= DataKind.Bool and <= DataKind.UInt64 && _replacement.Value is float or double or decimal
            && Convert.ToDouble(_replacement.Value) is var number && !double.IsInteger(number)
                ? DataType.Float64
                : type;

    public IDataHandle Apply(IDataHandle input)
    {
        var schema = this.OutputSchemaFor(input.Schema);
        return ColumnSteps.Apply(input, schema, _columnName, null, batch =>
        {
            var column = batch[_columnName];
            var type = schema[_columnName].Type;
            bool any = false;
            for (int row = 0; row < batch.Rows && !any; row++)
                any = ColumnSteps.IsMissing(column, row);
            if (!any && type.Equals(column.Type))
                return column.Retain();

            return (column.Type.Kind, type.Kind) switch
            {
                (DataKind.Float32, _) => Filled<float>(column),
                (DataKind.Float64, _) => Filled<double>(column),
                (DataKind.Int32, DataKind.Int32) => Filled<int>(column),
                (DataKind.Int64, DataKind.Int64) => Filled<long>(column),
                _ => Replaced(column, type)
            };
        });
    }

    private ColumnData Filled<T>(ColumnData column) where T : unmanaged, INumber<T>
    {
        using var one = ColumnData.FromArray(new[] { _replacement.Value }, column.Type);
        var value = one.Column<T>()[0];
        var view = column.Column<T>();
        var there = view.Validity;
        var values = view.Values.ToArray();
        for (int row = 0; row < values.Length; row++)
            if (!there[row] || T.IsNaN(values[row]))
                values[row] = value;
        return ColumnData.From<T>(values, column.Type);
    }

    private ColumnData Replaced(ColumnData column, DataType type)
    {
        // A yes or no column takes the 0 and 1 of a learner.
        var value = type.Kind == DataKind.Bool && _replacement.Value is 0f or 1f
            ? _replacement.Value is 1f
            : _replacement.Value;
        var values = new object?[column.Length];
        for (int row = 0; row < values.Length; row++)
            values[row] = ColumnSteps.IsMissing(column, row) ? value : column.GetValue(row);
        return ColumnData.FromArray(values, type);
    }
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

    public bool LearnsFromLabels => false;
    IEnumerable<ColumnRequirement> IRequiresColumns.RequiredColumns
        => [new(_columnName, ColumnKind.Number)];

    public DataSchema GetOutputSchema(DataSchema inputSchema) => inputSchema;

    public IModel Fit(LearnerInput input, CancellationToken ct = default)
    {
        input.RefuseInitialModel(this);

        var (value, rows, passes) = _strategy switch
        {
            ReplacementStrategy.Median => Median(input.TrainData, ct),
            ReplacementStrategy.Mode => Mode(input.TrainData, ct),
            _ => Mean(input.TrainData, ct)
        };
        var parameters = new MissingValueParameters(value) { Rows = rows, Passes = passes };
        var transform = new MissingValueReplaceTransform(_columnName, ReplacementValue.Constant(value));
        return new Model(transform, parameters, input.TrainData.Schema);
    }

    private (float, long, int) Mean(IDataHandle data, CancellationToken ct)
    {
        double sum = 0;
        long count = 0, rows = 0;
        foreach (var batch in data.Batches(new() { Columns = [_columnName] }, ct))
            using (batch)
            {
                rows += batch.Rows;
                foreach (double value in batch.ReadDoubles(_columnName, MissingNumbers.NaN))
                    if (!double.IsNaN(value))
                    {
                        count++;
                        if (_strategy == ReplacementStrategy.Mean)
                            sum += (float)value;
                    }
            }
        return (count == 0 || _strategy != ReplacementStrategy.Mean ? 0f : (float)(sum / count), rows, 1);
    }

    private (float, long, int) Mode(IDataHandle data, CancellationToken ct)
    {
        using var counts = new ModeCounter();
        long rows = 0;
        foreach (var batch in data.Batches(new() { Columns = [_columnName] }, ct))
            using (batch)
            {
                rows += batch.Rows;
                foreach (double value in batch.ReadDoubles(_columnName, MissingNumbers.NaN))
                    if (!double.IsNaN(value))
                        counts.Add((float)value);
            }
        return (counts.Mode(ct), rows, 1);
    }

    private (float, long, int) Median(IDataHandle data, CancellationToken ct)
    {
        using var read = new Reread(data, [_columnName], ct);
        long rows = 0;
        bool first = true;
        using var ranks = Ranks.Find("The median, of ILearner.ReplaceMissing,", sink =>
        {
            sink.Begin(1);
            read.Each(batch =>
            {
                if (first)
                    rows += batch.Rows;
                var values = batch.ReadDoubles(_columnName, MissingNumbers.NaN);
                var there = new float[values.Length];
                int count = 0;
                foreach (double value in values)
                    if (!double.IsNaN(value))
                        there[count++] = (float)value;
                sink.Add(0, there.AsSpan(0, count));
            });
            first = false;
        }, (_, count) => count == 0 ? [] : count % 2 == 0 ? [count / 2 - 1, count / 2] : [count / 2], ct: ct);

        float median = ranks.Of(0) switch
        {
            [var low, var high] => (low + high) / 2f,
            [var middle] => middle,
            _ => 0f
        };
        return (median, rows, ranks.Passes);
    }
}

public enum ReplacementStrategy { Mean, Median, Mode }
public sealed record MissingValueParameters(float Replacement) : ILearnedParameters
{
    /// <summary>The training rows that the value was found in; 0 in a model that was loaded, as it is not saved.</summary>
    public long Rows { get; init; }

    /// <summary>How many times they were read; more than once where a median did not fit in memory.</summary>
    public int Passes { get; init; }
}

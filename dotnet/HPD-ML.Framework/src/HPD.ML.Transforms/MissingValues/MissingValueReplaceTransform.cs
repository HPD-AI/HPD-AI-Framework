namespace HPD.ML.Transforms;

using System.Numerics;
using System.Runtime.InteropServices;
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

        // The mean and the mode need totals only; the median needs every value.
        using var room = new AllRows("The median, of ILearner.ReplaceMissing,");
        var values = new List<float>();
        var counts = new Dictionary<float, long>();
        double sum = 0;
        long count = 0;
        foreach (var batch in input.TrainData.Batches(new() { Columns = [_columnName] }, ct))
            using (batch)
            {
                if (_strategy == ReplacementStrategy.Median)
                    room.Add(batch.Rows * 2L * sizeof(float)); // a list grows by doubling
                foreach (double value in batch.ReadDoubles(_columnName, MissingNumbers.NaN))
                    if (!double.IsNaN(value))
                    {
                        float number = (float)value;
                        count++;
                        if (_strategy == ReplacementStrategy.Mean)
                            sum += number;
                        else if (_strategy == ReplacementStrategy.Median)
                            values.Add(number);
                        else if (_strategy == ReplacementStrategy.Mode)
                            CollectionsMarshal.GetValueRefOrAddDefault(counts, number, out _)++;
                    }
            }

        float replacement = count == 0 ? 0f : _strategy switch
        {
            ReplacementStrategy.Mean => (float)(sum / count),
            ReplacementStrategy.Median => Median(values),
            // Of values that occur equally often, the one that came first: nothing is removed, so the order is kept.
            ReplacementStrategy.Mode => counts.MaxBy(c => c.Value).Key,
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

}

public enum ReplacementStrategy { Mean, Median, Mode }
public sealed record MissingValueParameters(float Replacement) : ILearnedParameters;

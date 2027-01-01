namespace HPD.ML.Transforms;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// Joins numeric or bool scalar columns and columns of float vectors or lists, in the order given, into one
/// column of float vectors. A missing value stays missing.
/// </summary>
/// <remarks>
/// An existing column with the output name is replaced, and the output is always the last column.
/// The output may be one of the inputs, which are read before it is replaced.
/// A vector must have the same length in every row.
/// </remarks>
public sealed class ConcatenateTransform : ITransform, IRequiresColumns
{
    private readonly string _outputColumnName;
    private readonly string[] _inputColumnNames;

    public string OutputColumnName => _outputColumnName;
    public IReadOnlyList<string> InputColumnNames => _inputColumnNames;

    public ConcatenateTransform(string outputColumnName, IReadOnlyList<string> inputColumnNames)
    {
        if (inputColumnNames.Count == 0)
            throw new ArgumentException(
                $"Concatenating into '{outputColumnName}' needs at least one input column.", nameof(inputColumnNames));

        _outputColumnName = outputColumnName;
        _inputColumnNames = [.. inputColumnNames];
    }

    public TransformProperties Properties => new() { PreservesRowCount = true, RowsIndependent = true };

    IEnumerable<ColumnRequirement> IRequiresColumns.RequiredColumns
        => _inputColumnNames.Select(name => new ColumnRequirement(name, ColumnKind.Features));

    public DataSchema GetOutputSchema(DataSchema inputSchema)
        => ColumnSteps.Last(inputSchema, Output(inputSchema));

    public IDataHandle Apply(IDataHandle input)
    {
        var output = Output(input.Schema);
        // A list has the length of its first row, which all later batches must share; kept as the length plus 1.
        var lengths = new int[_inputColumnNames.Length];
        return ColumnSteps.ComputeLast(input, output, [.. _inputColumnNames.Distinct()], batch => Join(batch, output.Type, lengths));
    }

    private DataField Output(DataSchema schema)
    {
        int length = 0;
        bool isLengthKnown = true;
        foreach (var name in _inputColumnNames)
        {
            int? part = Length(schema, name);
            length += part ?? 0;
            isLengthKnown &= part is not null;
        }
        return new(_outputColumnName,
            isLengthKnown && length > 0 ? DataType.Vector(DataType.Float32, length) : DataType.List(DataType.Float32));
    }

    /// <summary>How many values an input has in a row, or null where only the rows tell.</summary>
    private int? Length(DataSchema schema, string name)
    {
        var type = (schema.Find(name) ?? throw new InvalidOperationException(
            $"Cannot concatenate column '{name}' into '{_outputColumnName}': the input has no such column.")).Type;
        var held = type.Kind == DataKind.Large ? type.Element! : type;

        if (held.IsNumber)
            return 1;
        if (held.Kind is DataKind.Vector or DataKind.List && held.Element!.Kind == DataKind.Float32)
            return held.Kind == DataKind.Vector ? held.Size : null;

        throw new InvalidOperationException(
            $"Cannot concatenate column '{name}' into '{_outputColumnName}': it holds {type}, " +
            "not a number, a bool or a vector of floats.");
    }

    private ColumnData Join(ColumnBatch batch, DataType type, int[] lengths)
    {
        var parts = new (FeatureMatrix Numbers, bool[]? Missing)[_inputColumnNames.Length];
        int width = 0;
        bool gaps = false;
        for (int i = 0; i < parts.Length; i++)
        {
            var name = _inputColumnNames[i];
            parts[i] = ColumnSteps.ReadNumbers(batch, name);
            int length = parts[i].Numbers.Width;
            if (batch.Rows > 0 && Interlocked.CompareExchange(ref lengths[i], length + 1, 0) is > 0 and var first && first != length + 1)
                throw new InvalidOperationException(
                    $"Cannot concatenate column '{name}' into '{_outputColumnName}': a row holds a vector " +
                    $"of length {length}, but length {first - 1} was expected.");
            width += length;
            gaps |= parts[i].Missing is not null;
        }

        var joined = new float[batch.Rows * width];
        var missing = gaps ? new bool[joined.Length] : null;
        int at = 0;
        foreach (var (numbers, absent) in parts)
        {
            for (int row = 0; row < batch.Rows; row++)
            {
                numbers[row].CopyTo(joined.AsSpan(row * width + at));
                absent?.AsSpan(row * numbers.Width, numbers.Width).CopyTo(missing.AsSpan(row * width + at));
            }
            at += numbers.Width;
        }
        return ColumnSteps.Floats(type, joined, missing, batch.Rows, width);
    }
}

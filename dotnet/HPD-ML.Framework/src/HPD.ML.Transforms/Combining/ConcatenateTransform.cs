namespace HPD.ML.Transforms;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// Joins numeric or bool scalar columns and float[] vector columns, in the order given, into one
/// float[] column.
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

    public TransformProperties Properties => new() { PreservesRowCount = true };

    IEnumerable<ColumnRequirement> IRequiresColumns.RequiredColumns
        => _inputColumnNames.Select(name => new ColumnRequirement(name, ColumnKind.Features));

    public ISchema GetOutputSchema(ISchema inputSchema)
    {
        int length = 0;
        bool isLengthKnown = true;
        foreach (var part in Parts(inputSchema))
        {
            length += part.Length ?? 0;
            isLengthKnown &= part.Length is not null;
        }

        var output = new Column(_outputColumnName,
            isLengthKnown ? FieldType.Vector<float>(length) : new FieldType(typeof(float), IsVector: true));
        return new Schema(
            [.. inputSchema.Columns.Where(c => c.Name != _outputColumnName), output], inputSchema.Level);
    }

    public IDataHandle Apply(IDataHandle input)
    {
        var outputSchema = GetOutputSchema(input.Schema);
        return new CursorDataHandle(
            outputSchema,
            columns =>
            {
                var parts = Parts(input.Schema);
                return new MappedCursor(
                    input.GetCursor(columns.Where(c => c != _outputColumnName).Concat(_inputColumnNames).Distinct()),
                    row => new ConcatenatedRow(row, outputSchema, _outputColumnName, Join(row, parts)));
            },
            input.RowCount,
            input.Ordering);
    }

    /// <summary>One input. Its length is null until a row tells, if the schema does not.</summary>
    private record struct Part(string Name, bool IsVector, int? Length);

    private Part[] Parts(ISchema schema) => Array.ConvertAll(_inputColumnNames, name =>
    {
        var type = (schema.FindByName(name) ?? throw new InvalidOperationException(
            $"Cannot concatenate column '{name}' into '{_outputColumnName}': the input has no such column.")).Type;

        if (type.ClrType == typeof(float[]) || (type.IsVector && type.ClrType == typeof(float)))
        {
            // A learner that is not fitted yet, such as one-hot encoding, describes its vector as empty.
            int length = type.Dimensions is { Count: > 0 } dimensions ? dimensions.Aggregate(1, (a, b) => a * b) : 0;
            return new Part(name, true, length > 0 ? length : null);
        }

        if (!type.IsVector && IsNumberOrBool(type.ClrType))
            return new Part(name, false, 1);

        throw new InvalidOperationException(
            $"Cannot concatenate column '{name}' into '{_outputColumnName}': it holds " +
            $"{(type.IsVector ? "vectors of " : "")}{type.ClrType.Name}, not a number, a bool or a float[].");
    });

    // The scalars that a row can read as float.
    private static bool IsNumberOrBool(Type type)
        => !type.IsEnum && Type.GetTypeCode(type) is TypeCode.Boolean or (>= TypeCode.SByte and <= TypeCode.Decimal);

    /// <summary>Joins one row, and keeps in <paramref name="parts"/> the lengths later rows must have.</summary>
    private float[] Join(IRow row, Part[] parts)
    {
        var vectors = new float[]?[parts.Length];
        int total = 0;
        for (int i = 0; i < parts.Length; i++)
        {
            ref var part = ref parts[i];
            if (!part.IsVector)
            {
                total++;
                continue;
            }

            var vector = row.GetValue<float[]>(part.Name);
            part.Length ??= vector.Length;
            if (vector.Length != part.Length)
                throw new InvalidOperationException(
                    $"Cannot concatenate column '{part.Name}' into '{_outputColumnName}': a row holds a vector " +
                    $"of length {vector.Length}, but length {part.Length} was expected.");
            vectors[i] = vector;
            total += vector.Length;
        }

        var joined = new float[total];
        int position = 0;
        for (int i = 0; i < parts.Length; i++)
        {
            if (vectors[i] is { } vector)
            {
                vector.CopyTo(joined, position);
                position += vector.Length;
            }
            else
            {
                joined[position++] = row.GetValue<float>(parts[i].Name);
            }
        }
        return joined;
    }
}

internal sealed class ConcatenatedRow(IRow inner, ISchema schema, string outputColumn, float[] joined) : IRow
{
    public ISchema Schema => schema;

    public T GetValue<T>(string columnName) where T : allows ref struct
        => columnName == outputColumn ? RowValue.Convert<T>(joined, columnName) : inner.GetValue<T>(columnName);

    public bool TryGetValue<T>(string columnName, out T value) where T : allows ref struct
        => columnName == outputColumn ? RowValue.TryConvert(joined, out value) : inner.TryGetValue(columnName, out value);
}

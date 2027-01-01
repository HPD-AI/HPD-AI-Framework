namespace HPD.ML.Transforms;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// Converts a column, or the values of a vector or list column, to another .NET type using Convert.ChangeType.
/// A missing value stays missing.
/// </summary>
public sealed class TypeConvertTransform : ITransform, IRequiresColumns
{
    private readonly string _columnName;
    private readonly Type _targetType;

    public string ColumnName => _columnName;
    public Type TargetType => _targetType;

    public TypeConvertTransform(string columnName, Type targetType)
    {
        _columnName = columnName;
        _targetType = targetType;
    }

    public static TypeConvertTransform To<T>(string columnName) => new(columnName, typeof(T));

    public TransformProperties Properties => new() { PreservesRowCount = true, RowsIndependent = true };

    IEnumerable<ColumnRequirement> IRequiresColumns.RequiredColumns
        => [new(_columnName)];

    public DataSchema GetOutputSchema(DataSchema inputSchema)
    {
        if (inputSchema.Find(_columnName) is not { } source)
            return inputSchema;

        var target = DataType.From(_targetType);
        var type = source.Type.Kind switch
        {
            DataKind.Vector => DataType.Vector(target, [.. source.Type.Shape]),
            DataKind.List => DataType.List(target),
            _ => target
        };
        return ColumnSteps.OutputSchema(inputSchema, _columnName, null, type);
    }

    public IDataHandle Apply(IDataHandle input)
    {
        var schema = this.OutputSchemaFor(input.Schema);
        return ColumnSteps.Apply(input, schema, _columnName, null, batch =>
        {
            var column = batch[_columnName];
            var values = new object?[batch.Rows];
            for (int row = 0; row < values.Length; row++)
                values[row] = column.GetValue(row) switch
                {
                    Array array and not byte[] => array.Cast<object?>().Select(Convert).ToArray(),
                    var value => Convert(value)
                };
            return ColumnData.FromArray(values, schema[_columnName].Type);
        });
    }

    private object? Convert(object? value) => value is null ? null : System.Convert.ChangeType(value, _targetType);
}

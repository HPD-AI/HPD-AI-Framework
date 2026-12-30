namespace HPD.ML.Transforms;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// Converts a column from one CLR type to another using Convert.ChangeType.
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

    public ISchema GetOutputSchema(ISchema inputSchema)
    {
        var columns = inputSchema.Columns.Select(c =>
            c.Name == _columnName
                ? new Column(c.Name, new FieldType(_targetType, c.Type.IsVector, c.Type.Dimensions), c.Annotations)
                : c).ToList();
        return new Schema(columns, inputSchema.Level);
    }

    public IDataHandle Apply(IDataHandle input)
        => new ColumnsDataHandle(input, this.OutputSchemaFor(input.Schema), ComputedColumns.One<object?>(_columnName, _columnName,
            row => Convert.ChangeType(row.GetValue<object>(_columnName)!, _targetType)));
}

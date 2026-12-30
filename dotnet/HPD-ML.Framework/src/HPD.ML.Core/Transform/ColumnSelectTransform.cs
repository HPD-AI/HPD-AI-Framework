namespace HPD.ML.Core;

using HPD.ML.Abstractions;

/// <summary>
/// Keeps or drops columns by name.
/// </summary>
public sealed class ColumnSelectTransform : ITransform, IRequiresColumns
{
    private readonly string[] _columns;
    private readonly bool _keep;

    public IReadOnlyList<string> Columns => _columns;
    public bool KeepsColumns => _keep;

    private ColumnSelectTransform(string[] columns, bool keep)
    {
        _columns = [.. columns];
        _keep = keep;
    }

    public static ColumnSelectTransform Keep(params string[] columns)
        => new(columns, true);

    public static ColumnSelectTransform Drop(params string[] columns)
        => new(columns, false);

    public TransformProperties Properties => new() { PreservesRowCount = true, RowsIndependent = true };

    IEnumerable<ColumnRequirement> IRequiresColumns.RequiredColumns
        => _keep ? _columns.Select(name => new ColumnRequirement(name)) : [];

    public ISchema GetOutputSchema(ISchema inputSchema)
    {
        var filtered = _keep
            ? inputSchema.Columns.Where(c => _columns.Contains(c.Name)).ToList()
            : inputSchema.Columns.Where(c => !_columns.Contains(c.Name)).ToList();
        return new Schema(filtered, inputSchema.Level);
    }

    public IDataHandle Apply(IDataHandle input) => new ColumnsDataHandle(input, this.OutputSchemaFor(input.Schema));
}

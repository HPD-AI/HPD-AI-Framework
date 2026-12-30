namespace HPD.ML.Core;

using HPD.ML.Abstractions;

/// <summary>
/// Renames columns. Schema-only operation — no data movement.
/// </summary>
public sealed class ColumnRenameTransform : ITransform, IRequiresColumns
{
    private readonly IReadOnlyDictionary<string, string> _renames; // old -> new

    public IReadOnlyDictionary<string, string> Renames => _renames;

    public ColumnRenameTransform(IReadOnlyDictionary<string, string> renames)
        => _renames = Owned.Copy(renames);

    public ColumnRenameTransform(string oldName, string newName)
        : this(new Dictionary<string, string> { [oldName] = newName }) { }

    public TransformProperties Properties => new() { PreservesRowCount = true, RowsIndependent = true };

    IEnumerable<ColumnRequirement> IRequiresColumns.RequiredColumns
        => _renames.Keys.Select(name => new ColumnRequirement(name));

    public ISchema GetOutputSchema(ISchema inputSchema)
    {
        var columns = inputSchema.Columns.Select(c =>
            _renames.TryGetValue(c.Name, out var newName)
                ? new Column(newName, c.Type, c.Annotations, c.IsHidden)
                : c).ToList();
        return new Schema(columns, inputSchema.Level);
    }

    public IDataHandle Apply(IDataHandle input)
        => new ColumnsDataHandle(input, this.OutputSchemaFor(input.Schema),
            renamed: _renames.ToDictionary(kv => kv.Value, kv => kv.Key));
}

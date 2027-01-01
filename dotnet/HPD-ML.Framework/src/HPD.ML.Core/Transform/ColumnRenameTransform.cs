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

    public DataSchema GetOutputSchema(DataSchema inputSchema)
        => new(inputSchema.Fields.Select(f => _renames.TryGetValue(f.Name, out var name) ? f with { Name = name } : f))
        {
            Level = inputSchema.Level
        };

    public IDataHandle Apply(IDataHandle input)
        => new SelectNode(input, this.OutputSchemaFor(input.Schema), [.. Enumerable.Range(0, input.Schema.Count)]);
}

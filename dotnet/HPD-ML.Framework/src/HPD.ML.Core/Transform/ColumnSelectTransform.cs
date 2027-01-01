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

    public DataSchema GetOutputSchema(DataSchema inputSchema)
        => new(inputSchema.Fields.Where(Stays)) { Level = inputSchema.Level };

    public IDataHandle Apply(IDataHandle input)
        => new SelectNode(input, this.OutputSchemaFor(input.Schema),
            [.. Enumerable.Range(0, input.Schema.Count).Where(i => Stays(input.Schema[i]))]);

    private bool Stays(DataField field) => _columns.Contains(field.Name) == _keep;
}

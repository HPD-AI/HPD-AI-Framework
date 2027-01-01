namespace HPD.ML.Transforms;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// Drops rows where specified columns have missing values.
/// </summary>
public sealed class MissingValueDropTransform : ITransform, IRequiresColumns
{
    private readonly string[] _columnNames;

    public IReadOnlyList<string> ColumnNames => _columnNames;

    public MissingValueDropTransform(params string[] columnNames)
        => _columnNames = columnNames;

    public TransformProperties Properties => new() { PreservesRowCount = false };

    IEnumerable<ColumnRequirement> IRequiresColumns.RequiredColumns
        => _columnNames.Select(name => new ColumnRequirement(name));

    public DataSchema GetOutputSchema(DataSchema inputSchema) => inputSchema;

    public IDataHandle Apply(IDataHandle input)
    {
        // Marked in a column of their own, which the filter reads, so that no value is made into an object per row.
        const string Dropped = "\0dropped";
        var marked = input.Compute([new DataField(Dropped, DataType.Bool)], [.. _columnNames.Distinct()], batch =>
        {
            var dropped = new bool[batch.Rows];
            foreach (var name in _columnNames)
            {
                var column = batch[name];
                for (int row = 0; row < dropped.Length; row++)
                    dropped[row] |= ColumnSteps.IsMissing(column, row);
            }
            return [ColumnData.From<bool>(dropped)];
        });
        return new SelectNode(marked.Where(!new ColumnName<bool>(Dropped)), input.Schema,
            [.. Enumerable.Range(0, input.Schema.Count)]);
    }
}

namespace HPD.ML.Images;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>Turns the names of photos into numbers that a network reads. The photos are read when they are needed.</summary>
public sealed class LoadImageTransform : ITransform, IRequiresColumns
{
    public LoadImageTransform(string column, int width, int height, string output)
    {
        ArgumentException.ThrowIfNullOrEmpty(column);
        ArgumentException.ThrowIfNullOrEmpty(output);
        ArgumentOutOfRangeException.ThrowIfLessThan(width, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(height, 1);
        (Column, Width, Height, Output) = (column, width, height, output);
    }

    public string Column { get; }
    public int Width { get; }
    public int Height { get; }
    public string Output { get; }

    public TransformProperties Properties => new() { PreservesRowCount = true };

    IEnumerable<ColumnRequirement> IRequiresColumns.RequiredColumns => [new(Column, ColumnKind.File)];

    public ISchema GetOutputSchema(ISchema inputSchema)
        => OutputColumn.AddTo(inputSchema, new Column(Output, FieldType.Vector<float>(3, Height, Width)));

    public IDataHandle Apply(IDataHandle input)
    {
        var schema = GetOutputSchema(input.Schema);
        return new CursorDataHandle(
            schema,
            columns => new MappedCursor(
                input.GetCursor(OutputColumn.Needed(input.Schema, columns, Column)),
                row => new ReplacedColumnRow(row, schema, Output, new Photo(LateValue.Of(row, Column), Width, Height))),
            input.RowCount,
            input.Ordering);
    }
}

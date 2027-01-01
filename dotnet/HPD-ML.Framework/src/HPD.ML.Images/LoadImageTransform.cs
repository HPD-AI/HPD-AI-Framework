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

    public TransformProperties Properties => new() { PreservesRowCount = true, RowsIndependent = true };

    IEnumerable<ColumnRequirement> IRequiresColumns.RequiredColumns => [new(Column, ColumnKind.File)];

    public DataSchema GetOutputSchema(DataSchema inputSchema) => inputSchema.With(Added);

    private DataType Numbers => DataType.Vector(DataType.Float32, 3, Height, Width);

    private DataField Added => new(Output, DataType.Large(Numbers));

    public IDataHandle Apply(IDataHandle input)
        => input.Compute([Added], [Column], batch =>
        {
            var column = batch[Column];
            var photos = new Photo[batch.Rows];
            for (int row = 0; row < photos.Length; row++)
                // Bytes that are themselves read later are left unread.
                photos[row] = new(column.Type.Kind == DataKind.Large ? column.Large()[row] : column.GetValue(row), Width, Height);
            return [ColumnData.Large(Numbers, photos)];
        });
}

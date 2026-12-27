namespace HPD.ML.Serialization.Zip;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>A model's contract as the manifest holds it.</summary>
internal static class ManifestContract
{
    private static readonly Type[] Types =
    [
        typeof(float), typeof(double), typeof(decimal), typeof(bool), typeof(string),
        typeof(sbyte), typeof(byte), typeof(short), typeof(ushort), typeof(int), typeof(uint), typeof(long), typeof(ulong),
        typeof(DateTime), typeof(DateTimeOffset)
    ];

    public static List<ManifestOperation> Write(ModelContract? contract)
        => contract is null
            ? throw new InvalidOperationException(
                "The model does not say what it takes, because one of its steps does not say which columns it reads. " +
                "A step of your own says so by implementing IRequiresColumns.")
            : [.. contract.Operations.Select(o => new ManifestOperation
            {
                Name = o.Name,
                Inputs = [.. o.Inputs.Columns.Select(Column)],
                Outputs = [.. o.Outputs.Columns.Select(Column)]
            })];

    public static ModelContract Read(List<ManifestOperation>? operations)
    {
        if (operations is not { Count: > 0 })
            throw Damaged("it does not say what the model takes");
        return new([.. operations.Select(o => new ModelOperation(
            o.Name ?? throw Damaged("an operation has no name"), Schema(o.Inputs), Schema(o.Outputs)))]);
    }

    private static ManifestColumn Column(IColumn column)
    {
        var clr = column.Type.ClrType;
        var value = clr.IsArray ? clr.GetElementType()! : clr;
        if (System.Array.IndexOf(Types, value) < 0)
            throw new InvalidOperationException(
                $"Column '{column.Name}' holds {clr.Name}, which cannot be written in a model file.");
        return new()
        {
            Name = column.Name,
            Type = value.Name,
            Array = clr.IsArray,
            Vector = column.Type.IsVector,
            Dimensions = column.Type.Dimensions?.ToList()
        };
    }

    private static Schema Schema(List<ManifestColumn>? columns)
        => new([.. (columns ?? throw Damaged("an operation has no columns")).Select(c =>
        {
            var value = Types.FirstOrDefault(t => t.Name == c.Type)
                ?? throw Damaged($"'{c.Type}' is not a type of column");
            return (IColumn)new Core.Column(
                c.Name ?? throw Damaged("a column has no name"),
                new FieldType(c.Array ? value.MakeArrayType() : value, c.Vector, c.Dimensions?.ToArray()));
        })]);

    private static InvalidOperationException Damaged(string problem)
        => new($"The model file cannot be read: {problem}.");
}

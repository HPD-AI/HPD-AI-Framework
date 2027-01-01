namespace HPD.ML.Core;

using HPD.ML.Abstractions;

/// <summary>
/// A transform or learner that names the columns it reads. A pipeline checks them against the schema
/// before it trains anything. They describe training: applying a fitted transform never checks them,
/// so an in-place change to a label column does not make that column necessary for prediction.
/// </summary>
/// <remarks>Optional for your own steps; without it a pipeline checks only what GetOutputSchema checks.</remarks>
public interface IRequiresColumns
{
    IEnumerable<ColumnRequirement> RequiredColumns { get; }
}

/// <summary>The kinds of column value a step can read, as <see cref="ValueReading"/> converts them.</summary>
public enum ColumnKind
{
    /// <summary>A value of any type.</summary>
    Any,
    /// <summary>One number, or a bool.</summary>
    Number,
    /// <summary>One number, or a vector or list of numbers, as <c>ReadFeatures</c> reads.</summary>
    Features,
    /// <summary>What <see cref="Features"/> is, or a sparse vector of numbers, for a step that reads those.</summary>
    SparseFeatures,
    Text,
    /// <summary>Text or a whole number, which names somebody or something.</summary>
    Id,
    /// <summary>The name of a file, or the bytes that are in it.</summary>
    File
}

/// <summary>A column that must exist and hold values of a kind.</summary>
public sealed record ColumnRequirement(string Name, ColumnKind Kind = ColumnKind.Any)
{
    /// <summary>
    /// False if the column is still part of the answer after the step has read it. It is true for a step that turns
    /// columns into others, after which the columns it read are of no more interest to the caller.
    /// </summary>
    public bool UsesUp { get; init; } = true;

    /// <summary>The values that the step knows, where the column is one of a set.</summary>
    public IReadOnlyList<string>? Values { get; init; }

    /// <summary>What is wrong with the schema, or null if it meets this requirement.</summary>
    internal string? FindProblem(DataSchema schema)
    {
        var column = schema.Find(Name);
        if (column is null)
            return $"column '{Name}' is missing. The columns at this step are: {string.Join(", ", schema.Fields.Select(c => c.Name))}.";
        return Accepts(column.Type)
            ? null
            : $"column '{Name}' holds {column.Type}, but {Expected} is needed.";
    }

    private bool Accepts(DataType type) => Kind switch
    {
        // A large value is read where it is wanted, such as the pixels of a picture.
        ColumnKind.Features or ColumnKind.SparseFeatures when type.Kind == DataKind.Large => Accepts(type.Element!),
        ColumnKind.Any => true,
        ColumnKind.Number => type.IsNumber,
        ColumnKind.Features => IsFeatures(type),
        ColumnKind.SparseFeatures => IsFeatures(type) || type.Kind == DataKind.Sparse && type.Element!.IsNumber,
        ColumnKind.Text => type.Kind is DataKind.Text or DataKind.Categorical,
        ColumnKind.Id => type.Kind is DataKind.Text or DataKind.Categorical or (>= DataKind.Int8 and <= DataKind.UInt64),
        ColumnKind.File => type.Kind is DataKind.Text or DataKind.Categorical or DataKind.Bytes
            || type.Kind == DataKind.Large && type.Element!.Kind == DataKind.Bytes,
        _ => throw new InvalidOperationException($"Unknown column kind '{Kind}'.")
    };

    private static bool IsFeatures(DataType type)
        => type.IsNumber || type.Kind is DataKind.Vector or DataKind.List && type.Element!.IsNumber;

    private string Expected => Kind switch
    {
        ColumnKind.Number => "a number",
        ColumnKind.Features => "a number, or a vector of numbers,",
        ColumnKind.SparseFeatures => "a number, or a dense or sparse vector of numbers,",
        ColumnKind.Text => "text",
        ColumnKind.Id => "text or a whole number",
        _ => "the name of a file or its bytes"
    };
}

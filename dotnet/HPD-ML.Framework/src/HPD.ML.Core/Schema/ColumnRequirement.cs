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

/// <summary>The kinds of column value a step can read, following the conversions documented on <see cref="IRow"/>.</summary>
public enum ColumnKind
{
    /// <summary>A value of any type.</summary>
    Any,
    /// <summary>One number, or a bool.</summary>
    Number,
    /// <summary>One number, or a <c>float[]</c>.</summary>
    Features,
    Text,
    /// <summary>Text or a whole number, which names somebody or something.</summary>
    Id,
    /// <summary>The name of a file, or a <c>byte[]</c> with what is in it.</summary>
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
    internal string? FindProblem(ISchema schema)
    {
        var column = schema.Columns.LastOrDefault(c => c.Name == Name);
        if (column is null)
            return $"column '{Name}' is missing. The columns at this step are: {string.Join(", ", schema.Columns.Select(c => c.Name))}.";
        return Accepts(column.Type)
            ? null
            : $"column '{Name}' holds {Describe(column.Type)}, but {Expected} is needed.";
    }

    private bool Accepts(IFieldType type)
    {
        var clr = Nullable.GetUnderlyingType(type.ClrType) ?? type.ClrType;
        if (Kind == ColumnKind.Any || clr == typeof(object))
            return true;

        // A vector is declared either by its array type or by its element type.
        bool isVector = type.IsVector || clr.IsArray;
        var element = clr.IsArray ? clr.GetElementType()! : clr;
        return Kind switch
        {
            ColumnKind.Number => !isVector && IsNumber(clr),
            ColumnKind.Features => isVector ? element == typeof(float) : IsNumber(clr),
            ColumnKind.Text => !isVector && clr == typeof(string),
            ColumnKind.Id => !isVector && (clr == typeof(string)
                || (!clr.IsEnum && Type.GetTypeCode(clr) is >= TypeCode.SByte and <= TypeCode.UInt64)),
            ColumnKind.File => isVector ? element == typeof(byte) : clr == typeof(string),
            _ => throw new InvalidOperationException($"Unknown column kind '{Kind}'.")
        };
    }

    private string Expected => Kind switch
    {
        ColumnKind.Number => "a number",
        ColumnKind.Features => "a number or a float[]",
        ColumnKind.Text => "text",
        ColumnKind.Id => "text or a whole number",
        _ => "the name of a file or a byte[]"
    };

    private static bool IsNumber(Type type)
        => type == typeof(decimal) || (!type.IsEnum && Type.GetTypeCode(type) is
            TypeCode.Boolean or (>= TypeCode.SByte and <= TypeCode.Double));

    private static string Describe(IFieldType type)
        => type.IsVector && !type.ClrType.IsArray ? $"{type.ClrType.Name}[]" : type.ClrType.Name;
}

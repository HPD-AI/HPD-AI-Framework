namespace HPD.ML.DataSources;

/// <summary>
/// Configuration for JSON/JSONL loading.
/// </summary>
public sealed record JsonOptions
{
    /// <summary>
    /// True = one JSON object per line (JSONL). False = single JSON array.
    /// Default: auto-detect from first character.
    /// </summary>
    public bool? IsJsonLines { get; init; }

    /// <summary>
    /// JSON property name mapping to column names.
    /// Example: { ["user.name"] = "UserName" } flattens nested objects.
    /// </summary>
    public IReadOnlyDictionary<string, string>? PropertyMapping { get; init; }

    /// <summary>
    /// Explicit type hints per column name. Overrides inference.
    /// </summary>
    public IReadOnlyDictionary<string, Type>? TypeHints { get; init; }

    /// <summary>
    /// Number of records to scan for schema inference. Default: 0, which scans every record.
    /// With a limit, a property that first appears later is not a column, and a later value that does not
    /// fit the type inferred fails when it is read.
    /// </summary>
    public int InferenceScanRows { get; init; }

    /// <summary>
    /// How to read a property that is null or absent in a record. A value of the wrong type is an error, not missing.
    /// Default: NaN for numbers, so that a gap is not mistaken for a real 0, and steps such as ReplaceMissing find it.
    /// </summary>
    public MissingValuePolicy MissingValuePolicy { get; init; } = MissingValuePolicy.NaN;

    /// <summary>Maximum depth to flatten nested objects. Default: 1 (top-level only).</summary>
    public int MaxFlattenDepth { get; init; } = 1;

    /// <summary>File encoding. Default: UTF-8.</summary>
    public System.Text.Encoding Encoding { get; init; } = System.Text.Encoding.UTF8;
}

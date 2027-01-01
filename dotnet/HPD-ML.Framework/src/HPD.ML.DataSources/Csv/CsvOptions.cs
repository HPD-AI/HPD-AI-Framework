namespace HPD.ML.DataSources;

/// <summary>
/// Configuration for CSV loading.
/// </summary>
public sealed record CsvOptions
{
    /// <summary>Column delimiter. Default: ','.</summary>
    public char Separator { get; init; } = ',';

    /// <summary>Whether the first row contains column names. Default: true.</summary>
    public bool HasHeader { get; init; } = true;

    /// <summary>
    /// Quote character. A field in quotes can hold separators and line breaks, and a quote that is written as two.
    /// A text in quotes is read exactly as it is. Without quotes, the spaces around it do not count, and nothing is a missing
    /// value.
    /// Default: '"'.
    /// </summary>
    public char Quote { get; init; } = '"';

    /// <summary>Comment prefix. Lines starting with this are skipped. Default: null.</summary>
    public char? CommentPrefix { get; init; }

    /// <summary>File encoding. Default: UTF-8.</summary>
    public System.Text.Encoding Encoding { get; init; } = System.Text.Encoding.UTF8;

    /// <summary>For <see cref="CsvSource"/>: replace bytes that are not UTF-8 rather than refuse the file.</summary>
    public bool ReplaceInvalidText { get; init; }

    /// <summary>
    /// Explicit type hints per column name. Overrides inference.
    /// </summary>
    public IReadOnlyDictionary<string, Type>? TypeHints { get; init; }

    /// <summary>
    /// Number of rows to scan for type inference. Default: 0, which scans every row a cursor returns.
    /// A limit reads less of a large file, but a later value that does not fit the type inferred, such as
    /// the first decimal of a column of whole numbers, then fails when it is read.
    /// </summary>
    public int InferenceScanRows { get; init; }

    /// <summary>
    /// How to read a blank field. Default: NaN for numbers, so that a gap is not mistaken for a real 0, and steps such as
    /// ReplaceMissing find it.
    /// </summary>
    public MissingValuePolicy MissingValuePolicy { get; init; } = MissingValuePolicy.NaN;

    /// <summary>Number of rows to skip from the start (after header). Default: 0.</summary>
    public int SkipRows { get; init; }

    /// <summary>Maximum rows to read. Default: null (all rows).</summary>
    public int? MaxRows { get; init; }
}

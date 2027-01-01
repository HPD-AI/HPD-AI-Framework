namespace HPD.ML.DataSources;

/// <summary>What to do where the files of one data differ. Columns match by name, and a type may only widen.</summary>
public sealed record SchemaPolicy
{
    /// <summary>A column that a file lacks is missing values in its rows; otherwise it is an error.</summary>
    public bool AllowMissingColumns { get; init; }
}

/// <summary>How Parquet files are opened. A file is untrusted input, and the limits bound what it can make the reader take.</summary>
public sealed record ParquetOptions
{
    /// <summary>The columns of the data, by name; null for all. A column left out may be of a type that is not read.</summary>
    public IReadOnlyList<string>? Columns { get; init; }

    /// <summary>The row groups of the data, numbered over all files in order; null for all.</summary>
    public IReadOnlyList<int>? RowGroups { get; init; }

    /// <summary>What to do where files differ.</summary>
    public SchemaPolicy Schema { get; init; } = new();

    /// <summary>
    /// Top-level list columns to read as vectors of this many values. A Parquet list has no size of its own, so every row
    /// is checked.
    /// </summary>
    public IReadOnlyDictionary<string, int>? Vectors { get; init; }

    public int MaxFooterBytes { get; init; } = 256 << 20;
    /// <summary>The most bytes of one page, before or after decompression.</summary>
    public int MaxPageBytes { get; init; } = 256 << 20;
    /// <summary>The most bytes of one dictionary page.</summary>
    public int MaxDictionaryBytes { get; init; } = 256 << 20;
    /// <summary>How deep the columns of the schema may nest.</summary>
    public int MaxDepth { get; init; } = 64;
    /// <summary>
    /// The most memory for reading one row group's columns, which a small file can ask much of. It also comes out of the
    /// pool's budget.
    /// </summary>
    public long MaxRowGroupBytes { get; init; } = 1L << 30;
}

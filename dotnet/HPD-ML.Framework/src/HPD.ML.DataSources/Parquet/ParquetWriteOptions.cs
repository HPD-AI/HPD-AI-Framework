namespace HPD.ML.DataSources;

using HPD.ML.Abstractions;

/// <summary>How the pages of a file are compressed. All are read by pyarrow and DuckDB.</summary>
public enum ParquetCompression { None, Snappy, Gzip, Zstd, Lz4 }

/// <summary>How <see cref="ParquetWriter"/> writes.</summary>
public sealed record ParquetWriteOptions
{
    /// <summary>
    /// A row group is closed before it would hold more bytes of values than this, as they are before encoding; one row
    /// alone may have more. A row group is held in memory while it is written, and is the block that is shuffled and
    /// skipped when read.
    /// </summary>
    public long RowGroupBytes { get; init; } = 64 << 20;

    /// <summary>The most rows of a row group.</summary>
    public int RowGroupRows { get; init; } = 1 << 20;

    /// <summary>A data page is closed once it holds this many bytes before compression. A row is never split.</summary>
    public int PageBytes { get; init; } = 1 << 20;

    /// <summary>The most rows of a data page.</summary>
    public int PageRows { get; init; } = 20_000;

    /// <summary>
    /// The most bytes of a column chunk's dictionary; 0 writes none. A chunk whose distinct values take more, or that
    /// would not be smaller with a dictionary, is written plain. The whole chunk is looked at before it is decided.
    /// </summary>
    public int DictionaryBytes { get; init; } = 1 << 20;

    public ParquetCompression Compression { get; init; } = ParquetCompression.Zstd;

    /// <summary>Write each page's minimum, maximum and place, so that a reader can skip pages.</summary>
    public bool PageIndex { get; init; } = true;

    /// <summary>Write each page's CRC-32.</summary>
    public bool PageChecksums { get; init; } = true;

    /// <summary>
    /// How many columns of a row group may be encoded and compressed at once; by default one per processor. It never
    /// changes what is written. With more than one, each column chunk is held compressed until it is its turn to be
    /// written, and each thread has buffers of its own; a row group for which the pool's budget has no room for that is
    /// encoded one column at a time. It is also how many blocks of the data may be read at once.
    /// </summary>
    public int? Threads { get; init; }

    /// <summary>The pool to read the data with, against whose budget the writer's memory counts.</summary>
    public BatchPool? Pool { get; init; }

    internal void Check()
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(RowGroupBytes);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(RowGroupBytes, 512L << 20);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(RowGroupRows);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(PageBytes);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(PageBytes, 128 << 20);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(PageRows);
        ArgumentOutOfRangeException.ThrowIfNegative(DictionaryBytes);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(DictionaryBytes, 128 << 20);
        if (Threads is { } threads)
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(threads, nameof(Threads));
        if (!Enum.IsDefined(Compression))
            throw new ArgumentOutOfRangeException(nameof(Compression), Compression, "There is no such compression.");
    }
}

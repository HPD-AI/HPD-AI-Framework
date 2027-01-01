namespace HPD.ML.DataSources;

using HPD.ML.Abstractions;

/// <summary>Parquet files as data. Row groups are the blocks that are read, shuffled and skipped.</summary>
public static class ParquetDataHandle
{
    /// <summary>
    /// Opens a file, or every file that matches a name with <c>*</c> or <c>?</c> in it, such as <c>train-*.parquet</c>,
    /// in the ordinal order of their names. Only the footers are read.
    /// </summary>
    public static IDataHandle Create(string path, ParquetOptions? options = null)
    {
        var name = Path.GetFileName(path);
        if (!name.AsSpan().ContainsAny('*', '?'))
            return Create([new FileRandomAccessSource(path)], options);
        var directory = Path.GetDirectoryName(path) is { Length: > 0 } folder ? folder : ".";
        var files = Directory.GetFiles(directory, name, new EnumerationOptions { MatchType = MatchType.Simple });
        if (files.Length == 0)
            throw new FileNotFoundException($"No file matches '{path}'.", path);
        Array.Sort(files, StringComparer.Ordinal);
        return Create([.. files.Select(file => new FileRandomAccessSource(file))], options);
    }

    /// <summary>Opens several sources as one data, one after another.</summary>
    public static IDataHandle Create(IReadOnlyList<IRandomAccessSource> sources, ParquetOptions? options = null)
        => ParquetScan.Open(sources, options ?? new());
}

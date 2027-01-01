namespace HPD.ML.DataSources;

using HPD.ML.Abstractions;

/// <summary>Parquet files, which cannot be read yet.</summary>
public static class ParquetDataHandle
{
    public static IDataHandle Create(string path, ParquetOptions? options = null)
        => throw new NotImplementedException("Reading Parquet is not built yet. Convert the file to CSV or JSON Lines.");
}

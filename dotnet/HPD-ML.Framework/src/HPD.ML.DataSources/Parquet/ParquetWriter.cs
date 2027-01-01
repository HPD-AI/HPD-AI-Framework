namespace HPD.ML.DataSources;

using HPD.ML.Abstractions;

/// <summary>Writes any IDataHandle to Apache Parquet format, which is not built yet.</summary>
public static class ParquetWriter
{
    public static void Write(IDataHandle data, string path, int rowGroupSize = 4096)
        => throw new NotImplementedException("Writing Parquet is not built yet. Write CSV with CsvWriter.");
}

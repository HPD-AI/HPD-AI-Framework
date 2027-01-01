namespace HPD.ML.DataSources.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;

public class ParquetTests
{
    [Fact]
    public void Create_RefusesAFileThatIsNotThere()
    {
        Assert.Throws<FileNotFoundException>(() => ParquetDataHandle.Create("nonexistent.parquet"));
        Assert.Throws<FileNotFoundException>(() => ParquetDataHandle.Create("nonexistent-*.parquet"));
    }

    [Fact]
    public void ParquetWriter_ThrowsNotImplemented()
    {
        var data = HPD.ML.Core.Table.From(
            ("V", new int[] { 1, 2, 3 }));

        Assert.Throws<NotImplementedException>(() =>
            ParquetWriter.Write(data, "output.parquet"));
    }

    [Fact]
    public void ParquetOptions_Defaults()
    {
        var options = new ParquetOptions();

        Assert.Null(options.Columns);
        Assert.Null(options.RowGroups);
        Assert.Null(options.Vectors);
        Assert.False(options.Schema.AllowMissingColumns);
        Assert.Equal(256 << 20, options.MaxFooterBytes);
        Assert.Equal(256 << 20, options.MaxPageBytes);
        Assert.Equal(256 << 20, options.MaxDictionaryBytes);
        Assert.Equal(64, options.MaxDepth);
        Assert.Equal(1L << 30, options.MaxRowGroupBytes);
    }
}

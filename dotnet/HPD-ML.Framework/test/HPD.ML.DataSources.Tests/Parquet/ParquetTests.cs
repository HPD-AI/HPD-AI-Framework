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
    public void ParquetWriter_WritesWhatIsReadBack()
    {
        var folder = Directory.CreateTempSubdirectory("hpd-pq-").FullName;
        try
        {
            var path = Path.Combine(folder, "output.parquet");
            ParquetWriter.Write(HPD.ML.Core.Table.From(("V", new int[] { 1, 2, 3 })), path);

            var read = ParquetDataHandle.Create(path);
            Assert.Equal(DataType.Int32, read.Schema["V"].Type);
            using var batch = Assert.Single(read.Batches().ToList());
            Assert.Equal([1, 2, 3], batch.Column<int>("V").Values.ToArray());
            Assert.Equal([path], Directory.GetFiles(folder));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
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

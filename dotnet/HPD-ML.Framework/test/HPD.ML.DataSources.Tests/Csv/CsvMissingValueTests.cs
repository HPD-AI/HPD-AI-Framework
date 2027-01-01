namespace HPD.ML.DataSources.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;

public class CsvMissingValueTests : IDisposable
{
    private readonly List<string> _tempFiles = [];

    private string CreateCsv(string content)
    {
        var path = TestFileHelper.WriteTempFile(content, ".csv");
        _tempFiles.Add(path);
        return path;
    }

    public void Dispose()
    {
        foreach (var f in _tempFiles)
            if (File.Exists(f)) File.Delete(f);
    }

    private CsvSource Open(DataType type, MissingValuePolicy policy = MissingValuePolicy.Missing)
        => CsvSource.Open(CreateCsv("V\n\"\"\nNaN"), new DataSchema(new DataField("V", type)), new() { MissingValuePolicy = policy });

    [Fact]
    public void ABlankField_IsMissing_AndNotANumber()
    {
        var path = CreateCsv("V,W\n ,1");
        var source = CsvSource.Open(path, new DataSchema(new DataField("V", DataType.Int32), new DataField("W", DataType.Int32)));

        Assert.Equal([null], source.ReadValues("V"));
        Assert.Contains("'V' has no value", Assert.Throws<InvalidOperationException>(() => source.ReadDoubles("V")).Message);
    }

    [Theory]
    [InlineData(DataKind.Float32)]
    [InlineData(DataKind.Float64)]
    public void TheTextNaN_IsANumber_AndABlankIsNot(DataKind kind)
    {
        var source = Open(kind == DataKind.Float32 ? DataType.Float32 : DataType.Float64);
        using var table = source.ToTable();

        Assert.True(table.Batches[0]["V"].IsMissing(0));
        Assert.False(table.Batches[0]["V"].IsMissing(1));
        Assert.True(double.IsNaN(table.ReadDoubles("V", MissingNumbers.NaN)[1]));
    }

    [Fact]
    public void MissingValue_Error_Throws()
    {
        var source = Open(DataType.Float32, MissingValuePolicy.Error);

        var error = Assert.Throws<InvalidOperationException>(() => source.ToTable());
        Assert.Contains("Missing value in column 'V' at row 0", error.Message);
    }
}

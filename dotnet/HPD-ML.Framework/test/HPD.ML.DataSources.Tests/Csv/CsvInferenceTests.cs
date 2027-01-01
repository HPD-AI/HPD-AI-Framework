namespace HPD.ML.DataSources.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;

public sealed class CsvInferenceTests : IDisposable
{
    private readonly List<string> _tempFiles = [];

    private CsvSource Load(string content, CsvOptions? options = null)
    {
        var path = TestFileHelper.WriteTempFile(content, ".csv");
        _tempFiles.Add(path);
        return CsvSource.Open(path, options);
    }

    public void Dispose() => _tempFiles.ForEach(File.Delete);

    private static Type TypeOf(IDataHandle data, string column) => data.Schema[column].Type.Kind switch
    {
        DataKind.Int32 => typeof(int),
        DataKind.Int64 => typeof(long),
        DataKind.Float64 => typeof(double),
        DataKind.Float32 => typeof(float),
        DataKind.Bool => typeof(bool),
        _ => typeof(string)
    };

    private static string Rows(params IEnumerable<string> values) => string.Join("\n", values.Prepend("V"));

    [Theory]
    [InlineData("2.5", typeof(double))]
    [InlineData("3000000000", typeof(long))]
    [InlineData("n/a", typeof(string))]
    public void Default_ScansEveryRow(string late, Type expected)
    {
        var data = Load(Rows([.. Enumerable.Repeat("1", 5000), late]));

        Assert.Equal(expected, TypeOf(data, "V"));
        Assert.Equal(5001, data.ToTable().RowCount);
    }

    [Fact]
    public void LateDecimal_IsReadExactly()
    {
        var data = Load(Rows([.. Enumerable.Repeat("1", 200), "2.5"]));

        Assert.Equal(2.5, TestFileHelper.CollectDoubleColumn(data, "V")[^1]);
        Assert.Equal(1.0, TestFileHelper.CollectDoubleColumn(data, "V")[0]);
    }

    [Fact]
    public void NoHeader_ScansEveryRowToo()
    {
        var data = Load(string.Join("\n", [.. Enumerable.Repeat("1,x", 200), "2.5,y"]), new CsvOptions { HasHeader = false });

        Assert.Equal(typeof(double), TypeOf(data, "Column0"));
        Assert.Equal(typeof(string), TypeOf(data, "Column1"));
    }

    [Fact]
    public void InferenceScanRows_LimitsTheScan()
    {
        var content = Rows("1", "2", "2.5");

        Assert.Equal(typeof(int), TypeOf(Load(content, new CsvOptions { InferenceScanRows = 2 }), "V"));
        Assert.Equal(typeof(double), TypeOf(Load(content, new CsvOptions { InferenceScanRows = 3 }), "V"));
        Assert.Equal(typeof(double), TypeOf(Load(content, new CsvOptions { InferenceScanRows = 0 }), "V"));
    }

    [Theory]
    [InlineData(typeof(int), "1", "-2")]
    [InlineData(typeof(long), "1", "3000000000")]
    [InlineData(typeof(double), "1", "2.5")]
    [InlineData(typeof(double), "3000000000", "2.5")]
    [InlineData(typeof(double), "1", "3000000000", "2.5")]
    [InlineData(typeof(double), "1", "1e3")]
    [InlineData(typeof(double), "1", "NaN")]
    [InlineData(typeof(double), "1", "123456789012345678901234567890")]
    [InlineData(typeof(bool), "true", "False")]
    [InlineData(typeof(string), "1", "x")]
    [InlineData(typeof(string), "2.5", "x")]
    [InlineData(typeof(string), "true", "x")]
    [InlineData(typeof(string), "true", "1")]
    [InlineData(typeof(string), "true", "2.5")]
    [InlineData(typeof(string), "true", "3000000000")]
    [InlineData(typeof(string), "x", "1", "2.5")]
    public void MixedValues_MergeTheSameInAnyOrder(Type expected, params string[] values)
    {
        Assert.Equal(expected, TypeOf(Load(Rows(values)), "V"));
        Assert.Equal(expected, TypeOf(Load(Rows(values.Reverse())), "V"));
    }

    [Fact]
    public void Blanks_DoNotDecideAType()
    {
        var data = Load("A,B,C,D,E\n,  ,,,\n1,2.5,true,,x\n,,,,\n2,3,false,,y\n3");

        Assert.Equal([typeof(int), typeof(double), typeof(bool), typeof(string), typeof(string)],
            data.Schema.Fields.Select(c => TypeOf(data, c.Name)));
    }

    // ── Only the rows a cursor returns decide ──────────────

    [Fact]
    public void SkippedRows_DoNotDecideAType()
    {
        var data = Load("V\nkg\n1\n2", new CsvOptions { SkipRows = 1 });

        Assert.Equal(typeof(int), TypeOf(data, "V"));
        Assert.Equal([1, 2], TestFileHelper.CollectIntColumn(data, "V"));
    }

    [Fact]
    public void RowsBeyondMaxRows_DoNotDecideAType()
    {
        var data = Load("V\n1\n2\ntotal", new CsvOptions { MaxRows = 2 });

        Assert.Equal(typeof(int), TypeOf(data, "V"));
        Assert.Equal([1, 2], TestFileHelper.CollectIntColumn(data, "V"));
    }

    [Fact]
    public void NoHeader_CountsColumnsOnTheFirstRowItReturns()
    {
        var data = Load("# made by hand\nskipped\n1,2\n3,4",
            new CsvOptions { HasHeader = false, CommentPrefix = '#', SkipRows = 1 });

        Assert.Equal(["Column0", "Column1"], data.Schema.Fields.Select(c => c.Name));
        Assert.Equal([1, 3], TestFileHelper.CollectIntColumn(data, "Column0"));
    }

    [Fact]
    public void HintedColumn_KeepsItsHint()
    {
        var options = new CsvOptions { TypeHints = new Dictionary<string, Type> { ["A"] = typeof(float) } };
        var data = Load("A,B\n1,1\n2,2.5", options);

        Assert.Equal(typeof(float), TypeOf(data, "A"));
        Assert.Equal(typeof(double), TypeOf(data, "B"));
    }
}

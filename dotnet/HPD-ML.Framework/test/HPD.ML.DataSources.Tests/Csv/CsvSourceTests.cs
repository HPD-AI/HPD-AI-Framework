namespace HPD.ML.DataSources.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.Tests.Shared;

public class CsvSourceTests : IDisposable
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

    [Fact]
    public void Create_InfersSchema_IntFloatString()
    {
        var path = CreateCsv("Id,Score,Name\n1,3.5,Alice\n2,4.0,Bob");
        var handle = CsvSource.Open(path);

        Assert.Equal(3, handle.Schema.Count);
        Assert.Equal(DataType.Int32, handle.Schema[0].Type);
        Assert.Equal(DataType.Float64, handle.Schema[1].Type);
        Assert.Equal(DataType.Text, handle.Schema[2].Type);
    }

    [Fact]
    public void Create_InfersSchema_AllStrings()
    {
        var path = CreateCsv("A,B\nhello,world\nfoo,bar");
        var handle = CsvSource.Open(path);

        Assert.Equal(DataType.Text, handle.Schema[0].Type);
        Assert.Equal(DataType.Text, handle.Schema[1].Type);
    }

    [Fact]
    public void Create_InfersSchema_BoolColumn()
    {
        var path = CreateCsv("Flag\ntrue\nfalse\ntrue");
        var handle = CsvSource.Open(path);

        Assert.Equal(DataType.Bool, handle.Schema[0].Type);
    }

    [Fact]
    public void Create_InfersSchema_WidensIntToLong()
    {
        var path = CreateCsv($"V\n1\n{long.MaxValue}");
        var handle = CsvSource.Open(path);

        Assert.Equal(DataType.Int64, handle.Schema[0].Type);
    }

    [Fact]
    public void Create_InfersSchema_WidensIntToDouble()
    {
        var path = CreateCsv("V\n1\n3.14");
        var handle = CsvSource.Open(path);

        Assert.Equal(DataType.Float64, handle.Schema[0].Type);
    }

    [Fact]
    public void Create_WithExplicitSchema_UsesProvided()
    {
        var path = CreateCsv("A,B\n1,2\n3,4");
        var schema = new DataSchema(new DataField("A", DataType.Float32), new DataField("B", DataType.Float32));
        var handle = CsvSource.Open(path, schema);

        Assert.Equal(DataType.Float32, handle.Schema[0].Type);
        Assert.Equal(DataType.Float32, handle.Schema[1].Type);
    }

    [Fact]
    public void Create_WithTypeHints_OverridesInference()
    {
        var path = CreateCsv("Age\n25\n30");
        var handle = CsvSource.Open(path, new CsvOptions
        {
            TypeHints = new Dictionary<string, Type> { ["Age"] = typeof(float) }
        });

        Assert.Equal(DataType.Float32, handle.Schema[0].Type);
    }

    [Fact]
    public void Create_NoHeader_GeneratesColumnNames()
    {
        var path = CreateCsv("1,hello,true");
        var handle = CsvSource.Open(path, new CsvOptions { HasHeader = false });

        Assert.Equal("Column0", handle.Schema[0].Name);
        Assert.Equal("Column1", handle.Schema[1].Name);
        Assert.Equal("Column2", handle.Schema[2].Name);
    }

    [Fact]
    public void Read_ReadsAllRows()
    {
        var path = CreateCsv("Id\n0\n1\n2\n3\n4");
        var handle = CsvSource.Open(path);

        var ids = TestFileHelper.CollectIntColumn(handle, "Id");
        Assert.Equal([0, 1, 2, 3, 4], ids);
    }

    [Fact]
    public void Read_SkipRows()
    {
        var path = CreateCsv("Id\n0\n1\n2\n3\n4");
        var handle = CsvSource.Open(path, new CsvOptions { SkipRows = 2 });

        var ids = TestFileHelper.CollectIntColumn(handle, "Id");
        Assert.Equal([2, 3, 4], ids);
    }

    [Fact]
    public void Read_MaxRows()
    {
        var path = CreateCsv("Id\n0\n1\n2\n3\n4\n5\n6\n7\n8\n9");
        var handle = CsvSource.Open(path, new CsvOptions { MaxRows = 3 });

        var ids = TestFileHelper.CollectIntColumn(handle, "Id");
        Assert.Equal([0, 1, 2], ids);
    }

    [Fact]
    public void Read_CommentsSkipped()
    {
        var path = CreateCsv("Id\n# this is a comment\n0\n1\n# another comment\n2");
        var handle = CsvSource.Open(path, new CsvOptions { CommentPrefix = '#' });

        var ids = TestFileHelper.CollectIntColumn(handle, "Id");
        Assert.Equal([0, 1, 2], ids);
    }

    [Fact]
    public void Read_QuotedFields()
    {
        var path = CreateCsv("Name\n\"Alice, Bob\"\n\"He said \"\"hi\"\"\"\n\"line1\"");
        var handle = CsvSource.Open(path);

        var names = TestFileHelper.CollectStringColumn(handle, "Name");
        Assert.Equal("Alice, Bob", names[0]);
        Assert.Equal("He said \"hi\"", names[1]);
        Assert.Equal("line1", names[2]);
    }

    [Fact]
    public void Read_CustomSeparator()
    {
        var path = CreateCsv("A\tB\n1\t2\n3\t4");
        var handle = CsvSource.Open(path, new CsvOptions { Separator = '\t' });

        var a = TestFileHelper.CollectIntColumn(handle, "A");
        Assert.Equal([1, 3], a);
    }

    [Fact]
    public void ToTable_HasAllRows()
    {
        var path = CreateCsv("Id,Name\n1,Alice\n2,Bob\n3,Carol");
        var handle = CsvSource.Open(path);
        using var table = handle.ToTable();

        Assert.Equal(3L, table.RowCount);
        var ids = TestFileHelper.CollectIntColumn(table, "Id");
        Assert.Equal([1, 2, 3], ids);
    }

    [Fact]
    public void TheRows_AreCountedWhenTheFileIsOpened()
    {
        var path = CreateCsv("Id\n1\n2");

        Assert.Equal(2L, CsvSource.Open(path).RowCount);
    }

    [Fact]
    public void AFileThatChanged_IsNotReadAsItWas()
    {
        var path = CreateCsv("Id\n1\n2");
        var source = CsvSource.Open(path);
        File.WriteAllText(path, "Id\n100\n200\n300");

        Assert.Contains("changed", Assert.Throws<IOException>(() => source.ReadValues("Id")).Message);
    }

    [Fact]
    public void Rows_GiveTheValuesByName()
    {
        var path = CreateCsv("I,F,S,B\n42,3.14,hello,true");
        var source = CsvSource.Open(path);

        int seen = 0;
        foreach (var row in source.Rows())
        {
            Assert.Equal(42, row.Get(new ColumnName<int>("I")));
            Assert.Equal(3.14, row.Get(new ColumnName<double>("F")));
            Assert.Equal("hello", row.Get(new ColumnName<string>("S")));
            Assert.True(row.Get(new ColumnName<bool>("B")));
            seen++;
        }
        Assert.Equal(1, seen);
        Assert.Throws<KeyNotFoundException>(() => source.ReadValues("NonExistent"));
    }
}

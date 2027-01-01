namespace HPD.ML.DataSources.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.Tests.Shared;

public class DataSourceExtensionsTests : IDisposable
{
    private readonly List<string> _tempFiles = [];

    private string CreateFile(string content, string ext)
    {
        var path = TestFileHelper.WriteTempFile(content, ext);
        _tempFiles.Add(path);
        return path;
    }

    public void Dispose()
    {
        foreach (var f in _tempFiles)
            if (File.Exists(f)) File.Delete(f);
    }

    [Fact]
    public void LoadCsv_ReturnsCorrectHandle()
    {
        var path = CreateFile("Id\n1\n2\n3", ".csv");
        IDataHandle handle = IDataHandle.LoadCsv(path);

        Assert.NotNull(handle.Schema.Find("Id"));
        Assert.Equal(3, TestFileHelper.CountRows(handle));
    }

    [Fact]
    public void LoadCsv_WithSchema_UsesProvided()
    {
        var path = CreateFile("V\n1\n2", ".csv");
        var schema = new DataSchema(new DataField("V", DataType.Float32));
        IDataHandle handle = IDataHandle.LoadCsv(path, schema);

        Assert.Equal(DataType.Float32, handle.Schema[0].Type);
        Assert.Equal([1f, 2f], handle.Values<float>("V"));
    }

    [Fact]
    public void LoadJson_ReturnsCorrectHandle()
    {
        var path = CreateFile("{\"v\":1}\n{\"v\":2}", ".jsonl");
        IDataHandle handle = IDataHandle.LoadJson(path, new JsonOptions { IsJsonLines = true });

        Assert.NotNull(handle.Schema.Find("v"));
        Assert.Equal(2, TestFileHelper.CountRows(handle));
    }

    [Fact]
    public void FromDictionaries_TakesTheColumnsOfAllRows_AndWidensNumbers()
    {
        using var data = IDataHandle.FromDictionaries(
        [
            new Dictionary<string, object> { ["A"] = 1, ["V"] = 1 },
            new Dictionary<string, object> { ["A"] = 2, ["V"] = 1.5, ["B"] = "x" },
            new Dictionary<string, object> { ["A"] = 3, ["V"] = 2 }
        ]);

        Assert.Equal(3L, data.RowCount);
        Assert.Equal(["A", "V", "B"], data.Schema.Fields.Select(f => f.Name));
        Assert.Equal([DataType.Int32, DataType.Float64, DataType.Text], data.Schema.Fields.Select(f => f.Type));
        Assert.Equal([1, 2, 3], data.Values<int>("A"));
        Assert.Equal([1, 1.5, 2], data.Values<double>("V"));
        Assert.Equal([null, "x", null], data.Values<string?>("B"));
    }

    [Fact]
    public void FromDictionaries_NoRows_Throws()
        => Assert.Throws<ArgumentException>(() => IDataHandle.FromDictionaries([]));

    [Fact]
    public void FromRows_HasTheSchema_AndWhatARowLacksIsMissing()
    {
        var schema = new DataSchema(new DataField("Id", DataType.Int32), new DataField("Name", DataType.Text));
        using var data = IDataHandle.FromRows(schema,
            new Dictionary<string, object> { ["Id"] = 1, ["Name"] = "Alice" },
            new Dictionary<string, object> { ["Name"] = "Bob" });

        Assert.Equal(["Id", "Name"], data.Schema.Fields.Select(f => f.Name));
        Assert.Equal([1, null], data.Values<int?>("Id"));
        Assert.Equal(["Alice", "Bob"], data.Values<string>("Name"));
    }

    [Fact]
    public void FromRows_None_ZeroRows()
    {
        using var data = IDataHandle.FromRows(new DataSchema(new DataField("V", DataType.Int32)));

        Assert.Equal(0L, data.RowCount);
    }

    [Fact]
    public void FromEnumerable_ConvertsToTheDeclaredTypes()
    {
        var schema = new DataSchema(
            new DataField("V", DataType.Vector(DataType.Float32, 2)), new DataField("D", DataType.Float64));
        using var data = IDataHandle.FromEnumerable([1, 2], schema, i => new() { ["V"] = new float[] { i, i }, ["D"] = i });

        Assert.Equal([1f, 1f, 2f, 2f], data.ReadFeatures("V").Values);
        Assert.Equal([1.0, 2.0], data.Values<double>("D"));
        using var none = IDataHandle.FromEnumerable(Array.Empty<int>(), schema, _ => []);
        Assert.Equal(0L, none.RowCount);
        Assert.Equal(2, none.Schema.Count);
    }
}

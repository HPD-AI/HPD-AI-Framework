namespace HPD.ML.DataSources.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Tests.Shared;

public sealed class JsonInferenceTests : IDisposable
{
    private readonly List<string> _tempFiles = [];

    /// <summary>Loads the values as one property, as lines or as one array.</summary>
    private JsonSource Load(bool isJsonLines, IEnumerable<string> values, JsonOptions? options = null)
    {
        var records = values.Select(v => $"{{\"V\":{v}}}");
        var path = TestFileHelper.WriteTempFile(
            isJsonLines ? string.Join("\n", records) : $"[{string.Join(",", records)}]", ".json");
        _tempFiles.Add(path);
        return JsonSource.Open(path, options);
    }

    public void Dispose() => _tempFiles.ForEach(File.Delete);

    private static DataType TypeOf(IDataHandle data) => data.Schema["V"].Type;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Default_ScansEveryRow(bool isJsonLines)
    {
        var data = Load(isJsonLines, [.. Enumerable.Repeat("1", 500), "2.5"]);

        Assert.Equal(DataType.Float64, TypeOf(data));
        Assert.Equal(2.5, TestFileHelper.CollectDoubleColumn(data, "V")[^1]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void InferenceScanRows_LimitsTheScan(bool isJsonLines)
    {
        string[] values = ["1", "2", "2.5"];

        Assert.Equal(DataType.Int32, TypeOf(Load(isJsonLines, values, new() { InferenceScanRows = 2 })));
        Assert.Equal(DataType.Float64, TypeOf(Load(isJsonLines, values, new() { InferenceScanRows = 3 })));
        Assert.Equal(DataType.Float64, TypeOf(Load(isJsonLines, values, new() { InferenceScanRows = 0 })));
    }

    [Theory]
    [InlineData("1")]
    [InlineData("3000000000")]
    [InlineData("2.5")]
    public void BoolAndNumber_IsText(string number)
    {
        // A column typed as a number could not read the bool.
        Assert.Equal(DataType.Text, TypeOf(Load(true, ["true", number])));
        Assert.Equal(DataType.Text, TypeOf(Load(true, [number, "true"])));
    }
}

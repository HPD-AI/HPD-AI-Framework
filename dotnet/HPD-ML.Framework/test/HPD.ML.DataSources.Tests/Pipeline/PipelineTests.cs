namespace HPD.ML.DataSources.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.Tests.Shared;

public class PipelineTests : IDisposable
{
    private readonly List<string> _tempFiles = [];

    private string CreateFile(string content, string ext)
    {
        var path = TestFileHelper.WriteTempFile(content, ext);
        _tempFiles.Add(path);
        return path;
    }

    private string TempPath(string ext = ".csv")
    {
        var path = Path.Combine(Path.GetTempPath(), $"hpdml_test_{Guid.NewGuid():N}{ext}");
        _tempFiles.Add(path);
        return path;
    }

    public void Dispose()
    {
        foreach (var f in _tempFiles)
            if (File.Exists(f)) File.Delete(f);
    }

    [Fact]
    public void CsvRoundTrip_Write_Read_DataMatches()
    {
        var source = Table.From(
            ("Id", new int[] { 10, 20, 30 }),
            ("Score", new double[] { 1.1, 2.2, 3.3 }));

        var path = TempPath();
        CsvWriter.Write(source, path);
        var loaded = CsvSource.Open(path);
        using var materialized = loaded.ToTable();

        var ids = TestFileHelper.CollectIntColumn(materialized, "Id");
        var scores = TestFileHelper.CollectDoubleColumn(materialized, "Score");
        Assert.Equal([10, 20, 30], ids);
        Assert.Equal(1.1, scores[0], 0.01);
        Assert.Equal(2.2, scores[1], 0.01);
        Assert.Equal(3.3, scores[2], 0.01);
    }

    [Fact]
    public void Csv_Load_Transform_Materialize()
    {
        var path = CreateFile("Id,Name,Score\n1,Alice,10\n2,Bob,20\n3,Carol,30", ".csv");
        var handle = CsvSource.Open(path);

        var transform = ColumnSelectTransform.Keep("Id", "Score");
        var result = transform.Apply(handle);
        using var materialized = result.ToTable();

        Assert.Equal(2, materialized.Schema.Count);
        Assert.NotNull(materialized.Schema.Find("Id"));
        Assert.NotNull(materialized.Schema.Find("Score"));
        Assert.Null(materialized.Schema.Find("Name"));
    }

    [Fact]
    public void Csv_Load_Split()
    {
        // Build a CSV with 100 rows
        var lines = new List<string> { "Id" };
        for (int i = 0; i < 100; i++) lines.Add(i.ToString());
        var path = CreateFile(string.Join('\n', lines), ".csv");

        var handle = CsvSource.Open(path);
        using var materialized = handle.ToTable();
        var (train, test) = materialized.Split(0.2, seed: 42);

        Assert.Equal(80L, train.RowCount);
        Assert.Equal(20L, test.RowCount);

        // All IDs present
        var trainIds = TestFileHelper.CollectIntColumn(train, "Id");
        var testIds = TestFileHelper.CollectIntColumn(test, "Id");
        var allIds = trainIds.Concat(testIds).ToHashSet();
        Assert.Equal(Enumerable.Range(0, 100).ToHashSet(), allIds);
    }

    [Fact]
    public void Json_Load_Filter_Materialize()
    {
        var path = CreateFile(
            "{\"id\":1,\"val\":10}\n{\"id\":2,\"val\":20}\n{\"id\":3,\"val\":30}\n{\"id\":4,\"val\":40}\n{\"id\":5,\"val\":50}",
            ".jsonl");
        var handle = JsonSource.Open(path, new JsonOptions { IsJsonLines = true });
        using var materialized = handle.ToTable();

        var filtered = materialized.Where(new ColumnName<int>("id") <= 3);
        using var result = filtered.ToTable();

        Assert.Equal(3L, result.RowCount);
        var ids = TestFileHelper.CollectIntColumn(result, "id");
        Assert.Equal([1, 2, 3], ids);
    }

    [Fact]
    public void DictionaryData_Shuffle_Read()
    {
        var rows = Enumerable.Range(0, 10).Select(i =>
            (IReadOnlyDictionary<string, object>)new Dictionary<string, object> { ["Id"] = i }
        ).ToList();

        using var handle = IDataHandle.FromDictionaries(rows);
        using var shuffled = handle.ToTable(new() { Order = Order.FullShuffle(42) });

        var ids = TestFileHelper.CollectIntColumn(shuffled, "Id");
        Assert.Equal(10, ids.Count);
        Assert.Equal(Enumerable.Range(0, 10).ToHashSet(), ids.ToHashSet());
        // Should be in a different order than 0-9
        Assert.NotEqual(Enumerable.Range(0, 10).ToList(), ids);
    }

    [Fact]
    public void Csv_MissingValues_Pipeline()
    {
        var path = CreateFile("Score,Id\n1.0,1\n,2\n3.0,3", ".csv");
        var schema = new DataSchema(new DataField("Score", DataType.Float32), new DataField("Id", DataType.Int32));
        var handle = CsvSource.Open(path, schema);

        using var materialized = handle.ToTable();

        Assert.Equal([1f, null, 3f], materialized.ReadValues("Score").Cast<float?>());
        Assert.Equal([1f, float.NaN, 3f], materialized.ReadSingles("Score", MissingNumbers.NaN));
    }
}

namespace HPD.ML.DataSources.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;

public sealed class CacheTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("hpd-cache-").FullName;
    private static readonly ColumnName<int> Number = new("n");

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private string At(string name) => Path.Combine(_folder, name);

    private IDataHandle Csv(string text = "n,name\n1,a\n2,b\n3,\n")
    {
        File.WriteAllText(At("in.csv"), text);
        return IDataHandle.LoadCsv(At("in.csv"));
    }

    // Counts the passes over the delegate, to tell a cache that is read from one that is made.
    private static IDataHandle Counted(IDataHandle data, Action run)
        => data.Compute("m", DataType.Int32, batch =>
        {
            run();
            return batch["n"].Retain();
        });

    [Fact]
    public void AnExpressionPlanIsMadeOnceAndNeedsNoKey()
    {
        var source = Csv();
        var data = source.Where(Number > 1).Compute("twice", Number * 2).Select("twice", "name");

        var cached = data.CacheTo(At("c.parquet"));
        Assert.Equal(RandomTables.Rows(data), RandomTables.Rows(cached));
        var written = File.GetLastWriteTimeUtc(At("c.parquet"));
        File.SetLastWriteTimeUtc(At("c.parquet"), written.AddDays(-1));
        var again = data.CacheTo(At("c.parquet"));

        Assert.Equal(written.AddDays(-1), File.GetLastWriteTimeUtc(At("c.parquet")));
        Assert.Equal(RandomTables.Rows(data), RandomTables.Rows(again));
    }

    [Fact]
    public void AnotherConditionOrFileContentOrReadingMakesItAnew()
    {
        var path = At("c.parquet");
        Assert.Equal(2, Csv().Where(Number > 1).CacheTo(path).ToTable().RowCount);
        Assert.Equal(1, Csv().Where(Number > 2).CacheTo(path).ToTable().RowCount);
        Assert.Equal(3, Csv("n,name\n1,a\n2,b\n3,\n4,d\n").Where(Number > 1).CacheTo(path).ToTable().RowCount);
        Csv("n,name\n1,a\n2,b\n3,\n4,d\n");
        var skipping = IDataHandle.LoadCsv(At("in.csv"), new CsvOptions { SkipRows = 2 });
        Assert.Equal(2, skipping.Where(Number > 1).CacheTo(path).ToTable().RowCount);
    }

    [Fact]
    public void ADelegateStepNeedsAKeyAndTheKeyDecides()
    {
        int runs = 0;
        var data = Counted(Csv(), () => runs++);

        var refused = Assert.Throws<InvalidOperationException>(() => data.CacheTo(At("c.parquet")));
        Assert.Contains("'m'", refused.Message);
        Assert.False(File.Exists(At("c.parquet")));

        data.CacheTo(At("c.parquet"), "v1");
        int once = runs;
        Assert.Equal(3, data.CacheTo(At("c.parquet"), "v1").ToTable().RowCount);
        Assert.Equal(once, runs);
        data.CacheTo(At("c.parquet"), "v2");
        Assert.Equal(2 * once, runs);
    }

    [Fact]
    public void DataInMemoryAndADelegateFilterNeedAKey()
    {
        var table = Table.From(("n", new[] { 1, 2 }));
        Assert.Throws<InvalidOperationException>(() => table.CacheTo(At("c.parquet")));
        Assert.Throws<InvalidOperationException>(() => Csv().Where(row => true).CacheTo(At("c.parquet")));
        Assert.Equal(2, table.CacheTo(At("c.parquet"), "k").ToTable().RowCount);
    }

    [Fact]
    public void ACacheKeepsCategoriesAndAnnotationsAndCanBeFilteredAndCachedAgain()
    {
        var map = new CategoryMap("a", "b");
        var column = ColumnData.Categorical(ColumnData.FromArray(new int?[] { 1, null, 0, 1 }), map);
        var annotations = new Marked();
        var schema = new DataSchema(new DataField("c", DataType.Categorical(map), annotations));
        var table = Table.From(schema, [new ColumnBatch(schema, [column])]);

        var cached = table.CacheTo(At("c.parquet"), "k");

        Assert.Equal(DataType.Categorical(map), cached.Schema["c"].Type);
        Assert.Same(annotations, cached.Schema["c"].Annotations);
        Assert.Equal(RandomTables.Rows(table), RandomTables.Rows(cached));
        Assert.Equal(2, cached.Where(new ColumnName<Category>("c").Is("b")).ToTable().RowCount);
        Assert.Equal(4, cached.CacheTo(At("d.parquet")).ToTable().RowCount);
    }

    [Fact]
    public void AFileThatIsNotACacheIsLeftAlone()
    {
        var path = At("mine.parquet");
        Table.From(("n", new[] { 7 })).SaveParquet(path);
        var bytes = File.ReadAllBytes(path);
        Assert.Throws<IOException>(() => Csv().CacheTo(path));
        File.WriteAllText(At("notes.txt"), "not parquet at all, and longer than that");
        Assert.Throws<IOException>(() => Csv().CacheTo(At("notes.txt")));
        Assert.Equal(bytes, File.ReadAllBytes(path));
    }

    private sealed class Marked : IAnnotationSet
    {
        public IEnumerable<string> Keys => [];
        public bool TryGetValue<T>(string key, out T value)
        {
            value = default!;
            return false;
        }
    }
}

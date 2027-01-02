namespace HPD.ML.EndToEnd.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.DataSources;
using HPD.ML.Regression;

/// <summary>
/// A classical learner's passes over a file under a tight memory budget. The pool never gives more than its budget, so a
/// fit that finishes has stayed within it. The budget is that of the shared pool, so these run alone.
/// </summary>
[Collection(nameof(MemoryBudgetTests))]
public sealed class MemoryBudgetTests : IDisposable
{
    private const int Rows = 400_000, Width = 20;
    private readonly string _root = Directory.CreateTempSubdirectory("hpd-memory-").FullName;
    private readonly long _budget = BatchPool.Shared.Budget;

    public MemoryBudgetTests() => PassLimits.Current = new() { ShuffleRows = 150_000 };

    public void Dispose()
    {
        BatchPool.Shared.Budget = _budget;
        PassLimits.Current = new();
        Directory.Delete(_root, recursive: true);
    }

    private static Table Data(int rows)
    {
        var random = new Random(1);
        float[] features = [.. Enumerable.Range(0, rows * Width).Select(_ => random.Next(1000) / 1000f)];
        return Table.From(
            ("Features", ColumnData.From<float>(features, DataType.Vector(DataType.Of<float>(), Width))),
            ("Label", ColumnData.From<float>([.. Enumerable.Range(0, rows).Select(i => features[i * Width] * 2 - 1)])));
    }

    private static byte[] Fit(IDataHandle data)
    {
        var model = new SdcaRegressionLearner(options: new() { NumberOfIterations = 2, Seed = 1 }).Fit(data);
        return System.Runtime.InteropServices.MemoryMarshal.AsBytes<float>(
            model.Apply(Data(20)).ToTable().Batches[0]["Score"].Column<float>().Values).ToArray();
    }

    // The 400,000 rows are 34 MB, and the window of 150,000 is 13 MB. At 48 MB the rows are not all held.
    [Theory]
    [InlineData(48)]
    [InlineData(80)]
    public void ShufflingFromParquet_FitsUnderATightBudget_WithTheSameModel(int megabytes)
    {
        string path = Path.Combine(_root, "data.parquet");
        ParquetWriter.Write(Data(Rows), path, new() { RowGroupRows = 100_000 });

        BatchPool.Shared.Budget = 2L << 30;
        var ample = Fit(IDataHandle.LoadParquet(path));

        GC.Collect();
        GC.WaitForPendingFinalizers();
        BatchPool.Shared.Budget = BatchPool.Shared.Used + ((long)megabytes << 20);
        Assert.Equal(ample, Fit(IDataHandle.LoadParquet(path)));
    }
}

[CollectionDefinition(nameof(MemoryBudgetTests), DisableParallelization = true)]
public sealed class MemoryBudgetCollection;

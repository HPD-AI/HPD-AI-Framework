namespace HPD.ML.NeuralNetworks.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.DataSources;
using static HPD.ML.NeuralNetworks.Tensor;

/// <summary>
/// Training from a file under a tight memory budget. The pool never gives more than its budget, so a fit that finishes
/// has stayed within it. The budget is that of the shared pool, so these run alone.
/// </summary>
[Collection(nameof(MemoryBudgetTests))]
public sealed class MemoryBudgetTests : IDisposable
{
    private const int Rows = 400_000, Features = 20;
    private readonly string _root = Directory.CreateTempSubdirectory("hpd-memory-").FullName;
    private readonly long _budget = BatchPool.Shared.Budget;

    public MemoryBudgetTests() => PassLimits.Current = new() { ShuffleRows = 150_000 };

    public void Dispose()
    {
        BatchPool.Shared.Budget = _budget;
        PassLimits.Current = new();
        Directory.Delete(_root, recursive: true);
    }

    private static readonly string[] Names = [.. Enumerable.Range(0, Features).Select(f => "F" + f)];

    private static Table Data(int rows)
    {
        var random = new Random(1);
        var columns = Names.Select(name => (name, (ColumnData)ColumnData.From<float>(
            [.. Enumerable.Range(0, rows).Select(_ => random.Next(1000) / 1000f)]))).ToList();
        columns.Add(("Amount", ColumnData.From<float>([.. Enumerable.Range(0, rows).Select(i => i % 13 / 13f)])));
        return Table.From([.. columns]);
    }

    private static byte[] Fit(IDataHandle data)
    {
        var model = ILearner.NeuralNetwork("Amount", () => new SumOfColumns(), features: Names,
            options: new() { Epochs = 2, BatchSize = 256, Seed = 1 }).Fit(data);
        return System.Runtime.InteropServices.MemoryMarshal.AsBytes<float>(
            model.Apply(Data(20)).ToTable().Batches[0]["Score"].Column<float>().Values).ToArray();
    }

    private static DataSchema Schema => new(Names.Append("Amount").Select(n => new DataField(n, DataType.Of<float>())));

    // The 400,000 rows are 34 MB, and the window of 150,000 is 13 MB.
    [Theory]
    [InlineData("parquet", 48)]
    [InlineData("csv", 24)]
    public void FitsUnderATightBudget_WithTheSameModel(string format, int megabytes)
    {
        string path = Path.Combine(_root, "data." + format);
        if (format == "parquet")
            ParquetWriter.Write(Data(Rows), path, new() { RowGroupRows = 100_000 });
        else
            CsvWriter.Write(Data(Rows), path);
        IDataHandle Open() => format == "parquet" ? IDataHandle.LoadParquet(path) : IDataHandle.LoadCsv(path, Schema);

        BatchPool.Shared.Budget = 2L << 30;
        var ample = Fit(Open());

        GC.Collect();
        GC.WaitForPendingFinalizers();
        BatchPool.Shared.Budget = BatchPool.Shared.Used + ((long)megabytes << 20);
        Assert.Equal(ample, Fit(Open()));
    }
}

[CollectionDefinition(nameof(MemoryBudgetTests), DisableParallelization = true)]
public sealed class MemoryBudgetCollection;

internal sealed partial class SumOfColumns : Module
{
    private readonly Weight weights = new(Start.Zeros);

    protected override Tensor Compute(Columns columns)
    {
        var x = Concat(1, [.. Enumerable.Range(0, 20).Select(f => Reshape(columns["F" + f], -1, 1))]);
        return MatMul(x, weights.Of(20, 1));
    }
}

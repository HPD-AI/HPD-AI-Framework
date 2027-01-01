using System.Runtime.CompilerServices;
using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.Tests.Shared;
using static HPD.ML.Core.Tests.Batches.Make;

namespace HPD.ML.Core.Tests.Batches;

/// <summary>Only passes use the pool. What the caller keeps is ordinary memory, and what is forgotten is collected.</summary>
public class KeptMemoryTests
{
    [Fact]
    public void ATable_HoldsNoPoolMemory_AndDisposingItsBatchesDoesNothing()
    {
        var pool = Make.Pool();
        var batch = Batch(
            ("id", Numbers<int>(pool, 1, 2, null)),
            ("s", Text(pool, "a", "a text that is too long to be inline", null)),
            ("l", Lists(pool, [1], [], null)));

        var table = Table.From(batch.Schema, [batch]);

        Assert.Equal(0, pool.Used);
        Assert.Throws<ObjectDisposedException>(() => batch["id"]);
        table.Batches[0].Dispose();
        table.Batches[0]["s"].Dispose();
        Assert.Equal(["a", "a text that is too long to be inline", null], table.Values<string>("s"));
        Assert.Equal(new int?[] { 1, 2, null }, table.Values<int?>("id"));
        Assert.Equal([1], (int[])table.Batches[0]["l"].GetValue(0)!);
    }

    [Fact]
    public void ABatchThatWasForgotten_GivesUpItsBudgetWhenItIsCollected()
    {
        var pool = Make.Pool(1 << 20);
        Forget(pool);
        Assert.True(pool.Used > 1 << 19);

        // It does not fit beside the forgotten batch, so that one is collected first.
        using var reservation = pool.Reserve(1 << 20);

        Assert.Equal(1 << 20, pool.Used);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Forget(BatchPool pool) => ColumnData.From<long>(new long[100_000], pool: pool);

    [Fact]
    public void ASecondPassThatCopiesItsRows_ReusesTheMemoryOfTheFirst()
    {
        const int rows = 100 * 4096;
        var pool = new BatchPool(1L << 30);
        var table = Table.From(
            ("id", ColumnData.From<long>([.. Enumerable.Range(0, rows).Select(i => (long)i)])),
            ("x", ColumnData.From<float>(new float[rows * 64], DataType.Vector(DataType.Float32, 64))));
        // Shuffled, as a training pass is: every batch is a copy in pool memory.
        long Pass()
        {
            long sum = 0;
            foreach (var batch in table.Batches(new() { Order = Order.Shuffled(1), Pool = pool }))
                using (batch)
                    sum += batch.Column<long>("id")[0] >= 0 ? batch.Rows : 0;
            return sum;
        }
        Pass();

        long before = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(rows, Pass());
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // The batches hold 108 MB. What is allocated is the order of the rows, under 100 bytes for each.
        Assert.InRange(allocated, 0, 45_000_000);
        Assert.Equal(0, pool.Used);
    }
}

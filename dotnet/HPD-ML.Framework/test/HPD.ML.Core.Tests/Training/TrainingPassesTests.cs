using HPD.ML.Abstractions;
using HPD.ML.Core;

namespace HPD.ML.Core.Tests;

/// <summary>What learners read their training data through.</summary>
public sealed class TrainingPassesTests : IDisposable
{
    private static readonly ColumnName<float> X = "X";
    private static readonly string[] Both = ["X", "Y"];

    public void Dispose() => PassLimits.Current = new();

    private static Table Numbers(int rows, int add = 0) => Table.From(
        ("X", ColumnData.From<float>([.. Enumerable.Range(0, rows).Select(i => (float)(i + add))])),
        ("Y", ColumnData.From<float>([.. Enumerable.Range(0, rows).Select(i => (float)(i % 7))])));

    // A step that computes, and one that leaves rows out.
    private static IDataHandle Lazy(Table table) => table.Where(new ColumnName<float>("Y") > 0f).Compute("Y", X * 2f);

    private static List<float> Pass(TrainingPasses passes, PlanReader reader, List<ReadPosition>? positions = null, string column = "Y")
    {
        var values = new List<float>();
        while (passes.Next(reader) is { } placed)
        {
            for (int i = 0; i < placed.Count; i++)
                values.Add(placed.Batches[placed.Of[i]][column].Column<float>()[placed.Rows[i]]);
            positions?.Add(reader.Position);
        }
        reader.DisposeAsync().AsTask().GetAwaiter().GetResult();
        return values;
    }

    [Theory]
    [InlineData(1_000_000)] // shuffled fully
    [InlineData(6_000)]     // within a window
    public void KeptAndComputedAgain_GiveTheSameBatches_AndResumeAtEveryOne(int most)
    {
        var table = Numbers(20_000);
        PassLimits.Current = new() { ShuffleRows = most };
        using var kept = TrainingPasses.Read(Lazy(table), Both);
        PassLimits.Current = new() { ShuffleRows = most, CacheBytes = 0 };
        using var computed = TrainingPasses.Read(Lazy(table), Both);

        Assert.True(kept.KeptBytes > 0);
        Assert.Equal(0, computed.KeptBytes);
        Assert.Equal(17_142, kept.Rows);
        Assert.Equal(most < 20_000 ? most : null, (int?)kept.Window);
        Assert.Equal(kept.Layout, computed.Layout);

        var positions = new List<ReadPosition>();
        var whole = Pass(kept, kept.Shuffled(3, 999), positions);
        Assert.Equal(whole, Pass(computed, computed.Shuffled(3, 999)));
        Assert.NotEqual(whole, Pass(computed, computed.Shuffled(4, 999)));
        Assert.Equal(Pass(computed, computed.Stored(999)).Order(), whole.Order());
        for (int batch = 0; batch < positions.Count; batch++)
            foreach (var passes in new[] { kept, computed })
                Assert.Equal(whole.Skip((batch + 1) * 999), Pass(passes, passes.Shuffled(3, 999, ReadPosition.Parse(positions[batch].ToString()))));
    }

    [Fact]
    public void AllRowsShuffled_AreInTheSameOrder_HoweverTheyAreInBlocks()
    {
        var several = Numbers(9_000);
        var one = Table.From(several.Schema, [several.Gather([.. Enumerable.Range(0, 9_000).Select(i => (long)i)])]);
        Assert.NotEqual(several.Batches.Count, one.Batches.Count);
        using var a = TrainingPasses.Read(several, Both);
        using var b = TrainingPasses.Read(one, Both);

        Assert.Equal(Pass(a, a.Shuffled(1, 100)), Pass(b, b.Shuffled(1, 100)));
    }

    [Fact]
    public void JoinedSources_AndStreams_AreShuffled()
    {
        var joined = Numbers(5_000).Concat(Numbers(5_000, add: 5_000));
        var stream = new Watched(Numbers(10_000), _ => { });

        foreach (var data in new IDataHandle[] { joined, stream })
        {
            using var passes = TrainingPasses.Read(data, ["X"]);
            var shuffled = Pass(passes, passes.Shuffled(1, 128), column: "X");
            Assert.NotEqual(Pass(passes, passes.Stored(128), column: "X"), shuffled);
            Assert.Equal(Enumerable.Range(0, 10_000).Select(i => (float)i), shuffled.Order());
        }
    }

    [Fact]
    public void DataLargerThanTheBudget_IsReadWithinIt()
    {
        // Computed, a million rows of Y take 4 MB.
        var table = Numbers(1_000_000);
        var pool = new BatchPool(3 << 20, fillReturned: true);
        PassLimits.Current = new() { ShuffleRows = 50_000 };
        using var passes = TrainingPasses.Read(table.Compute("Y", X * 2f), Both, pool: pool);

        Assert.Equal(0, passes.KeptBytes);
        double sum = Pass(passes, passes.Shuffled(1, 4096)).Sum(v => (double)v);
        Assert.Equal(999_999.0 * 1_000_000, sum);
    }

    [Fact]
    public void AWindowThatDoesNotFit_SaysWhatToSet()
    {
        var pool = new BatchPool(1 << 18);
        using var passes = TrainingPasses.Read(Numbers(100_000).Compute("Y", X * 2f), Both, pool: pool);

        var error = Assert.Throws<MemoryBudgetException>(() => Pass(passes, passes.Shuffled(1, 64)));
        Assert.Contains("BatchPool.Shared.Budget", error.Message);
    }

    [Fact]
    public void TheFingerprints_TellOtherValuesAndOtherSteps()
    {
        static (string? Values, string Layout) Of(IDataHandle data)
        {
            using var passes = TrainingPasses.Read(data, Both,
                fingerprint: (batch, hash) => hash.AppendData(System.Runtime.InteropServices.MemoryMarshal.AsBytes(batch["Y"].Column<float>().Values)));
            return (passes.Values, passes.Layout);
        }
        var table = Numbers(100);
        var first = Of(table.Where(X < 50f));

        Assert.Equal(first, Of(Numbers(100).Where(X < 50f)));
        // The same rows remain, but the step is another.
        Assert.Equal(first.Values, Of(table.Where(X <= 49f)).Values);
        Assert.NotEqual(first.Layout, Of(table.Where(X <= 49f)).Layout);
        Assert.NotEqual(first.Values, Of(Numbers(100, add: 1).Where(X < 50f)).Values);
    }

    /// <summary>A saved position of the reader alone is refused on a table of the same shape with other values.</summary>
    [Fact]
    public async Task APosition_IsRefused_OnChangedDataOrSteps()
    {
        var table = Numbers(10_000);
        var options = new ReadOptions { Order = Order.Shuffled(1), BatchRows = 100 };
        ReadPosition Saved(IDataHandle data)
        {
            var reader = data.Read(options);
            reader.NextAsync().AsTask().GetAwaiter().GetResult()!.Dispose();
            var position = reader.Position;
            reader.DisposeAsync().AsTask().GetAwaiter().GetResult();
            return position;
        }
        var position = Saved(table.Where(X < 500f));

        await using (Numbers(10_000).Where(X < 500f).Read(options with { From = position })) { }
        Assert.Throws<InvalidOperationException>(() => Numbers(10_000, add: 1).Where(X < 500f).Read(options with { From = position }));
        Assert.Throws<InvalidOperationException>(() => table.Where(X < 600f).Read(options with { From = position }));
        var joined = Saved(table.Concat(table));
        Assert.Throws<InvalidOperationException>(() => table.Concat(Numbers(10_000, add: 1)).Read(options with { From = joined }));
    }
}

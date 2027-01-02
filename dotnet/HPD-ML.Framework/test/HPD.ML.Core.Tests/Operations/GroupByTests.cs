namespace HPD.ML.Core.Tests.Operations;

using HPD.ML.Abstractions;

public class GroupByTests
{
    private static readonly ColumnName<string> City = "city";
    private static readonly ColumnName<int> Amount = "amount";
    private static readonly ColumnName<long> Total = "total";
    private static readonly ColumnName<double> Average = "average";
    private static readonly ColumnName<int> Most = "most";
    private static readonly ColumnName Amounts = "amounts";

    private static Table Sales() => Table.From(
        ("city", new[] { "b", "a", null, "b", "a", null, "c" }),
        ("amount", new int?[] { 1, 2, 3, null, 5, 6, null }));

    private static object?[] Row(Table table, int row)
        => [.. Enumerable.Range(0, table.Schema.Count).Select(c =>
            table.Batches[0][c].IsMissing(row) ? null : table.Batches[0][c].GetValue(row))];

    [Fact]
    public void Groups_come_in_the_order_they_appear_and_missing_is_one_of_them()
    {
        var totals = Sales().GroupBy(City).Aggregate(
            Total.Is(Agg.Sum(Amount)), Average.Is(Agg.Mean(Amount)), Most.Is(Agg.Max(Amount)), Amounts.Is(Agg.Collect(Amount)))
            .ToTable();

        Assert.Equal(4, totals.RowCount);
        Assert.Equal(DataType.Int64, totals.Schema["total"].Type);
        Assert.Equal(["b", 1L, 1.0, 1], Row(totals, 0)[..4]);
        Assert.Equal(["a", 7L, 3.5, 5], Row(totals, 1)[..4]);
        Assert.Equal([null, 9L, 4.5, 6], Row(totals, 2)[..4]);
        Assert.Equal(["c", null, null, null], Row(totals, 3)[..4]);
        Assert.Equal(2, totals.Batches[0]["amounts"].List().Range(0).Count);
    }

    [Fact]
    public void Distinct_and_value_counts()
    {
        Assert.Equal(4, Sales().Distinct(City).ToTable().RowCount);
        var counts = Sales().ValueCounts(City).ToTable();
        Assert.Equal(["b", 2L], Row(counts, 0));
        Assert.Equal(7, Sales().Distinct().ToTable().RowCount);
        Assert.Equal(0, Table.From(("city", Array.Empty<string>())).ValueCounts("city").ToTable().RowCount);
    }

    [Fact]
    public void Names_are_checked_when_the_group_by_is_made()
    {
        Assert.Throws<ArgumentException>(() => Sales().GroupBy(City).Aggregate(Agg.Count()));
        Assert.Throws<InvalidOperationException>(() => Sales().GroupBy(City).Aggregate(Agg.Count().As("city")));
        Assert.Throws<InvalidOperationException>(() => Sales().GroupBy("town").Aggregate());
        Assert.Throws<InvalidOperationException>(() => Sales().GroupBy(City).Aggregate(Agg.Sum("city").As("x")));
    }

    [Fact]
    public void Sums_of_decimals_are_exact_and_of_longs_that_do_not_fit_an_error()
    {
        var money = Table.From(("k", new[] { 1, 1, 1 }), ("d", new[] { 0.1m, 0.2m, 0.3m }),
            ("l", new[] { long.MaxValue, long.MaxValue, 0 }));

        var sum = money.GroupBy("k").Aggregate(Agg.Sum("d").As("sum"), Agg.Mean("d").As("mean")).ToTable();
        Assert.Equal(0.6m, sum.Batches[0]["sum"].GetValue(0));
        Assert.Equal(0.2, (double)sum.Batches[0]["mean"].GetValue(0)!, 12);
        Assert.Throws<OverflowException>(() => money.GroupBy("k").Aggregate(Agg.Sum("l").As("s")).ToTable());
    }

    [Fact]
    public void Many_rows_in_few_groups_need_little_memory_and_too_many_groups_are_an_error()
    {
        var data = Table.From(("k", Enumerable.Range(0, 300_000).ToArray()),
            ("few", Enumerable.Range(0, 300_000).Select(i => $"a long name of group {i % 10}").ToArray()));

        var few = data.GroupBy("few").Aggregate(Agg.Count().As("n"), Agg.Min("few").As("min"), Agg.Last("k").As("last"))
            .ToTable(new() { Pool = new BatchPool(1 << 22) });
        Assert.Equal(10, few.RowCount);
        Assert.Equal(30_000L, few.Batches[0]["n"].GetValue(0));
        Assert.Equal(299_990, few.Batches[0]["last"].GetValue(0));

        var error = Assert.Throws<MemoryBudgetException>(
            () => data.Distinct("k").ToTable(new() { Pool = new BatchPool(1 << 22) }));
        Assert.Contains("stage C", error.Message);
        // The collected values count too.
        Assert.Throws<MemoryBudgetException>(() => data.GroupBy("few").Aggregate(Agg.Collect("k").As("all"))
            .ToTable(new() { Pool = new BatchPool(1 << 21) }));
    }

    public static TheoryData<string> Kinds => ["Count", "Sum", "Mean", "Variance", "Min", "Max", "First", "Last", "Collect"];

    [Theory]
    [MemberData(nameof(Kinds))]
    public void An_aggregation_saved_loaded_and_merged_is_that_of_all_rows(string kind)
    {
        var random = new Random(5);
        var data = Table.From(("v", Enumerable.Range(0, 500).Select(_ => random.Next(6) == 0 ? (double?)null : random.Next(100)).ToArray()));
        Aggregation aggregation = kind switch
        {
            "Count" => Agg.Count("v"), "Sum" => Agg.Sum("v"), "Mean" => Agg.Mean("v"), "Variance" => Agg.Variance("v"),
            "Min" => Agg.Min("v"), "Max" => Agg.Max("v"), "First" => Agg.First("v"), "Last" => Agg.Last("v"), _ => Agg.Collect("v")
        };
        var groups = Enumerable.Range(0, 500).Select(i => i * 7 % 13).ToArray();

        IAggregator Seen(int from, int count)
        {
            var aggregator = aggregation.Make(data.Schema, BatchPool.Shared);
            using var batch = data.Batches[0].Slice(from, count);
            aggregator.Update(batch, groups.AsSpan(from, count));
            return aggregator;
        }

        var saved = new MemoryStream();
        Seen(0, 200).Save(new BinaryWriter(saved));
        saved.Position = 0;
        var loaded = aggregation.Make(data.Schema, BatchPool.Shared);
        loaded.Load(new BinaryReader(saved));
        loaded.Merge(Seen(200, 300));

        var expected = Seen(0, 500).Finish(13)[0];
        var actual = loaded.Finish(13)[0];
        for (int g = 0; g < 13; g++)
            if (expected.Type.Kind == DataKind.Float64 && !expected.IsMissing(g))
                Assert.Equal((double)expected.GetValue(g)!, (double)actual.GetValue(g)!, 6);
            else
                Assert.Equal(expected.GetValue(g), actual.GetValue(g));
    }
}

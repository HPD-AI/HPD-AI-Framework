namespace HPD.ML.Core.Tests.Operations;

using HPD.ML.Abstractions;

public class SampleTests
{
    private static Table Rows(int count = 10_000) => Table.From(
        ("i", Enumerable.Range(0, count).ToArray()),
        ("class", Enumerable.Range(0, count).Select(i => i < 5 ? "rare" : i % 2 == 0 ? "even" : null).ToArray()),
        ("clicked", Enumerable.Range(0, count).Select(i => i % 100 == 0).ToArray()));

    private static List<int> Taken(IDataHandle data, ReadOptions? options = null)
    {
        var taken = new List<int>();
        foreach (var batch in data.Batches(options))
            using (batch)
                for (int r = 0; r < batch.Rows; r++)
                    taken.Add(batch["i"].Column<int>()[r]);
        return taken;
    }

    [Fact]
    public void The_same_seed_takes_the_same_rows_whatever_the_order_and_the_threads()
    {
        var sample = Rows().Sample(0.3, seed: 7);
        var stored = Taken(sample);

        Assert.InRange(stored.Count, 2800, 3200);
        Assert.Equal(stored, Taken(sample, new() { Threads = 1, BatchRows = 17 }));
        Assert.Equal(stored, Taken(sample, new() { Order = Order.Shuffled(1) }).Order());
        Assert.NotEqual(stored, Taken(Rows().Sample(0.3, seed: 8)));
        Assert.Empty(Taken(Rows().Sample(0, seed: 1)));
        Assert.Equal(10_000, Taken(Rows().Sample(1, seed: 1)).Count);
    }

    [Fact]
    public void An_exact_number_of_rows_in_their_order()
    {
        var some = Taken(Rows().SampleRows(1234, seed: 3));

        Assert.Equal(1234, some.Count);
        Assert.Equal(some.Order(), some);
        Assert.Equal(some, Taken(Rows().SampleRows(1234, seed: 3), new() { Threads = 1 }));
        Assert.Equal(10_000, Taken(Rows().SampleRows(20_000, seed: 3)).Count);
        Assert.Empty(Taken(Rows().SampleRows(0, seed: 3)));
    }

    [Fact]
    public void A_number_of_each_class_and_all_of_a_small_one()
    {
        var counts = Rows().SamplePerClass("class", 100, seed: 2).ValueCounts("class").ToTable().Batches[0];

        var found = Enumerable.Range(0, counts.Rows).ToDictionary(
            r => counts["class"].IsMissing(r) ? "" : (string)counts["class"].GetValue(r)!, r => (long)counts["Count"].GetValue(r)!);
        Assert.Equal(3, found.Count);
        Assert.Equal(5, found["rare"]);
        Assert.Equal(100, found["even"]);
        Assert.Equal(100, found[""]);
    }

    [Fact]
    public void Negatives_are_thinned_and_every_positive_stays()
    {
        var taken = Taken(Rows().SampleNegatives("clicked", 0.1, seed: 4));

        Assert.Equal(100, taken.Count(i => i % 100 == 0));
        Assert.InRange(taken.Count - 100, 850, 1150);
        Assert.Equal(taken, Taken(new SelectNode(Rows().SampleNegatives("clicked", 0.1, seed: 4), "i")));
    }
}

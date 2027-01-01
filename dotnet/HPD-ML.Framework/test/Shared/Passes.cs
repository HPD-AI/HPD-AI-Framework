using HPD.ML.Abstractions;
using HPD.ML.Core;

namespace HPD.ML.Tests.Shared;

/// <summary>Passes over data with an "id" column, and what every source must keep to.</summary>
internal static class Passes
{
    /// <summary>The ids of each batch.</summary>
    public static List<long[]> Ids(IBatchHandle data, ReadOptions options)
        => [.. data.Batches(options).Select(Take)];

    public static long[] Take(ColumnBatch batch)
    {
        using (batch)
        {
            var id = batch["id"];
            var ids = new long[batch.Rows];
            for (int i = 0; i < ids.Length; i++)
                ids[i] = id.Type.Kind == DataKind.Int32 ? id.Column<int>()[i] : id.Column<long>()[i];
            return ids;
        }
    }

    public static void Same(List<long[]> expected, List<long[]> actual)
    {
        Assert.Equal(expected.Count, actual.Count);
        for (int i = 0; i < expected.Count; i++)
            Assert.Equal(expected[i], actual[i]);
    }

    /// <summary>Stops after every batch, and goes on from the saved position with a new reader.</summary>
    public static async Task ResumesAsUninterrupted(IBatchHandle data, ReadOptions options)
    {
        var whole = new List<long[]>();
        var positions = new List<ReadPosition>();
        await using (var reader = data.Read(options))
        {
            positions.Add(reader.Position);
            while (await reader.NextAsync() is { } batch)
            {
                Assert.Equal(whole.Count, batch.Sequence);
                whole.Add(Take(batch));
                positions.Add(reader.Position);
            }
        }

        // One batch from each position, and from a few of them all that follows.
        for (int i = 0; i < positions.Count; i++)
        {
            var from = options with { From = ReadPosition.Parse(positions[i].ToString()) };
            await using var reader = data.Read(from);
            if (i % 7 == 0)
            {
                var rest = new List<long[]>();
                while (await reader.NextAsync() is { } batch)
                    rest.Add(Take(batch));
                Same(whole[i..], rest);
            }
            else if (await reader.NextAsync() is { } batch)
                Assert.Equal(whole[i], Take(batch));
            else
                Assert.Equal(whole.Count, i);
        }
    }

    /// <summary>
    /// All parts take the same number of batches, and together give every row once. Without a byte bound that cuts
    /// batches short, they also get the same number of rows.
    /// </summary>
    public static void PartsCover(IBatchHandle data, ReadOptions options, int count, long[] rows)
    {
        foreach (var end in new[] { PartEnd.Drop, PartEnd.Pad })
        {
            var parts = Enumerable.Range(0, count).Select(i => Ids(data, options with { Part = Part.Of(i, count, end) })).ToList();
            Assert.Single(parts.Select(p => p.Count).Distinct());
            if (options.BatchBytes == new ReadOptions().BatchBytes)
                Assert.Single(parts.Select(p => p.Sum(b => b.Length)).Distinct());
            var given = parts.SelectMany(p => p).SelectMany(b => b).ToList();
            if (end == PartEnd.Drop)
            {
                Assert.Equal(given.Count, given.Distinct().Count());
                Assert.InRange(given.Count, rows.Length - count + 1, rows.Length);
                Assert.Subset(rows.ToHashSet(), given.ToHashSet());
            }
            else
            {
                Assert.InRange(given.Count, rows.Length, rows.Length + count - 1);
                Assert.Equal(rows.Order(), given.Distinct().Order());
            }
        }
    }

    public static IEnumerable<Order> Orders =>
        [Order.Stored, Order.Shuffled(3), Order.Shuffled(3, 1, window: 700), Order.FullShuffle(5)];
}

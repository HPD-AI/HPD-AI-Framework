namespace HPD.ML.Core.Tests.Operations;

using HPD.ML.Abstractions;

public class JoinTests
{
    private static readonly ColumnName<long> UserId = "user";
    private static readonly ColumnName<long> Id = "id";

    private static Table Orders() => Table.From(
        ("user", new long?[] { 2, 1, null, 3, 2 }), ("amount", new double[] { 10, 20, 30, 40, 50 }));

    private static Table Users() => Table.From(("user", new long?[] { 1, 2, null, null }), ("city", new[] { "a", "b", "c", "d" }));

    private static object?[] Column(IDataHandle data, string name)
        => [.. data.ToTable().Batches.SelectMany(b => Enumerable.Range(0, b.Rows)
            .Select(r => b[name].IsMissing(r) ? null : b[name].GetValue(r)))];

    [Fact]
    public void Lookup_keeps_the_left_rows_and_their_order_and_places()
    {
        var found = Orders().Lookup(Users(), on: UserId);

        Assert.Equal(5, found.RowCount);
        Assert.Equal(["user", "amount", "city"], found.Schema.Fields.Select(f => f.Name));
        Assert.Equal(["b", "a", null, null, "b"], Column(found, "city"));
        Assert.Equal(Orders().Batches[0].Sources[3], found.ToTable().Batches[0].Sources[3]);
    }

    [Fact]
    public void Lookup_refuses_a_key_that_is_twice_in_the_table()
    {
        var users = Table.From(("user", new long[] { 1, 2, 1 }), ("city", new[] { "a", "b", "c" }));
        var error = Assert.Throws<InvalidOperationException>(() => Orders().Lookup(users, on: UserId).ToTable());
        Assert.Contains("user = 1", error.Message);
    }

    [Fact]
    public void Keys_of_different_names_are_named_in_pairs()
    {
        var users = Table.From(("id", new long[] { 1, 2 }), ("city", new[] { "a", "b" }));

        Assert.Equal(["b", "a", null, null, "b"], Column(Orders().Lookup(users, on: JoinKey.Of(UserId, Id)), "city"));
        Assert.Equal(["b", "a", "b"], Column(Orders().InnerJoin(users, on: (UserId, Id)), "city"));
        var full = Orders().FullJoin(Table.From(("id", new long[] { 7 }), ("city", new[] { "z" })), on: ("user", "id"));
        Assert.Equal([2L, 1L, null, 3L, 2L, 7L], Column(full, "user"));
    }

    [Fact]
    public void Two_columns_of_one_name_and_keys_of_two_types_are_errors_when_the_join_is_made()
    {
        var clash = Table.From(("user", new long[] { 1 }), ("amount", new double[] { 1 }));
        Assert.Contains("'amount'", Assert.Throws<InvalidOperationException>(() => Orders().LeftJoin(clash, on: UserId)).Message);
        var other = Table.From(("user", new int[] { 1 }));
        Assert.Throws<InvalidOperationException>(() => Orders().SemiJoin(other, on: UserId));
        Assert.Throws<InvalidOperationException>(() => Orders().SemiJoin(Users(), on: "nobody"));
    }

    [Fact]
    public void Rows_made_of_one_row_are_told_apart()
    {
        var tags = Table.From(("user", new long[] { 2, 2 }), ("tag", new[] { "x", "y" }));
        var joined = Orders().InnerJoin(tags, on: UserId).ToTable();
        var sources = joined.Batches.SelectMany(b => Enumerable.Range(0, b.Rows).Select(r => b.Sources[r])).ToList();

        Assert.Equal(4, sources.Distinct().Count());
        Assert.Equal(["x", "y", "x", "y"], Column(joined, "tag"));
    }

    [Fact]
    public void Text_matches_categories()
    {
        var categories = new CategoryMap("b", "a");
        var left = Table.From(("k", ColumnData.FromArray(new[] { "a", "b", "b" }, DataType.Categorical(categories))));
        var right = Table.From(("k", new[] { "a", "b" }), ("n", new[] { 1, 2 }));

        Assert.Equal([1, 2, 2], Column(left.Lookup(right, on: "k"), "n"));
        Assert.Equal(["a", "z"], Column(Table.From(("k", new[] { "a", "z" })).AntiJoin(left, on: "k").Concat(
            Table.From(("k", new[] { "a", "z" })).SemiJoin(left, on: "k")), "k").Reverse());
    }

    [Fact]
    public void Every_kind_of_column_can_be_missing_where_the_right_side_is_empty()
    {
        DataType[] types =
        [
            DataType.Bool, DataType.Int64, DataType.Float16, DataType.Date, DataType.Timestamp(TimeUnit.Second),
            DataType.Decimal(10, 2), DataType.Uuid, DataType.Text, DataType.Bytes, DataType.Categorical(new CategoryMap("a")),
            DataType.Vector(DataType.Float32, 3), DataType.Sparse(DataType.Float32, 4), DataType.List(DataType.Text),
            DataType.Struct(new DataField("a", DataType.Int32)), DataType.Map(DataType.Text, DataType.Int32),
            DataType.Large(DataType.Bytes)
        ];
        var right = Table.From([("user", ColumnData.FromArray(Array.Empty<long>())),
            .. types.Select((t, i) => ($"c{i}", None(t)))]);

        var joined = Orders().LeftJoin(right, on: UserId).ToTable();

        Assert.Equal(5, joined.RowCount);
        for (int i = 0; i < types.Length; i++)
            Assert.All(Enumerable.Range(0, 5), r => Assert.True(joined.Batches[0][$"c{i}"].IsMissing(r), types[i].ToString()));
        var full = right.FullJoin(Table.From(("user", new long[] { 9 })), on: UserId).ToTable();
        Assert.Equal(1, full.RowCount);
        Assert.Equal([9L], Column(full, "user"));
    }

    private static ColumnData None(DataType type)
    {
        switch (type.Kind)
        {
            case DataKind.Sparse:
                using (var builder = new SparseBuilder<float>(type.Size))
                    return builder.Finish();
            case DataKind.Struct:
                using (var empty = new ColumnWriter<int>())
                    return ColumnData.Struct([("a", empty.Finish())]);
            case DataKind.Map:
                using (var lists = new ListBuilder())
                using (var values = new ColumnWriter<int>())
                using (var keys = new TextBuilder())
                    return lists.Finish(ColumnData.Struct([("key", keys.Finish()), ("value", values.Finish())]), type);
            default:
                return ColumnData.FromArray(Array.Empty<object?>(), type);
        }
    }

    [Fact]
    public void Joins_can_be_put_together()
    {
        var left = Orders().InnerJoin(Users(), on: UserId);

        var both = left.Concat(left);

        Assert.Equal(6, both.ToTable().RowCount);
        Assert.Equal(["b", "a", "b", "b", "a", "b"], Column(both, "city"));
    }

    [Fact]
    public void The_left_side_may_be_larger_than_the_budget_and_the_right_may_not()
    {
        const int rows = 200_000;
        var pool = new BatchPool(1 << 22);
        var left = Table.From(("user", Enumerable.Range(0, rows).Select(i => (long)(i % 3)).ToArray()),
            ("n", new double[rows]));

        var joined = left.Lookup(Users(), on: UserId);
        long at = 0;
        foreach (var batch in joined.Batches(new() { Pool = pool }))
            using (batch)
                for (int r = 0; r < batch.Rows; r++, at++)
                    Assert.Equal(at % 3 == 0, batch["city"].IsMissing(r));
        Assert.Equal(rows, at);

        var tooBig = Users().SemiJoin(left, on: UserId);
        tooBig.ToTable(new() { Pool = new BatchPool(1 << 22) });     // a semi join keeps the keys only
        var error = Assert.Throws<MemoryBudgetException>(
            () => Users().Join(left, JoinKind.Inner, UserId).ToTable(new() { Pool = new BatchPool(1 << 22) }));
        Assert.Contains("stage C", error.Message);
    }

    [Fact]
    public async Task A_pass_goes_on_from_a_position_and_not_on_another_join()
    {
        var left = Table.From(("user", Enumerable.Range(0, 100).Select(i => (long)(i % 4)).ToArray()));
        var joined = left.InnerJoin(Users(), on: UserId);
        var options = new ReadOptions { BatchRows = 8, Order = Order.Shuffled(3) };
        List<object?> all = [], rest = [];
        ReadPosition position;
        await using (var reader = joined.Read(options))
        {
            using var first = await reader.NextAsync();
            position = reader.Position;
            while (await reader.NextAsync() is { } batch)
                using (batch)
                    for (int r = 0; r < batch.Rows; r++)
                        all.Add(batch.Sources[r]);
        }
        foreach (var batch in left.InnerJoin(Users(), on: UserId).Batches(options with { From = position }))
            using (batch)
                for (int r = 0; r < batch.Rows; r++)
                    rest.Add(batch.Sources[r]);
        Assert.Equal(all, rest);

        await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            await using var other = left.LeftJoin(Users(), on: UserId).Read(options with { From = position });
            await other.NextAsync();
        });
    }
}

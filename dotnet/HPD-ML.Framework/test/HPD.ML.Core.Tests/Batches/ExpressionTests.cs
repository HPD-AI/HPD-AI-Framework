using HPD.ML.Abstractions;
using static HPD.ML.Core.Tests.Batches.Make;

namespace HPD.ML.Core.Tests.Batches;

public class ExpressionTests
{
    // What [Columns] will generate.
    private static class House
    {
        public static readonly ColumnName<float> Price = new("price");
        public static readonly ColumnName<float> Size = new("size");
        public static readonly ColumnName<int> Rooms = new("rooms");
        public static readonly ColumnName<string> City = new("city");
        public static readonly ColumnName<Category> Kind = new("kind");
        public static readonly ColumnName<DateTime> Sold = new("sold");
        public static readonly ColumnName<float[]> Embedding = new("embedding");
        public static readonly ColumnName<Sparse<float>> Words = new("words");
        public static readonly ColumnName<byte[]> Photo = new("photo");
    }

    private static ColumnBatch Houses(BatchPool pool) => Batch(
        ("price", Numbers<float>(pool, 10, null, float.NaN, 3)),
        ("size", Numbers<float>(pool, 2, 2, 2, null)),
        ("rooms", Numbers<int>(pool, 2, 3, null, 0)),
        ("city", Text(pool, "Boston", "Paris", null, "Boston")),
        ("kind", ColumnData.Categorical(Numbers<int>(pool, 0, 1, 0, null), new CategoryMap("flat", "house"))),
        ("sold", ColumnData.From<long>([0, 86_400, 172_800, 0], DataType.Timestamp(TimeUnit.Second), pool)));

    private static int[] Kept(ColumnBatch batch, Expr<bool> condition, BatchPool pool)
    {
        using var kept = batch.Where(condition, pool);
        return [.. Enumerable.Range(0, kept.Rows).Select(i => (int)kept.Sources[i].Row)];
    }

    [Fact]
    public void The_table_of_missing_values_and_nan()
    {
        using var pool = Pool();
        // Rows: 7, nothing, NaN, 5.
        using var batch = Batch(("x", Numbers<double>(pool, 7, null, double.NaN, 5)));
        ColumnName<double> x = "x";

        Assert.Equal([0], Kept(batch, x > 5, pool));
        Assert.Equal([3], Kept(batch, x.Is(5), pool));
        Assert.Equal([0, 2], Kept(batch, x.IsNot(5), pool));
        Assert.Equal([2, 3], Kept(batch, !(x > 5), pool));
        Assert.Equal([1], Kept(batch, x.IsMissing, pool));
        Assert.Equal([], Kept(batch, x.Is(double.NaN), pool));
    }

    [Fact]
    public void The_table_holds_for_every_kind_of_value()
    {
        using var pool = Pool();
        using var batch = Houses(pool);
        Assert.Equal([1], Kept(batch, House.City.IsNot("Boston"), pool));
        Assert.Equal([0, 3], Kept(batch, House.City.Is("Boston"), pool));
        Assert.Equal([2], Kept(batch, House.City.IsMissing, pool));
        Assert.Equal([0, 2], Kept(batch, House.Kind.Is("flat"), pool));
        Assert.Equal([1], Kept(batch, House.Kind.IsNot("flat"), pool));
        Assert.Equal([], Kept(batch, House.Kind.Is("castle"), pool));
        Assert.Equal([0, 1, 2], Kept(batch, House.Kind.IsNot("castle"), pool));
        Assert.Equal([1, 2], Kept(batch, House.Sold > new DateTime(1970, 1, 1), pool));
        Assert.Equal([1], Kept(batch, House.Sold.Is(new DateTime(1970, 1, 2)), pool));
        Assert.Equal([0, 1], Kept(batch, House.Rooms >= 2, pool));
        Assert.Equal([0, 1], Kept(batch, 2 <= House.Rooms, pool));
    }

    [Fact]
    public void Arithmetic_carries_missing_values_and_keeps_zero_under_them()
    {
        using var pool = Pool();
        using var batch = Houses(pool);
        using var ratio = (House.Price / House.Size).Evaluate(batch, pool);
        Assert.Equal(DataType.Float32, ratio.Type);
        Assert.Equal([true, false, true, false], Present(ratio.Validity));
        Assert.Equal(5, ratio.Column<float>()[0]);
        Assert.Equal(0, ratio.Column<float>()[1]);
        Assert.True(float.IsNaN(ratio.Column<float>()[2]));

        Assert.Equal([0], Kept(batch, House.Price / House.Size < 2_000, pool));
        using var other = (100f - House.Price * 2 + 1f).Evaluate(batch, pool);
        Assert.Equal([81f, 0f], other.Column<float>().Values[..2].ToArray());
        using var negated = (-House.Size).Evaluate(batch, pool);
        Assert.Equal(-2, negated.Column<float>()[0]);
        using var reversed = (12f / House.Size).Evaluate(batch, pool);
        Assert.Equal([6f, 6f, 6f, 0f], reversed.Column<float>().Values.ToArray());
        using var constant = new Literal<int>(4).Evaluate(batch, pool);
        Assert.Equal([4, 4, 4, 4], constant.Column<int>().Values.ToArray());
    }

    [Fact]
    public void And_and_or_are_settled_by_one_side_where_they_can_be()
    {
        using var pool = Pool();
        using var batch = Batch(
            ("a", Numbers<int>(pool, 1, 1, 1, 0, 0, 0, null, null, null)),
            ("b", Numbers<int>(pool, 1, 0, null, 1, 0, null, 1, 0, null)));
        ColumnName<int> a = "a", b = "b";

        Assert.Equal([0], Kept(batch, a.Is(1) & b.Is(1), pool));
        Assert.Equal([0, 1, 2, 3, 6], Kept(batch, a.Is(1) | b.Is(1), pool));
        // not (a and b) is known where either side is false.
        Assert.Equal([1, 3, 4, 5, 7], Kept(batch, !(a.Is(1) & b.Is(1)), pool));
        Assert.Equal([4], Kept(batch, !(a.Is(1) | b.Is(1)), pool));
    }

    [Fact]
    public void Whole_numbers_divided_by_zero_are_an_error_that_names_the_row()
    {
        using var pool = Pool();
        using var batch = Houses(pool);
        var error = Assert.Throws<DivideByZeroException>(() => (House.Rooms / House.Rooms).Evaluate(batch, pool));
        Assert.Contains("Row 3", error.Message);
        // The zero under a missing value divides nothing.
        using var rooms = batch.Slice(0, 3);
        using var ones = (House.Rooms / House.Rooms).Evaluate(rooms, pool);
        Assert.Equal([1, 1, 0], ones.Column<int>().Values.ToArray());
    }

    [Fact]
    public void Conversion_is_explicit_and_refuses_what_does_not_fit()
    {
        using var pool = Pool();
        using var batch = Houses(pool);
        Assert.Equal([0, 1], Kept(batch, House.Rooms.As<float>() * 2f > 3f, pool));
        var error = Assert.Throws<OverflowException>(() => House.Price.As<int>().Evaluate(batch, pool));
        Assert.Contains("Row 2", error.Message);
    }

    [Fact]
    public void Expressions_are_checked_against_the_schema_and_can_be_looked_at()
    {
        using var pool = Pool();
        using var batch = Houses(pool);
        var condition = House.Price / House.Size < 2_000 & House.City.Is("Boston");
        Assert.Equal(["price", "size", "city"], condition.ColumnNames);
        Assert.Equal(ExprOp.And, condition.Op);
        Assert.Equal(ExprOp.Less, condition.Operands[0].Op);
        Assert.Equal(2000f, Assert.IsType<Literal<float>>(condition.Operands[0].Operands[1]).Value);
        Assert.Equal(DataType.Bool, condition.Bind(batch.Schema));

        Assert.Throws<KeyNotFoundException>(() => (new ColumnName<float>("prize") > 1f).Bind(batch.Schema));
        var wrong = Assert.Throws<InvalidOperationException>(() => (new ColumnName<double>("price") > 1.0).Bind(batch.Schema));
        Assert.Contains("'price' holds Float32", wrong.Message);
        Assert.Equal(0, KeptNothing());

        int KeptNothing()
        {
            long used = pool.Used;
            Assert.Throws<KeyNotFoundException>(() => batch.Where(House.Price > 1f & new ColumnName<float>("no") > 1f, pool));
            return (int)(pool.Used - used);
        }
    }

    [Fact]
    public void Typed_names_give_the_views_of_what_they_hold()
    {
        using var pool = Pool();
        using var sparse = new SparseBuilder<float>(4, pool);
        sparse.Append([2], [1f]);
        using var vectors = new ColumnWriter<float>(DataType.Vector(DataType.Float32, 2), pool: pool);
        vectors.Append([1, 2]);
        using var bytes = new TextBuilder(DataType.Bytes, pool: pool);
        bytes.Append([1, 2, 3]);
        using var batch = Batch(("embedding", vectors.Finish()), ("words", sparse.Finish()), ("photo", bytes.Finish()),
            ("price", Numbers<float>(pool, 1)), ("city", Text(pool, "Boston")));

        Column<float> embedding = batch.Column(House.Embedding);
        SparseColumn<float> words = batch.Column(House.Words);
        TextColumn photo = batch.Column(House.Photo);
        Column<float> price = batch.Column(House.Price);
        TextColumn city = batch.Column(House.City);
        Assert.Equal(2, embedding.Width);
        Assert.Equal(4, words.Size);
        Assert.Equal(3, photo[0].Length);
        Assert.Equal(1, price[0]);
        Assert.Equal("Boston", city.GetString(0));
        Assert.Equal([0], Kept(batch, !House.Embedding.IsMissing & !House.Words.IsMissing, pool));
    }

    [Fact]
    public void Evaluation_returns_all_memory()
    {
        using var pool = Pool();
        var batch = Houses(pool);
        long used = pool.Used;
        using (batch.Where((House.Price / House.Size < 2_000 | !House.City.Is("Boston")) & House.Rooms.As<float>() > 0f, pool)) { }
        Assert.Equal(used, pool.Used);
        batch.Dispose();
        Assert.Equal(0, pool.Used);
    }
}

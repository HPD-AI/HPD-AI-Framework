using HPD.ML.Abstractions;
using static HPD.ML.Core.Tests.Batches.Make;

namespace HPD.ML.Core.Tests.Batches;

public class KeyTests
{
    [Fact]
    public void Nan_equals_nan_minus_zero_equals_zero_and_missing_matches_only_when_told()
    {
        using var pool = Pool();
        double otherNan = BitConverter.Int64BitsToDouble(0x7FF0000000000001);
        using var column = Numbers<double>(pool, double.NaN, otherNan, 0.0, -0.0, null, null, 1);

        Assert.True(Keys.Equal(column, 0, column, 1));
        Assert.Equal(Keys.Hash(column, 0), Keys.Hash(column, 1));
        Assert.True(Keys.Equal(column, 2, column, 3));
        Assert.Equal(Keys.Hash(column, 2), Keys.Hash(column, 3));
        Assert.False(Keys.Equal(column, 4, column, 5));
        Assert.True(Keys.Equal(column, 4, column, 5, missingMatches: true));
        Assert.False(Keys.Equal(column, 4, column, 2, missingMatches: true));
        Assert.False(Keys.Equal(column, 0, column, 6));
        Assert.Equal(Keys.Hash(column, 4), Keys.Hash(column, 5));
    }

    [Fact]
    public void Text_in_any_form_is_the_same_key()
    {
        using var pool = Pool();
        using var plain = Text(pool, "a category with a long name");
        using var dictionary = ColumnData.Dictionary(Numbers<int>(pool, 0), Text(pool, "a category with a long name"));
        using var categorical = ColumnData.Categorical(Numbers<int>(pool, 1), new CategoryMap("x", "a category with a long name"));
        foreach (var other in new[] { dictionary, categorical })
        {
            Assert.True(Keys.Equal(plain, 0, other, 0));
            Assert.Equal(Keys.Hash(plain, 0), Keys.Hash(other, 0));
        }
        using var number = Numbers<int>(pool, 1);
        Assert.Throws<ArgumentException>(() => Keys.Equal(plain, 0, number, 0));
    }

    [Fact]
    public void Vectors_lists_and_structs_are_keys_by_their_values()
    {
        using var pool = Pool();
        using var writer = new ColumnWriter<float>(DataType.Vector(DataType.Float32, 2), pool: pool);
        writer.Append([float.NaN, 0f]);
        writer.Append([float.NaN, -0f]);
        writer.Append(1);
        writer.AppendMissing();
        using var vectors = writer.Finish();
        Assert.True(Keys.Equal(vectors, 0, vectors, 1));
        Assert.Equal(Keys.Hash(vectors, 0), Keys.Hash(vectors, 1));
        Assert.False(Keys.Equal(vectors, 2, vectors, 2));
        Assert.True(Keys.Equal(vectors, 2, vectors, 2, missingMatches: true));

        using var lists = Lists(pool, [1, 2], [1, 2], [2, 1], [1], []);
        Assert.True(Keys.Equal(lists, 0, lists, 1));
        Assert.Equal(Keys.Hash(lists, 0), Keys.Hash(lists, 1));
        Assert.False(Keys.Equal(lists, 0, lists, 2));
        Assert.NotEqual(Keys.Hash(lists, 0), Keys.Hash(lists, 2));
        Assert.False(Keys.Equal(lists, 0, lists, 3));

        using var structs = ColumnData.Struct([("a", Numbers<int>(pool, 1, 1, 1)), ("b", Text(pool, "x", "x", "y"))], pool: pool);
        Assert.True(Keys.Equal(structs, 0, structs, 1));
        Assert.False(Keys.Equal(structs, 0, structs, 2));
    }

    [Fact]
    public void Hashes_of_several_columns_combine_in_order_and_are_the_same_in_every_process()
    {
        using var pool = Pool();
        using var a = Numbers<int>(pool, 1, 2);
        using var b = Numbers<int>(pool, 2, 1);
        var first = new ulong[2];
        Keys.AddHashes(a, first);
        Keys.AddHashes(b, first);
        Assert.NotEqual(first[0], first[1]);
        using var text = Text(pool, "abc");
        Assert.Equal(3018304574923447344UL, Keys.Hash(text, 0));
    }

    [Fact]
    public void Sorting_puts_nan_after_the_numbers_and_missing_last()
    {
        using var pool = Pool();
        using var column = Numbers<float>(pool, null, float.NaN, float.PositiveInfinity, -1, 0f, float.NegativeInfinity);
        var order = Enumerable.Range(0, 6).ToList();
        order.Sort((x, y) => Keys.Compare(column, x, column, y));
        Assert.Equal([5, 3, 4, 2, 1, 0], order);
        using var negative = Numbers<int>(pool, -1, 1);
        Assert.True(Keys.Compare(negative, 0, negative, 1) < 0);
    }
}

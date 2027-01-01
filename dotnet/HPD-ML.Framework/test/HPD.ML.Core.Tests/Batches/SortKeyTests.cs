using HPD.ML.Abstractions;

namespace HPD.ML.Core.Tests.Batches;

public class SortKeyTests
{
    private static readonly BatchPool Pool = BatchPool.Shared;

    public static TheoryData<string> Kinds => new()
    {
        "bool", "sbyte", "short", "int", "long", "byte", "ushort", "uint", "ulong", "half", "float", "double",
        "decimal", "date", "timestamp", "uuid", "text", "bytes", "category"
    };

    private static ColumnData Column(string kind) => kind switch
    {
        "bool" => Make.Numbers<bool>(Pool, true, false, null, true),
        "sbyte" => Make.Numbers<sbyte>(Pool, 0, -1, 1, null, sbyte.MinValue, sbyte.MaxValue, -1),
        "short" => Make.Numbers<short>(Pool, 0, -1, 256, null, short.MinValue, short.MaxValue),
        "int" => Make.Numbers<int>(Pool, 0, -1, 65536, null, int.MinValue, int.MaxValue, -65536),
        "long" => Make.Numbers<long>(Pool, 0, -1, 1L << 40, null, long.MinValue, long.MaxValue),
        "byte" => Make.Numbers<byte>(Pool, 0, 1, 200, null, byte.MaxValue),
        "ushort" => Make.Numbers<ushort>(Pool, 0, 1, 256, null, ushort.MaxValue),
        "uint" => Make.Numbers<uint>(Pool, 0, 1, 65536, null, uint.MaxValue),
        "ulong" => Make.Numbers<ulong>(Pool, 0, 1, 1UL << 63, null, ulong.MaxValue),
        "half" => Make.Numbers<Half>(Pool, (Half)0, -(Half)0, (Half)(-2), (Half)2, Half.NaN, null, Half.NegativeInfinity, Half.PositiveInfinity),
        "float" => Make.Numbers<float>(Pool, 0, -0f, -2, -1, 1e-40f, -1e-40f, float.NaN, null, float.NegativeInfinity, float.PositiveInfinity),
        "double" => Make.Numbers<double>(Pool, 0, -0d, -2, -1, 3.5, double.NaN, null, double.NegativeInfinity, double.MaxValue),
        "decimal" => ColumnData.FromArray(new object?[] { 0m, -1.5m, 1.5m, null, 1000000m, -1000000m }, DataType.Decimal(20, 3)),
        "date" => ColumnData.FromArray(new object?[] { new DateOnly(1969, 1, 1), new DateOnly(2000, 1, 1), null, new DateOnly(1970, 1, 1) }),
        "timestamp" => ColumnData.FromArray(new object?[] { new DateTime(1960, 5, 1), new DateTime(2000, 1, 1), null }),
        "uuid" => ColumnData.FromArray(new object?[] { Guid.Empty, new Guid("ffffffff-0000-0000-0000-000000000000"), null, new Guid("00000001-0000-0000-0000-000000000000") }),
        "text" => Make.Text(Pool, "", "a", "a\0", "a\0b", "ab", "b", null, "é", "a text too long to be held inline", "a\u0001"),
        "bytes" => ColumnData.FromArray(new object?[] { Array.Empty<byte>(), new byte[] { 0 }, new byte[] { 0, 0 }, new byte[] { 255 }, null, new byte[] { 0, 255 } }),
        _ => ColumnData.Categorical(Make.Numbers<int>(Pool, 0, 1, 2, null, 0), new CategoryMap("pear", "apple", "fig"))
    };

    /// <summary>The bytes are in the order that comparing the values gives, in both directions, with NaN and missing last.</summary>
    [Theory]
    [MemberData(nameof(Kinds))]
    public void KeysAreOrderedAsTheValues_InBothDirections(string kind)
    {
        using var column = Column(kind);
        foreach (bool descending in new[] { false, true })
        {
            using var keys = Keys.SortKeys([(column, descending)]);
            for (int left = 0; left < column.Length; left++)
                for (int right = 0; right < column.Length; right++)
                    Assert.True(Expected(column, left, right, descending) == Order(keys, left, right),
                        $"{kind}, rows {left} and {right}, descending: {descending}");
        }
    }

    [Fact]
    public void AFurtherColumnDecidesOnlyBetweenEqualOnes()
    {
        using var text = Make.Text(Pool, "a", "a", "a\0", "ab", null, null, "a", "b");
        using var number = Make.Numbers<double>(Pool, 2, 1, 0, 0, 5, double.NaN, null, -3);
        foreach (var (first, second) in new[] { (false, false), (false, true), (true, false), (true, true) })
        {
            using var keys = Keys.SortKeys([(text, first), (number, second)]);
            for (int left = 0; left < text.Length; left++)
                for (int right = 0; right < text.Length; right++)
                {
                    int expected = Expected(text, left, right, first);
                    if (expected == 0)
                        expected = Expected(number, left, right, second);
                    Assert.Equal(expected, Order(keys, left, right));
                }
        }
    }

    [Fact]
    public void AColumnWithoutAnOrderIsRefused()
    {
        using var lists = Make.Lists(Pool, [1], [2]);
        Assert.Throws<NotSupportedException>(() => Keys.SortKeys([(lists, false)]));
    }

    private static int Order(ColumnData keys, int left, int right)
        => Math.Sign(keys.Text()[left].SequenceCompareTo(keys.Text()[right]));

    private static int Expected(ColumnData column, int left, int right, bool descending)
    {
        // 0 for a value, 1 for NaN, 2 for missing: this part of the order is the same both ways.
        int Class(int row) => column.IsMissing(row) ? 2
            : column.GetValue(row) is float f && float.IsNaN(f) || column.GetValue(row) is double d && double.IsNaN(d)
                || column.GetValue(row) is Half h && Half.IsNaN(h) ? 1 : 0;
        if (Class(left) != 0 || Class(right) != 0)
            return Class(left).CompareTo(Class(right));
        int order = Math.Sign(Keys.Compare(column, left, column, right));
        return descending ? -order : order;
    }

    /// <summary>The hashes of a column at once are those of its rows one by one. The values are of version 1.</summary>
    [Theory]
    [MemberData(nameof(Kinds))]
    public void HashingAColumnAtOnceGivesTheHashOfEachRow(string kind)
    {
        using var column = Column(kind);
        using var slice = column.Slice(1, column.Length - 1);
        var hashes = new ulong[slice.Length];
        var twice = new ulong[slice.Length];
        Keys.Hashes([slice], hashes);
        Keys.Hashes([slice, slice], twice);

        var one = new ulong[1];
        for (int row = 0; row < slice.Length; row++)
        {
            // From zero, one column's combined hash depends on the row's own hash alone.
            using var alone = slice.Slice(row, 1);
            Keys.AddHashes(alone, one);
            Assert.Equal(Combined(0, Keys.Hash(slice, row)), hashes[row]);
            Assert.Equal(Combined(Combined(0, Keys.Hash(slice, row)), Keys.Hash(slice, row)), twice[row]);
            one[0] = 0;
        }
    }

    // Version 1 combines as SplitMix64 of 31 times the hash so far plus the next one.
    private static ulong Combined(ulong hash, ulong next)
    {
        ulong x = hash * 31 + next + 0x9E3779B97F4A7C15;
        x = (x ^ (x >> 30)) * 0xBF58476D1CE4E5B9;
        x = (x ^ (x >> 27)) * 0x94D049BB133111EB;
        return x ^ (x >> 31);
    }

    [Fact]
    public void TheHashHasAVersion() => Assert.Equal(1, Keys.HashVersion);
}

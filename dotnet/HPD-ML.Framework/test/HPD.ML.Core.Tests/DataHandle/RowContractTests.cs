using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.Tests.Shared;

namespace HPD.ML.Core.Tests;

public sealed class TableRowContractTests : RowContractTests
{
    internal static Table Handle(string column, object? value, DataType type)
        => Table.From((column, ColumnData.FromArray(new[] { value }, type)));

    protected override IDataHandle RowWith(object? value, DataType type) => Handle(Column, value, type);

    [Fact]
    public void NaN_IsANumber_AndNotMissing()
    {
        var data = RowWith(float.NaN, DataType.Float32);

        Assert.True(float.IsNaN(Assert.Single(data.ReadSingles(Column))));
        Assert.Empty(data.Where(new ColumnName<float>(Column).IsMissing).ReadValues(Column));
    }

    [Fact]
    public void AVector_IsReadByItsExactElementType()
    {
        using var table = Table.From(("V", new[] { new[] { -1 } }));

        Assert.Equal(-1, table.Batches[0].Column<int>("V").Row(0)[0]);
        Assert.Throws<InvalidOperationException>(() => { _ = table.Batches[0].Column<uint>("V").Length; });
    }

    [Fact]
    public void RowsOverMemory_DoNotAllocatePerRow()
    {
        using var table = Table.From(
            ("F", Enumerable.Repeat(1.5f, 4096).ToArray()), ("X", Enumerable.Repeat(new[] { 1f }, 4096).ToArray()));
        ColumnName<float> f = "F";
        ColumnName<float[]> x = "X";
        float sum = 0;
        void ReadAll()
        {
            foreach (var row in table.Rows(f, x))
                sum += row.Get(f) + row.Get(x)[0];
        }

        // Until the code is compiled for good, which allocates.
        for (int i = 0; i < 100; i++)
            ReadAll();
        long before = GC.GetAllocatedBytesForCurrentThread();
        ReadAll();

        // One object for each row would be 100 KB.
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 20_000);
    }
}

public sealed class RenamedRowContractTests : RowContractTests
{
    protected override IDataHandle RowWith(object? value, DataType type)
        => new ColumnRenameTransform("Old", Column).Apply(TableRowContractTests.Handle("Old", value, type));

    [Fact]
    public void OldName_IsAMissingColumn()
        => Assert.Throws<KeyNotFoundException>(() => RowWith(42, DataType.Int32).ReadValues("Old"));

    [Fact]
    public void SwappedNames_ReadEachOther()
    {
        var swap = new ColumnRenameTransform(new Dictionary<string, string> { ["A"] = "B", ["B"] = "A" });
        var data = swap.Apply(Table.From(("A", new[] { 1 }), ("B", new[] { 2 })));

        Assert.Equal([2], data.Values<int>("A"));
        Assert.Equal([1], data.Values<int>("B"));
    }
}

public sealed class CopiedRowContractTests : RowContractTests
{
    protected override IDataHandle RowWith(object? value, DataType type)
        => new ColumnCopyTransform("Source", Column).Apply(TableRowContractTests.Handle("Source", value, type));
}

public sealed class ViewRowContractTests : RowContractTests
{
    protected override IDataHandle RowWith(object? value, DataType type)
    {
        using var table = TableRowContractTests.Handle(Column, value, type);
        return new TableView(table, [0]);
    }
}

/// <summary>What a column takes of .NET values that are not of its type.</summary>
public class ValueConversionTests
{
    public static TheoryData<object, DataKind, object> Converts => new()
    {
        { 0.1, DataKind.Float32, 0.1f }, { 1.5f, DataKind.Float64, 1.5 }, { 1.25m, DataKind.Float32, 1.25f },
        { -3, DataKind.Float64, -3.0 }, { -3, DataKind.Int64, -3L }, { 7L, DataKind.Int32, 7 }, { 7u, DataKind.Int32, 7 },
        { 7, DataKind.UInt32, 7u }, { 7, DataKind.UInt8, (byte)7 }, { 7f, DataKind.Int32, 7 }, { -7.0, DataKind.Int64, -7L },
        { 7m, DataKind.Int32, 7 }, { 16777217, DataKind.Float32, 16777216f }, { 9007199791611905L, DataKind.Float32, 9007200328482816f },
        { ulong.MaxValue, DataKind.Float64, 18446744073709551616.0 }, { 9223372036854774784.0, DataKind.Int64, 9223372036854774784L },
        { true, DataKind.Float32, 1f }, { false, DataKind.Float64, 0.0 }, { true, DataKind.Int32, 1 },
        { double.NaN, DataKind.Float32, float.NaN }, { double.PositiveInfinity, DataKind.Float32, float.PositiveInfinity },
    };

    public static TheoryData<object, DataKind> Refuses => new()
    {
        { 2.5, DataKind.Int32 }, { 2.5f, DataKind.Int32 }, { 2.5m, DataKind.Int64 }, { 3e9, DataKind.Int32 },
        { 3000000000L, DataKind.Int32 }, { -1, DataKind.UInt32 }, { -1, DataKind.UInt64 }, { 256, DataKind.UInt8 },
        { 9223372036854775808.0, DataKind.Int64 }, { 18446744073709551616.0, DataKind.UInt64 }, { 1e300, DataKind.Float32 },
        { double.NaN, DataKind.Int32 }, { float.PositiveInfinity, DataKind.Int64 },
        { 1, DataKind.Bool }, { 1f, DataKind.Bool }, { "1.5", DataKind.Float32 }, { "abc", DataKind.Int32 },
        { "true", DataKind.Bool }, { 42, DataKind.Text }, { 1.5, DataKind.Text }, { true, DataKind.Text },
        { new[] { 1f }, DataKind.Float32 }, { new DateTime(2026, 1, 2), DataKind.Int64 },
    };

    private static DataType Type(DataKind kind) => kind switch
    {
        DataKind.Bool => DataType.Bool,
        DataKind.Int32 => DataType.Int32,
        DataKind.Int64 => DataType.Int64,
        DataKind.UInt8 => DataType.UInt8,
        DataKind.UInt32 => DataType.UInt32,
        DataKind.UInt64 => DataType.UInt64,
        DataKind.Float32 => DataType.Float32,
        DataKind.Float64 => DataType.Float64,
        _ => DataType.Text
    };

    [Theory]
    [MemberData(nameof(Converts))]
    public void ANumber_IsConvertedWhereNothingButPrecisionIsLost(object value, DataKind kind, object expected)
    {
        using var column = ColumnData.FromArray(new[] { value }, Type(kind));

        Assert.Equal(expected, column.GetValue(0));
        Assert.Equal(expected.GetType(), column.GetValue(0)!.GetType());
    }

    [Theory]
    [MemberData(nameof(Refuses))]
    public void WhatDoesNotFit_IsRefused(object value, DataKind kind)
        => Assert.Throws<ArgumentException>(() => ColumnData.FromArray(new[] { value }, Type(kind)));

    [Fact]
    public void Arrays_MakeVectorsOrLists_AndNullsAreMissing()
    {
        using var vectors = ColumnData.FromArray(new float[]?[] { [1, 2], null, [3, 4] });
        using var lists = ColumnData.FromArray(new int[][] { [1], [2, 3] });
        using var gaps = ColumnData.FromArray(new int?[] { 1, null });
        using var boxed = ColumnData.FromArray(new object?[] { 1, 2L, null, 0.5 });

        Assert.Equal(DataType.Vector(DataType.Float32, 2), vectors.Type);
        Assert.Null(vectors.GetValue(1));
        Assert.Equal(new[] { 3f, 4f }, vectors.GetValue(2));
        Assert.Equal(DataType.List(DataType.Int32), lists.Type);
        Assert.Equal(new[] { 2, 3 }, lists.GetValue(1));
        Assert.Equal((DataType.Int32, true), (gaps.Type, gaps.IsMissing(1)));
        Assert.Equal((DataType.Float64, true), (boxed.Type, boxed.IsMissing(2)));
        Assert.Throws<ArgumentException>(() => ColumnData.FromArray(new object[] { 1, "a" }));
    }
}

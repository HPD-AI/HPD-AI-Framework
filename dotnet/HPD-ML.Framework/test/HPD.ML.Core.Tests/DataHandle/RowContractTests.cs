using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.Tests.Shared;

namespace HPD.ML.Core.Tests;

public sealed class InMemoryRowContractTests : BoxedRowContractTests
{
    internal static IDataHandle Handle(string column, object? value, Type type)
    {
        var array = Array.CreateInstance(type, 1);
        array.SetValue(value, 0);
        return InMemoryDataHandle.FromColumns((column, array));
    }

    internal static IRow First(IDataHandle data)
    {
        using var cursor = data.GetCursor(data.Schema.Columns.Select(c => c.Name));
        Assert.True(cursor.MoveNext());
        return cursor.Current;
    }

    protected override IRow RowWith(object? value, Type columnType)
        => First(Handle(ReadCase.Column, value, columnType));

    [Fact]
    public void ColumnBatch_NeedsTheExactElementType()
    {
        var data = InMemoryDataHandle.FromColumns(("V", new[] { -1 }));

        Assert.True(data.TryGetColumnBatch<int>("V", 0, 1, out _));
        Assert.False(data.TryGetColumnBatch<uint>("V", 0, 1, out _));
    }

    [Fact]
    public void ExactScalarReads_DoNotAllocate()
    {
        var row = First(InMemoryDataHandle.FromColumns(
            ("F", new[] { 1.5f }), ("I", new[] { 7 }), ("X", new[] { new[] { 1f } })));

        float sum = 0;
        void ReadAll(int times)
        {
            for (int i = 0; i < times; i++)
            {
                row.TryGetValue<float>("F", out var f);
                row.TryGetValue<int>("I", out var n);
                row.TryGetValue<float[]>("X", out var x);
                sum += f + n + x![0];
            }
        }

        ReadAll(100);
        long before = GC.GetAllocatedBytesForCurrentThread();
        ReadAll(1000);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(allocated < 1000, $"3000 exact reads allocated {allocated} bytes.");
    }
}

public sealed class DictionaryRowContractTests : BoxedRowContractTests
{
    protected override IRow RowWith(object? value, Type columnType)
        => new DictionaryRow(
            new SchemaBuilder().AddColumn(ReadCase.Column, new FieldType(columnType)).Build(),
            new Dictionary<string, object> { [ReadCase.Column] = value! });
}

public sealed class RenamedRowContractTests : BoxedRowContractTests
{
    protected override IRow RowWith(object? value, Type columnType)
        => InMemoryRowContractTests.First(new ColumnRenameTransform("Old", ReadCase.Column)
            .Apply(InMemoryRowContractTests.Handle("Old", value, columnType)));

    [Fact]
    public void OldName_IsAMissingColumn()
    {
        var row = RowWith(42, typeof(int));

        Assert.Throws<KeyNotFoundException>(() => row.GetValue<int>("Old"));
        Assert.False(row.TryGetValue<int>("Old", out _));
    }

    [Fact]
    public void SwappedNames_ReadEachOther()
    {
        var swap = new ColumnRenameTransform(new Dictionary<string, string> { ["A"] = "B", ["B"] = "A" });
        var row = InMemoryRowContractTests.First(swap.Apply(
            InMemoryDataHandle.FromColumns(("A", new[] { 1 }), ("B", new[] { 2 }))));

        Assert.Equal(2, row.GetValue<int>("A"));
        Assert.Equal(1, row.GetValue<int>("B"));
    }
}

public sealed class CopiedRowContractTests : BoxedRowContractTests
{
    protected override IRow RowWith(object? value, Type columnType)
        => InMemoryRowContractTests.First(new ColumnCopyTransform("Source", ReadCase.Column)
            .Apply(InMemoryRowContractTests.Handle("Source", value, columnType)));
}

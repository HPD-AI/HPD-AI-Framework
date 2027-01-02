namespace HPD.ML.Core;

using HPD.ML.Abstractions;

internal static class EmptyColumns
{
    /// <summary>A column of no rows of any type, to gather missing values from.</summary>
    public static ColumnData Of(DataType type, BatchPool pool)
    {
        if (type.Kind is DataKind.List or DataKind.Map)
        {
            using var lists = new ListBuilder(pool);
            return lists.Finish(Of(type.Element!, pool), type);
        }
        if (type.Kind == DataKind.Struct)
            return ColumnData.Made(type, 0, null, children: [.. type.Fields.Select(f => Of(f.Type, pool))]);
        if (type.Kind != DataKind.Sparse)
            return ColumnData.FromArray(Array.Empty<object?>(), type, pool);
        return type.Element!.Kind switch
        {
            DataKind.Bool => Sparse<bool>(), DataKind.Int8 => Sparse<sbyte>(), DataKind.Int16 => Sparse<short>(),
            DataKind.Int32 => Sparse<int>(), DataKind.Int64 => Sparse<long>(), DataKind.UInt8 => Sparse<byte>(),
            DataKind.UInt16 => Sparse<ushort>(), DataKind.UInt32 => Sparse<uint>(), DataKind.UInt64 => Sparse<ulong>(),
            DataKind.Float16 => Sparse<Half>(), DataKind.Float32 => Sparse<float>(), _ => Sparse<double>()
        };

        ColumnData Sparse<T>() where T : unmanaged
        {
            using var builder = new SparseBuilder<T>(type.Size, pool);
            return builder.Finish();
        }
    }
}

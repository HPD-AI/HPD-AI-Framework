using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace HPD.ML.Abstractions;

/// <summary>
/// Columns as bytes and back, to keep them on disk while the process runs. Only the same process can read them: what a
/// column's type says, such as its categories, is not written, and a large value stays in memory as the reference it is.
/// Numbers are written in the machine's byte order. Several threads may read while one writes.
/// </summary>
internal sealed class BatchSerializer
{
    private const int PositionBytes = 16;

    private readonly Lock _gate = new();
    private readonly List<LargeValue> _large = [];

    public static void Write(RowPositions positions, BinaryWriter to)
    {
        // All rows at once: a spill writes positions for every row it writes.
        var bytes = new byte[checked(positions.Count * PositionBytes)];
        for (int row = 0; row < positions.Count; row++)
        {
            var (source, at, output) = positions[row];
            var one = bytes.AsSpan(row * PositionBytes, PositionBytes);
            BinaryPrimitives.WriteInt32LittleEndian(one, source);
            BinaryPrimitives.WriteInt64LittleEndian(one[4..], at);
            BinaryPrimitives.WriteInt32LittleEndian(one[12..], output);
        }
        to.Write(bytes);
    }

    public static RowPositions ReadPositions(BinaryReader from, int rows)
    {
        var positions = new SourceRow[rows];
        bool follow = true;
        var bytes = new byte[checked(rows * PositionBytes)];
        from.BaseStream.ReadExactly(bytes);
        for (int row = 0; row < rows; row++)
        {
            var one = bytes.AsSpan(row * PositionBytes, PositionBytes);
            positions[row] = new(BinaryPrimitives.ReadInt32LittleEndian(one), BinaryPrimitives.ReadInt64LittleEndian(one[4..]),
                BinaryPrimitives.ReadInt32LittleEndian(one[12..]));
            follow &= positions[row].Output == 0
                && (row == 0 || positions[row].Source == positions[0].Source && positions[row].Row == positions[0].Row + row);
        }
        return follow && rows > 0 ? RowPositions.Range(positions[0].Source, positions[0].Row, rows) : RowPositions.Own(positions);
    }

    public void Write(ColumnData column, BinaryWriter to)
    {
        var type = column.Type;
        int rows = column.Length;
        WriteBits(column.Validity, to);
        switch (type.Kind)
        {
            case DataKind.Text or DataKind.Bytes:
                // Every text by itself: its length, then its bytes. A dictionary or a shared buffer is not kept.
                for (int row = 0; row < rows; row++)
                {
                    var bytes = column.Utf8(row);
                    to.Write(bytes.Length);
                    to.Write(bytes);
                }
                break;
            case DataKind.List or DataKind.Map:
                var offsets = column.Offsets;
                int first = offsets[0], count = offsets[rows] - first;
                foreach (int offset in offsets)
                    to.Write(offset - first);
                using (var items = column.Children[0].Slice(first, count))
                    Write(items, to);
                break;
            case DataKind.Struct:
                foreach (var child in column.Children)
                    Write(child, to);
                break;
            case DataKind.Sparse:
                var ends = column.Offsets;
                int start = ends[0], entries = ends[rows] - start, width = type.Element!.ByteWidth;
                foreach (int end in ends)
                    to.Write(end - start);
                to.Write(MemoryMarshal.AsBytes(column.SparseIndices.Slice(start, entries)));
                to.Write(column.SparseBytes(start * width, entries * width));
                WriteBits(column.SparseValidity(start, entries), to);
                break;
            case DataKind.Large:
                var values = column.LargeValues;
                for (int row = 0; row < rows; row++)
                {
                    if (values[row] is not { } large)
                    {
                        to.Write(-1);
                        continue;
                    }
                    lock (_gate)
                    {
                        to.Write(_large.Count);
                        _large.Add(large);
                    }
                }
                break;
            default:
                if (type.Kind == DataKind.Vector)
                    WriteBits(column.ElementValidity, to);
                to.Write(column.AllBytes());
                break;
        }
    }

    public ColumnData Read(BinaryReader from, DataType type, int rows, BatchPool pool)
    {
        Block? validity = null, values = null, offsets = null, indices = null, elements = null;
        var children = new List<ColumnData>();
        LargeValue?[]? large = null;
        try
        {
            validity = ReadBits(from, rows, pool);
            switch (type.Kind)
            {
                case DataKind.Text or DataKind.Bytes:
                    using (var text = new TextBuilder(type, pool: pool))
                    {
                        var validBits = validity is null ? default : validity.Span<byte>();
                        var bytes = new byte[256];
                        for (int row = 0; row < rows; row++)
                        {
                            int length = from.ReadInt32();
                            if (length > bytes.Length)
                                bytes = new byte[length];
                            from.BaseStream.ReadExactly(bytes, 0, length);
                            if (validity is null || Validity.GetBit(validBits, row))
                                text.Append((ReadOnlySpan<byte>)bytes.AsSpan(0, length));
                            else
                                text.AppendMissing();
                        }
                        validity?.Release();
                        validity = null;
                        return text.Finish();
                    }
                case DataKind.List or DataKind.Map:
                    offsets = ReadBytes(from, (rows + 1L) * sizeof(int), pool);
                    children.Add(Read(from, type.Element!, offsets.Span<int>()[rows], pool));
                    break;
                case DataKind.Struct:
                    foreach (var field in type.Fields)
                        children.Add(Read(from, field.Type, rows, pool));
                    break;
                case DataKind.Sparse:
                    offsets = ReadBytes(from, (rows + 1L) * sizeof(int), pool);
                    int entries = offsets.Span<int>()[rows];
                    indices = ReadBytes(from, (long)entries * sizeof(int), pool);
                    values = ReadBytes(from, (long)entries * type.Element!.ByteWidth, pool);
                    elements = ReadBits(from, entries, pool);
                    break;
                case DataKind.Large:
                    large = new LargeValue?[rows];
                    for (int row = 0; row < rows; row++)
                        if (from.ReadInt32() is >= 0 and var at)
                            lock (_gate)
                                large[row] = _large[at];
                    break;
                case DataKind.Vector:
                    elements = ReadBits(from, checked(rows * type.Size), pool);
                    values = ReadBytes(from, (long)rows * type.Size * type.Element!.ByteWidth, pool);
                    break;
                default:
                    values = ReadBytes(from, (long)rows * type.ByteWidth, pool);
                    break;
            }
            return ColumnData.Made(type, rows, validity, values, offsets, indices, elements, children: [.. children], large: large);
        }
        catch
        {
            foreach (var block in new[] { validity, values, offsets, indices, elements })
                block?.Release();
            foreach (var child in children)
                child.Dispose();
            throw;
        }
    }

    private static Block ReadBytes(BinaryReader from, long count, BatchPool pool)
    {
        var block = pool.Rent(count);
        try
        {
            from.BaseStream.ReadExactly(block.Span<byte>()[..(int)count]);
            return block;
        }
        catch
        {
            block.Release();
            throw;
        }
    }

    // One byte that says whether any are missing, and then one bit for each value.
    private static void WriteBits(Validity validity, BinaryWriter to)
    {
        bool all = validity.AllValid || validity.CountMissing() == 0;
        to.Write(all);
        if (all)
            return;
        var bits = new byte[(validity.Length + 7) / 8];
        for (int i = 0; i < validity.Length; i++)
            Validity.SetBit(bits, i, validity[i]);
        to.Write(bits);
    }

    private static Block? ReadBits(BinaryReader from, int count, BatchPool pool)
        => from.ReadBoolean() ? null : ReadBytes(from, (count + 7L) / 8, pool);
}

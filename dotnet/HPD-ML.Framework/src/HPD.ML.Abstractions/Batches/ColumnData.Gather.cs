namespace HPD.ML.Abstractions;

/// <summary>A row of one of several sources; row -1 is a missing value.</summary>
internal readonly record struct Pick(int Source, int Row);

public sealed partial class ColumnData
{
    /// <summary>A column of the rows at <paramref name="indices"/>, in that order. -1 gives a missing value.</summary>
    public ColumnData Gather(ReadOnlySpan<int> indices, BatchPool? pool = null)
    {
        CheckLive();
        var picks = new Pick[indices.Length];
        for (int i = 0; i < picks.Length; i++)
        {
            int row = indices[i];
            if (row < -1 || row >= Length)
                throw new ArgumentOutOfRangeException(nameof(indices), $"Index {row} is not a row of {Length}, nor -1 for a missing value.");
            picks[i] = new(0, row);
        }
        return Gather([this], picks, pool ?? BatchPool.Shared);
    }

    internal static ColumnData Gather(ColumnData[] sources, ReadOnlySpan<Pick> picks, BatchPool pool)
    {
        var type = sources[0].Type;
        foreach (var source in sources)
        {
            source.CheckLive();
            if (!source.Type.Equals(type))
                throw new ArgumentException($"Rows can be gathered from columns of one type, not {type} and {source.Type}.");
        }

        var result = new ColumnData(type, picks.Length);
        try
        {
            // Where no source can miss a value and no row is left out, there are no bits to make.
            bool whole = true;
            foreach (var source in sources)
                whole &= source._validity is null;
            if (whole)
                foreach (var pick in picks)
                    whole &= pick.Row >= 0;
            if (!whole)
                result._validity = GatherValidity(sources, picks, pool);

            switch (type.Kind)
            {
                case DataKind.Text or DataKind.Bytes:
                    result.GatherText(sources, picks, pool);
                    break;
                case DataKind.Sparse:
                    result.GatherSparse(sources, picks, pool);
                    break;
                case DataKind.List or DataKind.Map:
                    result.GatherList(sources, picks, pool);
                    break;
                case DataKind.Struct:
                    var children = new List<ColumnData>(type.Fields.Count);
                    try
                    {
                        for (int f = 0; f < type.Fields.Count; f++)
                            children.Add(Gather(Array.ConvertAll(sources, s => s.Children[f]), picks, pool));
                    }
                    finally
                    {
                        result.Children = [.. children];
                    }
                    break;
                case DataKind.Large:
                    result._large = new LargeValue?[picks.Length];
                    for (int i = 0; i < picks.Length; i++)
                        if (picks[i].Row >= 0)
                            result._large[i] = sources[picks[i].Source].LargeValues[picks[i].Row];
                    break;
                default:
                    result.GatherFixed(sources, picks, pool);
                    break;
            }
            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }

    private void GatherFixed(ColumnData[] sources, ReadOnlySpan<Pick> picks, BatchPool pool)
    {
        int width = Type.Kind == DataKind.Vector ? Type.Element!.ByteWidth * Type.Size : Type.ByteWidth;
        _values = pool.Rent((long)width * picks.Length);
        var to = _values.Span<byte>();
        // The widths of single numbers are moved as one value, since a gather of many rows spends its time here.
        switch (width)
        {
            case 1:
                Move<byte>(sources, picks, to);
                break;
            case 2:
                Move<ushort>(sources, picks, to);
                break;
            case 4:
                Move<uint>(sources, picks, to);
                break;
            case 8:
                Move<ulong>(sources, picks, to);
                break;
            case 16:
                Move<UInt128>(sources, picks, to);
                break;
            default:
                for (int i = 0; i < picks.Length; i++)
                    if (picks[i].Row >= 0)
                        sources[picks[i].Source].FixedBytes(picks[i].Row).CopyTo(to[(i * width)..]);
                break;
        }
        if (Type.Kind != DataKind.Vector)
            return;
        using var valid = new BitBuilder(pool);
        foreach (var pick in picks)
        {
            if (pick.Row < 0)
            {
                valid.Add(false, Width);
                continue;
            }
            var source = sources[pick.Source];
            var from = source.ElementValidity;
            if (from.AllValid)
                valid.Add(true, Width);
            else
                for (int k = 0; k < Width; k++)
                    valid.Add(from[pick.Row * Width + k]);
        }
        _elementValidity = valid.Take();
    }

    // The bits of the rows, or null where each of them is there.
    private static Block? GatherValidity(ColumnData[] sources, ReadOnlySpan<Pick> picks, BatchPool pool)
    {
        var block = pool.Rent((picks.Length + 7) / 8);
        var bits = block.Bytes;
        bool missing = false;
        Block? seen = null;
        ReadOnlySpan<byte> there = default;
        for (int i = 0; i < picks.Length; i++)
        {
            var (s, row) = picks[i];
            var from = row >= 0 ? sources[s]._validity : null;
            if (from is not null && !ReferenceEquals(from, seen))
                there = (seen = from).Bytes;
            if (row >= 0 && (from is null || Validity.GetBit(there, sources[s]._offset + row)))
                bits[i >> 3] |= (byte)(1 << (i & 7));
            else
                missing = true;
        }
        if (missing)
            return block;
        block.Release();
        return null;
    }

    private static void Move<T>(ColumnData[] sources, ReadOnlySpan<Pick> picks, Span<byte> into) where T : unmanaged
    {
        var to = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, T>(into);
        // Slices of one column share its memory, which is then looked up once.
        Block? block = null;
        ReadOnlySpan<T> from = default;
        for (int i = 0; i < picks.Length; i++)
        {
            var (s, row) = picks[i];
            if (row < 0)
                continue;
            var source = sources[s];
            if (!ReferenceEquals(source._values, block))
            {
                block = source._values!;
                from = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, T>(block.Bytes);
            }
            to[i] = from[source._offset + row];
        }
    }

    // The bytes are not copied: the views are, and the buffers they point into are held once more.
    private void GatherText(ColumnData[] sources, ReadOnlySpan<Pick> picks, BatchPool pool)
    {
        _values = pool.Rent((sources is [{ Children.Length: 1 }] ? 4L : 16L) * picks.Length);
        if (sources is [{ Children.Length: 1 } coded])
        {
            var codes = _values.Span<int>();
            var given = coded.Fixed<int>();
            for (int i = 0; i < picks.Length; i++)
                codes[i] = picks[i].Row < 0 ? 0 : given[picks[i].Row];
            Children = [coded.Children[0].Retain()];
            return;
        }

        var views = _values.Span<TextView>();
        var buffers = new Dictionary<Block, int>(ReferenceEqualityComparer.Instance);
        var held = new List<Block>();
        try
        {
            Block? seen = null;
            ReadOnlySpan<TextView> from = default;
            for (int i = 0; i < picks.Length; i++)
            {
                var (s, row) = picks[i];
                if (row < 0 || sources[s]._validity is not null && sources[s].IsMissing(row))
                    continue;
                var source = sources[s];
                if (source.Children.Length == 1)
                    (source, row) = (source.Children[0], source.Fixed<int>()[row]);
                if (!ReferenceEquals(source._values, seen))
                    from = (seen = source._values!).Span<TextView>();
                var view = from[source._offset + row];
                if (!view.IsInline)
                {
                    var block = source._data[view.Buffer];
                    if (!buffers.TryGetValue(block, out int number))
                    {
                        buffers[block] = number = held.Count;
                        held.Add(block.Retain());
                    }
                    view = new(view.Length, view._prefix, number, view.Offset);
                }
                views[i] = view;
            }
        }
        finally
        {
            _data = [.. held];
        }
    }

    private void GatherSparse(ColumnData[] sources, ReadOnlySpan<Pick> picks, BatchPool pool)
    {
        int width = Type.Element!.ByteWidth;
        var offsets = new BlockBuilder<int>(pool);
        var indices = new BlockBuilder<int>(pool);
        var values = new BlockBuilder<byte>(pool);
        using var valid = new BitBuilder(pool);
        try
        {
            offsets.Add(0);
            foreach (var (s, row) in picks)
            {
                if (row >= 0)
                {
                    var source = sources[s];
                    var from = source.Offsets;
                    int start = from[row], count = from[row + 1] - start;
                    source._indices!.Span<int>().Slice(start, count).CopyTo(indices.Extend(count));
                    source._values!.Span<byte>().Slice(start * width, count * width).CopyTo(values.Extend(checked(count * width)));
                    var there = source.SparseValidity(start, count);
                    if (there.AllValid)
                        valid.Add(true, count);
                    else
                        for (int k = 0; k < count; k++)
                            valid.Add(there[k]);
                }
                offsets.Add(indices.Count);
            }
            _offsets = offsets.Take();
            _indices = indices.Take();
            _values = values.Take();
            _elementValidity = valid.Take();
        }
        finally
        {
            offsets.Dispose();
            indices.Dispose();
            values.Dispose();
        }
    }

    private void GatherList(ColumnData[] sources, ReadOnlySpan<Pick> picks, BatchPool pool)
    {
        _offsets = pool.Rent((picks.Length + 1L) * sizeof(int));
        var offsets = _offsets.Span<int>();
        var values = new List<Pick>();
        for (int i = 0; i < picks.Length; i++)
        {
            var (s, row) = picks[i];
            if (row >= 0)
            {
                var from = sources[s].Offsets;
                for (int k = from[row]; k < from[row + 1]; k++)
                    values.Add(new(s, k));
            }
            offsets[i + 1] = values.Count;
        }
        Children = [Gather(Array.ConvertAll(sources, s => s.Children[0]),
            System.Runtime.InteropServices.CollectionsMarshal.AsSpan(values), pool)];
    }
}

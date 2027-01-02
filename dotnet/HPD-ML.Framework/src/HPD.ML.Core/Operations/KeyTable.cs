namespace HPD.ML.Core;

using System.Runtime.InteropServices;
using HPD.ML.Abstractions;

/// <summary>Rows of one column that are kept, in chunks of copies that hold on to none of the batches they came from.</summary>
internal sealed class ValueStore(DataType type, BatchPool pool) : IDisposable
{
    private readonly List<ColumnData> _chunks = [];
    private long _count;

    public DataType Type => type;
    /// <summary>The rows held, also those that nothing points at any more.</summary>
    public long Count => _count;

    /// <summary>A copy of rows of a column, and the place of the first; the others follow it.</summary>
    public long Add(ColumnData column, ReadOnlySpan<int> rows)
    {
        long first = (long)_chunks.Count << 32;
        _chunks.Add(Copy(column, rows));
        _count += rows.Length;
        return first;
    }

    private ColumnData Copy(ColumnData column, ReadOnlySpan<int> rows)
    {
        // Gathered text would hold the whole buffers of the batch it came from.
        if (type.Kind is not (DataKind.Text or DataKind.Bytes))
            return column.Gather(rows, pool);
        using var text = new TextBuilder(type, pool: pool);
        foreach (int row in rows)
            if (column.IsMissing(row))
                text.AppendMissing();
            else
                text.Append(column.Utf8(row));
        return text.Finish();
    }

    public (ColumnData Column, int Row) At(long place) => (_chunks[(int)(place >> 32)], (int)place);

    /// <summary>A column of the rows at these places; -1 gives a missing value.</summary>
    public ColumnData Gather(ReadOnlySpan<long> places, BatchPool to)
    {
        if (_chunks.Count == 0)
        {
            using var none = EmptyColumns.Of(type, to);
            var missing = new int[places.Length];
            missing.AsSpan().Fill(-1);
            return none.Gather(missing, to);
        }
        var picks = new Pick[places.Length];
        for (int i = 0; i < places.Length; i++)
            picks[i] = places[i] < 0 ? new(0, -1) : new((int)(places[i] >> 32), (int)places[i]);
        return ColumnData.Gather([.. _chunks], picks, to);
    }

    /// <summary>Drops the rows that nothing points at, where they are most of them. The places are given anew.</summary>
    public void Compact(Span<long> places)
    {
        if (_count <= 2L * places.Length + 4096)
            return;
        var kept = Gather(places, pool);
        Clear();
        _chunks.Add(kept);
        _count = places.Length;
        for (int i = 0; i < places.Length; i++)
            if (places[i] >= 0)
                places[i] = i;
    }

    public void Clear()
    {
        foreach (var chunk in _chunks)
            chunk.Dispose();
        _chunks.Clear();
        _count = 0;
    }

    public void Dispose() => Clear();
}

/// <summary>
/// The different keys of some columns, numbered in the order in which they first appear, as <see cref="Keys"/> compares
/// them. It is not for several threads while keys are added.
/// </summary>
internal sealed class KeyTable : IDisposable
{
    private readonly ValueStore[] _values;
    private readonly bool _missingMatches;
    private readonly List<ulong> _hashes = [];          // of each key
    private readonly List<long> _places = [];           // of each key in the stores; below -1 for a row of the batch being added
    private int[] _slots = new int[16];                 // the number of a key plus one, or 0

    public KeyTable(IReadOnlyList<DataType> types, bool missingMatches, BatchPool pool)
    {
        _values = [.. types.Select(type => new ValueStore(type, pool))];
        _missingMatches = missingMatches;
    }

    public int Count => _hashes.Count;

    /// <summary>What the table takes beside the pool's memory.</summary>
    public long Bytes => _hashes.Capacity * 8L + _places.Capacity * 8L + _slots.Length * 4L;

    /// <summary>
    /// The number of each row's key, which is added where it is new; -1 for a row whose key matches nothing.
    /// </summary>
    public int[] Add(ColumnData[] columns)
    {
        int before = Count;
        var numbers = Look(columns, add: true);
        if (Count == before)
            return numbers;
        var rows = new int[Count - before];
        for (int i = 0; i < rows.Length; i++)
            rows[i] = (int)(-2 - _places[before + i]);
        long first = 0;
        for (int c = 0; c < columns.Length; c++)
            first = _values[c].Add(columns[c], rows);
        for (int i = 0; i < rows.Length; i++)
            _places[before + i] = first + i;
        return numbers;
    }

    /// <summary>The number of each row's key, or -1 where it has none.</summary>
    public int[] Find(ColumnData[] columns) => Look(columns, add: false);

    private int[] Look(ColumnData[] columns, bool add)
    {
        int rows = columns[0].Length;
        var hashes = new ulong[rows];
        Keys.Hashes(columns, hashes);
        var numbers = new int[rows];
        for (int row = 0; row < rows; row++)
        {
            if (!_missingMatches && AnyMissing(columns, row))
            {
                numbers[row] = -1;
                continue;
            }
            ulong hash = hashes[row];
            int slot = (int)(hash & (ulong)(_slots.Length - 1));
            int found;
            while ((found = _slots[slot] - 1) >= 0 && (_hashes[found] != hash || !Same(found, columns, row)))
                slot = (slot + 1) & (_slots.Length - 1);
            if (found < 0 && add)
            {
                found = Count;
                _hashes.Add(hash);
                _places.Add(-2 - row);
                _slots[slot] = found + 1;
                if (2L * Count > _slots.Length)
                    Grow();
            }
            numbers[row] = found;
        }
        return numbers;
    }

    private static bool AnyMissing(ColumnData[] columns, int row)
    {
        foreach (var column in columns)
            if (column.IsMissing(row))
                return true;
        return false;
    }

    private bool Same(int key, ColumnData[] columns, int row)
    {
        long place = _places[key];
        for (int c = 0; c < columns.Length; c++)
        {
            var (other, at) = place < -1 ? (columns[c], (int)(-2 - place)) : _values[c].At(place);
            if (!Keys.Equal(columns[c], row, other, at, _missingMatches))
                return false;
        }
        return true;
    }

    private void Grow()
    {
        _slots = new int[checked(_slots.Length * 2)];
        for (int key = 0; key < _hashes.Count; key++)
        {
            int slot = (int)(_hashes[key] & (ulong)(_slots.Length - 1));
            while (_slots[slot] != 0)
                slot = (slot + 1) & (_slots.Length - 1);
            _slots[slot] = key + 1;
        }
    }

    /// <summary>One key column of the keys numbered from <paramref name="first"/>.</summary>
    public ColumnData Column(int column, int first, int count, BatchPool pool)
        => _values[column].Gather(CollectionsMarshal.AsSpan(_places).Slice(first, count), pool);

    public void Dispose()
    {
        foreach (var values in _values)
            values.Dispose();
    }
}

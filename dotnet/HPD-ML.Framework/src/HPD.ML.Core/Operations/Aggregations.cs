namespace HPD.ML.Core;

using System.Runtime.InteropServices;
using HPD.ML.Abstractions;

/// <summary>An aggregator that says what it was set to, which tells apart two of one type.</summary>
internal interface IDescribed
{
    string Description { get; }
}

internal enum Reduction { Count, Sum, Mean, Variance, Deviation }

/// <summary>Count, sum, mean or variance of each group.</summary>
internal sealed class NumberAggregator : IAggregator, IDescribed
{
    private struct State
    {
        public long Count;
        public Int128 Whole;                            // the sum of whole numbers, and of decimals as they are stored
        public double Real, Mean, Squares;
    }

    private const string Saved = "NumberAggregator/1";
    private readonly List<State> _groups = [];
    private readonly string? _column;
    private readonly DataType _type;
    private readonly Reduction _reduction;
    private readonly bool _real;                        // floating point, or a variance of anything

    public NumberAggregator(string? column, DataType type, Reduction reduction)
    {
        (_column, _type, _reduction) = (column, type, reduction);
        _real = type.Kind is DataKind.Float16 or DataKind.Float32 or DataKind.Float64
            || reduction is Reduction.Variance or Reduction.Deviation;
        if (reduction != Reduction.Count && type.Kind is not (>= DataKind.Bool and <= DataKind.Float64 or DataKind.Decimal))
            throw new InvalidOperationException($"Column '{column}' holds {type}, not numbers.");
        Outputs = [new(reduction.ToString(), reduction switch
        {
            Reduction.Count => DataType.Int64,
            Reduction.Sum when type.Kind == DataKind.Decimal => DataType.Decimal(38, type.Scale),
            Reduction.Sum when !_real => DataType.Int64,
            _ => DataType.Float64
        })];
    }

    public IReadOnlyList<string> Columns => _column is null ? [] : [_column];
    public IReadOnlyList<DataField> Outputs { get; }
    public string Description => $"{_reduction} {_column}";
    public int Groups => _groups.Count;
    public long Bytes => _groups.Capacity * 56L;

    private ref State Group(int group)
    {
        while (_groups.Count <= group)
            _groups.Add(default);
        return ref CollectionsMarshal.AsSpan(_groups)[group];
    }

    public void Update(ColumnBatch batch, ReadOnlySpan<int> groups = default)
    {
        if (_reduction == Reduction.Count)
        {
            var column = _column is null ? null : batch[_column];
            for (int row = 0; row < batch.Rows; row++)
            {
                ref var state = ref Group(groups.IsEmpty ? 0 : groups[row]);
                if (column is null || !column.IsMissing(row))
                    state.Count++;
            }
            return;
        }

        var values = batch[_column!];
        switch (_type.Kind)
        {
            case DataKind.Bool: AddWholes(values, groups, values.Column<bool>().Values, v => v ? 1 : 0); break;
            case DataKind.Int8: AddWholes(values, groups, values.Column<sbyte>().Values, v => v); break;
            case DataKind.Int16: AddWholes(values, groups, values.Column<short>().Values, v => v); break;
            case DataKind.Int32: AddWholes(values, groups, values.Column<int>().Values, v => v); break;
            case DataKind.Int64: AddWholes(values, groups, values.Column<long>().Values, v => v); break;
            case DataKind.UInt8: AddWholes(values, groups, values.Column<byte>().Values, v => v); break;
            case DataKind.UInt16: AddWholes(values, groups, values.Column<ushort>().Values, v => v); break;
            case DataKind.UInt32: AddWholes(values, groups, values.Column<uint>().Values, v => v); break;
            case DataKind.UInt64: AddWholes(values, groups, values.Column<ulong>().Values, v => v); break;
            case DataKind.Decimal: AddWholes(values, groups, values.Fixed<Int128>(), v => v); break;
            case DataKind.Float16: AddReals(values, groups, values.Column<Half>().Values, v => (double)v); break;
            case DataKind.Float32: AddReals(values, groups, values.Column<float>().Values, v => v); break;
            default: AddReals(values, groups, values.Column<double>().Values, v => v); break;
        }
    }

    private void AddWholes<T>(ColumnData column, ReadOnlySpan<int> groups, ReadOnlySpan<T> values, Func<T, Int128> whole)
    {
        var there = column.Validity;
        for (int row = 0; row < values.Length; row++)
        {
            ref var state = ref Group(groups.IsEmpty ? 0 : groups[row]);
            if (!there[row])
                continue;
            if (_real)
                Real(ref state, (double)whole(values[row]) / Scale);
            else
            {
                state.Count++;
                state.Whole += whole(values[row]);
            }
        }
    }

    private void AddReals<T>(ColumnData column, ReadOnlySpan<int> groups, ReadOnlySpan<T> values, Func<T, double> real)
    {
        var there = column.Validity;
        for (int row = 0; row < values.Length; row++)
        {
            ref var state = ref Group(groups.IsEmpty ? 0 : groups[row]);
            if (there[row])
                Real(ref state, real(values[row]));
        }
    }

    private double Scale => _type.Kind == DataKind.Decimal ? Math.Pow(10, _type.Scale) : 1;

    private static void Real(ref State state, double value)
    {
        state.Count++;
        state.Real += value;
        double difference = value - state.Mean;
        state.Mean += difference / state.Count;
        state.Squares += difference * (value - state.Mean);
    }

    public void Merge(IAggregator other, ReadOnlySpan<int> groups = default)
    {
        var from = ((NumberAggregator)other)._groups;
        for (int g = 0; g < from.Count; g++)
        {
            ref var into = ref Group(groups.IsEmpty ? g : groups[g]);
            var add = from[g];
            long count = into.Count + add.Count;
            if (count > 0)
            {
                double difference = add.Mean - into.Mean;
                into.Squares += add.Squares + difference * difference * into.Count * add.Count / count;
                into.Mean += difference * add.Count / count;
            }
            into.Count = count;
            into.Whole += add.Whole;
            into.Real += add.Real;
        }
    }

    public ColumnData[] Finish(int groups, BatchPool? pool = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(groups, Groups);
        var type = Outputs[0].Type;
        if (type.Kind == DataKind.Int64)
            return [Write<long>(type, groups, pool, (s, out there) =>
            {
                there = _reduction == Reduction.Count || s.Count > 0;
                if (_reduction == Reduction.Count)
                    return s.Count;
                if (s.Whole < long.MinValue || s.Whole > long.MaxValue)
                    throw new OverflowException($"The sum of '{_column}' does not fit a long.");
                return (long)s.Whole;
            })];
        if (type.Kind == DataKind.Decimal)
            return [Write<Int128>(type, groups, pool, (s, out there) => { there = s.Count > 0; return s.Whole; })];
        return [Write<double>(type, groups, pool, (s, out there) =>
        {
            there = s.Count > 0;
            if (!there)
                return 0;
            return _reduction switch
            {
                Reduction.Sum => s.Real,
                Reduction.Mean => _real ? s.Real / s.Count : (double)s.Whole / s.Count / Scale,
                Reduction.Variance => s.Squares / s.Count,
                _ => Math.Sqrt(s.Squares / s.Count)
            };
        })];
    }

    private delegate T Answer<T>(State state, out bool there);

    private ColumnData Write<T>(DataType type, int groups, BatchPool? pool, Answer<T> answer) where T : unmanaged
    {
        using var writer = new ColumnWriter<T>(type, groups, pool);
        for (int g = 0; g < groups; g++)
        {
            var value = answer(g < _groups.Count ? _groups[g] : default, out bool there);
            if (there)
                writer.Append(value);
            else
                writer.AppendMissing();
        }
        return writer.Finish();
    }

    public void Save(BinaryWriter to)
    {
        to.Write(Saved);
        to.Write(_groups.Count);
        to.Write(MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(_groups)));
    }

    public void Load(BinaryReader from)
    {
        AggregatorFiles.Check(from, Saved);
        var loaded = new State[AggregatorFiles.Count(from)];
        var bytes = MemoryMarshal.AsBytes(loaded.AsSpan());
        if (from.BaseStream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false) < bytes.Length)
            throw new InvalidDataException("What was saved is cut short.");
        _groups.Clear();
        _groups.AddRange(loaded);
    }
}

internal enum Picked { Min, Max, First, Last }

/// <summary>One of each group's values: the least, the greatest, the first or the last.</summary>
internal sealed class PickAggregator : IAggregator, IDescribed, IDisposable
{
    private const string Saved = "PickAggregator/1";
    private readonly string _column;
    private readonly Picked _pick;
    private readonly List<long> _places = [];           // of each group's value in the store, -1 for none
    private readonly ValueStore _values;

    public PickAggregator(string column, DataType type, Picked pick, BatchPool pool)
    {
        (_column, _pick) = (column, pick);
        if (pick is Picked.Min or Picked.Max && type.ByteWidth == 0 && type.Kind is not (DataKind.Text or DataKind.Bytes))
            throw new InvalidOperationException($"Column '{column}' holds {type}, which has no order.");
        _values = new(type, pool);
        Outputs = [new(pick.ToString(), type)];
    }

    public IReadOnlyList<string> Columns => [_column];
    public IReadOnlyList<DataField> Outputs { get; }
    public string Description => $"{_pick} {_column}";
    public int Groups => _places.Count;
    public long Bytes => _places.Capacity * 8L;

    private void Ensure(int group)
    {
        while (_places.Count <= group)
            _places.Add(-1);
    }

    public void Update(ColumnBatch batch, ReadOnlySpan<int> groups = default)
    {
        var column = batch[_column];
        var best = new Dictionary<int, int>();          // the row of this batch that a group takes
        for (int row = 0; row < batch.Rows; row++)
        {
            int group = groups.IsEmpty ? 0 : groups[row];
            Ensure(group);
            if (Takes(column, row, group, best))
                best[group] = row;
        }
        Keep(column, best);
    }

    private bool Takes(ColumnData column, int row, int group, Dictionary<int, int> best)
    {
        bool chosen = best.TryGetValue(group, out int at);
        if (_pick == Picked.First)
            return !chosen && _places[group] < 0;
        if (_pick == Picked.Last)
            return true;
        if (column.IsMissing(row))
            return false;
        ColumnData other;
        if (chosen)
            other = column;
        else if (_places[group] >= 0)
            (other, at) = _values.At(_places[group]);
        else
            return true;
        int order = Keys.Compare(column, row, other, at);
        return _pick == Picked.Min ? order < 0 : order > 0;
    }

    private void Keep(ColumnData column, Dictionary<int, int> best)
    {
        if (best.Count == 0)
            return;
        var rows = best.Values.ToArray();
        long first = _values.Add(column, rows);
        int i = 0;
        foreach (int group in best.Keys)
            _places[group] = first + i++;
        _values.Compact(CollectionsMarshal.AsSpan(_places));
    }

    public void Merge(IAggregator other, ReadOnlySpan<int> groups = default)
    {
        var from = (PickAggregator)other;
        for (int g = 0; g < from._places.Count; g++)
        {
            int group = groups.IsEmpty ? g : groups[g];
            Ensure(group);
            if (from._places[g] < 0)
                continue;
            var (column, row) = from._values.At(from._places[g]);
            var best = new Dictionary<int, int>();
            if (Takes(column, row, group, best))
            {
                best[group] = row;
                Keep(column, best);
            }
        }
    }

    public ColumnData[] Finish(int groups, BatchPool? pool = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(groups, Groups);
        var places = new long[groups];
        places.AsSpan().Fill(-1);
        CollectionsMarshal.AsSpan(_places).CopyTo(places);
        return [_values.Gather(places, pool ?? BatchPool.Shared)];
    }

    public void Save(BinaryWriter to)
    {
        to.Write(Saved);
        to.Write(_places.Count);
        foreach (long place in _places)
            to.Write(place >= 0);
        long[] held = [.. _places.Where(p => p >= 0)];
        to.Write(held.Length);
        if (held.Length == 0)
            return;
        using var values = _values.Gather(held, BatchPool.Shared);
        new BatchSerializer().Write(values, to);
    }

    public void Load(BinaryReader from)
    {
        AggregatorFiles.Check(from, Saved);
        var there = new bool[AggregatorFiles.Count(from)];
        for (int g = 0; g < there.Length; g++)
            there[g] = from.ReadBoolean();
        int count = AggregatorFiles.Count(from);
        if (count != there.Count(t => t))
            throw new InvalidDataException("What was saved does not fit together.");
        _values.Clear();
        _places.Clear();
        long next = 0;
        if (count > 0)
        {
            using var values = new BatchSerializer().Read(from, _values.Type, count, BatchPool.Shared);
            next = _values.Add(values, [.. Enumerable.Range(0, count)]);
        }
        _places.AddRange(there.Select(t => t ? next++ : -1));
    }

    public void Dispose() => _values.Dispose();
}

/// <summary>All values of each group as a list, in the order in which they came.</summary>
internal sealed class CollectAggregator(string column, DataType type, BatchPool held) : IAggregator, IDescribed, IDisposable
{
    private const string Saved = "CollectAggregator/1";
    private readonly ValueStore _values = new(type, held);
    private readonly List<long> _places = [];           // of each value in the store
    private readonly List<int> _groupOf = [];           // of each value
    private int _groups;

    public IReadOnlyList<string> Columns => [column];
    public IReadOnlyList<DataField> Outputs => [new("Values", DataType.List(type))];
    public string Description => $"Collect {column}";
    public int Groups => _groups;
    public long Bytes => _places.Capacity * 8L + _groupOf.Capacity * 4L;

    public void Update(ColumnBatch batch, ReadOnlySpan<int> groups = default)
    {
        var values = batch[column];
        for (int row = 0; row < batch.Rows; row++)
        {
            int group = groups.IsEmpty ? 0 : groups[row];
            _groupOf.Add(group);
            _groups = Math.Max(_groups, group + 1);
        }
        Append(values, [.. Enumerable.Range(0, batch.Rows)]);
    }

    private void Append(ColumnData values, int[] rows)
    {
        long first = _values.Add(values, rows);
        for (int i = 0; i < rows.Length; i++)
            _places.Add(first + i);
    }

    public void Merge(IAggregator other, ReadOnlySpan<int> groups = default)
    {
        var from = (CollectAggregator)other;
        for (int g = 0; g < from._groups; g++)
            _groups = Math.Max(_groups, (groups.IsEmpty ? g : groups[g]) + 1);
        if (from._places.Count == 0)
            return;
        foreach (int g in from._groupOf)
            _groupOf.Add(groups.IsEmpty ? g : groups[g]);
        using var values = from._values.Gather(CollectionsMarshal.AsSpan(from._places), BatchPool.Shared);
        Append(values, [.. Enumerable.Range(0, values.Length)]);
    }

    public ColumnData[] Finish(int groups, BatchPool? pool = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(groups, Groups);
        var starts = new int[groups + 1];
        foreach (int group in _groupOf)
            starts[group + 1]++;
        for (int g = 1; g <= groups; g++)
            starts[g] += starts[g - 1];
        var places = new long[_places.Count];
        var next = starts[..^1];
        for (int i = 0; i < _places.Count; i++)
            places[next[_groupOf[i]]++] = _places[i];
        using var lists = new ListBuilder(pool);
        for (int g = 0; g < groups; g++)
            lists.Append(starts[g + 1] - starts[g]);
        return [lists.Finish(_values.Gather(places, pool ?? BatchPool.Shared))];
    }

    public void Save(BinaryWriter to)
    {
        to.Write(Saved);
        to.Write(_groups);
        to.Write(_places.Count);
        foreach (int group in _groupOf)
            to.Write(group);
        if (_places.Count == 0)
            return;
        using var values = _values.Gather(CollectionsMarshal.AsSpan(_places), BatchPool.Shared);
        new BatchSerializer().Write(values, to);
    }

    public void Load(BinaryReader from)
    {
        AggregatorFiles.Check(from, Saved);
        int groups = AggregatorFiles.Count(from), count = AggregatorFiles.Count(from);
        var groupOf = new List<int>();
        for (int i = 0; i < count; i++)
        {
            int group = from.ReadInt32();
            if ((uint)group >= (uint)groups)
                throw new InvalidDataException("What was saved does not fit together.");
            groupOf.Add(group);
        }
        _values.Clear();
        _places.Clear();
        _groupOf.Clear();
        _groups = groups;
        _groupOf.AddRange(groupOf);
        if (count == 0)
            return;
        using var values = new BatchSerializer().Read(from, type, count, BatchPool.Shared);
        Append(values, [.. Enumerable.Range(0, count)]);
    }

    public void Dispose() => _values.Dispose();
}

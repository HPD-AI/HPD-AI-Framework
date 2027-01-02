namespace HPD.ML.Core;

using System.Runtime.InteropServices;
using HPD.ML.Abstractions;

/// <summary>What <see cref="NumberStatistics"/> finds of the values that are there. NaN is a value.</summary>
public readonly record struct NumberSummary(long Count, long Missing, double Mean, double Variance, double Min, double Max);

/// <summary>
/// Count, mean, variance (of the values seen), minimum and maximum of a numeric column. A group without values has a
/// missing mean, variance, minimum and maximum; in a <see cref="NumberSummary"/> they are NaN.
/// </summary>
public sealed class NumberStatistics(string column) : IAggregator<NumberSummary>
{
    private record struct State(long Count, long Missing, double Mean, double Squares, double Min, double Max)
    {
        public static State Empty => new(0, 0, 0, 0, double.PositiveInfinity, double.NegativeInfinity);
    }

    private const string Saved = "NumberStatistics/1";
    private readonly List<State> _groups = [];

    public IReadOnlyList<string> Columns => [column];

    public IReadOnlyList<DataField> Outputs =>
    [
        new("Count", DataType.Int64), new("Missing", DataType.Int64), new("Mean", DataType.Float64),
        new("Variance", DataType.Float64), new("Min", DataType.Float64), new("Max", DataType.Float64)
    ];

    public int Groups => _groups.Count;

    public long Bytes => _groups.Capacity * 48L;

    public void Update(ColumnBatch batch, ReadOnlySpan<int> groups = default)
    {
        using var values = Numbers(batch);
        var there = values.Validity;
        var numbers = values.Column<double>().Values;
        for (int row = 0; row < numbers.Length; row++)
        {
            ref var state = ref Group(groups.IsEmpty ? 0 : groups[row]);
            if (!there[row])
            {
                state.Missing++;
                continue;
            }
            double value = numbers[row], difference = value - state.Mean;
            state.Mean += difference / ++state.Count;
            state.Squares += difference * (value - state.Mean);
            (state.Min, state.Max) = (Math.Min(state.Min, value), Math.Max(state.Max, value));
        }
    }

    // The column as doubles, whatever number type it holds.
    private ColumnData Numbers(ColumnBatch batch)
    {
        var type = batch.Schema[column].Type;
        Expr number = type.Kind switch
        {
            DataKind.Float64 => new ColumnName<double>(column),
            DataKind.Float32 => new ColumnName<float>(column).As<double>(),
            DataKind.Float16 => new ColumnName<Half>(column).As<double>(),
            DataKind.Bool => new ColumnName<bool>(column).As<double>(),
            DataKind.Int8 => new ColumnName<sbyte>(column).As<double>(),
            DataKind.Int16 => new ColumnName<short>(column).As<double>(),
            DataKind.Int32 => new ColumnName<int>(column).As<double>(),
            DataKind.Int64 => new ColumnName<long>(column).As<double>(),
            DataKind.UInt8 => new ColumnName<byte>(column).As<double>(),
            DataKind.UInt16 => new ColumnName<ushort>(column).As<double>(),
            DataKind.UInt32 => new ColumnName<uint>(column).As<double>(),
            DataKind.UInt64 => new ColumnName<ulong>(column).As<double>(),
            DataKind.Decimal => new ColumnName<decimal>(column).As<double>(),
            _ => throw new InvalidOperationException($"Column '{column}' holds {type}, not numbers.")
        };
        return number.Evaluate(batch);
    }

    public void Merge(IAggregator other, ReadOnlySpan<int> groups = default)
    {
        var from = ((NumberStatistics)other)._groups;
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
            (into.Count, into.Missing) = (count, into.Missing + add.Missing);
            (into.Min, into.Max) = (Math.Min(into.Min, add.Min), Math.Max(into.Max, add.Max));
        }
    }

    public NumberSummary Result(int group = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(group);
        var s = group < _groups.Count ? _groups[group] : State.Empty;
        return s.Count == 0
            ? new(0, s.Missing, double.NaN, double.NaN, double.NaN, double.NaN)
            : new(s.Count, s.Missing, s.Mean, s.Squares / s.Count, s.Min, s.Max);
    }

    public ColumnData[] Finish(int groups, BatchPool? pool = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(groups, Groups);
        using var count = new ColumnWriter<long>(pool: pool);
        using var missing = new ColumnWriter<long>(pool: pool);
        using var mean = new ColumnWriter<double>(pool: pool);
        using var variance = new ColumnWriter<double>(pool: pool);
        using var min = new ColumnWriter<double>(pool: pool);
        using var max = new ColumnWriter<double>(pool: pool);
        for (int g = 0; g < groups; g++)
        {
            var result = Result(g);
            count.Append(result.Count);
            missing.Append(result.Missing);
            Write(mean, result.Mean);
            Write(variance, result.Variance);
            Write(min, result.Min);
            Write(max, result.Max);

            void Write(ColumnWriter<double> to, double value)
            {
                if (result.Count == 0)
                    to.AppendMissing();
                else
                    to.Append(value);
            }
        }
        return [count.Finish(), missing.Finish(), mean.Finish(), variance.Finish(), min.Finish(), max.Finish()];
    }

    public void Save(BinaryWriter to)
    {
        to.Write(Saved);
        to.Write(_groups.Count);
        foreach (var s in _groups)
        {
            to.Write(s.Count);
            to.Write(s.Missing);
            to.Write(s.Mean);
            to.Write(s.Squares);
            to.Write(s.Min);
            to.Write(s.Max);
        }
    }

    public void Load(BinaryReader from)
    {
        AggregatorFiles.Check(from, Saved);
        int count = AggregatorFiles.Count(from);
        var loaded = new List<State>();
        for (int g = 0; g < count; g++)
            loaded.Add(new(from.ReadInt64(), from.ReadInt64(), from.ReadDouble(), from.ReadDouble(), from.ReadDouble(), from.ReadDouble()));
        _groups.Clear();
        _groups.AddRange(loaded);
    }

    private ref State Group(int group)
    {
        while (_groups.Count <= group)
            _groups.Add(State.Empty);
        return ref CollectionsMarshal.AsSpan(_groups)[group];
    }
}

/// <summary>
/// As <see cref="NumberStatistics"/> for each element of a vector column of <paramref name="width"/> numbers, such as a
/// label of several numbers. A column of single numbers is a vector of one. Missing elements are left out, and where an
/// element has no value, its mean, variance, minimum and maximum are NaN.
/// </summary>
public sealed class VectorStatistics(string column, int width) : IAggregator<NumberSummary[]>
{
    private const string Saved = "VectorStatistics/1";
    private readonly List<NumberSummary[]> _groups = []; // Variance holds the sum of squares while gathering

    public IReadOnlyList<string> Columns => [column];

    public IReadOnlyList<DataField> Outputs =>
    [
        new("Count", DataType.Vector(DataType.Int64, width)), new("Missing", DataType.Vector(DataType.Int64, width)),
        new("Mean", DataType.Vector(DataType.Float64, width)), new("Variance", DataType.Vector(DataType.Float64, width)),
        new("Min", DataType.Vector(DataType.Float64, width)), new("Max", DataType.Vector(DataType.Float64, width))
    ];

    public int Groups => _groups.Count;

    public long Bytes => _groups.Count * (width * 48L + 24);

    public void Update(ColumnBatch batch, ReadOnlySpan<int> groups = default)
    {
        var type = batch.Schema[column].Type;
        if (type.Kind == DataKind.Vector)
        {
            if (type.Size != width)
                throw new InvalidOperationException($"Column '{column}' holds {type}, not {width} numbers.");
            var matrix = batch.ReadFeatures(column, MissingNumbers.NaN);
            for (int row = 0; row < batch.Rows; row++)
                for (int i = 0; i < width; i++)
                    Add(groups.IsEmpty ? 0 : groups[row], i, matrix.Values[row * width + i]);
        }
        else
        {
            if (width != 1)
                throw new InvalidOperationException($"Column '{column}' holds {type}, not {width} numbers.");
            var values = batch.ReadDoubles(column, MissingNumbers.NaN);
            for (int row = 0; row < values.Length; row++)
                Add(groups.IsEmpty ? 0 : groups[row], 0, values[row]);
        }
    }

    // NaN stands for missing here.
    private void Add(int group, int element, double value)
    {
        ref var state = ref Group(group)[element];
        if (double.IsNaN(value))
        {
            state = state with { Missing = state.Missing + 1 };
            return;
        }
        long count = state.Count + 1;
        double difference = value - state.Mean, mean = state.Mean + difference / count;
        state = new(count, state.Missing, mean, state.Variance + difference * (value - mean),
            Math.Min(state.Min, value), Math.Max(state.Max, value));
    }

    private NumberSummary[] Group(int group)
    {
        while (_groups.Count <= group)
        {
            var empty = new NumberSummary[width];
            empty.AsSpan().Fill(new(0, 0, 0, 0, double.PositiveInfinity, double.NegativeInfinity));
            _groups.Add(empty);
        }
        return _groups[group];
    }

    public void Merge(IAggregator other, ReadOnlySpan<int> groups = default)
    {
        var from = ((VectorStatistics)other)._groups;
        for (int g = 0; g < from.Count; g++)
        {
            var into = Group(groups.IsEmpty ? g : groups[g]);
            for (int i = 0; i < width; i++)
            {
                NumberSummary a = into[i], b = from[g][i];
                long count = a.Count + b.Count;
                double mean = a.Mean, squares = a.Variance;
                if (count > 0)
                {
                    double difference = b.Mean - a.Mean;
                    squares += b.Variance + difference * difference * a.Count * b.Count / count;
                    mean += difference * b.Count / count;
                }
                into[i] = new(count, a.Missing + b.Missing, mean, squares, Math.Min(a.Min, b.Min), Math.Max(a.Max, b.Max));
            }
        }
    }

    public NumberSummary[] Result(int group = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(group);
        var held = group < _groups.Count ? _groups[group] : null;
        return [.. Enumerable.Range(0, width).Select(i => held?[i] is { Count: > 0 } s
            ? s with { Variance = s.Variance / s.Count }
            : new(0, held?[i].Missing ?? 0, double.NaN, double.NaN, double.NaN, double.NaN))];
    }

    public ColumnData[] Finish(int groups, BatchPool? pool = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(groups, Groups);
        var all = Enumerable.Range(0, groups).SelectMany(g => Result(g)).ToArray();
        ColumnData Numbers<T>(Func<NumberSummary, T> of, DataType element) where T : unmanaged
            => ColumnData.From<T>([.. all.Select(of)], DataType.Vector(element, width), pool);
        return
        [
            Numbers(s => s.Count, DataType.Int64), Numbers(s => s.Missing, DataType.Int64),
            Numbers(s => s.Mean, DataType.Float64), Numbers(s => s.Variance, DataType.Float64),
            Numbers(s => s.Min, DataType.Float64), Numbers(s => s.Max, DataType.Float64)
        ];
    }

    public void Save(BinaryWriter to)
    {
        to.Write(Saved);
        to.Write(width);
        to.Write(_groups.Count);
        foreach (var s in _groups.SelectMany(g => g))
        {
            to.Write(s.Count);
            to.Write(s.Missing);
            to.Write(s.Mean);
            to.Write(s.Variance);
            to.Write(s.Min);
            to.Write(s.Max);
        }
    }

    public void Load(BinaryReader from)
    {
        AggregatorFiles.Check(from, Saved);
        if (from.ReadInt32() != width)
            throw new InvalidDataException($"The statistics saved are of another width than {width}.");
        int count = AggregatorFiles.Count(from);
        var loaded = new List<NumberSummary[]>();
        for (int g = 0; g < count; g++)
        {
            var group = new NumberSummary[width];
            for (int i = 0; i < width; i++)
                group[i] = new(from.ReadInt64(), from.ReadInt64(), from.ReadDouble(), from.ReadDouble(), from.ReadDouble(), from.ReadDouble());
            loaded.Add(group);
        }
        _groups.Clear();
        _groups.AddRange(loaded);
    }
}

/// <summary>
/// The different texts of a column, in the order in which they first appear. As a column, a list of texts for each
/// group; as a .NET value, categories.
/// </summary>
public sealed class Vocabulary(string column) : IAggregator<CategoryMap>
{
    private const string Saved = "Vocabulary/1";
    // What a string and its two entries take beside its characters, roughly.
    private const int EntryBytes = 80;

    private readonly List<(List<string> Values, HashSet<string> Seen)> _groups = [];
    private long _bytes;

    public IReadOnlyList<string> Columns => [column];

    public IReadOnlyList<DataField> Outputs => [new("Values", DataType.List(DataType.Text))];

    public int Groups => _groups.Count;

    public long Bytes => _bytes + _groups.Count * 128L;

    public void Update(ColumnBatch batch, ReadOnlySpan<int> groups = default)
    {
        var text = batch[column].Text();
        for (int row = 0; row < text.Length; row++)
            if (text.GetString(row) is { } value)
                Add(groups.IsEmpty ? 0 : groups[row], value);
    }

    public void Merge(IAggregator other, ReadOnlySpan<int> groups = default)
    {
        var from = ((Vocabulary)other)._groups;
        for (int g = 0; g < from.Count; g++)
            foreach (string value in from[g].Values)
                Add(groups.IsEmpty ? g : groups[g], value);
    }

    public CategoryMap Result(int group = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(group);
        return new(group < _groups.Count ? _groups[group].Values : []);
    }

    public ColumnData[] Finish(int groups, BatchPool? pool = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(groups, Groups);
        using var lists = new ListBuilder(pool);
        using var values = new TextBuilder(pool: pool);
        for (int g = 0; g < groups; g++)
        {
            var group = g < _groups.Count ? _groups[g].Values : [];
            foreach (string value in group)
                values.Append(value);
            lists.Append(group.Count);
        }
        return [lists.Finish(values.Finish())];
    }

    public void Save(BinaryWriter to)
    {
        to.Write(Saved);
        to.Write(_groups.Count);
        foreach (var (values, _) in _groups)
        {
            to.Write(values.Count);
            foreach (string value in values)
                to.Write(value);
        }
    }

    public void Load(BinaryReader from)
    {
        AggregatorFiles.Check(from, Saved);
        int groups = AggregatorFiles.Count(from);
        var loaded = new List<List<string>>();
        for (int g = 0; g < groups; g++)
        {
            int count = AggregatorFiles.Count(from);
            var values = new List<string>();
            for (int i = 0; i < count; i++)
                values.Add(from.ReadString());
            loaded.Add(values);
        }
        _groups.Clear();
        _bytes = 0;
        for (int g = 0; g < loaded.Count; g++)
        {
            Ensure(g);
            foreach (string value in loaded[g])
                Add(g, value);
        }
    }

    private void Ensure(int group)
    {
        while (_groups.Count <= group)
            _groups.Add(([], []));
    }

    private void Add(int group, string value)
    {
        Ensure(group);
        if (_groups[group].Seen.Add(value))
        {
            _groups[group].Values.Add(value);
            _bytes += EntryBytes + 2L * value.Length;
        }
    }
}

internal static class AggregatorFiles
{
    public static void Check(BinaryReader from, string kind)
    {
        // The length first, so that other content is not read as a long string.
        int length = from.ReadByte();
        if (length != kind.Length || !from.ReadBytes(length).AsSpan().SequenceEqual(System.Text.Encoding.UTF8.GetBytes(kind)))
            throw new InvalidDataException($"This is not what {kind} saved.");
    }

    public static int Count(BinaryReader from)
        => from.ReadInt32() is >= 0 and var count ? count : throw new InvalidDataException("A saved count is negative.");
}

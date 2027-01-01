namespace HPD.ML.Core;

using HPD.ML.Abstractions;

/// <summary>What <see cref="NumberStatistics"/> finds of the values that are there. NaN is a value.</summary>
public readonly record struct NumberSummary(long Count, long Missing, double Mean, double Variance, double Min, double Max);

/// <summary>Count, mean, variance (of the values seen), minimum and maximum of a numeric column.</summary>
public sealed class NumberStatistics(string column) : IAggregator<NumberSummary>
{
    private record struct State(long Count, long Missing, double Mean, double Squares, double Min, double Max)
    {
        public static State Empty => new(0, 0, 0, 0, double.PositiveInfinity, double.NegativeInfinity);
    }

    private readonly List<State> _groups = [State.Empty];

    public IReadOnlyList<string> Columns => [column];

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

    public IReadOnlyList<NumberSummary> Finish() => [.. _groups.Select(s => s.Count == 0
        ? new NumberSummary(0, s.Missing, double.NaN, double.NaN, double.NaN, double.NaN)
        : new NumberSummary(s.Count, s.Missing, s.Mean, s.Squares / s.Count, s.Min, s.Max))];

    private ref State Group(int group)
    {
        while (_groups.Count <= group)
            _groups.Add(State.Empty);
        return ref System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_groups)[group];
    }
}

/// <summary>The different texts of a column, in the order in which they first appear, as categories.</summary>
public sealed class Vocabulary(string column) : IAggregator<CategoryMap>
{
    private readonly List<(List<string> Values, HashSet<string> Seen)> _groups = [([], [])];

    public IReadOnlyList<string> Columns => [column];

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

    public IReadOnlyList<CategoryMap> Finish() => [.. _groups.Select(g => new CategoryMap(g.Values))];

    private void Add(int group, string value)
    {
        while (_groups.Count <= group)
            _groups.Add(([], []));
        if (_groups[group].Seen.Add(value))
            _groups[group].Values.Add(value);
    }
}

namespace HPD.ML.Core;

using System.Globalization;
using HPD.ML.Abstractions;

/// <summary>
/// Counts how the values of rows are spread, in the ranges and values of the summary that a model keeps of its training
/// data, and says how far the two are apart. It keeps counts and no row. Rows may be added by several threads at once.
/// </summary>
public sealed class DriftCounter
{
    private readonly Counted[] _columns;
    private readonly IReadOnlyList<ColumnSummary> _reference;

    /// <param name="reference">The summary, as <see cref="ModelContract.Reference"/> has it.</param>
    public DriftCounter(IReadOnlyList<ColumnSummary> reference)
    {
        ArgumentNullException.ThrowIfNull(reference);
        _reference = reference;
        _columns = [.. reference.Where(c => c.Shares.Count > 0 && c.Rows > 0).Select(c => new Counted(c))];
    }

    /// <summary>
    /// Counts the columns of one side that the rows have: what the model was given, or what it answered. Other columns
    /// are not read.
    /// </summary>
    public void Add(IDataHandle rows, bool output, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(rows);
        foreach (var column in _columns)
        {
            if (column.Reference.Output != output || rows.Schema.FindByName(column.Reference.Column) is not { } there)
                continue;
            // Rows that are in memory are counted from their arrays, which is many times faster than row by row.
            if (rows is InMemoryDataHandle held && column.TryCount(held.Column(there.Name), (int)held.RowCount!.Value))
                continue;
            var bin = column.Binner(there.Type);
            using var cursor = rows.GetCursor([there.Name]);
            while (cursor.MoveNext())
            {
                ct.ThrowIfCancellationRequested();
                Interlocked.Increment(ref column.Counts[bin(cursor.Current)]);
            }
        }
    }

    /// <summary>Adds what another counter of the same summary counted.</summary>
    public void Add(DriftCounter other)
    {
        ArgumentNullException.ThrowIfNull(other);
        for (int i = 0; i < _columns.Length; i++)
            for (int bin = 0; bin < _columns[i].Counts.Length; bin++)
                _columns[i].Counts[bin] += Interlocked.Read(ref other._columns[i].Counts[bin]);
    }

    /// <summary>
    /// The summary with what was counted added to it, in the same ranges and values: the summary of its rows and these.
    /// </summary>
    public IReadOnlyList<ColumnSummary> Merged()
        => [.. _reference.Select(summary => Array.Find(_columns, c => c.Reference == summary)?.Merged() ?? summary)];

    public void Clear()
    {
        foreach (var column in _columns)
            Array.Clear(column.Counts);
    }

    public DriftReport Report(DriftOptions? options = null)
    {
        options ??= new();
        // Shared among the columns, so that a model with many of them does not raise more false alarms.
        double z = Statistics.NormalQuantile(1 - options.FalseAlarms / Math.Max(1, _columns.Length));
        return new([.. _columns.Select(c => c.Judge(options, z))]);
    }

    private sealed class Counted
    {
        public ColumnSummary Reference { get; }

        /// <summary>One for each share of the summary, and then one for rows without a value.</summary>
        public long[] Counts { get; }

        private readonly double[] _edges;
        private readonly Dictionary<string, int>.AlternateLookup<ReadOnlySpan<char>> _values;

        public Counted(ColumnSummary reference)
        {
            Reference = reference;
            Counts = new long[reference.Shares.Count + 1];
            _edges = [.. reference.Edges];
            _values = reference.Values.Select((value, i) => (value, i))
                .ToDictionary(p => p.value, p => p.i, StringComparer.Ordinal)
                .GetAlternateLookup<ReadOnlySpan<char>>();
        }

        private int Missing => Counts.Length - 1;

        /// <returns>False if the array is of a kind that is counted row by row.</returns>
        public bool TryCount(Array values, int rows)
        {
            // Counted apart and added once, so that threads do not take turns at every row.
            Span<long> counted = Counts.Length <= 128 ? stackalloc long[Counts.Length] : new long[Counts.Length];
            switch (values)
            {
                case float[] numbers:
                    foreach (float x in numbers.AsSpan(0, rows))
                        counted[Number(x)]++;
                    break;
                case double[] numbers:
                    foreach (double x in numbers.AsSpan(0, rows))
                        counted[Number(x)]++;
                    break;
                case int[] numbers:
                    foreach (int x in numbers.AsSpan(0, rows))
                        counted[Whole(x)]++;
                    break;
                case string?[] texts:
                    foreach (var text in texts.AsSpan(0, rows))
                        counted[Text(text)]++;
                    break;
                case float[]?[] vectors:
                    foreach (var vector in vectors.AsSpan(0, rows))
                        counted[Norm(vector)]++;
                    break;
                default:
                    return false;
            }

            for (int i = 0; i < counted.Length; i++)
                if (counted[i] != 0)
                    Interlocked.Add(ref Counts[i], counted[i]);
            return true;
        }

        /// <summary>Which count a row of a column of this type goes to.</summary>
        public Func<IRow, int> Binner(IFieldType type)
        {
            string name = Reference.Column;
            var clr = type.ClrType;
            if (!type.IsVector)
            {
                if (clr == typeof(float))
                    return row => Number(row.GetValue<float>(name));
                if (clr == typeof(double))
                    return row => Number(row.GetValue<double>(name));
                if (clr == typeof(int))
                    return row => Whole(row.GetValue<int>(name));
                if (clr == typeof(bool))
                    return row => Reference.Of == SummaryOf.Category
                        ? Value(row.GetValue<bool>(name) ? bool.TrueString : bool.FalseString)
                        : Ranged(row.GetValue<bool>(name) ? 1 : 0);
                if (clr == typeof(string))
                    return row => Text(row.GetValue<string>(name));
            }
            else if (clr == typeof(float))
            {
                return row => Norm(row.GetValue<float[]>(name));
            }

            return row => Other(LateValue.Of(row, name));
        }

        private int Ranged(double number)
        {
            int range = Array.BinarySearch(_edges, number);
            return range >= 0 ? range : ~range;
        }

        private int Value(ReadOnlySpan<char> value)
            => _values.TryGetValue(value, out int at) ? at : Reference.Values.Count; // all others

        private int Number(double number)
        {
            if (double.IsNaN(number))
                return Missing;
            return Reference.Of == SummaryOf.Category
                ? Value(number.ToString(CultureInfo.InvariantCulture))
                : Ranged(number);
        }

        private int Whole(int number)
        {
            if (Reference.Of != SummaryOf.Category)
                return Ranged(number);
            Span<char> written = stackalloc char[11];
            number.TryFormat(written, out int length, provider: CultureInfo.InvariantCulture);
            return Value(written[..length]);
        }

        private int Text(string? text)
        {
            if (string.IsNullOrEmpty(text))
                return Missing;
            return Reference.Of == SummaryOf.Category ? Value(text) : Ranged(text.Length);
        }

        private int Norm(float[]? vector)
        {
            if (vector is null)
                return Missing;
            double sum = 0;
            foreach (float x in vector)
                sum += (double)x * x;
            return Ranged(Math.Sqrt(sum));
        }

        private int Other(object? value) => value switch
        {
            null => Missing,
            float x => Number(x), // the same value may be boxed, such as one that may be missing
            double x => Number(x),
            string text => Text(text),
            float[] vector => Norm(vector),
            byte[] bytes => Ranged(bytes.Length),
            double[] vector => Ranged(Math.Sqrt(vector.Sum(x => x * x))),
            int[] vector => Ranged(Math.Sqrt(vector.Sum(x => (double)x * x))),
            IConvertible x => Reference.Of == SummaryOf.Category
                ? Value(x.ToString(CultureInfo.InvariantCulture))
                : Ranged(x.ToDouble(CultureInfo.InvariantCulture)),
            _ => Missing
        };

        public ColumnSummary Merged()
        {
            long added = 0;
            foreach (ref long count in Counts.AsSpan())
                added += Interlocked.Read(ref count);
            if (added == 0)
                return Reference;

            double missing = Reference.Missing * Reference.Rows + Interlocked.Read(ref Counts[Missing]);
            double there = Reference.Rows + added - missing;
            var shares = new double[Missing];
            for (int i = 0; i < Missing; i++)
            {
                double held = Reference.Shares[i] * (1 - Reference.Missing) * Reference.Rows + Interlocked.Read(ref Counts[i]);
                shares[i] = there <= 0 ? Reference.Shares[i] : held / there;
            }

            long rows = Reference.Rows + added;
            return Reference with { Rows = rows, Missing = missing / rows, Shares = shares };
        }

        public ColumnDrift Judge(DriftOptions options, double z)
        {
            long rows = 0;
            foreach (ref long count in Counts.AsSpan())
                rows += Interlocked.Read(ref count);

            double divergence = 0;
            int bins = 0;
            for (int i = 0; i < Counts.Length && rows > 0; i++)
            {
                double before = i == Missing ? Reference.Missing : Reference.Shares[i] * (1 - Reference.Missing);
                double now = (double)Interlocked.Read(ref Counts[i]) / rows;
                double mean = (before + now) / 2;
                if (mean == 0)
                    continue;
                bins++;
                if (before > 0)
                    divergence += before / 2 * Math.Log(before / mean);
                if (now > 0)
                    divergence += now / 2 * Math.Log(now / mean);
            }

            // Between two samples of one spread, 8 · divergence / (1/n + 1/m) is close to a chi-square with a degree of
            // freedom for each range but one.
            double chance = rows == 0 || bins < 2
                ? 0
                : Statistics.ChiSquareQuantile(bins - 1, z) * (1.0 / rows + 1.0 / Reference.Rows) / 8;
            double distance = Distance(divergence);
            var state = rows < Math.Max(1, options.MinRows) ? DriftState.TooFewRows
                : distance >= options.Threshold && divergence > chance ? DriftState.Drifted
                : DriftState.Steady;
            return new(
                Reference.Column, Reference.Output, rows, distance, Distance(chance),
                rows == 0 ? 0 : (double)Interlocked.Read(ref Counts[Missing]) / rows, Reference.Missing, state);

            static double Distance(double nats) => Math.Sqrt(Math.Clamp(nats / Math.Log(2), 0, 1));
        }
    }
}

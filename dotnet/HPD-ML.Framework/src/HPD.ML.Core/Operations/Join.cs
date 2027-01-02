namespace HPD.ML.Core;

using HPD.ML.Abstractions;

/// <summary>
/// A column of the left side and the one of the right side that must be equal. A name alone is the same on both sides.
/// </summary>
public readonly record struct JoinKey(string Left, string Right)
{
    /// <summary>Two columns of one type, which C# checks. Columns called differently are named this way.</summary>
    public static JoinKey Of<T>(ColumnName<T> left, ColumnName<T> right) => new(left.Name, right.Name);

    public static implicit operator JoinKey(string column) => new(column, column);
    public static implicit operator JoinKey(Expr column) => new(Name(column), Name(column));
    public static implicit operator JoinKey((string Left, string Right) pair) => new(pair.Left, pair.Right);

    private static string Name(Expr column) => column is IColumnName named ? named.Name
        : throw new ArgumentException($"A join is on columns, not on '{column}'. Compute it as a column first.");
}

public enum JoinKind { Inner, Left, Full, Semi, Anti }

/// <summary>Joins of two tables on equal keys.</summary>
/// <remarks>
/// <para>Keys are compared as <see cref="Keys"/> says: NaN equals NaN, and a missing key matches nothing. The two
/// columns of a key have one type, except that text and categories can be matched.</para>
/// <para>The rows come in the order of the left side, and where a row matches several, those come in the order of the
/// right side. A full join gives the rows of the right side that matched nothing after them, in their order.</para>
/// <para>The result has the columns of the left side, then those of the right side without its keys: in a full join
/// the left side's key columns hold the right side's keys in the rows that only it has. Two columns of one name are an
/// error; rename or select first. A result has no type of its own in C#, so names are checked when the join is made,
/// not when the program is built.</para>
/// <para>The right side is held in memory, within the budget of the pool that the join is read with; a join that does
/// not fit throws a <see cref="MemoryBudgetException"/>. The left side may be larger than memory: the answer is written
/// to disk where it does not fit. Put the smaller table on the right.</para>
/// </remarks>
public static class JoinExtensions
{
    extension(IDataHandle data)
    {
        /// <summary>
        /// Adds the columns of <paramref name="table"/>, which has at most one row for each key: every row of this data
        /// stays, once and in its place, and one without a match has missing values. Two rows of the table with one key
        /// are an error.
        /// </summary>
        public IDataHandle Lookup(IDataHandle table, params ReadOnlySpan<JoinKey> on)
            => new JoinNode(data, table, JoinKind.Left, [.. on], lookup: true);

        public IDataHandle Lookup(IDataHandle table, JoinKey on) => new JoinNode(data, table, JoinKind.Left, [on], lookup: true);

        public IDataHandle Join(IDataHandle right, JoinKind kind, params ReadOnlySpan<JoinKey> on)
            => new JoinNode(data, right, kind, [.. on], lookup: false);

        /// <summary>A row for each pair of rows with equal keys.</summary>
        public IDataHandle InnerJoin(IDataHandle right, params ReadOnlySpan<JoinKey> on) => data.Join(right, JoinKind.Inner, on);
        public IDataHandle InnerJoin(IDataHandle right, JoinKey on) => data.Join(right, JoinKind.Inner, on);

        /// <summary>As an inner join, and the rows of the left side that match nothing.</summary>
        public IDataHandle LeftJoin(IDataHandle right, params ReadOnlySpan<JoinKey> on) => data.Join(right, JoinKind.Left, on);
        public IDataHandle LeftJoin(IDataHandle right, JoinKey on) => data.Join(right, JoinKind.Left, on);

        /// <summary>As a left join, and the rows of the right side that match nothing.</summary>
        public IDataHandle FullJoin(IDataHandle right, params ReadOnlySpan<JoinKey> on) => data.Join(right, JoinKind.Full, on);
        public IDataHandle FullJoin(IDataHandle right, JoinKey on) => data.Join(right, JoinKind.Full, on);

        /// <summary>The rows that match a row of the right side, once each, without its columns.</summary>
        public IDataHandle SemiJoin(IDataHandle right, params ReadOnlySpan<JoinKey> on) => data.Join(right, JoinKind.Semi, on);
        public IDataHandle SemiJoin(IDataHandle right, JoinKey on) => data.Join(right, JoinKind.Semi, on);

        /// <summary>The rows that match no row of the right side.</summary>
        public IDataHandle AntiJoin(IDataHandle right, params ReadOnlySpan<JoinKey> on) => data.Join(right, JoinKind.Anti, on);
        public IDataHandle AntiJoin(IDataHandle right, JoinKey on) => data.Join(right, JoinKind.Anti, on);
    }
}

internal sealed class JoinNode : OperatorNode
{
    private const int BlockRows = 4096;

    private readonly JoinKind _kind;
    private readonly bool _lookup;
    private readonly string[] _leftKeys, _rightKeys;
    private readonly int[] _carried;                    // the right side's columns that are in the result
    private readonly DataSchema _schema;

    public JoinNode(IDataHandle left, IDataHandle right, JoinKind kind, JoinKey[] on, bool lookup) : base(left, right)
    {
        if (on.Length == 0)
            throw new ArgumentException("A join needs at least one key. Say it with on:.", nameof(on));
        if (!Enum.IsDefined(kind))
            throw new ArgumentOutOfRangeException(nameof(kind));
        (_kind, _lookup) = (kind, lookup);
        _leftKeys = [.. on.Select(k => k.Left)];
        _rightKeys = [.. on.Select(k => k.Right)];
        if (_leftKeys.Distinct().Count() != on.Length)
            throw new ArgumentException("A column of the left side is named twice in on:.", nameof(on));
        DataSchema a = Inputs[0].Schema, b = Inputs[1].Schema;
        foreach (var key in on)
        {
            var type = Field(a, key.Left, "left").Type;
            var other = Field(b, key.Right, "right").Type;
            static bool Textual(DataType t) => t.Kind is DataKind.Text or DataKind.Categorical;
            if (type.Kind is DataKind.Sparse or DataKind.Large)
                throw new InvalidOperationException($"Column '{key.Left}' holds {type}, which cannot be a key.");
            if (!type.Equals(other) && !(Textual(type) && Textual(other) && kind != JoinKind.Full))
                throw new InvalidOperationException(
                    $"The key '{key.Left}' holds {type} on the left and {other} on the right" +
                    (Textual(type) && Textual(other) ? ", and a full join puts both in one column. " : ". ") +
                    "Give it one type in both.");
        }

        if (kind is JoinKind.Semi or JoinKind.Anti)
        {
            _carried = [];
            _schema = a;
            return;
        }
        _carried = [.. Enumerable.Range(0, b.Count).Where(i => !b[i].IsHidden && !_rightKeys.Contains(b[i].Name))];
        foreach (int i in _carried)
            if (a.Find(b[i].Name) is not null)
                throw new InvalidOperationException(
                    $"Both sides have a column '{b[i].Name}'. Rename one, or select it away, before joining.");
        _schema = new([.. a.Fields, .. _carried.Select(i => b[i])]) { Level = a.Level };

        static DataField Field(DataSchema schema, string name, string side) => schema.Find(name) ?? throw new InvalidOperationException(
            $"The {side} side has no column '{name}' to join on. Its columns are: {string.Join(", ", schema.Fields.Select(f => f.Name))}.");
    }

    public override DataSchema Schema => _schema;
    public override long? RowCount => _lookup ? Inputs[0].RowCount ?? base.RowCount : base.RowCount;

    internal override string Settings => $"{_kind} {_lookup} {string.Join('|', _leftKeys)} {string.Join('|', _rightKeys)}";

    protected override async ValueTask<ScanNode> PrepareAsync(BatchPool pool, CancellationToken ct)
    {
        var result = new SpillTable(Schema, pool: pool);
        try
        {
            using var right = new Right(this, pool);
            await right.ReadAsync(ct).ConfigureAwait(false);
            await ProbeAsync(right, result, pool, ct).ConfigureAwait(false);
            return result;
        }
        catch (MemoryBudgetException error)
        {
            result.Dispose();
            throw new MemoryBudgetException(
                "The join does not fit in memory: its right side is held in memory, and a join that spills to disk " +
                "is not built yet (stage C of the table operations). Put the smaller table on the right, select fewer " +
                "of its columns, filter it first, or raise the pool's Budget. " + error.Message);
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }

    /// <summary>The right side in memory: its keys, and where there are columns to add, its rows by key.</summary>
    private sealed class Right(JoinNode join, BatchPool pool) : IDisposable
    {
        private readonly List<int> _keyOfRow = [];
        private readonly MemoryReservation _memory = pool.Reserve();
        private long _reserved;

        public List<ColumnBatch> Batches { get; } = [];     // the carried columns
        public List<ColumnBatch> KeyBatches { get; } = [];  // for a full join, the key columns by the keys' order
        public KeyTable Table { get; } = new(
            [.. join._rightKeys.Select(name => join.Inputs[1].Schema[name].Type)], missingMatches: false, pool);

        // The rows of key k are Rows[Starts[k] .. Starts[k + 1]], in the order of the right side.
        public int[] Starts { get; private set; } = [0];
        public long[] Rows { get; private set; } = [];
        public long Count { get; private set; }

        private bool Needed => join._kind is not (JoinKind.Semi or JoinKind.Anti);

        public async ValueTask ReadAsync(CancellationToken ct)
        {
            var schema = join.Inputs[1].Schema;
            string[] names = [.. join._rightKeys.Concat(Needed ? join._carried.Select(i => schema[i].Name) : []).Distinct()];
            var carried = new DataSchema(join._carried.Select(i => schema[i]));
            // A full join puts them in the left side's columns, under their names.
            var keyed = join._kind != JoinKind.Full ? null : new DataSchema(
                join._leftKeys.Select((name, k) => new DataField(name, schema[join._rightKeys[k]].Type)));
            await using var reader = join.Inputs[1].Read(new() { Columns = names, Pool = pool });
            long held = 0;
            while (await reader.NextAsync(ct).ConfigureAwait(false) is { } batch)
                using (batch)
                {
                    ct.ThrowIfCancellationRequested();
                    var keys = Array.ConvertAll(join._rightKeys, name => batch[name]);
                    int before = Table.Count;
                    var numbers = Table.Add(keys);
                    if (join._lookup)
                        CheckOnce(keys, numbers, before);
                    if (keyed is not null)
                    {
                        var copy = new ColumnBatch(keyed, keys.Select(k => k.Retain()).ToArray(), batch.Rows);
                        KeyBatches.Add(copy);
                        held += Unpooled(copy);
                    }
                    if (Needed)
                    {
                        var columns = join._carried.Select(i => batch[schema[i].Name].Retain()).ToArray();
                        var kept = new ColumnBatch(carried, columns, batch.Rows, sources: batch.Sources);
                        Batches.Add(kept);
                        _keyOfRow.AddRange(numbers);
                        held += Unpooled(kept) + batch.Rows * 16L;
                    }
                    Count += batch.Rows;
                    Reserve(held + Table.Bytes);
                }
            if (Needed)
                Group();
        }

        private void Reserve(long bytes)
        {
            if (bytes <= _reserved)
                return;
            _memory.Grow(bytes - _reserved);
            _reserved = bytes;
        }

        // Rows that are not in the pool's memory, such as a table's, count against the budget all the same.
        private static long Unpooled(ColumnBatch batch)
        {
            var blocks = new HashSet<Block>();
            long bytes = 0;
            for (int c = 0; c < batch.Schema.Count; c++)
            {
                var column = batch[c];
                column.PoolMemory(blocks);
                if (ColumnData.FixedRowBytes(column.Type) is { } width)
                    bytes += width * column.Length;
                else
                    for (int row = 0; row < column.Length; row++)
                        bytes += column.RowBytes(row);
            }
            return Math.Max(0, bytes - blocks.Sum(b => (long)b.Size));
        }

        private void CheckOnce(ColumnData[] keys, int[] numbers, int before)
        {
            // New keys are numbered in the order of their rows; any other number has been there already.
            int next = before;
            for (int row = 0; row < numbers.Length; row++)
                if (numbers[row] == next)
                    next++;
                else if (numbers[row] >= 0)
                    throw new InvalidOperationException(
                        "A lookup takes one row of the table for each key, but " +
                        string.Join(", ", keys.Select((k, i) => $"{join._rightKeys[i]} = {k.GetValue(row)}")) +
                        " is there more than once. Make the table's keys unique, such as by grouping, or use LeftJoin.");
        }

        private void Group()
        {
            var starts = new int[Table.Count + 1];
            foreach (int key in _keyOfRow)
                if (key >= 0)
                    starts[key + 1]++;
            for (int k = 1; k < starts.Length; k++)
                starts[k] += starts[k - 1];
            var rows = new long[starts[^1]];
            var next = starts[..^1];
            for (int row = 0; row < _keyOfRow.Count; row++)
                if (_keyOfRow[row] is >= 0 and var key)
                    rows[next[key]++] = row;
            (Starts, Rows) = (starts, rows);
        }

        public void Dispose()
        {
            foreach (var batch in Batches.Concat(KeyBatches))
                batch.Dispose();
            Table.Dispose();
            _memory.Dispose();
        }
    }

    private async ValueTask ProbeAsync(Right right, SpillTable result, BatchPool pool, CancellationToken ct)
    {
        var left = Inputs[0].Schema;
        bool[]? matched = _kind == JoinKind.Full ? new bool[right.Count] : null;
        // Where the right side has no batch, its columns are still needed, for missing values.
        using var none = right.Batches.Count == 0 ? Missing([.. _carried.Select(i => Inputs[1].Schema[i])], pool) : null;
        IReadOnlyList<ColumnBatch> others = none is null ? right.Batches : [none];

        var rows = new List<int>(BlockRows);
        var places = new List<long>(BlockRows);
        var sources = new List<SourceRow>(BlockRows);
        SourceRow last = new(-1, -1);
        int output = 0;

        await using var reader = Inputs[0].Read(new() { Pool = pool });
        while (await reader.NextAsync(ct).ConfigureAwait(false) is { } batch)
            using (batch)
            {
                var keys = right.Table.Find(Array.ConvertAll(_leftKeys, name => batch[name]));
                for (int row = 0; row < batch.Rows; row++)
                {
                    int key = keys[row];
                    switch (_kind)
                    {
                        case JoinKind.Semi or JoinKind.Anti:
                            if (key >= 0 == (_kind == JoinKind.Semi))
                                Add(batch, row, -1);
                            break;
                        default:
                            if (key < 0)
                            {
                                if (_kind != JoinKind.Inner)
                                    Add(batch, row, -1);
                                break;
                            }
                            for (int at = right.Starts[key]; at < right.Starts[key + 1]; at++)
                            {
                                if (matched is not null)
                                    matched[right.Rows[at]] = true;
                                Add(batch, row, right.Rows[at]);
                            }
                            break;
                    }
                }
                Flush(batch);
                ct.ThrowIfCancellationRequested();
            }

        if (matched is not null)
            AddRightOnly(right, others, matched, result, pool, ct);

        void Add(ColumnBatch batch, int row, long place)
        {
            var source = batch.Sources[row];
            // Several rows made from one source row are told apart by their number.
            if (_kind is JoinKind.Inner or JoinKind.Left or JoinKind.Full && !_lookup)
            {
                output = source.Source == last.Source && source.Row == last.Row ? output + 1 : 0;
                last = source;
                source = source with { Output = output };
            }
            rows.Add(row);
            places.Add(place);
            sources.Add(source);
            if (rows.Count == BlockRows)
                Flush(batch);
        }

        void Flush(ColumnBatch batch)
        {
            if (rows.Count == 0)
                return;
            var columns = new List<ColumnData>(Schema.Count);
            try
            {
                var at = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(rows);
                bool all = rows.Count == batch.Rows && rows[0] == 0 && rows[^1] == batch.Rows - 1 && InOrder(at);
                for (int c = 0; c < left.Count; c++)
                    columns.Add(all ? batch[c].Retain() : batch[c].Gather(at, pool));
                if (_carried.Length > 0)
                {
                    var picked = ColumnBatch.Gather(others, System.Runtime.InteropServices.CollectionsMarshal.AsSpan(places), pool: pool);
                    for (int c = 0; c < _carried.Length; c++)
                        columns.Add(picked[c]);
                }
            }
            catch
            {
                foreach (var column in columns)
                    column.Dispose();
                throw;
            }
            result.Add(new(Schema, columns.ToArray(), rows.Count,
                sources: RowPositions.From(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(sources))));
            rows.Clear();
            places.Clear();
            sources.Clear();
        }

        static bool InOrder(ReadOnlySpan<int> rows)
        {
            for (int i = 0; i < rows.Length; i++)
                if (rows[i] != i)
                    return false;
            return true;
        }
    }

    private void AddRightOnly(Right right, IReadOnlyList<ColumnBatch> batches, bool[] matched, SpillTable result,
        BatchPool pool, CancellationToken ct)
    {
        var left = Inputs[0].Schema;
        var places = new List<long>(BlockRows);
        for (long row = 0; row < matched.Length; row++)
        {
            if (matched[row])
                continue;
            places.Add(row);
            if (places.Count == BlockRows)
                Flush();
        }
        Flush();

        void Flush()
        {
            if (places.Count == 0)
                return;
            ct.ThrowIfCancellationRequested();
            var at = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(places);
            var columns = new List<ColumnData>(Schema.Count);
            try
            {
                var keys = ColumnBatch.Gather(right.KeyBatches, at, pool: pool);
                var missing = new int[places.Count];
                missing.AsSpan().Fill(-1);
                for (int c = 0; c < left.Count; c++)
                {
                    int key = left[c].IsHidden ? -1 : Array.IndexOf(_leftKeys, left[c].Name);
                    if (key >= 0)
                        columns.Add(keys[key].Retain());
                    else
                    {
                        using var none = EmptyColumns.Of(left[c].Type, pool);
                        columns.Add(none.Gather(missing, pool));
                    }
                }
                keys.Dispose();
                if (_carried.Length > 0)
                {
                    var picked = ColumnBatch.Gather(batches, at, pool: pool);
                    for (int c = 0; c < _carried.Length; c++)
                        columns.Add(picked[c]);
                }
            }
            catch
            {
                foreach (var column in columns)
                    column.Dispose();
                throw;
            }
            var sources = new SourceRow[places.Count];
            for (int i = 0; i < sources.Length; i++)
                sources[i] = new(-1, -1, checked((int)places[i]));
            result.Add(new(Schema, columns.ToArray(), places.Count, sources: RowPositions.From(sources)));
            places.Clear();
        }
    }

    private static ColumnBatch Missing(DataField[] fields, BatchPool pool)
        => new(new DataSchema(fields), fields.Select(f => EmptyColumns.Of(f.Type, pool)).ToArray(), 0);
}

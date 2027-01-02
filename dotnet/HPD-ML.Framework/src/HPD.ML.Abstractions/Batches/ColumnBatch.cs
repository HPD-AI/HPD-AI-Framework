namespace HPD.ML.Abstractions;

/// <summary>Where a row came from: which source, such as a file, and its number there. (-1, -1) for a row from nowhere.</summary>
/// <param name="Output">
/// Which of the rows made from that source row this is, from 0, where a step makes several, such as one for each value of
/// a list; 0 otherwise.
/// </param>
[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Auto)]
public readonly record struct SourceRow(int Source, long Row, int Output = 0);

/// <summary>Where each row of a batch came from.</summary>
public sealed class RowPositions
{
    private readonly SourceRow[]? _rows;     // null for rows that follow one another
    private readonly SourceRow _first;

    private RowPositions(SourceRow[]? rows, SourceRow first, int count) => (_rows, _first, Count) = (rows, first, count);

    public static RowPositions Range(int source, long firstRow, int count) => new(null, new(source, firstRow), count);
    public static RowPositions From(params ReadOnlySpan<SourceRow> rows) => new(rows.ToArray(), default, rows.Length);

    public int Count { get; }

    public SourceRow this[int row]
    {
        get
        {
            if ((uint)row >= (uint)Count)
                throw new ArgumentOutOfRangeException(nameof(row), row, $"There are {Count} rows.");
            return _rows is null ? _first with { Row = _first.Row + row } : _rows[row];
        }
    }

    /// <summary>These positions, without a copy: do not change the array afterwards.</summary>
    internal static RowPositions Own(SourceRow[] rows) => new(rows, default, rows.Length);

    internal RowPositions Slice(int start, int count)
        => _rows is null ? Range(_first.Source, _first.Row + start, count) : From(_rows.AsSpan(start, count));
}

/// <summary>
/// Rows as typed columns. Disposing a batch returns its memory to the pool early, so that a pass reuses it; one that is
/// never disposed is collected. <see cref="Slice"/> and <see cref="Retain"/> are further batches with their own hold on
/// the same memory.
/// </summary>
public sealed class ColumnBatch : IDisposable
{
    private readonly ColumnData[] _columns;
    private bool _disposed;
    private bool _kept;

    /// <summary>A batch of these columns, which it now owns, even if this throws.</summary>
    /// <param name="rows">Needed only where there are no columns.</param>
    public ColumnBatch(DataSchema schema, ReadOnlySpan<ColumnData> columns, int? rows = null, long sequence = 0, RowPositions? sources = null)
    {
        _columns = columns.ToArray();
        Schema = schema;
        Rows = rows ?? (_columns.Length > 0 ? _columns[0].Length : 0);
        Sequence = sequence;
        Sources = sources ?? RowPositions.Range(0, 0, Rows);
        string? problem = _columns.Length != schema.Count ? $"The schema has {schema.Count} columns, but {_columns.Length} were given."
            : Sources.Count != Rows ? $"There are positions for {Sources.Count} rows of {Rows}."
            : null;
        for (int i = 0; problem is null && i < _columns.Length; i++)
            problem = !_columns[i].Type.Equals(schema[i].Type) ? $"Column '{schema[i].Name}' holds {_columns[i].Type}, but the schema says {schema[i].Type}."
                : _columns[i].Length != Rows ? $"Column '{schema[i].Name}' has {_columns[i].Length} rows, but the batch has {Rows}."
                : null;
        if (problem is not null)
        {
            Dispose();
            throw new ArgumentException(problem);
        }
    }

    public DataSchema Schema { get; }
    public int Rows { get; }
    /// <summary>The order of batches, whoever computes them.</summary>
    public long Sequence { get; }
    public RowPositions Sources { get; }

    /// <summary>A column by position or name. It belongs to the batch: do not dispose it.</summary>
    public ColumnData this[int column]
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _columns[column];
        }
    }

    public ColumnData this[string name] => this[Schema.IndexOf(name)];

    public Column<T> Column<T>(ColumnName<T> name) where T : unmanaged => this[name.Name].Column<T>();
    public Column<T> Column<T>(ColumnName<T[]> name) where T : unmanaged => this[name.Name].Column<T>();
    public Column<T> Column<T>(string name) where T : unmanaged => this[name].Column<T>();
    public SparseColumn<T> Column<T>(ColumnName<Sparse<T>> name) where T : unmanaged => this[name.Name].Sparse<T>();
    public TextColumn Column(ColumnName<string> name) => this[name.Name].Text();
    public TextColumn Column(ColumnName<byte[]> name) => this[name.Name].Text();
    public CategoricalColumn Column(ColumnName<Category> name) => this[name.Name].Categorical();
    public TypedColumn<DateTime> Column(ColumnName<DateTime> name) => this[name.Name].Typed<DateTime>();
    public TypedColumn<DateOnly> Column(ColumnName<DateOnly> name) => this[name.Name].Typed<DateOnly>();
    public TypedColumn<TimeOnly> Column(ColumnName<TimeOnly> name) => this[name.Name].Typed<TimeOnly>();
    public TypedColumn<decimal> Column(ColumnName<decimal> name) => this[name.Name].Typed<decimal>();
    public TypedColumn<Guid> Column(ColumnName<Guid> name) => this[name.Name].Typed<Guid>();

    public ColumnBatch Retain() => Slice(0, Rows);

    /// <summary>These rows in ordinary memory, which disposing leaves alone. See <see cref="ColumnData.Keep"/>.</summary>
    internal ColumnBatch Keep(Dictionary<Block, Block> moved)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return new(Schema, Array.ConvertAll(_columns, c => c.Keep(moved)), Rows, Sequence, Sources) { _kept = true };
    }

    public ColumnBatch Slice(int start, int rows)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (start < 0 || rows < 0 || start > Rows - rows)
            throw new ArgumentOutOfRangeException(nameof(start), $"Rows {start} to {(long)start + rows} are not within the {Rows} rows.");
        return new(Schema, Array.ConvertAll(_columns, c => c.Slice(start, rows)), rows, Sequence, Sources.Slice(start, rows));
    }

    /// <summary>A batch of some of the columns, sharing their memory.</summary>
    public ColumnBatch Select(params ReadOnlySpan<string> names)
    {
        var fields = new DataField[names.Length];
        var columns = new ColumnData[names.Length];
        for (int i = 0; i < names.Length; i++)
        {
            int index = Schema.IndexOf(names[i]);
            fields[i] = Schema[index];
            columns[i] = this[index].Retain();
        }
        return new(new DataSchema(fields), columns, Rows, Sequence, Sources);
    }

    /// <summary>A batch of the rows at <paramref name="indices"/>, in that order. -1 gives a row of missing values.</summary>
    public ColumnBatch Gather(ReadOnlySpan<int> indices, BatchPool? pool = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var picks = new Pick[indices.Length];
        for (int i = 0; i < picks.Length; i++)
        {
            if (indices[i] < -1 || indices[i] >= Rows)
                throw new ArgumentOutOfRangeException(nameof(indices), $"Index {indices[i]} is not a row of {Rows}, nor -1 for missing values.");
            picks[i] = new(0, indices[i]);
        }
        return Gather([this], picks, Sequence, pool ?? BatchPool.Shared);
    }

    /// <summary>
    /// A batch of rows taken from several batches of one schema, numbered as if they followed one another. -1 gives a
    /// row of missing values.
    /// </summary>
    public static ColumnBatch Gather(IReadOnlyList<ColumnBatch> batches, ReadOnlySpan<long> indices, long sequence = 0, BatchPool? pool = null)
    {
        if (batches.Count == 0)
            throw new ArgumentException("There are no batches to gather from.");
        var starts = new long[batches.Count + 1];
        for (int b = 0; b < batches.Count; b++)
        {
            if (batches[b].Schema.Count != batches[0].Schema.Count
                || batches[b].Schema.Fields.Zip(batches[0].Schema.Fields).Any(p => p.First.Name != p.Second.Name))
                throw new ArgumentException("The batches have different columns; rows can be gathered from one schema only.");
            starts[b + 1] = starts[b] + batches[b].Rows;
        }
        var picks = new Pick[indices.Length];
        for (int i = 0; i < picks.Length; i++)
        {
            long index = indices[i];
            if (index < -1 || index >= starts[^1])
                throw new ArgumentOutOfRangeException(nameof(indices), $"Index {index} is not a row of {starts[^1]}, nor -1 for missing values.");
            if (index < 0)
            {
                picks[i] = new(0, -1);
                continue;
            }
            // The last batch that starts at or before the row; empty ones share their start with the next.
            int low = 0, high = batches.Count - 1;
            while (low < high)
            {
                int middle = (low + high + 1) / 2;
                if (starts[middle] <= index)
                    low = middle;
                else
                    high = middle - 1;
            }
            picks[i] = new(low, (int)(index - starts[low]));
        }
        return Gather([.. batches], picks, sequence, pool ?? BatchPool.Shared);
    }

    private static ColumnBatch Gather(ColumnBatch[] batches, ReadOnlySpan<Pick> picks, long sequence, BatchPool pool)
    {
        var schema = batches[0].Schema;
        var columns = new List<ColumnData>(schema.Count);
        try
        {
            for (int c = 0; c < schema.Count; c++)
                columns.Add(ColumnData.Gather(Array.ConvertAll(batches, b => b[c]), picks, pool));
        }
        catch
        {
            foreach (var column in columns)
                column.Dispose();
            throw;
        }
        var sources = new SourceRow[picks.Length];
        for (int i = 0; i < picks.Length; i++)
            sources[i] = picks[i].Row < 0 ? new(-1, -1) : batches[picks[i].Source].Sources[picks[i].Row];
        return new(schema, System.Runtime.InteropServices.CollectionsMarshal.AsSpan(columns), picks.Length, sequence,
            RowPositions.From(sources));
    }

    /// <summary>
    /// Rows of many batches of one schema, for one who gathers from them again and again: what does not depend on the
    /// rows is made once, and each row says its batch. It does not hold the batches.
    /// </summary>
    internal sealed class Gatherer
    {
        private readonly DataSchema _schema;
        private readonly ColumnData[][] _columns;
        private readonly RowPositions[] _sources;

        public Gatherer(IReadOnlyList<ColumnBatch> batches)
        {
            _schema = batches[0].Schema;
            _columns = new ColumnData[_schema.Count][];
            for (int c = 0; c < _columns.Length; c++)
            {
                _columns[c] = new ColumnData[batches.Count];
                for (int b = 0; b < batches.Count; b++)
                    _columns[c][b] = batches[b][c];
            }
            _sources = new RowPositions[batches.Count];
            for (int b = 0; b < batches.Count; b++)
                _sources[b] = batches[b].Sources;
        }

        /// <summary>A batch of these rows. Several threads may ask at once.</summary>
        public ColumnBatch Gather(ReadOnlySpan<Pick> picks, long sequence, BatchPool pool)
        {
            var columns = new ColumnData[_columns.Length];
            try
            {
                for (int c = 0; c < columns.Length; c++)
                    columns[c] = ColumnData.Gather(_columns[c], picks, pool);
            }
            catch
            {
                foreach (var column in columns)
                    column?.Dispose();
                throw;
            }
            var sources = new SourceRow[picks.Length];
            for (int i = 0; i < picks.Length; i++)
                sources[i] = picks[i].Row < 0 ? new(-1, -1) : _sources[picks[i].Source][picks[i].Row];
            return new(_schema, columns, picks.Length, sequence, RowPositions.Own(sources));
        }
    }

    /// <summary>A batch of the rows for which the condition is true; not those for which it is false or missing.</summary>
    public ColumnBatch Where(Expr<bool> condition, BatchPool? pool = null)
    {
        using var result = condition.Evaluate(this, pool);
        var column = result.Column<bool>();
        var values = column.Values;
        var valid = column.Validity;
        var kept = new int[Rows];
        int count = 0;
        for (int row = 0; row < values.Length; row++)
            if (values[row] && valid[row])
                kept[count++] = row;
        return count == Rows ? Retain() : Gather(kept.AsSpan(0, count), pool);
    }

    public void Dispose()
    {
        if (_kept || _disposed)
            return;
        _disposed = true;
        foreach (var column in _columns)
            column.Dispose();
    }
}

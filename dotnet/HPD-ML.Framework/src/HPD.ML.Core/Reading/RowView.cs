namespace HPD.ML.Core;

using HPD.ML.Abstractions;

/// <summary>One row of a batch, for your own code. It is a view: nothing is allocated for it.</summary>
public readonly ref struct RowView
{
    private readonly ColumnBatch _batch;
    private readonly int _row;

    internal RowView(ColumnBatch batch, int row) => (_batch, _row) = (batch, row);

    public DataSchema Schema => _batch.Schema;
    public SourceRow Source => _batch.Sources[_row];
    public bool IsMissing(string column) => _batch[column].IsMissing(_row);
    public bool IsMissing<T>(ColumnName<T> column) => IsMissing(column.Name);

    /// <summary>The number, date, time, decimal or UUID of a column.</summary>
    /// <exception cref="InvalidOperationException">The value is missing.</exception>
    public T Get<T>(ColumnName<T> column) where T : unmanaged
        => TryGet(column, out var value) ? value : throw Missing(column.Name);

    /// <summary>False if the value is missing.</summary>
    public bool TryGet<T>(ColumnName<T> column, out T value) where T : unmanaged
    {
        var data = _batch[column.Name];
        value = data.Type.Kind == ColumnData.KindOf<T>() ? data.Typed<T>()[_row] : data.Column<T>()[_row];
        return !data.IsMissing(_row);
    }

    /// <summary>The text, or null if it is missing.</summary>
    public string? Get(ColumnName<string> column) => _batch.Column(column).GetString(_row);

    /// <summary>The category's value, or null if it is missing.</summary>
    public string? Get(ColumnName<Category> column) => _batch.Column(column)[_row];

    public byte[]? Get(ColumnName<byte[]> column)
    {
        var bytes = _batch.Column(column);
        return bytes.Validity[_row] ? bytes[_row].ToArray() : null;
    }

    /// <summary>The values of a vector; a missing element is 0.</summary>
    /// <exception cref="InvalidOperationException">The vector is missing.</exception>
    public ReadOnlySpan<T> Get<T>(ColumnName<T[]> column) where T : unmanaged
        => _batch[column.Name].IsMissing(_row) ? throw Missing(column.Name) : _batch.Column(column).Row(_row);

    private InvalidOperationException Missing(string column)
        => new($"Row {Source.Row} has no value in column '{column}'. Ask with IsMissing or TryGet first, or filter such rows out.");
}

/// <summary>The rows of data, one by one.</summary>
public readonly struct RowSequence
{
    private readonly IDataHandle _data;
    private readonly ReadOptions _options;

    internal RowSequence(IDataHandle data, ReadOptions options) => (_data, _options) = (data, options);

    public Enumerator GetEnumerator() => new(_data.Batches(_options).GetEnumerator());

    public struct Enumerator : IDisposable
    {
        private readonly IEnumerator<ColumnBatch> _batches;
        private ColumnBatch? _batch;
        private int _row;

        internal Enumerator(IEnumerator<ColumnBatch> batches) => _batches = batches;

        public readonly RowView Current => new(_batch ?? throw new InvalidOperationException("Call MoveNext first."), _row);

        public bool MoveNext()
        {
            while (_batch is null || ++_row >= _batch.Rows)
            {
                _batch?.Dispose();
                _batch = null;
                if (!_batches.MoveNext())
                    return false;
                (_batch, _row) = (_batches.Current, -1);
            }
            return true;
        }

        public void Dispose()
        {
            _batch?.Dispose();
            _batch = null;
            _batches.Dispose();
        }
    }
}

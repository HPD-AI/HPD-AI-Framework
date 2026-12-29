using System.Numerics;
using System.Numerics.Tensors;
using System.Runtime.CompilerServices;
using HPD.ML.Abstractions;
using HPD.ML.Core;

namespace HPD.ML.TimeSeries;

/// <summary>
/// Adapts an IScanTransform&lt;TState&gt; into an ITransform by managing state internally.
/// The DataHandle returned by Apply() processes rows sequentially, maintaining state.
/// </summary>
public sealed class ScanTransformAdapter<TState> : IScanning, IRequiresColumns, IProvidesSessions
{
    private readonly IScanTransform<TState> _scan;

    public IScanTransform<TState> Scan => _scan;

    public ScanTransformAdapter(IScanTransform<TState> scan) => _scan = scan;

    public TransformProperties Properties => _scan.Properties;

    IEnumerable<ColumnRequirement> IRequiresColumns.RequiredColumns
        => (_scan as IRequiresColumns)?.RequiredColumns ?? [];

    public ISchema GetOutputSchema(ISchema inputSchema) => _scan.GetOutputSchema(inputSchema);

    public IReadOnlyList<string> OperationNames => (_scan as IProvidesOperations)?.OperationNames ?? [];

    public IReadOnlyList<ModelOperation> Operations(ISchema trainedOn)
        => (_scan as IProvidesOperations)?.Operations(trainedOn) ?? [];

    public IDataHandle Invoke(string operation, IDataHandle rows, IReadOnlyDictionary<string, object> settings)
        => ((IProvidesOperations)_scan).Invoke(operation, rows, settings);

    public IScanning Scanning(string operation, IReadOnlyDictionary<string, object> settings)
        => ((IProvidesSessions)_scan).Scanning(operation, settings);

    public IDataHandle Answer(string operation, IRow? last, long rows)
        => ((IProvidesSessions)_scan).Answer(operation, last, rows);

    public IScanState Start() => _scan.Start();

    public IScanState Resume(System.Buffers.ReadOnlySequence<byte> saved) => _scan.Resume(saved);

    public IDataHandle Apply(IDataHandle input)
        => new ScanDataHandle<TState>(_scan, input);
}

internal sealed class ScanDataHandle<TState> : IDataHandle
{
    private readonly IScanTransform<TState> _scan;
    private readonly IDataHandle _input;

    public ScanDataHandle(IScanTransform<TState> scan, IDataHandle input)
    {
        _scan = scan;
        _input = input;
    }

    public ISchema Schema => _scan.GetOutputSchema(_input.Schema);
    public long? RowCount => _input.RowCount;
    public OrderingPolicy Ordering => OrderingPolicy.StrictlyOrdered;
    public MaterializationCapabilities Capabilities => MaterializationCapabilities.CursorOnly;

    public IRowCursor GetCursor(IEnumerable<string> columnsNeeded)
        => new ScanCursor<TState>(_scan, _input.GetCursor(columnsNeeded));

    public IDataHandle Materialize()
        => new CursorDataHandle(Schema, GetCursor, RowCount, Ordering).Materialize();

    public async IAsyncEnumerable<IRow> StreamRows(
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var allColumns = Schema.Columns.Select(c => c.Name);
        using var cursor = GetCursor(allColumns);
        while (cursor.MoveNext())
        {
            ct.ThrowIfCancellationRequested();
            yield return cursor.Current;
        }
    }

    public bool TryGetColumnBatch<T>(
        string columnName, int startRow, int rowCount,
        out ReadOnlyTensorSpan<T> batch) where T : unmanaged, INumber<T>
    {
        batch = default;
        return false;
    }
}

internal sealed class ScanCursor<TState> : IRowCursor
{
    private readonly IScanTransform<TState> _scan;
    private readonly IRowCursor _inner;
    private TState _state;
    private IRow? _current;

    public ScanCursor(IScanTransform<TState> scan, IRowCursor inner)
    {
        _scan = scan;
        _inner = inner;
        _state = scan.InitializeState();
    }

    public IRow Current => _current ?? throw new InvalidOperationException("Call MoveNext first.");

    public bool MoveNext()
    {
        if (!_inner.MoveNext()) return false;
        (_state, _current) = _scan.ProcessRow(_state, _inner.Current);
        return true;
    }

    public void Dispose() => _inner.Dispose();
}

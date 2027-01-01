using HPD.ML.Abstractions;
using HPD.ML.Core;

namespace HPD.ML.TimeSeries;

/// <summary>
/// Adapts an IScanTransform&lt;TState&gt; into an ITransform by managing state internally.
/// The data that Apply() gives passes the rows in their stored order through one state.
/// </summary>
public sealed class ScanTransformAdapter<TState> : IScanning, IRequiresColumns, IProvidesSessions
{
    private readonly IScanTransform<TState> _scan;

    public IScanTransform<TState> Scan => _scan;

    public ScanTransformAdapter(IScanTransform<TState> scan) => _scan = scan;

    public TransformProperties Properties => _scan.Properties;

    IEnumerable<ColumnRequirement> IRequiresColumns.RequiredColumns
        => (_scan as IRequiresColumns)?.RequiredColumns ?? [];

    public DataSchema GetOutputSchema(DataSchema inputSchema) => _scan.GetOutputSchema(inputSchema);

    public IReadOnlyList<string> OperationNames => (_scan as IProvidesOperations)?.OperationNames ?? [];

    public IReadOnlyList<ModelOperation> Operations(DataSchema trainedOn)
        => (_scan as IProvidesOperations)?.Operations(trainedOn) ?? [];

    public IDataHandle Invoke(string operation, IDataHandle rows, IReadOnlyDictionary<string, object> settings)
        => ((IProvidesOperations)_scan).Invoke(operation, rows, settings);

    public IScanning Scanning(string operation, IReadOnlyDictionary<string, object> settings)
        => ((IProvidesSessions)_scan).Scanning(operation, settings);

    public IDataHandle Answer(string operation, ColumnBatch? last, long rows)
        => ((IProvidesSessions)_scan).Answer(operation, last, rows);

    public IScanState Start() => _scan.Start();

    public IScanState Resume(System.Buffers.ReadOnlySequence<byte> saved) => _scan.Resume(saved);

    public IDataHandle Apply(IDataHandle input) => input.Scan(this);
}

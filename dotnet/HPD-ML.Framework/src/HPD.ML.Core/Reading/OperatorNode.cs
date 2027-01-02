namespace HPD.ML.Core;

using HPD.ML.Abstractions;

/// <summary>
/// A step of a plan that reads one or more inputs and must see rows before it can give any, such as a sort or a join.
/// The first read prepares its answer, without holding a thread while it waits, and every read after it uses that answer,
/// which is a source of blocks: it can be shuffled, split into parts and resumed.
/// </summary>
/// <remarks>
/// A position is taken up by another process too: the node prepares again and goes on, as long as the inputs and the kind
/// of node are the same. So it must give the same rows, in the same order and in the same blocks, for the same inputs,
/// whatever the memory and the threads.
/// </remarks>
public abstract class OperatorNode : PlanNode
{
    private readonly PlanNode[] _inputs;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile ScanNode? _result;

    protected OperatorNode(params IReadOnlyList<IDataHandle> inputs)
    {
        if (inputs.Count == 0)
            throw new ArgumentException("An operator needs at least one input.", nameof(inputs));
        _inputs = [.. inputs.Select(Of)];
    }

    public sealed override IReadOnlyList<PlanNode> Inputs => _inputs;

    /// <summary>What sets a node apart from another of its kind over the same inputs, such as a join's keys.</summary>
    internal virtual string Settings => "";

    /// <summary>Known once prepared, unless a node can tell before.</summary>
    public override long? RowCount => _result?.RowCount;

    /// <summary>
    /// The answer, as a source of blocks with this node's columns: a <see cref="SpillTable"/> for one that may not fit in
    /// memory. It reads the inputs with <see cref="IDataHandle.Read"/> and awaits them. One that fails or is cancelled is
    /// called again by the next read. Cancellation is seen where it looks, such as between the batches of an input.
    /// </summary>
    protected abstract ValueTask<ScanNode> PrepareAsync(BatchPool pool, CancellationToken ct);

    /// <summary>The answer, prepared once; readers that come meanwhile wait for it.</summary>
    internal async ValueTask<ScanNode> PreparedAsync(BatchPool pool, CancellationToken ct)
    {
        if (_result is { } ready)
            return ready;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_result is null)
            {
                var result = await PrepareAsync(pool, ct).ConfigureAwait(false);
                Schema.CheckSameColumns(result.Schema);
                _result = result;
            }
            return _result;
        }
        finally
        {
            _gate.Release();
        }
    }

    internal ScanNode Prepared => _result!;

    // Of the node and its inputs, not of the answer, whose own identity may not tell them apart. Asked only once
    // prepared: by then the inputs are read, and asking a source cannot block.
    internal override ulong StampIdentity()
    {
        ulong identity = StreamNode.Hash(GetType().FullName! + Settings);
        foreach (var input in _inputs)
            identity = SeededRandom.Key(identity, input.StampIdentity());
        return identity;
    }

    internal override ulong? StampVersion()
    {
        ulong? version = 0;
        foreach (var input in _inputs)
            version = Versions(version, input.StampVersion());
        return version;
    }
}

/// <summary>A read of a plan over an operator, which is prepared at the first batch.</summary>
internal sealed class OperatorReader(PlanNode plan, OperatorNode source, ReadOptions options) : IBatchReader
{
    private PlanReader? _reader;
    private bool _disposed;

    public async ValueTask<ColumnBatch?> NextAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_reader is null)
        {
            await source.PreparedAsync(options.Pool ?? BatchPool.Shared, ct).ConfigureAwait(false);
            _reader = new(plan, options);
        }
        return await _reader.NextAsync(ct).ConfigureAwait(false);
    }

    public ReadPosition Position => _reader?.Position ?? options.From ?? default;

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        if (_reader is not null)
            await _reader.DisposeAsync().ConfigureAwait(false);
    }
}

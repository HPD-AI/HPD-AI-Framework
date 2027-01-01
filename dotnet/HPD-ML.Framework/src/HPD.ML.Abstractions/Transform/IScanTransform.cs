namespace HPD.ML.Abstractions;

using System.Buffers;

/// <summary>
/// A transform that carries state from row to row, whose state can be kept between calls and saved.
/// </summary>
public interface IScanning : ITransform
{
    /// <summary>A state that has seen no row.</summary>
    IScanState Start();

    /// <summary>The state that <see cref="IScanState.Save"/> wrote.</summary>
    /// <exception cref="InvalidOperationException">The bytes are not such a state of this transform.</exception>
    IScanState Resume(ReadOnlySequence<byte> saved);
}

/// <summary>What a transform knows after the rows that it has seen. One thread uses it at a time.</summary>
public interface IScanState
{
    /// <summary>
    /// Takes the next rows, in their order, and gives the answers to them: a batch of as many rows, with the columns of
    /// the output schema, which the caller disposes. The rows given stay the caller's.
    /// </summary>
    ColumnBatch Push(ColumnBatch rows);

    void Save(IBufferWriter<byte> destination);
}

/// <summary>
/// Stateful transform: ordered input, state carried across rows,
/// one output per input. Used for time series, sliding windows,
/// running aggregations.
/// </summary>
public interface IScanTransform<TState> : IScanning
{
    TState InitializeState();

    /// <summary>The state after the rows, and the answers to them, as <see cref="IScanState.Push"/> gives them.</summary>
    (TState NextState, ColumnBatch Output) Process(TState state, ColumnBatch rows);

    /// <summary>Writes and reads the state, so that it can be kept between calls.</summary>
    IStateSerializer<TState> StateSerializer { get; }

    IScanState IScanning.Start() => new ScanState<TState>(this, InitializeState());

    IScanState IScanning.Resume(ReadOnlySequence<byte> saved)
        => new ScanState<TState>(this, StateSerializer.Deserialize(saved));
}

internal sealed class ScanState<TState>(IScanTransform<TState> scan, TState state) : IScanState
{
    private TState _state = state;

    public ColumnBatch Push(ColumnBatch rows)
    {
        (_state, var answers) = scan.Process(_state, rows);
        return answers;
    }

    public void Save(IBufferWriter<byte> destination) => scan.StateSerializer.Serialize(_state, destination);
}

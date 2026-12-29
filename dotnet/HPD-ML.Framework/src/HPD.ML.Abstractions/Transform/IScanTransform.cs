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
    /// <summary>Takes the next row and gives the answer to it.</summary>
    IRow Push(IRow row);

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
    (TState NextState, IRow Output) ProcessRow(TState state, IRow input);

    /// <summary>Writes and reads the state, so that it can be kept between calls.</summary>
    IStateSerializer<TState> StateSerializer { get; }

    IScanState IScanning.Start() => new ScanState<TState>(this, InitializeState());

    IScanState IScanning.Resume(ReadOnlySequence<byte> saved)
        => new ScanState<TState>(this, StateSerializer.Deserialize(saved));
}

internal sealed class ScanState<TState>(IScanTransform<TState> scan, TState state) : IScanState
{
    private TState _state = state;

    public IRow Push(IRow row)
    {
        (_state, var answer) = scan.ProcessRow(_state, row);
        return answer;
    }

    public void Save(IBufferWriter<byte> destination) => scan.StateSerializer.Serialize(_state, destination);
}

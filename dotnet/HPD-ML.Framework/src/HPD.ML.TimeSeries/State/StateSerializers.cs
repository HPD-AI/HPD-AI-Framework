namespace HPD.ML.TimeSeries;

using System.Buffers;
using System.Buffers.Binary;
using HPD.ML.Abstractions;

/// <summary>Writes a state as numbers, and reads it back into a state that the same transform made.</summary>
internal static class StateBytes
{
    public static void Write(this IBufferWriter<byte> to, long value)
    {
        BinaryPrimitives.WriteInt64LittleEndian(to.GetSpan(8), value);
        to.Advance(8);
    }

    public static void Write(this IBufferWriter<byte> to, double value) => to.Write(BitConverter.DoubleToInt64Bits(value));

    public static void Write(this IBufferWriter<byte> to, SlidingWindow<double> window)
    {
        to.Write((long)window.Count);
        for (int i = 0; i < window.Count; i++)
            to.Write(window[i]);
    }

    public static long ReadLong(ref SequenceReader<byte> from)
        => from.TryReadLittleEndian(out long value) ? value : throw Damaged();

    public static double ReadDouble(ref SequenceReader<byte> from) => BitConverter.Int64BitsToDouble(ReadLong(ref from));

    public static void Read(ref SequenceReader<byte> from, SlidingWindow<double> window)
    {
        long count = ReadLong(ref from);
        if (count < 0 || count > window.Capacity)
            throw Damaged();
        for (long i = 0; i < count; i++)
            window.Push(ReadDouble(ref from));
    }

    public static InvalidOperationException Damaged()
        => new("The saved state is damaged, or was made by a transform that is set up otherwise.");

    public static T End<T>(in SequenceReader<byte> from, T state) => from.End ? state : throw Damaged();
}

internal sealed class IidAnomalyStateSerializer(int scoreWindowSize) : IStateSerializer<IidAnomalyState>
{
    public void Serialize(IidAnomalyState state, IBufferWriter<byte> destination)
    {
        destination.Write(state.ScoreHistory);
        destination.Write(state.LogMartingale);
        destination.Write(state.RowCount);
    }

    public IidAnomalyState Deserialize(ReadOnlySequence<byte> source)
    {
        var from = new SequenceReader<byte>(source);
        var state = new IidAnomalyState(scoreWindowSize);
        StateBytes.Read(ref from, state.ScoreHistory);
        state.LogMartingale = StateBytes.ReadDouble(ref from);
        state.RowCount = StateBytes.ReadLong(ref from);
        return StateBytes.End(in from, state);
    }
}

internal sealed class SpectralResidualStateSerializer(int windowSize) : IStateSerializer<SpectralResidualState>
{
    public void Serialize(SpectralResidualState state, IBufferWriter<byte> destination)
    {
        destination.Write(state.Window);
        destination.Write(state.RowCount);
    }

    public SpectralResidualState Deserialize(ReadOnlySequence<byte> source)
    {
        var from = new SequenceReader<byte>(source);
        var state = new SpectralResidualState(windowSize);
        StateBytes.Read(ref from, state.Window);
        state.RowCount = StateBytes.ReadLong(ref from);
        return StateBytes.End(in from, state);
    }
}

internal sealed class SsaAnomalyStateSerializer(SsaModelParameters parameters, int scoreWindowSize)
    : IStateSerializer<SsaAnomalyState>
{
    public void Serialize(SsaAnomalyState state, IBufferWriter<byte> destination)
    {
        destination.Write(state.ObservationWindow);
        destination.Write(state.ScoreHistory);
        destination.Write((long)state.SsaStateVector.Length);
        foreach (double value in state.SsaStateVector)
            destination.Write(value);
        destination.Write(state.LogMartingale);
        destination.Write(state.RowCount);
    }

    public SsaAnomalyState Deserialize(ReadOnlySequence<byte> source)
    {
        var from = new SequenceReader<byte>(source);
        var state = new SsaAnomalyState(parameters, scoreWindowSize);
        StateBytes.Read(ref from, state.ObservationWindow);
        StateBytes.Read(ref from, state.ScoreHistory);
        if (StateBytes.ReadLong(ref from) != state.SsaStateVector.Length)
            throw StateBytes.Damaged();
        for (int i = 0; i < state.SsaStateVector.Length; i++)
            state.SsaStateVector[i] = StateBytes.ReadDouble(ref from);
        state.LogMartingale = StateBytes.ReadDouble(ref from);
        state.RowCount = StateBytes.ReadLong(ref from);
        return StateBytes.End(in from, state);
    }
}

internal sealed class SsaForecastStateSerializer(SsaModelParameters parameters) : IStateSerializer<SsaForecastState>
{
    public void Serialize(SsaForecastState state, IBufferWriter<byte> destination)
    {
        destination.Write(state.ObservationWindow);
        destination.Write((long)state.SsaStateVector.Length);
        foreach (double value in state.SsaStateVector)
            destination.Write(value);
        destination.Write(state.RowCount);
    }

    public SsaForecastState Deserialize(ReadOnlySequence<byte> source)
    {
        var from = new SequenceReader<byte>(source);
        var state = new SsaForecastState(parameters);
        StateBytes.Read(ref from, state.ObservationWindow);
        if (StateBytes.ReadLong(ref from) != state.SsaStateVector.Length)
            throw StateBytes.Damaged();
        for (int i = 0; i < state.SsaStateVector.Length; i++)
            state.SsaStateVector[i] = StateBytes.ReadDouble(ref from);
        state.RowCount = StateBytes.ReadLong(ref from);
        return StateBytes.End(in from, state);
    }
}

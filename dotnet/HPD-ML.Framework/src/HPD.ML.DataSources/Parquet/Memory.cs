namespace HPD.ML.DataSources;

using System.Buffers;
using System.Runtime.CompilerServices;
using HPD.ML.Abstractions;

/// <summary>
/// The memory that reading one row group takes beside its result: counted against the pool's budget and bounded, before it
/// is taken. The arrays are returned together when this is disposed.
/// </summary>
internal sealed class ReadMemory(BatchPool pool, long limit) : IDisposable
{
    private readonly MemoryReservation _reservation = pool.Reserve();
    private readonly List<Action> _returns = [];

    public BatchPool Pool => pool;

    public T[] Rent<T>(long count) where T : unmanaged
    {
        long bytes = count * Unsafe.SizeOf<T>();
        if (bytes > limit - _reservation.Bytes || count > Array.MaxLength)
            throw new InvalidDataException(
                $"Reading the row group needs more than {limit:N0} bytes. Raise ParquetOptions.MaxRowGroupBytes if the file is sound.");
        _reservation.Grow(bytes);
        var array = ArrayPool<T>.Shared.Rent((int)count);
        _returns.Add(() => ArrayPool<T>.Shared.Return(array));
        return array;
    }

    public void Dispose()
    {
        foreach (var give in _returns)
            give();
        _returns.Clear();
        _reservation.Dispose();
    }
}

/// <summary>Values appended to memory of a <see cref="ReadMemory"/>, which grows as needed.</summary>
internal sealed class Growing<T>(ReadMemory memory) where T : unmanaged
{
    private T[] _array = [];

    public int Count { get; private set; }
    public Span<T> Written => _array.AsSpan(0, Count);
    public Memory<T> WrittenMemory => _array.AsMemory(0, Count);

    /// <summary>Makes room for this many in all, where it is known, so that growing does not take the memory twice.</summary>
    public void Reserve(long count)
    {
        if (count <= _array.Length)
            return;
        var bigger = memory.Rent<T>(count);
        Written.CopyTo(bigger);
        _array = bigger;
    }

    public Span<T> Extend(long count)
    {
        long needed = Count + count;
        if (needed > _array.Length)
            Reserve(Math.Max(needed, Math.Min(Math.Max(2L * _array.Length, 64), Array.MaxLength)));
        var added = _array.AsSpan(Count, (int)count);
        Count = (int)needed;
        return added;
    }

    public void Add(T value) => Extend(1)[0] = value;
    public void Append(ReadOnlySpan<T> values) => values.CopyTo(Extend(values.Length));
    public void Clear() => Count = 0;
}

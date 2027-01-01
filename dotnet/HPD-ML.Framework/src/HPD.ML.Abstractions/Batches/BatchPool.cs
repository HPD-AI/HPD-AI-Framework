using System.Buffers;
using System.Numerics;
using System.Runtime.InteropServices;

namespace HPD.ML.Abstractions;

/// <summary>
/// The memory of batches, aligned to 64 bytes, and the budget that it and everything else that holds data in quantity
/// reserve from. Memory returns when the last batch that holds it is disposed, never from a finalizer.
/// </summary>
public sealed class BatchPool : IDisposable
{
    internal const int Alignment = 64;

    private readonly Lock _gate = new();
    private readonly Dictionary<int, Stack<nint>> _free = [];
    private readonly bool _fillReturned;
    private long _budget, _used, _cached;
    private bool _disposed;

    /// <param name="budget">The most bytes that may be in use at once.</param>
    /// <param name="fillReturned">For tests: returned memory is filled with 0xDD, so that use after disposal shows.</param>
    public BatchPool(long budget, bool fillReturned = false)
    {
        Budget = budget;
        _fillReturned = fillReturned;
    }

    /// <summary>The pool used where none is given. Its budget starts at half the memory the process may use.</summary>
    public static BatchPool Shared { get; } = new(Math.Max(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 2, 1L << 26));

    public long Budget
    {
        get => Interlocked.Read(ref _budget);
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);
            Interlocked.Exchange(ref _budget, value);
        }
    }

    /// <summary>Bytes held by batches and reservations now.</summary>
    public long Used => Interlocked.Read(ref _used);

    /// <summary>Reserves memory that you hold yourself, such as a sort's table.</summary>
    /// <exception cref="MemoryBudgetException">It does not fit the budget.</exception>
    public MemoryReservation Reserve(long bytes = 0)
    {
        var reservation = new MemoryReservation(this);
        reservation.Grow(bytes);
        return reservation;
    }

    internal bool TryTake(long bytes)
    {
        lock (_gate)
        {
            if (bytes > Budget - _used)
                return false;
            _used += bytes;
            if (_used + _cached > Budget)
                Trim();
            return true;
        }
    }

    internal void Give(long bytes)
    {
        lock (_gate)
            _used -= bytes;
    }

    internal MemoryBudgetException Exceeded(long bytes) => new(
        $"{bytes:N0} more bytes do not fit the memory budget of {Budget:N0} bytes, of which {Used:N0} are in use. " +
        $"Dispose batches you are done with, read smaller batches, or raise the pool's Budget.");

    internal unsafe Block Rent(long bytes)
    {
        if (bytes > 1 << 30)
            throw new InvalidOperationException($"One block of a batch would need {bytes:N0} bytes; the most is {1 << 30:N0}. Use smaller batches.");
        int size = (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(bytes, Alignment));
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!TryTake(size))
            throw Exceeded(size);
        nint memory = 0;
        lock (_gate)
            if (_free.TryGetValue(size, out var stack) && stack.TryPop(out memory))
                _cached -= size;
        if (memory == 0)
            memory = (nint)NativeMemory.AlignedAlloc((nuint)size, Alignment);
        new Span<byte>((void*)memory, size).Clear();
        return new Block(this, memory, size);
    }

    internal unsafe void Return(nint memory, int size)
    {
        if (_fillReturned)
            new Span<byte>((void*)memory, size).Fill(0xDD);
        lock (_gate)
        {
            _used -= size;
            if (!_disposed && _used + _cached + size <= Budget)
            {
                if (!_free.TryGetValue(size, out var stack))
                    _free[size] = stack = new();
                stack.Push(memory);
                _cached += size;
                return;
            }
        }
        NativeMemory.AlignedFree((void*)memory);
    }

    private unsafe void Trim()
    {
        foreach (var stack in _free.Values)
            while (stack.TryPop(out nint memory))
                NativeMemory.AlignedFree((void*)memory);
        _cached = 0;
    }

    /// <summary>Frees the memory kept for reuse. Batches still held stay valid and free theirs when disposed.</summary>
    public void Dispose()
    {
        if (ReferenceEquals(this, Shared))
            return;
        lock (_gate)
        {
            _disposed = true;
            Trim();
        }
    }
}

/// <summary>A hold on part of a pool's budget.</summary>
public sealed class MemoryReservation : IDisposable
{
    private readonly BatchPool _pool;
    private long _bytes;

    internal MemoryReservation(BatchPool pool) => _pool = pool;

    public long Bytes => _bytes;

    public bool TryGrow(long bytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        if (!_pool.TryTake(bytes))
            return false;
        Interlocked.Add(ref _bytes, bytes);
        return true;
    }

    /// <exception cref="MemoryBudgetException">It does not fit the budget.</exception>
    public void Grow(long bytes)
    {
        if (!TryGrow(bytes))
            throw _pool.Exceeded(bytes);
    }

    public void Dispose() => _pool.Give(Interlocked.Exchange(ref _bytes, 0));
}

public sealed class MemoryBudgetException(string message) : InvalidOperationException(message);

/// <summary>Memory held by columns, counted. Either rented from a pool or borrowed from the caller, who keeps it unchanged.</summary>
internal sealed unsafe class Block
{
    private readonly BatchPool? _pool;
    private MemoryHandle _pin;
    private int _holds = 1;

    public Block(BatchPool pool, nint memory, int size)
    {
        _pool = pool;
        Pointer = (byte*)memory;
        Size = size;
    }

    public Block(MemoryHandle pin, int size)
    {
        _pin = pin;
        Pointer = (byte*)pin.Pointer;
        Size = size;
    }

    public byte* Pointer { get; private set; }
    public int Size { get; }

    /// <summary>Whether its one holder may write to it.</summary>
    public bool Writable => _pool is not null && Volatile.Read(ref _holds) == 1;

    public Span<T> Span<T>() where T : unmanaged => new(Pointer, Size / sizeof(T));

    public Block Retain()
    {
        Interlocked.Increment(ref _holds);
        return this;
    }

    public void Release()
    {
        if (Interlocked.Decrement(ref _holds) != 0)
            return;
        if (_pool is null)
            _pin.Dispose();
        else
            _pool.Return((nint)Pointer, Size);
        Pointer = null;
    }
}

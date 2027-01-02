using System.Numerics;
using System.Runtime.InteropServices;

namespace HPD.ML.Abstractions;

/// <summary>
/// The memory that reading, training and other passes over data make and drop, aligned to 64 bytes, and the budget that
/// it and everything else that holds data in quantity reserve from. It is .NET memory: disposing a batch returns its
/// memory for reuse early, and what is never disposed is collected, which also frees its part of the budget.
/// </summary>
public sealed class BatchPool
{
    internal const int Alignment = 64;

    private readonly Lock _gate = new();
    private readonly Dictionary<int, Stack<byte[]>> _free = [];
    private readonly bool _fillReturned;
    private long _budget, _used, _cached;
    private readonly List<WeakReference<Holder>> _holders = [];
    [ThreadStatic] private static bool _asking;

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

    /// <summary>
    /// Registers something that holds memory of this pool and can give some back, such as by writing it to disk. It is
    /// asked when a rent or reservation does not fit, again and again until it does or it gives 0.
    /// </summary>
    /// <param name="giveBack">
    /// Called with the bytes that are wanted, to release memory of this pool, and gives about how much it released. It runs
    /// on the thread that wants the memory, possibly on several at once and from within a call of its owner to the pool, so
    /// it must not wait for a lock that may be held by someone who is asking the pool. While it runs, its own thread's
    /// requests ask nobody.
    /// </param>
    /// <returns>
    /// The registration: dispose it to end it. The pool does not keep it alive, so keep it as long as what it registers.
    /// </returns>
    public IDisposable WhenShort(Func<long, long> giveBack) => Register(giveBack, last: false);

    /// <summary>
    /// As <see cref="WhenShort"/>, for what is asked only after all others: what is dearer to do without than a cache or
    /// blocks read ahead.
    /// </summary>
    internal IDisposable WhenShortLast(Func<long, long> giveBack) => Register(giveBack, last: true);

    private IDisposable Register(Func<long, long> giveBack, bool last)
    {
        ArgumentNullException.ThrowIfNull(giveBack);
        var holder = new Holder(this, giveBack, last);
        lock (_gate)
        {
            _holders.RemoveAll(h => !h.TryGetTarget(out _));
            _holders.Add(new(holder));
        }
        return holder;
    }

    internal bool TryTake(long bytes)
    {
        if (Take(bytes))
            return true;
        if (bytes > Budget)
            return false;
        // What was never disposed counts until it is collected.
        GC.Collect();
        GC.WaitForPendingFinalizers();
        return Take(bytes) || Ask(bytes);
    }

    private bool Ask(long bytes)
    {
        if (_asking)
            return false;
        Holder[] holders;
        lock (_gate)
            holders = [.. _holders.Select(h => h.TryGetTarget(out var holder) ? holder : null).OfType<Holder>().OrderBy(h => h.Last)];
        _asking = true;
        try
        {
            // Again, while it gives something: what it let go of may still be held by someone who reads it.
            foreach (var holder in holders)
                do
                    if (Take(bytes))
                        return true;
                while (holder.GiveBack(Math.Max(bytes - (Budget - Used), 1)) > 0);
            return Take(bytes);
        }
        finally
        {
            _asking = false;
        }
    }

    private sealed class Holder(BatchPool pool, Func<long, long> giveBack, bool last) : IDisposable
    {
        public Func<long, long> GiveBack => giveBack;
        public bool Last => last;

        public void Dispose()
        {
            lock (pool._gate)
                pool._holders.RemoveAll(h => !h.TryGetTarget(out var holder) || holder == this);
        }
    }

    private bool Take(long bytes)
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

    internal Block Rent(long bytes)
    {
        if (bytes > 1 << 30)
            throw new InvalidOperationException($"One block of a batch would need {bytes:N0} bytes; the most is {1 << 30:N0}. Use smaller batches.");
        // Sizes of eight steps between the powers of two: few enough to be reused, and at most an eighth unused.
        long step = Math.Max((long)BitOperations.RoundUpToPowerOf2((uint)Math.Max(bytes, Alignment)) / 16, Alignment);
        int size = (int)((Math.Max(bytes, Alignment) + step - 1) / step * step);
        if (!TryTake(size))
            throw Exceeded(size);
        byte[]? memory = null;
        lock (_gate)
            if (_free.TryGetValue(size, out var stack) && stack.TryPop(out memory))
                _cached -= size;
        // Pinned, so that its start stays aligned.
        memory ??= GC.AllocateUninitializedArray<byte>(size + Alignment - 1, pinned: true);
        var block = new PooledBlock(this, memory, size) { Used = (int)bytes };
        block.Bytes.Clear();
        return block;
    }

    internal void Return(byte[] memory, int size, Span<byte> bytes)
    {
        if (_fillReturned)
            bytes.Fill(0xDD);
        lock (_gate)
        {
            _used -= size;
            if (_used + _cached + size > Budget)
                return;
            if (!_free.TryGetValue(size, out var stack))
                _free[size] = stack = new();
            stack.Push(memory);
            _cached += size;
        }
    }

    private void Trim()
    {
        _free.Clear();
        _cached = 0;
    }
}

/// <summary>A hold on part of a pool's budget, given up when disposed or collected.</summary>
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

    ~MemoryReservation() => Dispose();
}

public sealed class MemoryBudgetException(string message) : InvalidOperationException(message);

/// <summary>Memory held by columns, counted.</summary>
internal abstract class Block
{
    private int _holds = 1;

    public abstract Span<byte> Bytes { get; }
    public int Size => Bytes.Length;
    /// <summary>How many of the bytes, from the first, hold anything.</summary>
    public int Used { get; set; }
    /// <summary>Whether its one holder may write to it.</summary>
    public virtual bool Writable => false;
    protected bool HeldOnce => Volatile.Read(ref _holds) == 1;

    public Span<T> Span<T>() where T : unmanaged => MemoryMarshal.Cast<byte, T>(Bytes);

    public Block Retain()
    {
        Interlocked.Increment(ref _holds);
        return this;
    }

    public void Release()
    {
        if (Interlocked.Decrement(ref _holds) == 0)
            Free();
    }

    protected virtual void Free() { }
}

/// <summary>
/// A pool's memory. The last release returns it for reuse. If it is never released, only its part of the budget is given
/// back when this is collected: a span over the memory may still be in use then, so the memory is not reused.
/// </summary>
internal sealed class PooledBlock : Block
{
    private readonly BatchPool _pool;
    private readonly int _start, _size;
    private byte[]? _memory;

    public PooledBlock(BatchPool pool, byte[] memory, int size)
    {
        (_pool, _memory, _size) = (pool, memory, size);
        _start = (int)(-Marshal.UnsafeAddrOfPinnedArrayElement(memory, 0) & (BatchPool.Alignment - 1));
    }

    public override Span<byte> Bytes => _memory is null ? default : _memory.AsSpan(_start, _size);
    public override bool Writable => HeldOnce;

    protected override void Free()
    {
        var memory = _memory!;
        var bytes = Bytes;
        _memory = null;
        GC.SuppressFinalize(this);
        _pool.Return(memory, _size, bytes);
    }

    ~PooledBlock()
    {
        if (_memory is not null)
            _pool.Give(_size);
    }
}

/// <summary>Ordinary .NET memory, the library's or the caller's, who keeps it unchanged. The garbage collector frees it.</summary>
internal sealed class HeldBlock<T>(ReadOnlyMemory<T> memory) : Block where T : unmanaged
{
    public override Span<byte> Bytes => MemoryMarshal.AsBytes(MemoryMarshal.AsMemory(memory).Span);
}

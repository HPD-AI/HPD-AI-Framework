#nullable enable

using System.Buffers;

namespace HPD.Buffers;

/// <summary>
/// Owns a leased byte buffer used to transfer retained payloads without steady-state allocation.
/// </summary>
public interface IByteBufferLease : IDisposable
{
    /// <summary>Gets the leased memory.</summary>
    Memory<byte> Memory { get; }
}

/// <summary>
/// Rents byte buffers for retained async, queued, fanout, and reorder boundaries.
/// </summary>
public interface IByteBufferPool
{
    /// <summary>Rents a buffer with at least <paramref name="minimumLength"/> bytes.</summary>
    IByteBufferLease Rent(int minimumLength);
}

/// <summary>
/// Rents byte buffers from <see cref="ArrayPool{T}"/> for retained media payload ownership.
/// </summary>
/// <remarks>
/// <para>
/// The pool recycles its lease objects, so renting and returning allocate nothing once the pool has as many leases as are
/// ever outstanding at once and the backing <see cref="ArrayPool{T}"/> holds an array of the size. Renting and disposing
/// are safe from any thread.
/// </para>
/// <para>
/// A disposed lease is poisoned: reading <see cref="IByteBufferLease.Memory"/> or disposing it again throws
/// <see cref="ObjectDisposedException"/>. The pool hands the same object out again on a later rent, so a lease must be
/// dropped once it is disposed: a reference kept past that rent is the next owner's lease.
/// </para>
/// </remarks>
public sealed class ArrayPoolByteBufferPool : IByteBufferPool
{
    private readonly ArrayPool<byte> pool;
    private readonly bool clearOnReturn;
    private readonly Lock sync = new();
    private readonly Stack<ArrayPoolByteBufferLease> free = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="ArrayPoolByteBufferPool"/> class.
    /// </summary>
    public ArrayPoolByteBufferPool(ArrayPool<byte>? pool = null, bool clearOnReturn = false)
    {
        this.pool = pool ?? ArrayPool<byte>.Shared;
        this.clearOnReturn = clearOnReturn;
    }

    /// <inheritdoc />
    public IByteBufferLease Rent(int minimumLength)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(minimumLength);
        byte[] buffer = pool.Rent(minimumLength);
        ArrayPoolByteBufferLease? lease;
        lock (sync)
        {
            free.TryPop(out lease);
        }

        lease ??= new ArrayPoolByteBufferLease(this);
        lease.Attach(buffer);
        return lease;
    }

    internal void Return(ArrayPoolByteBufferLease lease, byte[] buffer)
    {
        pool.Return(buffer, clearOnReturn);
        lock (sync)
        {
            free.Push(lease);
        }
    }
}

/// <summary>
/// Owns one byte array rented from an <see cref="ArrayPool{T}"/>. <see cref="ArrayPoolByteBufferPool"/> recycles the object.
/// </summary>
public sealed class ArrayPoolByteBufferLease : IByteBufferLease
{
    private readonly ArrayPoolByteBufferPool owner;
    private byte[]? buffer;

    internal ArrayPoolByteBufferLease(ArrayPoolByteBufferPool owner) => this.owner = owner;

    /// <inheritdoc />
    /// <exception cref="ObjectDisposedException">The lease was disposed.</exception>
    public Memory<byte> Memory
    {
        get
        {
            byte[]? current = Volatile.Read(ref buffer);
            ObjectDisposedException.ThrowIf(current is null, this);
            return current;
        }
    }

    /// <summary>Returns the array to the pool and poisons the lease.</summary>
    /// <exception cref="ObjectDisposedException">The lease was already disposed.</exception>
    public void Dispose()
    {
        byte[]? returned = Interlocked.Exchange(ref buffer, null);
        ObjectDisposedException.ThrowIf(returned is null, this);
        owner.Return(this, returned);
    }

    internal void Attach(byte[] rented) => Volatile.Write(ref buffer, rented);
}

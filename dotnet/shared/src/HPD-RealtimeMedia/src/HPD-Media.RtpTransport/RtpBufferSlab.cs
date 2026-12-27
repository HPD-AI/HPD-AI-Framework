#nullable enable

namespace HPD.Media.RtpTransport;

/// <summary>
/// A transport-owned set of fixed-size buffers for RTCP the transport itself builds (feedback), so that a buffer rented on one
/// thread and returned on another does not spill to the garbage collector as <see cref="System.Buffers.ArrayPool{T}.Shared"/>
/// does under volume (design section 10, code review M-03). Buffers are made once, on demand, up to a limit; when all are out,
/// <see cref="TryRent"/> fails and the caller drops the item, which is better than allocating without bound.
/// </summary>
/// <remarks>The lock is a leaf: nothing is called while it is held.</remarks>
internal sealed class RtpBufferSlab(int bufferSize, int limit)
{
    private readonly object gate = new();
    private readonly byte[][] free = new byte[limit][];
    private int freeCount;
    private int created;

    /// <summary>Gets the size of every buffer.</summary>
    public int BufferSize => bufferSize;

    /// <summary>Gets the buffers made so far.</summary>
    public int Created
    {
        get
        {
            lock (gate)
            {
                return created;
            }
        }
    }

    /// <summary>Gets the buffers that are out now: made and not given back.</summary>
    public int Outstanding
    {
        get
        {
            lock (gate)
            {
                return created - freeCount;
            }
        }
    }

    /// <summary>Takes a buffer, or returns null when <c>limit</c> buffers are out.</summary>
    public byte[]? TryRent()
    {
        lock (gate)
        {
            if (freeCount > 0)
            {
                byte[] buffer = free[--freeCount];
                free[freeCount] = null!;
                return buffer;
            }

            if (created >= limit)
            {
                return null;
            }

            created++;
        }

        return new byte[bufferSize];
    }

    /// <summary>Gives a buffer back.</summary>
    /// <param name="buffer">A buffer from <see cref="TryRent"/>.</param>
    public void Return(byte[] buffer)
    {
        if (buffer.Length != bufferSize)
        {
            return;
        }

        lock (gate)
        {
            if (freeCount < free.Length)
            {
                free[freeCount++] = buffer;
            }
        }
    }
}

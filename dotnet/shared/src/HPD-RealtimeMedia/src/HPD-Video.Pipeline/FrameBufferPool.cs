#nullable enable

using System.Numerics;

namespace HPD.Video.Pipeline;

/// <summary>
/// Recycled byte buffers in power-of-two sizes. A buffer that was returned is kept while everything kept stays within a
/// bound, so a stream in its steady state allocates nothing and a burst cannot pin memory. Not safe for concurrent use.
/// </summary>
internal sealed class FrameBufferPool
{
    // Holds a packet of the usual 1,200 bytes, so one size serves the slots of an ordinary stream.
    private const int SmallestShift = 11;

    // 16 MiB: no frame is longer, because no more than that waits in the assembler.
    private const int LargestShift = 24;

    private readonly Stack<byte[]>[] classes = new Stack<byte[]>[LargestShift - SmallestShift + 1];
    private readonly long maxRetainedBytes;

    public FrameBufferPool(long maxRetainedBytes)
    {
        this.maxRetainedBytes = maxRetainedBytes;
        for (int i = 0; i < classes.Length; i++)
        {
            classes[i] = new Stack<byte[]>();
        }
    }

    public long RetainedBytes { get; private set; }

    public byte[] Rent(int length)
    {
        int shift = Math.Max(SmallestShift, 32 - BitOperations.LeadingZeroCount((uint)Math.Max(length - 1, 0)));
        if (shift > LargestShift)
        {
            return new byte[length];
        }

        if (classes[shift - SmallestShift].TryPop(out byte[]? buffer))
        {
            RetainedBytes -= buffer.Length;
            return buffer;
        }

        return new byte[1 << shift];
    }

    public void Return(byte[] buffer)
    {
        int shift = BitOperations.Log2((uint)buffer.Length);
        if (buffer.Length != 1 << shift || shift < SmallestShift || shift > LargestShift ||
            RetainedBytes + buffer.Length > maxRetainedBytes)
        {
            return;
        }

        RetainedBytes += buffer.Length;
        classes[shift - SmallestShift].Push(buffer);
    }
}

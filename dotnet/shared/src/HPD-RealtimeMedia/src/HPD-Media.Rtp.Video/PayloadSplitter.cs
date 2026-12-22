#nullable enable

namespace HPD.Media.Rtp.Video;

/// <summary>
/// Splits a run of bytes over packets about equally, the reductions counted as if they were bytes of their packets.
/// </summary>
internal struct PayloadSplitter
{
    private int firstReduction;
    private int lastReduction;
    private int minFirstLength;
    private int remaining;
    private int packetsLeft;
    private bool started;

    public readonly bool HasNext => packetsLeft > 0;

    /// <param name="length">The bytes to split, at least one.</param>
    /// <param name="maxLength">The bytes a packet in the middle holds.</param>
    /// <param name="first">What the first of several packets holds less.</param>
    /// <param name="last">What the last of several packets holds less.</param>
    /// <param name="single">What an only packet holds less.</param>
    /// <param name="minFirst">The bytes the first of several packets must have.</param>
    /// <param name="allowSingle">False when the bytes must be split over two packets or more.</param>
    /// <param name="splitter">The split.</param>
    /// <returns>False when no split fits, every packet having at least one byte.</returns>
    public static bool TryCreate(
        int length,
        int maxLength,
        int first,
        int last,
        int single,
        int minFirst,
        bool allowSingle,
        out PayloadSplitter splitter)
    {
        splitter = default;
        if (length <= 0 || maxLength <= 0)
        {
            return false;
        }

        if (allowSingle && length <= maxLength - single)
        {
            splitter = new PayloadSplitter { remaining = length, packetsLeft = 1 };
            return true;
        }

        if (first >= maxLength || last >= maxLength)
        {
            return false;
        }

        long total = (long)length + first + last;
        long packets = Math.Max(2, (total + maxLength - 1) / maxLength);
        if (packets > length)
        {
            return false;
        }

        minFirst = Math.Clamp(minFirst, 1, length - (int)packets + 1);
        if (minFirst > maxLength - first)
        {
            return false;
        }

        splitter = new PayloadSplitter
        {
            firstReduction = first,
            lastReduction = last,
            minFirstLength = minFirst,
            remaining = length,
            packetsLeft = (int)packets,
        };
        return true;
    }

    /// <summary>Gets the length of the next packet without taking it.</summary>
    public readonly int Peek()
    {
        if (packetsLeft == 1)
        {
            return remaining;
        }

        int reduction = started ? 0 : firstReduction;
        long size = (((long)remaining + reduction + lastReduction) / packetsLeft) - reduction;
        return (int)Math.Clamp(size, started ? 1 : minFirstLength, remaining - packetsLeft + 1);
    }

    public int Next()
    {
        int length = Peek();
        remaining -= length;
        packetsLeft--;
        started = true;
        return length;
    }
}

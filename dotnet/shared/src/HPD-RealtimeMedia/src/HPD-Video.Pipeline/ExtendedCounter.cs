#nullable enable

namespace HPD.Video.Pipeline;

/// <summary>
/// A counter of a few bits that packets carry, such as a PictureID, extended past its width against the newest packet that
/// carried it. Frames are numbered in the order their packets are sent, so the sequence number says which way to count.
/// </summary>
internal struct ExtendedCounter
{
    // Values start here, so that reordering at the start of a stream never makes one negative.
    private const long Base = 1L << 32;

    private bool started;
    private long value;
    private long sequence;

    /// <summary>Extends the value of a packet.</summary>
    /// <param name="history">Which packets arrived.</param>
    /// <param name="read">The value the packet carries.</param>
    /// <param name="modulus">The number of values it can have, a power of two.</param>
    /// <param name="sequenceNumber">The packet's sequence number.</param>
    public long Extend(SequenceHistory history, int read, int modulus, long sequenceNumber)
    {
        if (!started)
        {
            started = true;
            value = Base + read;
            sequence = sequenceNumber;
            return value;
        }

        if (sequenceNumber <= sequence)
        {
            return value - ((value - read) & (modulus - 1));
        }

        long extended = value + ((read - value) & (modulus - 1));

        // Every missing frame had at least one packet. With as many of them as the counter has other values, it may have
        // gone all the way round, and how often is not known: count it past a whole lap, so that it proves nothing and
        // never takes the identity of a frame already known.
        if (!history.FewerMissing(sequence, sequenceNumber, modulus - 1))
        {
            extended += modulus;
        }

        value = extended;
        sequence = sequenceNumber;
        return extended;
    }
}

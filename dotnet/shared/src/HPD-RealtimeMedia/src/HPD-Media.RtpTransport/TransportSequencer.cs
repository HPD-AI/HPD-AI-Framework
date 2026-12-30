#nullable enable

namespace HPD.Media.RtpTransport;

/// <summary>
/// The transport-wide sequencer (design section 3.3): the counter that numbers every RTP packet the egress loop sends, except a same-SSRC resend
/// (which carries the number of its original) and what the peer's feedback does not report, in the order they leave: media, RTX, padding and probes.
/// </summary>
/// <remarks>
/// <para>
/// The counter is 64 bits wide, so a controller keeps contiguous numbers across the 16-bit wrap; the extension carries the low 16 bits
/// (draft-holmer-rmcat-transport-wide-cc-extensions-01 section 2.2). Only the egress loop calls <see cref="Next"/>: no lock. Other threads
/// read <see cref="LastAssigned"/>, which is written with release semantics, to extend the 16-bit numbers a feedback report carries.
/// </para>
/// <para>With RFC 8888, which has no transport-wide number on the wire, the counter still numbers every packet: the controller's history is indexed by it.</para>
/// </remarks>
internal sealed class TransportSequencer
{
    private long next;
    private long lastAssigned = -1;

    /// <summary>Gets the number the next packet takes.</summary>
    public long NextToAssign => Volatile.Read(ref next);

    /// <summary>Gets the highest number assigned, or -1 before any.</summary>
    public long LastAssigned => Volatile.Read(ref lastAssigned);

    /// <summary>Takes the next number. Called by the egress loop only.</summary>
    public long Next()
    {
        long number = next;
        Volatile.Write(ref next, number + 1);
        Volatile.Write(ref lastAssigned, number);
        return number;
    }

    /// <summary>Starts the numbering at <paramref name="start"/>, for tests that need the 16-bit wrap. Not for use while packets are sent.</summary>
    public void StartAt(long start)
    {
        Volatile.Write(ref next, start);
        Volatile.Write(ref lastAssigned, start - 1);
    }

    /// <summary>Extends a 16-bit transport-wide number from a feedback report to the 64-bit number of the latest packet it can be about: the highest at or below the latest assigned that has the same low 16 bits.</summary>
    /// <param name="sequence">The 16-bit number.</param>
    /// <returns>The extended number, or -1 when no packet was numbered yet or the number would precede the first.</returns>
    public long Extend(ushort sequence)
    {
        long latest = LastAssigned;
        if (latest < 0)
        {
            return -1;
        }

        long extended = latest - (ushort)((ushort)latest - sequence);
        return extended < 0 ? -1 : extended;
    }
}

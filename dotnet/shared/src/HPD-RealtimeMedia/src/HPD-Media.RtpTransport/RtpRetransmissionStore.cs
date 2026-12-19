#nullable enable

using System.Buffers;

namespace HPD.Media.RtpTransport;

/// <summary>
/// The recent plaintext RTP packets of one sender, by sequence number, for NACK retransmission (RFC 4585 section 6.2.1):
/// bounded by <see cref="RtpRetransmissionOptions.MaxPackets"/> and <see cref="RtpRetransmissionOptions.MaxAge"/>. Each
/// packet is resent at most once per <see cref="RtpTransportLimits.MinResendInterval"/>, so a NACK storm cannot multiply
/// the stream's bandwidth.
/// </summary>
/// <remarks>
/// A slot keeps the packet as the sender wrote it, header and payload without header extensions, with the extension
/// values: a resend runs through the pacer and the egress writer again, which writes fresh extensions and protects the
/// packet again. With the same key the SRTP index is the same, so the packet on the wire is the same. Buffers come from the
/// shared array pool and are reused slot by slot, so the steady state allocates nothing. Not thread-safe; the sender
/// serializes access.
/// </remarks>
internal sealed class RtpRetransmissionStore : IDisposable
{
    private readonly Slot[] slots;
    private readonly long maxAgeTicks;
    private readonly long minResendTicks;

    public RtpRetransmissionStore(RtpRetransmissionOptions options, long timestampFrequency)
    {
        slots = new Slot[options.MaxPackets];
        maxAgeTicks = (long)(options.MaxAge.TotalSeconds * timestampFrequency);
        minResendTicks = (long)(RtpTransportLimits.MinResendInterval.TotalSeconds * timestampFrequency);
    }

    /// <summary>Gets the number of slots.</summary>
    public int Capacity => slots.Length;

    /// <summary>Keeps one plaintext packet (header and payload) under its sequence number.</summary>
    /// <param name="sequenceNumber">The sequence number.</param>
    /// <param name="extendedSequenceNumber">The sequence number with its rollover cycles, which bounds how far back the packet can be protected again.</param>
    /// <param name="packet">The packet.</param>
    /// <param name="values">The packet's extension values.</param>
    /// <param name="now">The time, in <see cref="TimeProvider"/> timestamp ticks.</param>
    public void Store(ushort sequenceNumber, ulong extendedSequenceNumber, ReadOnlySpan<byte> packet, in RtpExtensionValues values, long now)
    {
        ref Slot slot = ref slots[sequenceNumber % slots.Length];
        if (slot.Buffer is null || slot.Buffer.Length < packet.Length)
        {
            if (slot.Buffer is not null)
            {
                ArrayPool<byte>.Shared.Return(slot.Buffer);
            }

            slot.Buffer = ArrayPool<byte>.Shared.Rent(Math.Max(packet.Length, 256));
        }

        packet.CopyTo(slot.Buffer);
        slot.Length = packet.Length;
        slot.SequenceNumber = sequenceNumber;
        slot.ExtendedSequenceNumber = extendedSequenceNumber;
        slot.Values = values;
        slot.StoredAt = now;
        slot.Valid = true;
        slot.LastResent = long.MinValue;
    }

    /// <summary>
    /// Copies the packet with <paramref name="sequenceNumber"/> into <paramref name="destination"/> when it is still kept
    /// (not older than the maximum age), was not resent within the last <see cref="RtpTransportLimits.MinResendInterval"/>,
    /// and can be protected again (<see cref="CanProtectAgain"/>); records the resend.
    /// </summary>
    public RetransmissionLookup TryTakeForResend(
        ushort sequenceNumber,
        long now,
        Span<byte> destination,
        ulong latestExtendedSequenceNumber,
        out int length,
        out RtpExtensionValues values)
    {
        length = 0;
        values = default;
        ref Slot slot = ref slots[sequenceNumber % slots.Length];
        if (!slot.Valid || slot.SequenceNumber != sequenceNumber || slot.Length > destination.Length || now - slot.StoredAt > maxAgeTicks)
        {
            return RetransmissionLookup.NotStored;
        }

        if (!CanProtectAgain(slot.ExtendedSequenceNumber, latestExtendedSequenceNumber))
        {
            return RetransmissionLookup.TooOld;
        }

        if (slot.LastResent != long.MinValue && now - slot.LastResent < minResendTicks)
        {
            return RetransmissionLookup.Throttled;
        }

        slot.LastResent = now;
        slot.Buffer.AsSpan(0, slot.Length).CopyTo(destination);
        length = slot.Length;
        values = slot.Values;
        return RetransmissionLookup.Found;
    }

    /// <summary>
    /// Whether a packet can go through the sender's outbound SRTP protector again. The protector derives the index of a packet
    /// behind its highest one from its own ROC and s_l (RFC 3711 section 3.3.1) without moving them, which is unambiguous
    /// only when the packet is less than 2^15 sequence numbers behind the latest (section 3.3.1 estimates within a window of
    /// 2^15), including across a rollover.
    /// </summary>
    public static bool CanProtectAgain(ulong packetExtended, ulong latestExtended) =>
        latestExtended >= packetExtended && latestExtended - packetExtended < 0x8000;

    /// <summary>Forgets every packet, as when the sender takes a new SSRC.</summary>
    public void Clear()
    {
        for (int i = 0; i < slots.Length; i++)
        {
            slots[i].Valid = false;
        }
    }

    public void Dispose()
    {
        for (int i = 0; i < slots.Length; i++)
        {
            if (slots[i].Buffer is { } buffer)
            {
                ArrayPool<byte>.Shared.Return(buffer);
                slots[i] = default;
            }
        }
    }

    private struct Slot
    {
        public byte[]? Buffer;
        public int Length;
        public ushort SequenceNumber;
        public ulong ExtendedSequenceNumber;
        public RtpExtensionValues Values;
        public long StoredAt;
        public bool Valid;
        public long LastResent;
    }
}

/// <summary>What looking a packet up for resend found.</summary>
internal enum RetransmissionLookup
{
    /// <summary>The packet was copied out.</summary>
    Found,

    /// <summary>No such packet is kept (never stored, overwritten, or older than the maximum age).</summary>
    NotStored,

    /// <summary>The packet was resent within the last 100 ms.</summary>
    Throttled,

    /// <summary>The packet cannot be protected again: it is 2^15 or more sequence numbers behind the latest packet, so its index is ambiguous.</summary>
    TooOld
}

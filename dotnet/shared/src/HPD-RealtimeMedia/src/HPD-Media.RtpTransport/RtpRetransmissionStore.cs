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
/// A slot keeps the packet as the sender wrote it, header and payload without header extensions, with the sender's extension
/// values. When the egress loop has sent the packet it also records what the packet went out with: the extension map and the
/// transport values (design 3.1 and 3.5). A resend on the media SSRC runs through the pacer, the egress writer and SRTP again
/// with exactly those, so the packet on the wire is byte for byte the original: the same key and SRTP index with a changed
/// header would reuse an AEAD nonce under another authenticated header (RFC 7714 section 8.1). A packet that has not gone out
/// yet is not resent. Buffers come from the shared array pool and are reused slot by slot, so the steady state allocates
/// nothing. Not thread-safe; the sender serializes access.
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
        slot.Transmitted = false;
        slot.Map = null;
        slot.Transport = default;
    }

    /// <summary>
    /// Records what the egress loop wrote into a packet that went out, so a resend repeats it. Ignored when the slot no longer
    /// holds that packet (overwritten, or cleared by a new SSRC) or already has a record.
    /// </summary>
    /// <param name="sequenceNumber">The packet's sequence number.</param>
    /// <param name="map">The extension map the packet was written with.</param>
    /// <param name="transport">The transport values the packet was written with.</param>
    /// <returns>True when the record was kept.</returns>
    public bool RecordTransmission(ushort sequenceNumber, RtpHeaderExtensionMap map, in RtpTransportValues transport)
    {
        ref Slot slot = ref slots[sequenceNumber % slots.Length];
        if (!slot.Valid || slot.SequenceNumber != sequenceNumber || slot.Transmitted)
        {
            return false;
        }

        slot.Map = map;
        slot.Transport = transport;
        slot.Transmitted = true;
        return true;
    }

    /// <summary>
    /// Copies the packet with <paramref name="sequenceNumber"/> into <paramref name="destination"/> when it is still kept
    /// (not older than the maximum age), was not resent within the last <see cref="RtpTransportLimits.MinResendInterval"/>,
    /// and can be protected again (<see cref="CanProtectAgain"/>), and whose extensions read the same under
    /// <paramref name="currentMap"/>; records the resend.
    /// </summary>
    public RetransmissionLookup TryTakeForResend(
        ushort sequenceNumber,
        long now,
        Span<byte> destination,
        ulong latestExtendedSequenceNumber,
        RtpHeaderExtensionMap currentMap,
        out int length,
        out RtpExtensionValues values,
        out RtpHeaderExtensionMap? map,
        out RtpTransportValues transport)
    {
        length = 0;
        values = default;
        map = null;
        transport = default;
        ref Slot slot = ref slots[sequenceNumber % slots.Length];
        if (!slot.Valid || slot.SequenceNumber != sequenceNumber || slot.Length > destination.Length || now - slot.StoredAt > maxAgeTicks)
        {
            return RetransmissionLookup.NotStored;
        }

        if (!slot.Transmitted)
        {
            // Never went out (still queued, or dropped before SRTP): nobody can have lost it, and a resend would race its original.
            return RetransmissionLookup.NotSent;
        }

        if (!slot.Map!.ReadsTheSameUnder(currentMap))
        {
            // The header must stay as it was (SRTP), but the peer now reads identifiers by the new negotiation: an old one could mean another kind.
            return RetransmissionLookup.MapChanged;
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
        map = slot.Map;
        transport = slot.Transport;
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
        public RtpHeaderExtensionMap? Map;
        public RtpTransportValues Transport;
        public bool Transmitted;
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

    /// <summary>The packet is kept but has not gone out yet (it is queued, or was dropped before SRTP), so there is nothing to repeat.</summary>
    NotSent,

    /// <summary>The extensions were renegotiated so that an identifier the packet carries moved or went; only RTX, which writes fresh extensions, can repair it.</summary>
    MapChanged,

    /// <summary>The packet cannot be protected again: it is 2^15 or more sequence numbers behind the latest packet, so its index is ambiguous.</summary>
    TooOld
}

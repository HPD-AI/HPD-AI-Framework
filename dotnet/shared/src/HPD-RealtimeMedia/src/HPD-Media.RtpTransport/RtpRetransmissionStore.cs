#nullable enable

using System.Buffers;
using HPD.Media.Rtp.Repair;

namespace HPD.Media.RtpTransport;

/// <summary>
/// The recent plaintext RTP packets of one sender, by sequence number, for NACK retransmission (RFC 4585 section 6.2.1):
/// bounded by <see cref="RtpRetransmissionOptions.MaxPackets"/> and an age the sender chooses per lookup (<c>max(MaxAge, 3 x RTT,
/// rtx-time)</c>, design section 3.5). Each packet is resent at most once per round trip, so a NACK storm cannot multiply the stream's bandwidth.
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

    public RtpRetransmissionStore(RtpRetransmissionOptions options, long timestampFrequency)
    {
        slots = new Slot[options.MaxPackets];
        ConfiguredMaxAgeTicks = (long)(options.MaxAge.TotalSeconds * timestampFrequency);
    }

    /// <summary>Gets the number of slots.</summary>
    public int Capacity => slots.Length;

    /// <summary>Gets the configured maximum age, in timestamp ticks: the least a packet is kept (the sender raises it with the round trip and <c>rtx-time</c>).</summary>
    public long ConfiguredMaxAgeTicks { get; }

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
    /// <param name="sentAt">When the packet was sent, in timestamp ticks: a request for it within one measured round trip of that is skipped (libwebrtc <c>rtp_packet_history.cc</c>).</param>
    /// <returns>True when the record was kept.</returns>
    public bool RecordTransmission(ushort sequenceNumber, RtpHeaderExtensionMap map, in RtpTransportValues transport, long sentAt)
    {
        ref Slot slot = ref slots[sequenceNumber % slots.Length];
        if (!slot.Valid || slot.SequenceNumber != sequenceNumber || slot.Transmitted)
        {
            return false;
        }

        slot.Map = map;
        slot.Transport = transport;
        slot.Transmitted = true;
        slot.SentAt = sentAt;
        return true;
    }

    /// <summary>
    /// Says whether the packet with <paramref name="sequenceNumber"/> can be resent now, without taking it: it is still kept (not older than
    /// <paramref name="maxAgeTicks"/>), went out, was not resent within <paramref name="minResendTicks"/>, and, for a resend on the media SSRC, can be
    /// protected again (<see cref="CanProtectAgain"/>) and its extensions read the same under <paramref name="currentMap"/>. An RTX packet writes fresh
    /// extensions under its own SSRC and sequence space, so those two conditions do not bind it.
    /// </summary>
    /// <param name="sequenceNumber">The requested sequence number.</param>
    /// <param name="now">The time, in <see cref="TimeProvider"/> timestamp ticks.</param>
    /// <param name="maxAgeTicks">How long a packet is kept after it was stored.</param>
    /// <param name="minResendTicks">The shortest time between two resends of one packet: one round trip.</param>
    /// <param name="minSinceSendTicks">The shortest time between the send of the original and a resend: one measured round trip, or zero while none is known.</param>
    /// <param name="viaRtx">True when the resend is an RTX packet.</param>
    /// <param name="latestExtendedSequenceNumber">The extended sequence number of the latest packet the sender wrote.</param>
    /// <param name="currentMap">The extension map now.</param>
    /// <param name="length">The stored packet's length.</param>
    /// <param name="payloadType">The stored packet's payload type.</param>
    public RetransmissionLookup Probe(
        ushort sequenceNumber,
        long now,
        long maxAgeTicks,
        long minResendTicks,
        long minSinceSendTicks,
        bool viaRtx,
        ulong latestExtendedSequenceNumber,
        RtpHeaderExtensionMap currentMap,
        out int length,
        out byte payloadType)
    {
        length = 0;
        payloadType = 0;
        ref Slot slot = ref slots[sequenceNumber % slots.Length];
        if (!slot.Valid || slot.SequenceNumber != sequenceNumber || now - slot.StoredAt > maxAgeTicks)
        {
            return RetransmissionLookup.NotStored;
        }

        if (!slot.Transmitted)
        {
            // Never went out (still queued, or dropped before SRTP): nobody can have lost it, and a resend would race its original.
            return RetransmissionLookup.NotSent;
        }

        if (!viaRtx)
        {
            if (!slot.Map!.ReadsTheSameUnder(currentMap))
            {
                // The header must stay as it was (SRTP), but the peer now reads identifiers by the new negotiation: an old one could mean another kind.
                return RetransmissionLookup.MapChanged;
            }

            if (!CanProtectAgain(slot.ExtendedSequenceNumber, latestExtendedSequenceNumber))
            {
                return RetransmissionLookup.TooOld;
            }
        }

        if (now - slot.SentAt < minSinceSendTicks)
        {
            // Sent less than one measured round trip ago: the peer cannot have lost it yet, and the request is a reordering the next packet will settle.
            return RetransmissionLookup.Throttled;
        }

        if (slot.LastResent != long.MinValue && now - slot.LastResent < minResendTicks)
        {
            return RetransmissionLookup.Throttled;
        }

        length = slot.Length;
        payloadType = (byte)(slot.Buffer![1] & 0x7F);
        return RetransmissionLookup.Found;
    }

    /// <summary>
    /// Copies the packet found by <see cref="Probe"/> into <paramref name="destination"/> for a resend on the media SSRC, with the extension map and
    /// transport values it went out with; records the resend.
    /// </summary>
    public void TakeForResend(
        ushort sequenceNumber,
        long now,
        Span<byte> destination,
        out int length,
        out RtpExtensionValues values,
        out RtpHeaderExtensionMap? map,
        out RtpTransportValues transport)
    {
        ref Slot slot = ref slots[sequenceNumber % slots.Length];
        slot.LastResent = now;
        slot.Buffer.AsSpan(0, slot.Length).CopyTo(destination);
        length = slot.Length;
        values = slot.Values;
        map = slot.Map;
        transport = slot.Transport;
    }

    /// <summary>
    /// Writes the RTX packet of the packet found by <see cref="Probe"/> into <paramref name="destination"/> (RFC 4588 section 4: the OSN, the
    /// original timestamp and marker, the RTX SSRC, payload type and sequence number); records the resend.
    /// </summary>
    /// <returns>The status of the packetizer: anything but success leaves the resend unrecorded.</returns>
    public RtpRepairStatus TakeForRtx(
        ushort sequenceNumber,
        long now,
        in RtpRtxRepairMapping mapping,
        ushort rtxSequenceNumber,
        Span<byte> destination,
        out int length,
        out RtpExtensionValues values)
    {
        ref Slot slot = ref slots[sequenceNumber % slots.Length];
        RtpRepairStatus status = RtpRtxPacketizer.TryPacketize(slot.Buffer.AsSpan(0, slot.Length), mapping, rtxSequenceNumber, destination, out length);
        values = slot.Values;
        if (status == RtpRepairStatus.Success)
        {
            slot.LastResent = now;
        }

        return status;
    }

    /// <summary>
    /// Says whether the packet with <paramref name="sequenceNumber"/> is kept, went out, and is not older than <paramref name="maxAgeTicks"/>, and how big it is:
    /// the lookup of payload padding (design section 3.5), which does not count as a resend.
    /// </summary>
    public bool TryMeasure(ushort sequenceNumber, long now, long maxAgeTicks, out int length, out byte payloadType)
    {
        ref Slot slot = ref slots[sequenceNumber % slots.Length];
        if (!slot.Valid || slot.SequenceNumber != sequenceNumber || !slot.Transmitted || now - slot.StoredAt > maxAgeTicks)
        {
            length = 0;
            payloadType = 0;
            return false;
        }

        length = slot.Length;
        payloadType = (byte)(slot.Buffer![1] & 0x7F);
        return true;
    }

    /// <summary>
    /// Writes the RTX packet of a stored packet as payload padding (design section 3.5): the same packet as <see cref="TakeForRtx"/> makes, which a peer
    /// that has the original drops as a duplicate, but not recorded as a resend, so a NACK for the packet is still answered.
    /// </summary>
    public RtpRepairStatus TakeForPadding(
        ushort sequenceNumber,
        in RtpRtxRepairMapping mapping,
        ushort rtxSequenceNumber,
        Span<byte> destination,
        out int length,
        out RtpExtensionValues values)
    {
        ref Slot slot = ref slots[sequenceNumber % slots.Length];
        values = slot.Values;
        return RtpRtxPacketizer.TryPacketize(slot.Buffer.AsSpan(0, slot.Length), mapping, rtxSequenceNumber, destination, out length);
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
        public long SentAt;
    }
}

/// <summary>What looking a packet up for resend found.</summary>
internal enum RetransmissionLookup
{
    /// <summary>The packet was copied out.</summary>
    Found,

    /// <summary>No such packet is kept (never stored, overwritten, or older than the maximum age).</summary>
    NotStored,

    /// <summary>The packet was resent within the last round trip.</summary>
    Throttled,

    /// <summary>The packet is kept but has not gone out yet (it is queued, or was dropped before SRTP), so there is nothing to repeat.</summary>
    NotSent,

    /// <summary>The extensions were renegotiated so that an identifier the packet carries moved or went; only RTX, which writes fresh extensions, can repair it.</summary>
    MapChanged,

    /// <summary>The packet cannot be protected again: it is 2^15 or more sequence numbers behind the latest packet, so its index is ambiguous.</summary>
    TooOld,

    /// <summary>The retransmission budget (<c>target rate x 500 ms</c>, decision R14) has no room for the packet.</summary>
    OverBudget
}

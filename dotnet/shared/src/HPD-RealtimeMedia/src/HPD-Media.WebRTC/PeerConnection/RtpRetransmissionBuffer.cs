#nullable enable

using System.Buffers;

namespace HPD.Media.WebRTC;

/// <summary>
/// The last <see cref="Capacity"/> protected RTP packets of one sending stream, by sequence number, for NACK
/// retransmission (RFC 4585 generic NACK): about 10 s of 20 ms audio. Each packet is resent at most once per
/// <see cref="MinResendInterval"/>, so a NACK storm cannot multiply the stream's bandwidth.
/// </summary>
/// <remarks>
/// Packets are kept as sent, SRTP included: a resent packet is byte for byte the original, so its SRTP index and tag
/// stay valid and the receiver, which never got it, accepts it. Buffers come from the shared array pool and are reused
/// slot by slot, so the steady state allocates nothing. Not thread-safe; the stream serializes access.
/// </remarks>
internal sealed class RtpRetransmissionBuffer : IDisposable
{
    /// <summary>The number of packets kept.</summary>
    public const int Capacity = 512;

    /// <summary>The shortest time between two resends of one packet.</summary>
    public static readonly TimeSpan MinResendInterval = TimeSpan.FromMilliseconds(100);

    private readonly Slot[] slots = new Slot[Capacity];
    private readonly long minResendTicks;

    public RtpRetransmissionBuffer(long timestampFrequency)
    {
        minResendTicks = (long)(MinResendInterval.TotalSeconds * timestampFrequency);
    }

    /// <summary>Keeps one protected packet under its RTP sequence number.</summary>
    public void Store(ushort sequenceNumber, ReadOnlySpan<byte> protectedPacket)
    {
        ref Slot slot = ref slots[sequenceNumber % Capacity];
        if (slot.Buffer is null || slot.Buffer.Length < protectedPacket.Length)
        {
            if (slot.Buffer is not null)
            {
                ArrayPool<byte>.Shared.Return(slot.Buffer);
            }

            slot.Buffer = ArrayPool<byte>.Shared.Rent(Math.Max(protectedPacket.Length, 256));
        }

        protectedPacket.CopyTo(slot.Buffer);
        slot.Length = protectedPacket.Length;
        slot.SequenceNumber = sequenceNumber;
        slot.Valid = true;
        slot.LastResent = long.MinValue;
    }

    /// <summary>
    /// Copies the packet with <paramref name="sequenceNumber"/> into <paramref name="destination"/> when it is still kept
    /// and was not resent within the last <see cref="MinResendInterval"/>, and records the resend.
    /// </summary>
    public bool TryTakeForResend(ushort sequenceNumber, long now, Span<byte> destination, out int length)
    {
        length = 0;
        ref Slot slot = ref slots[sequenceNumber % Capacity];
        if (!slot.Valid || slot.SequenceNumber != sequenceNumber || slot.Length > destination.Length)
        {
            return false;
        }

        if (slot.LastResent != long.MinValue && now - slot.LastResent < minResendTicks)
        {
            return false;
        }

        slot.LastResent = now;
        slot.Buffer.AsSpan(0, slot.Length).CopyTo(destination);
        length = slot.Length;
        return true;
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
        public bool Valid;
        public long LastResent;
    }
}

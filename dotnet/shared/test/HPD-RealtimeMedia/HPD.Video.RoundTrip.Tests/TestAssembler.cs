#nullable enable

using HPD.Media.Rtp.Video;
using HPD.Video.Codecs;

namespace HPD.Video.RoundTrip.Tests;

/// <summary>
/// A test assembler, not the one a receiver needs: it orders packets by sequence number, assembles a frame from its first to its
/// marker packet with the depacketiser's facts, and drops a frame with a packet missing. It has no timers, NACK or keyframe
/// requests, and it expects every packet of a frame to be pushed before <see cref="TryTake"/> resolves it. It allocates nothing
/// after construction.
/// </summary>
internal sealed class TestAssembler(IRtpVideoDepacketizer depacketizer, EncodedVideoFormat format, ushort firstSequenceNumber)
{
    private const int SlotCount = 1024;
    private const int MaxPayload = 1500;

    private readonly Slot[] slots = CreateSlots();
    private readonly byte[] frame = new byte[1 << 20];
    private ushort next = firstSequenceNumber; // The first sequence number not yet resolved.
    private ushort end = firstSequenceNumber; // One past the highest pushed.

    /// <summary>Gets the frames given up because a packet was missing.</summary>
    public int Dropped { get; private set; }

    public void Push(ushort sequenceNumber, uint timestamp, bool marker, ReadOnlySpan<byte> payload)
    {
        Slot slot = slots[sequenceNumber % SlotCount];
        slot.Used = true;
        slot.SequenceNumber = sequenceNumber;
        slot.Timestamp = timestamp;
        slot.Marker = marker;
        slot.Length = payload.Length;
        payload.CopyTo(slot.Payload);
        if ((short)(sequenceNumber + 1 - end) > 0)
        {
            end = (ushort)(sequenceNumber + 1);
        }
    }

    /// <summary>Returns the next complete frame. Its data is valid until the next call.</summary>
    public bool TryTake(out EncodedVideoFrame assembled)
    {
        assembled = default;
        for (ushort at = next; at != end; at++)
        {
            if (Find(at) is not { Marker: true } last)
            {
                continue;
            }

            ushort first = at;
            while (first != next && Find((ushort)(first - 1)) is { } before && before.Timestamp == last.Timestamp)
            {
                first--;
            }

            // A missing packet just before an H.264 "first" packet could have been the true start, such as a lost STAP-A.
            bool startKnown = format.Encoding == VideoEncoding.Vp8 || first == next || Find((ushort)(first - 1)) is not null;
            next = (ushort)(at + 1);
            if (startKnown && TryBuild(first, at, out assembled))
            {
                return true;
            }

            Dropped++;
        }

        return false;
    }

    private bool TryBuild(ushort first, ushort last, out EncodedVideoFrame assembled)
    {
        assembled = default;
        int length = 0;
        bool keyFrame = false;
        int width = 0;
        int height = 0;
        uint timestamp = 0;
        for (ushort at = first; at != (ushort)(last + 1); at++)
        {
            Slot slot = Find(at)!;
            Assert.True(depacketizer.TryParse(slot.Payload.AsSpan(0, slot.Length), slot.Marker, out RtpVideoPacketInfo info));
            if (at == first && !info.FrameStartCandidate)
            {
                return false;
            }

            keyFrame |= info.IsKeyFrameStart || info.HasIdr;
            width = info.Width != 0 ? info.Width : width;
            height = info.Height != 0 ? info.Height : height;
            timestamp = slot.Timestamp;
            Assert.True(info.TryWriteFrameData(frame.AsSpan(length), out int written));
            length += written;
        }

        assembled = new EncodedVideoFrame
        {
            Format = format,
            Data = frame.AsMemory(0, length),
            IsKeyFrame = keyFrame,
            Width = width,
            Height = height,
            RtpTimestamp = timestamp,
        };
        return true;
    }

    private Slot? Find(ushort sequenceNumber)
    {
        Slot slot = slots[sequenceNumber % SlotCount];
        return slot.Used && slot.SequenceNumber == sequenceNumber ? slot : null;
    }

    private static Slot[] CreateSlots()
    {
        var created = new Slot[SlotCount];
        for (int i = 0; i < created.Length; i++)
        {
            created[i] = new Slot();
        }

        return created;
    }

    private sealed class Slot
    {
        public readonly byte[] Payload = new byte[MaxPayload];

        public bool Used;
        public ushort SequenceNumber;
        public uint Timestamp;
        public bool Marker;
        public int Length;
    }
}

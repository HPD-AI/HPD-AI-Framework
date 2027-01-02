#nullable enable

using HPD.Media.Rtp.Video;
using HPD.Media.RtpTransport;
using HPD.Video.Codecs;
using HPD.Video.Primitives;

namespace HPD.Video.Pipeline;

/// <summary>Why the picture needs a keyframe.</summary>
[Flags]
internal enum VideoKeyFrameNeeds
{
    None = 0,

    /// <summary>The stream starts, or restarted, with a delta frame.</summary>
    NoKeyFrame = 1,

    /// <summary>A frame's reference is missing and no packet is: repair cannot bring it.</summary>
    MissingReference = 2,

    /// <summary>A frame names a parameter set that is not known.</summary>
    UnknownParameterSet = 4,

    /// <summary>Waiting packets or frames were dropped: a bound, or a jump in the sequence numbers.</summary>
    BufferCleared = 8,

    /// <summary>The sender started its sequence numbers again.</summary>
    StreamRestarted = 16,

    /// <summary>A frame cannot be what was sent: media after its marker under its timestamp, or parts that do not fit.</summary>
    BrokenFrame = 32,

    /// <summary>
    /// A keyframe without its own parameter sets waits: since the stored ones arrived, a packet was lost that may have
    /// carried new ones. Repair of it releases the frame, and so does a keyframe with its own sets.
    /// </summary>
    StaleParameterSet = 64,
}

/// <summary>
/// Puts RTP video packets together into whole frames, holds the frames until their references were decoded, and hands them
/// out in decoding order. It has no thread and no clock. Not safe for concurrent use. Hostile input makes it drop and ask
/// for a keyframe; it neither throws nor holds more than its bounds.
/// </summary>
internal sealed class VideoFrameAssembler
{
    // The ring of packet slots starts at 512 and grows to 2048, libwebrtc's sizes: 2048 packets are 2.4 MB at 1,200 bytes,
    // about two seconds at 10 Mbit/s, longer than a frame is repaired.
    public const int InitialSlots = 512;
    public const int MaxSlots = 2048;

    // A jump that leaves no slot of the ring in use.
    public const int MaxSequenceJump = MaxSlots;

    // Packets in a row, far behind and newer in time, that say the sender started again: one or two may be stray.
    public const int RestartPackets = 3;

    // Four seconds of 30 fps: more than repair ever takes. Frames pile up only behind something that does not come.
    public const int MaxWaitingFrames = 128;

    // Far above a keyframe of the largest picture the decoders take, and small enough to hold for one stream.
    public const int MaxWaitingBytes = 16 * 1024 * 1024;

    // The largest payload a UDP datagram can bring (RFC 768).
    public const int MaxPayloadBytes = 65535;

    // Timestamps of finished frames remembered to catch a wrong marker: what follows it follows at once.
    private const int FinishedFrames = 16;

    private readonly VideoEncoding encoding;
    private readonly IRtpVideoDepacketizer depacketizer;
    private readonly bool requireSpsPpsIdr;
    private readonly H264ParameterSetStore? parameterSets;
    private readonly SequenceHistory history = new();
    private readonly VideoReferenceTracker tracker;
    private readonly Vp8ReferenceRules? vp8References;
    private readonly DescriptorReferenceRules descriptors;
    private readonly FrameBufferPool pool = new(MaxWaitingBytes);
    private readonly List<VideoAssembledFrame> waiting = new(MaxWaitingFrames + 2);
    private readonly Stack<VideoAssembledFrame> spare = new(MaxWaitingFrames + 2);
    private readonly (uint Timestamp, long Last)[] finished = new (uint, long)[FinishedFrames];

    private Slot[] slots = new Slot[InitialSlots];
    private int finishedCount;
    private bool started;
    private long lowest;
    private long newest;
    private uint newestTimestamp;
    private int behind;
    private long floor = long.MinValue;
    private long bufferedBytes;
    private bool hasKeyStart;
    private uint keyTimestamp;
    private long keyStart;
    private bool reportedNoKeyFrame;
    private bool reportedLayer;
    private VideoKeyFrameNeeds needs;

    public VideoFrameAssembler(
        in EncodedVideoFormat format,
        bool requireSpsPpsIdrInKeyFrame = false,
        IReadOnlyList<ReadOnlyMemory<byte>>? descriptionParameterSets = null)
    {
        encoding = format.Encoding;
        depacketizer = RtpVideoPayloadFormats.Create(format).Depacketizer;
        requireSpsPpsIdr = requireSpsPpsIdrInKeyFrame;
        parameterSets = encoding == VideoEncoding.H264 ? new H264ParameterSetStore(descriptionParameterSets ?? []) : null;
        vp8References = encoding == VideoEncoding.Vp8 ? new Vp8ReferenceRules(history) : null;
        descriptors = new DescriptorReferenceRules(history);
        tracker = new VideoReferenceTracker(vp8References ?? new VideoReferenceRules(history), descriptors);
    }

    /// <summary>Gets what proves references. The caller tells it what was decoded, and when the decoder lost the chain.</summary>
    public VideoReferenceTracker Tracker => tracker;

    /// <summary>Gets the frames that were dropped without being handed out.</summary>
    public long DroppedFrames { get; private set; }

    public int WaitingFrames => waiting.Count;

    public long BufferedBytes => bufferedBytes;

    public long RetainedBytes => pool.RetainedBytes;

    public int SlotCount => slots.Length;

    /// <summary>Gets the whole frames that were put together.</summary>
    public long CompletedFrames { get; private set; }

    /// <summary>Gets the keyframes that arrived and were dropped because they cannot be decoded.</summary>
    public long UndecodableKeyFrames { get; private set; }

    /// <summary>Gets a number that grows when a newer keyframe begins to arrive.</summary>
    public long KeyFramesBegun { get; private set; }

    /// <summary>Gets the width the newest keyframe's first packets say, or zero.</summary>
    public int NewestKeyFrameWidth { get; private set; }

    /// <summary>Gets the height the newest keyframe's first packets say, or zero.</summary>
    public int NewestKeyFrameHeight { get; private set; }

    /// <summary>Whether a packet with this timestamp belongs to the newest keyframe that began to arrive.</summary>
    public bool IsOfNewestKeyFrame(uint timestamp) => hasKeyStart && timestamp == keyTimestamp;

    /// <summary>
    /// Gets when the first packet arrived of a picture that could be decoded in part and is held for the rest of its layers, or null.
    /// </summary>
    public DateTimeOffset? HeldForLayersSince { get; private set; }

    /// <summary>Gets a waiting frame; they are in sequence order.</summary>
    public VideoAssembledFrame WaitingFrame(int index) => waiting[index];

    /// <summary>Whether a keyframe waits because the stored parameter sets may not be the current ones.</summary>
    public bool IsAwaitingParameterSets
    {
        get
        {
            for (int i = 0; i < waiting.Count; i++)
            {
                if (waiting[i].HeldForSets)
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>Whether nothing but padding lies between two sequence numbers.</summary>
    public bool Follows(long lastSequenceNumber, long firstSequenceNumber) =>
        history.OnlyPaddingBetween(lastSequenceNumber, firstSequenceNumber);

    /// <summary>Drops every delta frame that waits.</summary>
    public void DiscardDeltaFrames()
    {
        for (int i = waiting.Count - 1; i >= 0; i--)
        {
            if (!waiting[i].IsKeyFrame)
            {
                Drop(i);
            }
        }
    }

    /// <summary>Returns the reasons for a keyframe that arose since the last call.</summary>
    public VideoKeyFrameNeeds TakeKeyFrameNeeds()
    {
        VideoKeyFrameNeeds taken = needs;
        needs = VideoKeyFrameNeeds.None;
        return taken;
    }

    public void Insert(in VideoRtpPacket packet)
    {
        long sequence = packet.SequenceNumber;
        if (started)
        {
            if (sequence - newest > MaxSequenceJump)
            {
                Clear();
                floor = long.MinValue;
                lowest = sequence;
                needs |= VideoKeyFrameNeeds.BufferCleared;
            }
            else if (newest - sequence > MaxSequenceJump)
            {
                if ((int)(packet.Timestamp - newestTimestamp) <= 0)
                {
                    behind = 0;
                    return;
                }

                if (++behind < RestartPackets)
                {
                    return;
                }

                Restart();
            }
        }

        behind = 0;
        if (!started)
        {
            started = true;
            lowest = newest = sequence;
            newestTimestamp = packet.Timestamp;
        }

        if (Find(sequence) >= 0 || !TryReserve(sequence, out int index))
        {
            return;
        }

        bool late = sequence < newest;
        bool isPadding = packet.Skipped || packet.Payload.IsEmpty;
        history.Add(sequence, isPadding);
        if (sequence > newest)
        {
            newest = sequence;
            newestTimestamp = packet.Timestamp;
        }

        lowest = Math.Min(lowest, sequence);
        ref Slot slot = ref slots[index];
        if (isPadding)
        {
            slot = new Slot { Sequence = sequence, State = SlotState.Padding };
            TryComplete(sequence);
            EnforceBounds();
            return;
        }

        // A packet that cannot be read is not stored. It counts as received, as it does for NACK, so no repair is waited for.
        if (packet.Payload.Length > MaxPayloadBytes || !depacketizer.TryParse(packet.Payload, packet.Marker, out RtpVideoPacketInfo info))
        {
            if (parameterSets is not null)
            {
                history.MarkUnread(sequence);
            }

            return;
        }

        // A set that is whole in one packet is known even when the rest of its frame is lost or refused. A part of one is
        // unread until its frame is whole.
        if (parameterSets is not null && (info.HasSps || info.HasPps))
        {
            if (info.IsFragment)
            {
                parameterSets.NoteInBand();
                history.MarkUnread(sequence);
            }
            else
            {
                foreach (H264RtpNalUnit unit in info.EnumerateNalUnits())
                {
                    Harvest(unit, sequence);
                }
            }
        }

        if (IsAfterFinishedFrame(packet.Timestamp, sequence))
        {
            slot = new Slot { Sequence = sequence, State = SlotState.Done, Timestamp = packet.Timestamp };
            Break(VideoKeyFrameNeeds.BrokenFrame, sequence - 1);
            return;
        }

        bool described = !packet.DependencyDescriptor.IsEmpty;
        RtpDependencyDescriptor descriptorRead = default;
        bool readable = described && descriptors.TryRead(packet.DependencyDescriptor, sequence, out descriptorRead);
        bool structure = readable && descriptorRead.AttachedStructure is not null;

        (long PictureId, long Tl0PicIdx) counters = info.Vp8 is { } descriptor ? vp8References!.Observe(descriptor, sequence) : default;

        if (info.IsKeyFrameStart || info.HasIdr || info.HasSps || structure)
        {
            if (!hasKeyStart || (packet.Timestamp != keyTimestamp && sequence > keyStart))
            {
                hasKeyStart = true;
                keyTimestamp = packet.Timestamp;
                keyStart = sequence;
                KeyFramesBegun++;
                NewestKeyFrameWidth = 0;
                NewestKeyFrameHeight = 0;
            }
            else if (packet.Timestamp == keyTimestamp)
            {
                keyStart = Math.Min(keyStart, sequence);
            }
        }

        if (hasKeyStart && packet.Timestamp == keyTimestamp)
        {
            ReadKeyFrameSize(info, descriptorRead);
        }

        slot = new Slot
        {
            Sequence = sequence,
            State = SlotState.Media,
            Timestamp = packet.Timestamp,
            Marker = packet.Marker,
            Late = late,
            Arrival = packet.Arrival,
            Orientation = packet.Orientation,
            PlayoutDelay = packet.PlayoutDelay,
            PictureId = counters.PictureId,
            Tl0PicIdx = counters.Tl0PicIdx,
            StartsFrame = info.Vp8 is not null && info.FrameStartCandidate,
            EndsFrame = packet.Marker && (!described || readable),
            StartsKeyFrame = info.IsKeyFrameStart,
            TemporalId = info.Vp8?.TemporalId ?? 0,
        };
        if (readable)
        {
            Describe(ref slot, descriptorRead);
        }

        // Below the floor only the fact that it arrived matters: it can prove where a later frame starts. What belongs to
        // the newest keyframe is kept whole.
        if (sequence < floor && !(hasKeyStart && packet.Timestamp == keyTimestamp))
        {
            slot.State = SlotState.Done;
        }
        else
        {
            // A descriptor that cannot be read yet waits behind the payload for its structure.
            int kept = described && !readable ? Math.Min(packet.DependencyDescriptor.Length, byte.MaxValue) : 0;
            slot.Buffer = pool.Rent(packet.Payload.Length + kept);
            packet.Payload.CopyTo(slot.Buffer);
            packet.DependencyDescriptor[..kept].CopyTo(slot.Buffer.AsSpan(packet.Payload.Length));
            slot.Length = packet.Payload.Length;
            slot.UnreadDescriptor = (byte)kept;
            bufferedBytes += slot.Length;
        }

        if (structure)
        {
            ReadWaitingDescriptors(sequence);
        }
        else if (described && !readable && packet.Marker && !tracker.HasDecodedKeyFrame && !reportedNoKeyFrame)
        {
            // Its frame cannot be put together before a keyframe brings a structure, so nothing that waits would ask for one.
            reportedNoKeyFrame = true;
            needs |= VideoKeyFrameNeeds.NoKeyFrame;
        }

        TryComplete(sequence);
        EnforceBounds();
    }

    /// <summary>
    /// Takes the next picture to decode: the newest keyframe that may be decoded, or else the oldest delta frame whose
    /// references were decoded, with every higher layer of it that can follow it. Frames that can no longer be decoded are dropped.
    /// The caller says <see cref="VideoReferenceTracker.Decoded"/> before it asks again, and gives the frame back with
    /// <see cref="Recycle"/>.
    /// </summary>
    /// <param name="partsBefore">
    /// A picture whose first packet arrived at this time or before it is taken without the layers that are still missing; a later one is held for
    /// them (<see cref="HeldForLayersSince"/>).
    /// </param>
    /// <param name="frame">The picture.</param>
    public bool TryTakeDecodable(DateTimeOffset partsBefore, out VideoAssembledFrame frame)
    {
        HeldForLayersSince = null;
        while (true)
        {
            while (waiting.Count > 0 && !tracker.IsNewer(waiting[0]))
            {
                Drop(0);
            }

            // The newest keyframe whose sets are there, or else the oldest delta frame whose references were decoded.
            int chosen = -1;
            int unknown = -1;
            for (int i = waiting.Count - 1; chosen < 0 && unknown < 0 && i >= 0; i--)
            {
                if (waiting[i].IsKeyFrame)
                {
                    Consider(i, ref chosen, ref unknown);
                }
            }

            for (int i = 0; chosen < 0 && unknown < 0 && i < waiting.Count; i++)
            {
                if (!waiting[i].IsKeyFrame && tracker.CanDecode(waiting[i]))
                {
                    Consider(i, ref chosen, ref unknown);
                }
            }

            if (unknown >= 0)
            {
                // Dropped whole. Nothing that refers to it passes the reference rules, so no barrier is needed.
                if (waiting[unknown].IsKeyFrame)
                {
                    UndecodableKeyFrames++;
                }

                Drop(unknown);
                needs |= VideoKeyFrameNeeds.UnknownParameterSet;
                continue;
            }

            if (chosen < 0)
            {
                Diagnose();
                frame = null!;
                return false;
            }

            VideoAssembledFrame candidate = waiting[chosen];
            if (!candidate.EndsPicture && candidate.FirstArrival > partsBefore && IsOpen(chosen))
            {
                HeldForLayersSince = candidate.FirstArrival;
                frame = null!;
                return false;
            }

            if (candidate.IsKeyFrame)
            {
                // Every older frame is discarded.
                for (; chosen > 0; chosen--)
                {
                    Drop(0);
                }

                reportedNoKeyFrame = false;
                reportedLayer = false;
            }

            waiting.RemoveAt(chosen);
            bufferedBytes -= candidate.Length;
            JoinLayers(candidate, chosen);
            frame = candidate;
            return true;
        }
    }

    // Whether a layer of the picture that starts at this frame may still come: a packet is missing after it, or none came yet.
    private bool IsOpen(int index)
    {
        // What ends the picture may be there and need none of what is missing, as where layers refer to each other at keyframes only.
        for (int next = index + 1; next < waiting.Count && waiting[next].Timestamp == waiting[index].Timestamp; next++)
        {
            if (waiting[next].EndsPicture && tracker.CanDecodeWith(waiting[next], waiting[index]))
            {
                return false;
            }
        }

        VideoAssembledFrame last = waiting[index];
        for (int next = index + 1; next < waiting.Count && waiting[next].Timestamp == last.Timestamp && Follows(last.LastSequenceNumber, waiting[next].FirstSequenceNumber); next++)
        {
            last = waiting[next];
            if (last.EndsPicture)
            {
                return false;
            }
        }

        for (long at = last.LastSequenceNumber + 1; at <= newest; at++)
        {
            if (!history.IsReceived(at))
            {
                return true;
            }

            int slot = Find(at);
            if (slot >= 0 && slots[slot].State != SlotState.Padding)
            {
                // Packets of the picture that do not make a frame yet, or already the next picture.
                return slots[slot].Timestamp == last.Timestamp && slots[slot].State == SlotState.Media;
            }
        }

        return true;
    }

    // Joins what follows of the picture to the frame that was taken from this place. A layer without its references goes, and so do
    // those that build on it; when it is one of the base rate, only a keyframe brings it back.
    private void JoinLayers(VideoAssembledFrame picture, int index)
    {
        while (index < waiting.Count && waiting[index].Timestamp == picture.Timestamp && picture.LayerCount < VideoAssembledFrame.MaxLayers)
        {
            VideoAssembledFrame layer = waiting[index];
            if (!tracker.CanDecodeWith(layer, picture))
            {
                // A keyframe that is decoded answers what was asked before it, so a layer it lacks itself is missed by the next picture.
                if (layer.TemporalId == 0 && !reportedLayer && !picture.IsKeyFrame)
                {
                    reportedLayer = true;
                    needs |= VideoKeyFrameNeeds.MissingReference;
                }

                Drop(index);
                continue;
            }

            waiting.RemoveAt(index);
            bufferedBytes -= layer.Length;
            pool.Return(picture.Join(layer, pool.Rent(picture.Length + layer.Length)));
            Recycle(layer);
        }
    }

    // What the descriptor says of the packet stands in place of what the payload says.
    private void Describe(ref Slot slot, in RtpDependencyDescriptor descriptor)
    {
        slot.Described = true;
        slot.StartsFrame = descriptor.StartOfFrame;
        slot.EndsFrame = descriptor.EndOfFrame;
        slot.StartsKeyFrame |= descriptor.AttachedStructure is not null;
        slot.FrameId = descriptors.ExtendFrameNumber(descriptor.FrameNumber, slot.Sequence);
        slot.SpatialId = (byte)descriptor.SpatialId;
        slot.TemporalId = (byte)descriptor.TemporalId;
        slot.References = descriptor.References;
        slot.Width = descriptor.Width;
        slot.Height = descriptor.Height;
    }

    // A structure arrived after packets that need it.
    private void ReadWaitingDescriptors(long from)
    {
        for (long at = from + 1; at <= newest; at++)
        {
            int index = Find(at);
            if (index < 0 || slots[index].UnreadDescriptor == 0 || slots[index].Buffer is not { } buffer)
            {
                continue;
            }

            ref Slot slot = ref slots[index];
            if (descriptors.TryRead(buffer.AsSpan(slot.Length, slot.UnreadDescriptor), at, out RtpDependencyDescriptor read))
            {
                slot.UnreadDescriptor = 0;
                Describe(ref slot, read);
                TryComplete(at);
            }
        }
    }

    // Whether a frame that may be decoded has its parameter sets.
    private void Consider(int index, ref int chosen, ref int unknown)
    {
        VideoAssembledFrame frame = waiting[index];
        switch (parameterSets is null ? SetState.Ready : Prepare(frame))
        {
            case SetState.Ready:
                chosen = index;
                break;

            case SetState.Unknown:
                unknown = index;
                break;

            default:
                // It stays: the lost packet may still be repaired, and the frames before this one wait for it anyway.
                if (!frame.HeldForSets)
                {
                    frame.HeldForSets = true;
                    needs |= VideoKeyFrameNeeds.StaleParameterSet;
                }

                break;
        }
    }

    public void Recycle(VideoAssembledFrame frame)
    {
        if (frame.Buffer is { } buffer)
        {
            pool.Return(buffer);
            frame.Buffer = null;
        }

        frame.Length = 0;
        frame.PrefixLength = 0;
        frame.Separate();
        if (spare.Count < MaxWaitingFrames)
        {
            spare.Push(frame);
        }
    }

    /// <summary>
    /// Writes the missing sequence numbers that keep the next frame from being decoded: the first gap after the last decoded
    /// frame, to the end of the frame it is in. Repair of these, or a keyframe, ends the wait.
    /// </summary>
    /// <returns>How many were written; zero when nothing is missing there.</returns>
    public int CopyBlockingSequenceNumbers(Span<long> destination)
    {
        if (!started)
        {
            return 0;
        }

        long from = tracker.LastDecodedSequenceNumber is { } last ? last + 1 : lowest;
        from = Math.Max(Math.Max(from, newest - MaxSlots + 1), floor);
        int count = 0;
        for (long at = from; at <= newest && count < destination.Length; at++)
        {
            if (!history.IsReceived(at))
            {
                destination[count++] = at;
                continue;
            }

            int index = Find(at);
            if (count > 0 && index >= 0 && slots[index].EndsFrame)
            {
                break;
            }
        }

        return count;
    }

    private void Restart()
    {
        Clear();
        history.Clear();
        tracker.Reset();
        parameterSets?.Reset();
        finishedCount = 0;
        floor = long.MinValue;
        started = false;
        reportedNoKeyFrame = false;
        needs |= VideoKeyFrameNeeds.StreamRestarted;
    }

    // Drops every packet and frame that waits.
    private void Clear()
    {
        for (int i = 0; i < slots.Length; i++)
        {
            Release(ref slots[i]);
            slots[i] = default;
        }

        while (waiting.Count > 0)
        {
            Drop(waiting.Count - 1);
        }

        hasKeyStart = false;
    }

    private void Break(VideoKeyFrameNeeds reason, long afterSequenceNumber)
    {
        needs |= reason;
        tracker.RequireKeyFrame(afterSequenceNumber);
    }

    private void Release(ref Slot slot)
    {
        if (slot.Buffer is { } buffer)
        {
            pool.Return(buffer);
            bufferedBytes -= slot.Length;
            slot.Buffer = null;
            slot.Length = 0;
        }

        if (slot.State == SlotState.Media)
        {
            slot.State = SlotState.Done;
        }
    }

    private void Drop(int index)
    {
        VideoAssembledFrame frame = waiting[index];
        waiting.RemoveAt(index);
        bufferedBytes -= frame.Length;
        DroppedFrames++;
        Recycle(frame);
    }

    private int Find(long sequence)
    {
        int index = (int)(sequence & (slots.Length - 1));
        return slots[index].State != SlotState.Empty && slots[index].Sequence == sequence ? index : -1;
    }

    // The slot of a number, growing the ring while two numbers within its largest size collide.
    private bool TryReserve(long sequence, out int index)
    {
        while (true)
        {
            index = (int)(sequence & (slots.Length - 1));
            ref Slot slot = ref slots[index];
            if (slot.State == SlotState.Empty)
            {
                return true;
            }

            if (slots.Length < MaxSlots && Math.Abs(slot.Sequence - sequence) < MaxSlots)
            {
                var grown = new Slot[slots.Length * 2];
                foreach (Slot old in slots)
                {
                    if (old.State != SlotState.Empty)
                    {
                        grown[old.Sequence & (grown.Length - 1)] = old;
                    }
                }

                slots = grown;
                continue;
            }

            if (slot.Sequence > sequence)
            {
                return false;
            }

            Release(ref slot);
            slot = default;
            return true;
        }
    }

    private bool IsAfterFinishedFrame(uint timestamp, long sequence)
    {
        for (int i = 0; i < Math.Min(finishedCount, FinishedFrames); i++)
        {
            if (finished[i].Timestamp == timestamp && sequence > finished[i].Last)
            {
                return true;
            }
        }

        return false;
    }

    private void Harvest(H264RtpNalUnit unit, long sequence)
    {
        if (unit.Type is not (H264NalUnitType.Sps or H264NalUnitType.Pps) || unit.Data.Length >= H264ParameterSetStore.MaxSetBytes)
        {
            return;
        }

        Span<byte> whole = stackalloc byte[unit.Data.Length + 1];
        whole[0] = unit.Header;
        unit.Data.CopyTo(whole[1..]);
        parameterSets!.Add(whole, sequence);
    }

    // A packet can complete the frame it is in, and prove the start of the one after it: try the first ends reached from it.
    private void TryComplete(long sequence)
    {
        int ends = 0;
        for (long at = sequence; at <= newest && ends < 2; at++)
        {
            int index = Find(at);
            if (index < 0)
            {
                return;
            }

            if (slots[index].EndsFrame)
            {
                ends++;
                if (slots[index].State == SlotState.Media)
                {
                    TryAssemble(at);
                }
            }
        }
    }

    private void TryAssemble(long last)
    {
        uint timestamp = slots[Find(last)].Timestamp;
        long first = last;
        bool afterGap = false;
        bool exact = encoding == VideoEncoding.Vp8 || slots[Find(last)].Described;
        if (!exact || !slots[Find(last)].StartsFrame)
        {
            for (long at = last - 1; ; at--)
            {
                int index = Find(at);
                if (index < 0)
                {
                    if (exact)
                    {
                        return;
                    }

                    afterGap = true;
                    break;
                }

                ref Slot slot = ref slots[index];
                if (slot.State == SlotState.Padding)
                {
                    continue;
                }

                if (slot.Timestamp != timestamp)
                {
                    // Where the start is marked, by the S bit of VP8's partition 0 or by a descriptor, a change of timestamp proves nothing.
                    if (exact)
                    {
                        return;
                    }

                    break;
                }

                if (slot.EndsFrame)
                {
                    DropPackets(first, last);
                    Break(VideoKeyFrameNeeds.BrokenFrame, at);
                    return;
                }

                if (slot.State == SlotState.Done)
                {
                    return;
                }

                first = at;
                if (exact && slot.StartsFrame)
                {
                    break;
                }
            }
        }

        // A sender never goes on under the timestamp of a frame it marked as finished.
        for (long at = last + 1; slots[Find(last)].Marker && at <= newest; at++)
        {
            int index = Find(at);
            if (index >= 0 && slots[index].State != SlotState.Padding && slots[index].Timestamp == timestamp)
            {
                DropPackets(first, last);
                Break(VideoKeyFrameNeeds.BrokenFrame, last);
                return;
            }
        }

        Build(first, last, afterGap);
    }

    // VP8 says its size in the first packet of a keyframe, and H.264 in the SPS in front of one.
    private void ReadKeyFrameSize(in RtpVideoPacketInfo info, in RtpDependencyDescriptor descriptor)
    {
        // The size of the largest layer that may come, which the structure says with the lowest one.
        if (descriptor.AttachedStructure is { Resolutions: [.., var largest] })
        {
            NewestKeyFrameWidth = largest.Width;
            NewestKeyFrameHeight = largest.Height;
            return;
        }

        if (info.Vp8 is not null)
        {
            if (info.IsKeyFrameStart)
            {
                NewestKeyFrameWidth = info.Width;
                NewestKeyFrameHeight = info.Height;
            }

            return;
        }

        if (!info.HasSps || info.IsFragment)
        {
            return;
        }

        foreach (H264RtpNalUnit unit in info.EnumerateNalUnits())
        {
            if (unit.Type == H264NalUnitType.Sps && unit.Data.Length < H264ParameterSetStore.MaxSetBytes)
            {
                ReadSequenceSetSize(unit);
            }
        }
    }

    private void ReadSequenceSetSize(H264RtpNalUnit unit)
    {
        Span<byte> whole = stackalloc byte[unit.Data.Length + 1];
        whole[0] = unit.Header;
        unit.Data.CopyTo(whole[1..]);
        if (H264Sps.TryParse(whole, out H264Sps set))
        {
            NewestKeyFrameWidth = set.Width;
            NewestKeyFrameHeight = set.Height;
        }
    }

    // A frame of the newest keyframe's timestamp that is given up is a keyframe that arrived and cannot be decoded.
    private void CountUndecodableKeyFrame(uint timestamp)
    {
        if (IsOfNewestKeyFrame(timestamp))
        {
            UndecodableKeyFrames++;
        }
    }

    private void DropPackets(long first, long last)
    {
        for (long at = first; at <= last; at++)
        {
            int index = Find(at);
            if (index >= 0)
            {
                Release(ref slots[index]);
            }
        }

        DroppedFrames++;
    }

    private void Build(long first, long last, bool afterGap)
    {
        int length = 0;
        int packets = 0;
        bool sound = true;
        Vp8RtpDescriptor? head = null;
        for (long at = first; at <= last; at++)
        {
            ref Slot slot = ref slots[Find(at)];
            if (slot.State != SlotState.Media)
            {
                continue;
            }

            depacketizer.TryParse(slot.Buffer.AsSpan(0, slot.Length), slot.Marker, out RtpVideoPacketInfo info);
            length += info.MaxFrameDataLength;
            packets++;
            if (info.Vp8 is { } descriptor)
            {
                head ??= descriptor;
                sound &= descriptor.PictureId == head.Value.PictureId && descriptor.TemporalId == head.Value.TemporalId &&
                    descriptor.Tl0PicIdx == head.Value.Tl0PicIdx;
            }
        }

        if (!sound || length > MaxWaitingBytes)
        {
            Refuse(first, last, afterGap);
            return;
        }

        VideoAssembledFrame frame = spare.TryPop(out VideoAssembledFrame? recycled) ? recycled : new VideoAssembledFrame();
        frame.Epoch = tracker.Epoch;
        frame.FirstSequenceNumber = first;
        frame.LastSequenceNumber = last;
        frame.Timestamp = slots[Find(last)].Timestamp;
        frame.Rotation = (VideoRotation)(slots[Find(last)].Orientation?.Degrees ?? 0);
        frame.PlayoutDelay = slots[Find(first)].PlayoutDelay;
        frame.ExtendedPictureId = slots[Find(first)].PictureId;
        frame.ExtendedTl0PicIdx = slots[Find(first)].Tl0PicIdx;
        frame.Vp8 = head;
        ref Slot start = ref slots[Find(first)];
        frame.IsDescribed = start.Described;
        frame.FrameId = start.FrameId;
        frame.References = start.References;
        frame.SpatialId = start.SpatialId;
        frame.TemporalId = start.TemporalId;
        frame.EndsPicture = slots[Find(last)].Marker;
        frame.PacketCount = packets;
        frame.Reordered = false;
        frame.FirstArrival = DateTimeOffset.MaxValue;
        frame.LastArrival = DateTimeOffset.MinValue;
        frame.Width = start.Width;
        frame.Height = start.Height;
        frame.IsKeyFrame = start.StartsKeyFrame;
        frame.Diagnosed = false;
        frame.HeldForSets = false;
        frame.PrefixLength = 0;
        frame.Buffer = pool.Rent(length);
        frame.Length = length;

        var assembly = new RtpVideoFrameAssembly(frame.Buffer.AsSpan(0, length));
        for (long at = first; at <= last; at++)
        {
            ref Slot slot = ref slots[Find(at)];
            if (slot.State != SlotState.Media)
            {
                continue;
            }

            depacketizer.TryParse(slot.Buffer.AsSpan(0, slot.Length), slot.Marker, out RtpVideoPacketInfo info);
            sound &= assembly.TryAdd(info);
            if (at == first && !frame.IsDescribed && info.IsKeyFrameStart)
            {
                frame.Width = info.Width;
                frame.Height = info.Height;
            }

            frame.Reordered |= slot.Late;
            frame.FirstArrival = slot.Arrival < frame.FirstArrival ? slot.Arrival : frame.FirstArrival;
            frame.LastArrival = slot.Arrival > frame.LastArrival ? slot.Arrival : frame.LastArrival;
        }

        frame.Length = assembly.Length;
        if (!sound || !assembly.IsWhole || (encoding == VideoEncoding.H264 && !TryRead(frame, afterGap)))
        {
            Refuse(first, last, afterGap);
            Recycle(frame);
            return;
        }

        history.MarkRead(first, last);
        for (long at = first; at <= last; at++)
        {
            Release(ref slots[Find(at)]);
        }

        if (frame.EndsPicture)
        {
            finished[finishedCount++ % FinishedFrames] = (frame.Timestamp, last);
            if (finishedCount == 2 * FinishedFrames)
            {
                finishedCount = FinishedFrames;
            }
        }

        int place = waiting.Count;
        while (place > 0 && waiting[place - 1].FirstSequenceNumber > first)
        {
            place--;
        }

        waiting.Insert(place, frame);
        CompletedFrames++;
        bufferedBytes += frame.Length;
    }

    // The packets do not make a frame, or not provably. After a gap they stay: they may be the tail of one whose head repair still brings.
    private void Refuse(long first, long last, bool afterGap)
    {
        if (!afterGap)
        {
            CountUndecodableKeyFrame(slots[Find(last)].Timestamp);
            DropPackets(first, last);
            Break(VideoKeyFrameNeeds.BrokenFrame, last);
        }
    }

    // Reads the access unit: its sets, its slices, and whether its start is proven when a packet before it is missing.
    private bool TryRead(VideoAssembledFrame frame, bool afterGap)
    {
        frame.ExternalPps = default;
        frame.ExternalSps = default;
        frame.InlineSps = default;
        frame.InlinePps = default;
        frame.PrefixOffset = -1;
        bool idr = false;
        bool sps = false;
        bool pps = false;
        int slices = 0;
        H264AnnexBEnumerator units = H264Nal.EnumerateAnnexB(frame.Buffer.AsSpan(0, frame.Length));
        while (units.MoveNext())
        {
            ReadOnlySpan<byte> unit = units.Current;
            H264NalUnitType type = H264NalHeader.Parse(unit[0]).Type;
            switch (type)
            {
                case H264NalUnitType.Sps:
                    if (!H264Sps.TryParse(unit, out H264Sps sequenceSet) || (uint)sequenceSet.Id >= H264ParameterSetStore.SpsIdCount)
                    {
                        return false;
                    }

                    parameterSets!.Add(unit, frame.FirstSequenceNumber);
                    frame.InlineSps.Add(sequenceSet.Id);
                    frame.Width = sequenceSet.Width;
                    frame.Height = sequenceSet.Height;
                    sps = true;
                    break;

                case H264NalUnitType.Pps:
                    if (!H264Pps.TryParse(unit, out H264Pps pictureSet))
                    {
                        return false;
                    }

                    MarkPrefixOffset(frame, units.CurrentOffset);
                    parameterSets!.Add(unit, frame.FirstSequenceNumber);
                    frame.InlinePps.Add(pictureSet.Id);
                    if (!frame.InlineSps.Contains(pictureSet.SpsId))
                    {
                        frame.ExternalSps.Add(pictureSet.SpsId);
                    }

                    pps = true;
                    break;

                case H264NalUnitType.Slice:
                case H264NalUnitType.Idr:
                    if (!H264SliceHeader.TryParse(unit[0], unit[1..], out H264SliceHeader slice))
                    {
                        return false;
                    }

                    // After a gap the first slice must also start the picture: an earlier slice may be what is missing.
                    if (afterGap && slices == 0 && slice.FirstMacroblock != 0)
                    {
                        return false;
                    }

                    MarkPrefixOffset(frame, units.CurrentOffset);
                    if (!frame.InlinePps.Contains(slice.PpsId))
                    {
                        frame.ExternalPps.Add(slice.PpsId);
                    }

                    slices++;
                    idr |= type == H264NalUnitType.Idr;
                    break;

                // Data partitions belong to no profile that is negotiated (RFC 6184 section 8.1).
                case H264NalUnitType.PartitionA:
                case H264NalUnitType.PartitionB:
                case H264NalUnitType.PartitionC:
                    return false;
            }
        }

        // RFC 6184 section 5.1: after a gap nothing but the frame's own parameter sets says where it begins. A slice whose
        // sets are both in front of it in this frame implies the SPS; without a slice this may be the tail of a frame.
        if (afterGap && (slices == 0 || !frame.ExternalPps.IsEmpty || !frame.ExternalSps.IsEmpty))
        {
            return false;
        }

        frame.IsKeyFrame = idr && (!requireSpsPpsIdr || (sps && pps));
        return true;

        // Where stored sets go: before the first PPS or slice, after a delimiter and the frame's own SPS. Every unit was
        // written with a four-byte start code.
        static void MarkPrefixOffset(VideoAssembledFrame frame, int unitOffset)
        {
            if (frame.PrefixOffset < 0)
            {
                frame.PrefixOffset = unitOffset - 4;
            }
        }
    }

    // Every set the frame names must be known, and a keyframe gets those it does not hold in front, when they are certain to
    // be current: in a stream that sends sets, a lost keyframe could have brought new ones under the same identifiers.
    private SetState Prepare(VideoAssembledFrame frame)
    {
        H264ParameterSetStore store = parameterSets!;
        long before = frame.FirstSequenceNumber;
        frame.PrefixLength = 0;
        IdSet needed = default;
        long oldestArrival = long.MaxValue;
        for (int id = 0; id < H264ParameterSetStore.SpsIdCount; id++)
        {
            if (frame.ExternalSps.Contains(id))
            {
                needed.Add(id);
            }
        }

        for (int id = 0; id < H264ParameterSetStore.PpsIdCount; id++)
        {
            if (!frame.ExternalPps.Contains(id))
            {
                continue;
            }

            if (!store.TryGetPps(id, before, out _, out int spsId, out long arrived))
            {
                return SetState.Unknown;
            }

            oldestArrival = Math.Min(oldestArrival, arrived);

            if (!frame.InlineSps.Contains(spsId))
            {
                needed.Add(spsId);
            }
        }

        for (int id = 0; id < H264ParameterSetStore.SpsIdCount; id++)
        {
            if (!needed.Contains(id))
            {
                continue;
            }

            if (!store.TryGetSps(id, before, out ReadOnlySpan<byte> unit, out int width, out int height, out long arrived))
            {
                return SetState.Unknown;
            }

            oldestArrival = Math.Min(oldestArrival, arrived);

            if (frame.IsKeyFrame)
            {
                Append(frame, unit);
                frame.Width = width;
                frame.Height = height;
            }
        }

        if (!frame.IsKeyFrame)
        {
            return SetState.Ready;
        }

        if (oldestArrival != long.MaxValue && store.CarriedInBand && history.AnyUnknownBetween(oldestArrival, before))
        {
            frame.PrefixLength = 0;
            return SetState.Stale;
        }

        for (int id = 0; id < H264ParameterSetStore.PpsIdCount; id++)
        {
            if (frame.ExternalPps.Contains(id) && store.TryGetPps(id, before, out ReadOnlySpan<byte> unit, out _, out _))
            {
                Append(frame, unit);
            }
        }

        return SetState.Ready;

        static void Append(VideoAssembledFrame target, ReadOnlySpan<byte> unit)
        {
            int length = target.PrefixLength + 4 + unit.Length;
            if (target.Prefix is null || target.Prefix.Length < length)
            {
                byte[] grown = new byte[Math.Max(256, length * 2)];
                target.Prefix.AsSpan(0, target.PrefixLength).CopyTo(grown);
                target.Prefix = grown;
            }

            Span<byte> at = target.Prefix.AsSpan(target.PrefixLength);
            ReadOnlySpan<byte> startCode = [0, 0, 0, 1];
            startCode.CopyTo(at);
            unit.CopyTo(at[4..]);
            target.PrefixLength = length;
        }
    }

    // Why the oldest frame that waits cannot be decoded, when repair will not change it.
    private void Diagnose()
    {
        if (waiting.Count == 0)
        {
            return;
        }

        if (!tracker.HasDecodedKeyFrame)
        {
            if (!reportedNoKeyFrame)
            {
                reportedNoKeyFrame = true;
                needs |= VideoKeyFrameNeeds.NoKeyFrame;
            }

            return;
        }

        // A lost upper temporal layer is normal: a server on the way drops them (RFC 7741 section 4.2). Only the base layer must go on.
        VideoAssembledFrame? oldest = null;
        foreach (VideoAssembledFrame frame in waiting)
        {
            if (frame.TemporalId == 0)
            {
                oldest = frame;
                break;
            }
        }

        if (oldest is null || oldest.Diagnosed || tracker.LastDecodedSequenceNumber is not { } last ||
            !history.FewerMissing(last, oldest.FirstSequenceNumber, 1))
        {
            return;
        }

        oldest.Diagnosed = true;
        needs |= VideoKeyFrameNeeds.MissingReference;
    }

    // At most MaxWaitingFrames whole frames and MaxWaitingBytes wait. Beyond that, everything before the newest keyframe
    // that began to arrive goes, or everything.
    private void EnforceBounds()
    {
        if (waiting.Count <= MaxWaitingFrames && bufferedBytes <= MaxWaitingBytes)
        {
            return;
        }

        // What was dropped is not marked as decoded, so nothing that refers to it passes the reference rules.
        needs |= VideoKeyFrameNeeds.BufferCleared;
        if (hasKeyStart)
        {
            floor = Math.Max(floor, keyStart);
            for (int i = waiting.Count - 1; i >= 0; i--)
            {
                if (waiting[i].FirstSequenceNumber < keyStart && waiting[i].Timestamp != keyTimestamp)
                {
                    Drop(i);
                }
            }

            for (int i = 0; i < slots.Length; i++)
            {
                if (slots[i].State == SlotState.Media && slots[i].Sequence < keyStart && slots[i].Timestamp != keyTimestamp)
                {
                    Release(ref slots[i]);
                }
            }

            if (waiting.Count <= MaxWaitingFrames && bufferedBytes <= MaxWaitingBytes)
            {
                return;
            }
        }

        while (waiting.Count > 0)
        {
            Drop(waiting.Count - 1);
        }

        for (int i = 0; i < slots.Length; i++)
        {
            Release(ref slots[i]);
        }

        floor = newest + 1;
        hasKeyStart = false;
    }

    private enum SetState
    {
        Ready,
        Unknown,
        Stale,
    }

    private enum SlotState : byte
    {
        Empty,
        Media,
        Padding,
        Done,
    }

    private struct Slot
    {
        public long Sequence;
        public SlotState State;
        public bool Marker;
        public bool Late;
        public bool StartsFrame;
        public bool EndsFrame;
        public bool StartsKeyFrame;
        public bool Described;
        public byte SpatialId;
        public byte TemporalId;
        public byte UnreadDescriptor;
        public long FrameId;
        public RtpFrameDistances References;
        public int Width;
        public int Height;
        public uint Timestamp;
        public int Length;
        public byte[]? Buffer;
        public long PictureId;
        public long Tl0PicIdx;
        public DateTimeOffset Arrival;
        public RtpVideoOrientation? Orientation;
        public RtpPlayoutDelay? PlayoutDelay;
    }
}

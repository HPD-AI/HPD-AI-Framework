#nullable enable

using HPD.Media.Rtp.Video;

namespace HPD.Video.Pipeline;

/// <summary>
/// What the frames of a stream with dependency descriptors refer to (RTP Payload Format For AV1, appendix A): each names the
/// frames by their distance, for any codec and any layers. A frame whose references are decodable is itself decodable
/// (appendix A.3).
/// </summary>
internal sealed class DescriptorReferenceRules(SequenceHistory history) : VideoReferenceRules(history)
{
    private const int FrameNumberModulus = 0x10000;

    private readonly DecodedFrames decoded = new();
    private ExtendedCounter numbers;

    // The structure in force, and the one before it: packets of both are on the way around a keyframe.
    private RtpFrameDependencyStructure? current;
    private RtpFrameDependencyStructure? previous;
    private long currentSince = long.MinValue;

    public override void Reset()
    {
        base.Reset();
        decoded.Clear();
        numbers = default;
        current = null;
        previous = null;
        currentSince = long.MinValue;
    }

    /// <summary>Reads the descriptor of a packet by the structure that was in force when it was sent.</summary>
    /// <returns>False when it is malformed, or the structure it needs has not arrived.</returns>
    public bool TryRead(ReadOnlySpan<byte> extension, long sequenceNumber, out RtpDependencyDescriptor descriptor)
    {
        RtpFrameDependencyStructure? inForce = sequenceNumber >= currentSince ? current : previous;
        if (!RtpDependencyDescriptor.TryRead(extension, inForce, out descriptor))
        {
            return false;
        }

        if (descriptor.AttachedStructure is { } attached)
        {
            if (sequenceNumber > currentSince)
            {
                previous = current;
                current = attached;
                currentSince = sequenceNumber;
            }
            else if (sequenceNumber < currentSince)
            {
                previous = attached;
            }
        }

        return true;
    }

    public long ExtendFrameNumber(ushort number, long sequenceNumber) => numbers.Extend(History, number, FrameNumberModulus, sequenceNumber);

    public override bool HasReferences(VideoAssembledFrame frame, VideoAssembledFrame? below)
    {
        for (int i = 0; i < frame.References.Count; i++)
        {
            long id = frame.FrameId - frame.References[i];
            if (!decoded.Contains(id) && below?.Holds(id) != true)
            {
                return false;
            }
        }

        // One that names none is a keyframe, which is decided elsewhere, or a layer of one.
        return frame.References.Count > 0;
    }

    public override void Decoded(VideoAssembledFrame frame)
    {
        base.Decoded(frame);
        if (frame.IsDescribed)
        {
            decoded.Add(frame);
        }
    }
}

/// <summary>The newest frames that were decoded, by number.</summary>
internal sealed class DecodedFrames
{
    // Far more than any encoder refers back: a frame that reaches further is refused.
    private const int Window = 1024;

    private readonly long[] ids = new long[Window];

    public void Clear() => Array.Clear(ids);

    public bool Contains(long id) => ids[id & (Window - 1)] == id;

    public void Add(VideoAssembledFrame frame)
    {
        for (int i = 0; i < frame.LayerCount; i++)
        {
            long id = frame.LayerId(i);
            ref long held = ref ids[id & (Window - 1)];
            held = Math.Max(held, id);
        }
    }
}

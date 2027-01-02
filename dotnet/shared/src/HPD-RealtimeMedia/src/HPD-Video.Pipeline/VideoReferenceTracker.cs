#nullable enable

namespace HPD.Video.Pipeline;

/// <summary>
/// Says which whole frames may be decoded: a keyframe newer than the last decoded frame, and a delta frame whose every
/// possible reference was decoded, which the rules of the stream know. A frame counts as decoded only when the caller says so
/// (<see cref="Decoded"/>). When a reference cannot be proven the frame is refused: an unneeded keyframe costs bandwidth, a wrong
/// picture costs the guarantee.
/// </summary>
internal sealed class VideoReferenceTracker(VideoReferenceRules rules, DescriptorReferenceRules described)
{
    private bool hasDecoded;
    private bool hasKeyFrame;
    private long lastDecodedSequence;

    // Delta frames that start after brokenFrom are refused until a keyframe that starts after brokenTo is decoded.
    private long brokenFrom = long.MaxValue;
    private long brokenTo = long.MinValue;

    public int Epoch { get; private set; }

    public bool HasDecodedKeyFrame => hasKeyFrame;

    /// <summary>Gets the last sequence number of the last decoded frame, when one was decoded.</summary>
    public long? LastDecodedSequenceNumber => hasDecoded ? lastDecodedSequence : null;

    /// <summary>The stream restarted: nothing decoded before counts, and frames assembled before are refused.</summary>
    public void Reset()
    {
        Epoch++;
        hasDecoded = false;
        hasKeyFrame = false;
        brokenFrom = long.MaxValue;
        brokenTo = long.MinValue;
        rules.Reset();
        described.Reset();
    }

    /// <summary>
    /// Refuses every delta frame that starts after <paramref name="sequenceNumber"/>, until a keyframe that starts after it
    /// is decoded.
    /// </summary>
    public void RequireKeyFrame(long sequenceNumber)
    {
        brokenFrom = Math.Min(brokenFrom, sequenceNumber);
        brokenTo = Math.Max(brokenTo, sequenceNumber);
    }

    /// <summary>The decoder lost the chain: nothing but a keyframe newer than the last decoded frame goes on.</summary>
    public void RequireKeyFrame() => RequireKeyFrame(hasDecoded ? lastDecodedSequence : long.MinValue);

    /// <summary>Whether a frame is newer than the last decoded one. One that is not will never be decoded.</summary>
    public bool IsNewer(VideoAssembledFrame frame) =>
        frame.Epoch == Epoch && (!hasDecoded || frame.FirstSequenceNumber > lastDecodedSequence);

    /// <summary>Whether every frame this one can refer to was decoded, and it is newer than the last decoded frame.</summary>
    public bool CanDecode(VideoAssembledFrame frame)
    {
        if (!IsNewer(frame))
        {
            return false;
        }

        return frame.IsKeyFrame || (hasKeyFrame && frame.FirstSequenceNumber <= brokenFrom && RulesOf(frame).HasReferences(frame, null));
    }

    /// <summary>
    /// Whether a frame can go to the decoder right after the lower layers of its picture, which <see cref="CanDecode"/> allowed.
    /// </summary>
    public bool CanDecodeWith(VideoAssembledFrame frame, VideoAssembledFrame below) =>
        frame.Epoch == Epoch && (below.IsKeyFrame || frame.FirstSequenceNumber <= brokenFrom) && RulesOf(frame).HasReferences(frame, below);

    // A stream may say what it refers to in its own way and in descriptors: these win, since they say it of every layer.
    private VideoReferenceRules RulesOf(VideoAssembledFrame frame) => frame.IsDescribed ? described : rules;

    /// <summary>Records that a frame was given to the decoder. It must be one <see cref="CanDecode"/> allows.</summary>
    public void Decoded(VideoAssembledFrame frame)
    {
        if (frame.Epoch != Epoch)
        {
            return;
        }

        hasDecoded = true;
        lastDecodedSequence = frame.LastSequenceNumber;
        rules.Decoded(frame);
        described.Decoded(frame);
        if (!frame.IsKeyFrame)
        {
            return;
        }

        hasKeyFrame = true;
        if (frame.FirstSequenceNumber > brokenTo)
        {
            brokenFrom = long.MaxValue;
            brokenTo = long.MinValue;
        }
        else if (frame.FirstSequenceNumber > brokenFrom)
        {
            brokenFrom = brokenTo;
        }
    }
}

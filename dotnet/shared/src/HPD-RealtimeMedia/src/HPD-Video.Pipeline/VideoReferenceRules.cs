#nullable enable

namespace HPD.Video.Pipeline;

/// <summary>
/// How a stream says what its frames refer to, and whether every such frame was decoded. These, used as they are, are for a
/// stream that says nothing: a frame may refer to anything before it, so nothing may be missing since the last decoded frame.
/// </summary>
internal class VideoReferenceRules(SequenceHistory history)
{
    private bool hasDecoded;
    private long lastDecodedSequence;

    protected SequenceHistory History => history;

    /// <summary>The stream restarted: nothing decoded before counts.</summary>
    public virtual void Reset() => hasDecoded = false;

    /// <summary>
    /// Whether every frame that a delta frame can refer to was decoded. When it cannot be proven the answer is no.
    /// </summary>
    /// <param name="frame">The frame.</param>
    /// <param name="below">The lower layers of the same picture, which go to the decoder just before it, or null.</param>
    public virtual bool HasReferences(VideoAssembledFrame frame, VideoAssembledFrame? below) => below is null && Follows(frame);

    /// <summary>Records that a frame was given to the decoder.</summary>
    public virtual void Decoded(VideoAssembledFrame frame)
    {
        hasDecoded = true;
        lastDecodedSequence = frame.LastSequenceNumber;
    }

    /// <summary>Whether no packet of media is missing between the last decoded frame and this one.</summary>
    protected bool Follows(VideoAssembledFrame frame) =>
        hasDecoded && history.OnlyPaddingBetween(lastDecodedSequence, frame.FirstSequenceNumber);
}

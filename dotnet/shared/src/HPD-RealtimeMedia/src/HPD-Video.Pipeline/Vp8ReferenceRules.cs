#nullable enable

using HPD.Media.Rtp.Video;

namespace HPD.Video.Pipeline;

/// <summary>
/// What a VP8 frame refers to, by its payload descriptor (RFC 7741 section 4.2): PictureID, TL0PICIDX, the temporal layer and
/// KEYIDX, as far as the sender writes them.
/// </summary>
internal sealed class Vp8ReferenceRules(SequenceHistory history) : VideoReferenceRules(history)
{
    // PictureIDs remembered. A TID > 0 frame without the layer sync bit refers back at most a few temporal periods
    // (RFC 7741 section 4.2); a frame that reaches further back than this is refused.
    private const int PictureWindow = 256;

    // TL0PICIDX has eight bits (RFC 7741 section 4.2).
    private const int Tl0Modulus = 256;

    private readonly Picture[] pictures = new Picture[PictureWindow];
    private ExtendedCounter pictureIds;
    private ExtendedCounter tl0Indexes;

    private bool lastHasPictureId;
    private long lastExtendedPictureId;

    private bool hasBase;
    private long baseTl0;

    private byte? keyIndex;
    private bool keyHasPictureId;
    private long keyPictureId;

    public override void Reset()
    {
        base.Reset();
        hasBase = false;
        lastHasPictureId = false;
        pictureIds = default;
        tl0Indexes = default;
        keyIndex = null;
        keyHasPictureId = false;
        Array.Clear(pictures);
    }

    /// <summary>
    /// Records a VP8 packet's counters and layer, and returns PictureID and TL0PICIDX extended past their widths (zero where
    /// the packet has none). A frame that arrived only in part is known this way, and blocks what may refer to it.
    /// </summary>
    /// <remarks>
    /// The reference rules compare the extended values: a counter also goes round through frames that arrived and were not
    /// decoded, so its low bits alone never say which frame is meant.
    /// </remarks>
    public (long PictureId, long Tl0PicIdx) Observe(in Vp8RtpDescriptor descriptor, long sequenceNumber)
    {
        long tl0 = descriptor.Tl0PicIdx is { } index ? tl0Indexes.Extend(History, index, Tl0Modulus, sequenceNumber) : 0;
        if (descriptor.PictureId is not { } pictureId)
        {
            return (0, tl0);
        }

        long extended = pictureIds.Extend(History, pictureId, Modulus(descriptor), sequenceNumber);
        ref Picture picture = ref pictures[extended & (PictureWindow - 1)];
        if (picture.Id != extended)
        {
            if (picture.Id > extended)
            {
                return (extended, tl0);
            }

            picture = new Picture { Id = extended, TemporalId = descriptor.TemporalId, Tl0 = tl0 };
        }

        return (extended, tl0);
    }

    public override bool HasReferences(VideoAssembledFrame frame, VideoAssembledFrame? below)
    {
        if (frame.Vp8 is not { } vp8)
        {
            return Follows(frame);
        }

        // RFC 7741 section 4.2: an interframe is not decoded before the keyframe of its KEYIDX.
        if (vp8.KeyIndex is { } index && keyIndex != index)
        {
            return false;
        }

        if (vp8.PictureId is null)
        {
            return Follows(frame);
        }

        if (vp8.TemporalId is not { } temporalId || vp8.Tl0PicIdx is null)
        {
            return lastHasPictureId && frame.ExtendedPictureId == lastExtendedPictureId + 1;
        }

        if (!hasBase)
        {
            return false;
        }

        if (temporalId == 0)
        {
            return frame.ExtendedTl0PicIdx == baseTl0 + 1;
        }

        if (frame.ExtendedTl0PicIdx != baseTl0 || frame.ExtendedPictureId <= lastExtendedPictureId)
        {
            return false;
        }

        return vp8.LayerSync || AllLayersDecoded(frame, temporalId);
    }

    public override void Decoded(VideoAssembledFrame frame)
    {
        base.Decoded(frame);
        lastHasPictureId = frame.Vp8?.PictureId is not null;
        lastExtendedPictureId = frame.ExtendedPictureId;

        if (frame.Vp8?.PictureId is not null)
        {
            ref Picture picture = ref pictures[frame.ExtendedPictureId & (PictureWindow - 1)];
            if (picture.Id == frame.ExtendedPictureId)
            {
                picture.Decoded = true;
            }
        }

        if (frame.IsKeyFrame)
        {
            keyIndex = frame.Vp8?.KeyIndex;
            keyHasPictureId = frame.Vp8?.PictureId is not null;
            keyPictureId = frame.ExtendedPictureId;
            hasBase = false;
        }

        if (frame.Vp8 is { Tl0PicIdx: not null } vp8 && (frame.IsKeyFrame || vp8.TemporalId == 0))
        {
            hasBase = true;
            baseTl0 = frame.ExtendedTl0PicIdx;
        }
    }

    private static int Modulus(in Vp8RtpDescriptor descriptor) => descriptor.HasLongPictureId ? 0x8000 : 0x80;

    // RFC 7741 section 4.2: without the Y bit a frame may refer to any earlier frame of its layer or below, also one older
    // than the base frame of its own TL0PICIDX. So the newest frame of each layer since the keyframe (which counts for every
    // layer) must have been decoded, and no PictureID may be missing on the way: it could be a newer one of those layers.
    private bool AllLayersDecoded(VideoAssembledFrame frame, byte temporalId)
    {
        if (!keyHasPictureId)
        {
            return false;
        }

        int needed = (2 << temporalId) - 1;
        for (long id = frame.ExtendedPictureId - 1; id >= keyPictureId && frame.ExtendedPictureId - id < PictureWindow; id--)
        {
            ref Picture picture = ref pictures[id & (PictureWindow - 1)];
            if (picture.Id != id)
            {
                return false;
            }

            if (id == keyPictureId)
            {
                return picture.Decoded;
            }

            if (picture.TemporalId is not { } layer)
            {
                return false;
            }

            if ((needed & (1 << layer)) == 0)
            {
                continue;
            }

            // The newest base frame is the one of the frame's own TL0PICIDX.
            if (!picture.Decoded || (layer == 0 && picture.Tl0 != frame.ExtendedTl0PicIdx))
            {
                return false;
            }

            needed &= ~(1 << layer);
            if (needed == 0)
            {
                return true;
            }
        }

        return false;
    }

    private struct Picture
    {
        public long Id;
        public byte? TemporalId;
        public long Tl0;
        public bool Decoded;
    }
}

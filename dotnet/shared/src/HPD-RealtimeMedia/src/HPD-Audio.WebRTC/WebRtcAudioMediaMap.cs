#nullable enable

using HPD.Media.Rtp.Audio;
using HPD.Media.Rtp.Audio.Sdp;
using HPD.Media.Sdp;
using HPD.Media.WebRTC;

namespace HPD.Audio.WebRTC;

/// <summary>
/// Classifies <see cref="WebRtcAudioMediaMap"/> creation results without relying on exception text.
/// </summary>
public enum WebRtcAudioMediaMapStatus
{
    /// <summary>The map was created.</summary>
    Success = 0,

    /// <summary>The negotiated answer has no accepted audio m-line matching the request.</summary>
    AudioMediaNotFound = 1,

    /// <summary>The accepted audio m-line could not produce an RTP audio payload map.</summary>
    InvalidRtpAudioFormatMap = 2
}

/// <summary>
/// Represents the negotiated audio media of one WebRTC media generation: which m-line carries
/// audio, the RTP payload map for it, the local direction, and the RTP header extensions.
/// </summary>
/// <remarks>
/// <see cref="Version"/> changes only when the negotiated audio changes: payload types, codecs,
/// fmtp, packet time, header extensions, direction, or the m-line itself. A renegotiation that
/// keeps all of these, such as an ICE restart, reuses the previous <see cref="FormatMap"/>
/// instance, so packetizers and depacketizers need no map swap and drop no in-flight RTP.
/// </remarks>
public sealed class WebRtcAudioMediaMap
{
    private WebRtcAudioMediaMap(
        string? mid,
        ulong version,
        ulong mediaGeneration,
        RtpAudioFormatMap formatMap,
        SdpMediaDirection localDirection,
        SdpMediaSection negotiatedMedia)
    {
        Mid = mid;
        Version = version;
        MediaGeneration = mediaGeneration;
        FormatMap = formatMap;
        LocalDirection = localDirection;
        NegotiatedMedia = negotiatedMedia;
    }

    /// <summary>Gets the media identifier of the audio m-line.</summary>
    public string? Mid { get; }

    /// <summary>Gets the map version. It starts at 1 and increases only when the negotiated audio changes.</summary>
    public ulong Version { get; }

    /// <summary>Gets the media generation this map was created from.</summary>
    public ulong MediaGeneration { get; }

    /// <summary>Gets the RTP audio payload map. Its version equals <see cref="Version"/>.</summary>
    public RtpAudioFormatMap FormatMap { get; }

    /// <summary>Gets the direction from the local peer's point of view.</summary>
    public SdpMediaDirection LocalDirection { get; }

    /// <summary>Gets a value indicating whether the local peer may send audio.</summary>
    public bool CanSend => LocalDirection is SdpMediaDirection.SendRecv or SdpMediaDirection.SendOnly;

    /// <summary>Gets a value indicating whether the local peer may receive audio.</summary>
    public bool CanReceive => LocalDirection is SdpMediaDirection.SendRecv or SdpMediaDirection.RecvOnly;

    /// <summary>Gets the negotiated RTP header extensions.</summary>
    public ReadOnlyMemory<SdpExtMap> ExtMaps => NegotiatedMedia.ExtMaps;

    /// <summary>Gets the answer's audio media section the map was built from.</summary>
    public SdpMediaSection NegotiatedMedia { get; }

    /// <summary>
    /// Attempts to create the audio media map for a media generation.
    /// </summary>
    /// <param name="generation">The completed media generation.</param>
    /// <param name="previous">The map of the previous generation, or null for the first one.</param>
    /// <param name="mediaId">The audio media identifier to select, or null for the first accepted audio m-line.</param>
    /// <param name="map">The created map on success.</param>
    public static WebRtcAudioMediaMapStatus TryCreate(
        WebRtcMediaGeneration generation,
        WebRtcAudioMediaMap? previous,
        string? mediaId,
        out WebRtcAudioMediaMap? map)
    {
        ArgumentNullException.ThrowIfNull(generation);
        map = null;

        if (!TrySelectAudio(generation.Answer.MediaDescriptions.Span, mediaId, out WebRtcMediaDescription audio))
        {
            return WebRtcAudioMediaMapStatus.AudioMediaNotFound;
        }

        SdpMediaSection media = audio.SdpMedia;
        SdpMediaDirection localDirection = generation.LocalRole == WebRtcNegotiationRole.Answerer
            ? media.Direction
            : Reverse(media.Direction);

        if (previous is not null &&
            string.Equals(previous.Mid, audio.Mid, StringComparison.Ordinal) &&
            previous.LocalDirection == localDirection &&
            SameNegotiatedAudio(previous.NegotiatedMedia, media))
        {
            map = new WebRtcAudioMediaMap(
                audio.Mid,
                previous.Version,
                generation.Generation,
                previous.FormatMap,
                localDirection,
                media);
            return WebRtcAudioMediaMapStatus.Success;
        }

        ulong version = previous is null ? 1 : previous.Version + 1;
        if (!SdpRtpAudioFormatMapBuilder.TryBuild(media, version, out RtpAudioFormatMap formatMap))
        {
            return WebRtcAudioMediaMapStatus.InvalidRtpAudioFormatMap;
        }

        map = new WebRtcAudioMediaMap(audio.Mid, version, generation.Generation, formatMap, localDirection, media);
        return WebRtcAudioMediaMapStatus.Success;
    }

    private static bool TrySelectAudio(
        ReadOnlySpan<WebRtcMediaDescription> media,
        string? mediaId,
        out WebRtcMediaDescription audio)
    {
        foreach (WebRtcMediaDescription candidate in media)
        {
            if (candidate.SdpMedia.Kind == SdpMediaKind.Audio &&
                !candidate.IsRejected &&
                (mediaId is null || string.Equals(candidate.Mid, mediaId, StringComparison.Ordinal)))
            {
                audio = candidate;
                return true;
            }
        }

        audio = default;
        return false;
    }

    private static SdpMediaDirection Reverse(SdpMediaDirection direction)
    {
        return direction switch
        {
            SdpMediaDirection.SendOnly => SdpMediaDirection.RecvOnly,
            SdpMediaDirection.RecvOnly => SdpMediaDirection.SendOnly,
            _ => direction
        };
    }

    private static bool SameNegotiatedAudio(in SdpMediaSection left, in SdpMediaSection right)
    {
        return left.PayloadTypes.Span.SequenceEqual(right.PayloadTypes.Span) &&
            SameRtpMaps(left.RtpMaps.Span, right.RtpMaps.Span) &&
            SameFmtps(left.Fmtps.Span, right.Fmtps.Span) &&
            SameExtMaps(left.ExtMaps.Span, right.ExtMaps.Span) &&
            string.Equals(FindAttribute(left, "ptime"), FindAttribute(right, "ptime"), StringComparison.Ordinal) &&
            string.Equals(FindAttribute(left, "maxptime"), FindAttribute(right, "maxptime"), StringComparison.Ordinal);
    }

    private static bool SameRtpMaps(ReadOnlySpan<SdpRtpMap> left, ReadOnlySpan<SdpRtpMap> right)
    {
        if (left.Length != right.Length)
        {
            return false;
        }

        for (int i = 0; i < left.Length; i++)
        {
            if (left[i].PayloadType != right[i].PayloadType ||
                !left[i].EncodingName.Equals(right[i].EncodingName, StringComparison.OrdinalIgnoreCase) ||
                left[i].ClockRate != right[i].ClockRate ||
                left[i].ChannelCount != right[i].ChannelCount)
            {
                return false;
            }
        }

        return true;
    }

    private static bool SameFmtps(ReadOnlySpan<SdpFmtp> left, ReadOnlySpan<SdpFmtp> right)
    {
        if (left.Length != right.Length)
        {
            return false;
        }

        for (int i = 0; i < left.Length; i++)
        {
            if (left[i].PayloadType != right[i].PayloadType ||
                !string.Equals(left[i].Parameters, right[i].Parameters, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static bool SameExtMaps(ReadOnlySpan<SdpExtMap> left, ReadOnlySpan<SdpExtMap> right)
    {
        if (left.Length != right.Length)
        {
            return false;
        }

        for (int i = 0; i < left.Length; i++)
        {
            if (left[i].Id != right[i].Id ||
                !string.Equals(left[i].Uri, right[i].Uri, StringComparison.Ordinal) ||
                !string.Equals(left[i].Direction, right[i].Direction, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static string? FindAttribute(in SdpMediaSection media, string name)
    {
        foreach (SdpAttribute attribute in media.Attributes.Span)
        {
            if (attribute.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return attribute.Value;
            }
        }

        return null;
    }
}

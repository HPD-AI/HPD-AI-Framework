#nullable enable

namespace HPD.Media.Sdp;

/// <summary>
/// One media format of an RTP m-line: its payload type and rtpmap, its fmtp parameters, and the RTCP feedback declared for
/// it (<c>a=rtpmap</c> RFC 8866 section 6.6, <c>a=fmtp</c>, <c>a=rtcp-fb</c> RFC 4585 section 4.2).
/// </summary>
public readonly struct SdpMediaFormat
{
    /// <summary>Gets the rtpmap binding the payload type to its encoding, clock rate and channel count.</summary>
    public required SdpRtpMap RtpMap { get; init; }

    /// <summary>Gets the fmtp parameter text, or null (or empty) for a format written without an fmtp line.</summary>
    public string? Fmtp { get; init; }

    /// <summary>
    /// Gets the RTCP feedback declared for this format. Each item's <see cref="SdpRtcpFeedback.PayloadType"/> is null or
    /// the format's payload type; the section is written with the format's payload type either way. Feedback that applies
    /// to every format is <see cref="SdpMediaOfferOptions.WildcardRtcpFeedback"/>.
    /// </summary>
    public ReadOnlyMemory<SdpRtcpFeedback> RtcpFeedback { get; init; }

    /// <summary>Gets the RTP payload type, which is <see cref="SdpRtpMap.PayloadType"/> of <see cref="RtpMap"/>.</summary>
    public byte PayloadType => RtpMap.PayloadType;
}

/// <summary>The direction of a restriction identifier: the stream the restrictions apply to (RFC 8851 section 4).</summary>
public enum SdpRidDirection
{
    /// <summary>The restrictions apply to the stream this side sends (<c>send</c>).</summary>
    Send = 0,

    /// <summary>The restrictions apply to the stream this side receives (<c>recv</c>).</summary>
    Receive = 1
}

/// <summary>One <c>a=rid</c> line: a restriction identifier and its restrictions (RFC 8851 section 4).</summary>
public readonly struct SdpRid
{
    /// <summary>Gets the identifier: one or more of letters, digits, <c>-</c> and <c>_</c> (<c>rid-id</c>, RFC 8851 section 10).</summary>
    public required string Id { get; init; }

    /// <summary>Gets the direction the restrictions apply to.</summary>
    public required SdpRidDirection Direction { get; init; }

    /// <summary>
    /// Gets the restrictions after the direction, such as <c>pt=96,97;max-width=1280</c>, or null for none. The text is
    /// written as given.
    /// </summary>
    public string? Restrictions { get; init; }
}

/// <summary>The <c>a=simulcast</c> value: alternatives of restriction identifiers per direction (RFC 8853 section 5.1).</summary>
public sealed record SdpSimulcast
{
    /// <summary>
    /// Gets the streams this side sends as <c>sc-str-list</c>: alternatives separated by <c>;</c>, each a comma-separated
    /// list of restriction identifiers, with <c>~</c> before a paused one (<c>1,2;3</c>). Null for none.
    /// </summary>
    public string? Send { get; init; }

    /// <summary>Gets the streams this side receives, in the form of <see cref="Send"/>. Null for none.</summary>
    public string? Receive { get; init; }
}

/// <summary>
/// The local side of an RTP m-line of any media kind, whatever the profile: its formats in preference order, the
/// direction, and RTP header extensions. Profiles such as WebRTC or SIP add their own attributes.
/// </summary>
public sealed record SdpMediaOfferOptions
{
    /// <summary>Gets the media kind of the section: <see cref="SdpMediaKind.Audio"/> or <see cref="SdpMediaKind.Video"/>.</summary>
    public required SdpMediaKind Kind { get; init; }

    /// <summary>
    /// Gets the media identifier (<c>a=mid</c>, RFC 5888) to write, or null to write none. WebRTC needs one;
    /// SIP offers usually carry none. An answer echoes the offer's identifier when the offer has one.
    /// </summary>
    public string? Mid { get; init; } = "0";

    /// <summary>Gets the media port written in the m-line.</summary>
    public int Port { get; init; } = 9;

    /// <summary>Gets the preferred media direction.</summary>
    public SdpMediaDirection Direction { get; init; } = SdpMediaDirection.SendRecv;

    /// <summary>Gets the local formats in preference order.</summary>
    public required ReadOnlyMemory<SdpMediaFormat> Formats { get; init; }

    /// <summary>
    /// Gets the RTCP feedback that applies to every format (<c>a=rtcp-fb:*</c>, RFC 4585 section 4.2). Each item's payload
    /// type is null.
    /// </summary>
    public ReadOnlyMemory<SdpRtcpFeedback> WildcardRtcpFeedback { get; init; }

    /// <summary>Gets RTP header extension mappings.</summary>
    public ReadOnlyMemory<SdpExtMap> ExtMaps { get; init; }

    /// <summary>Gets local SSRC attributes.</summary>
    public ReadOnlyMemory<SdpSsrcAttribute> SsrcAttributes { get; init; }

    /// <summary>Gets local source groups (<c>a=ssrc-group</c>, RFC 5576 section 4.2), such as <c>FID</c> pairs of a media SSRC and its RTX SSRC.</summary>
    public ReadOnlyMemory<SdpSsrcGroup> SsrcGroups { get; init; }

    /// <summary>
    /// Gets additional media-level attributes. An <c>extmap-allow-mixed</c> attribute (RFC 8285 section 6) offers mixed
    /// one-byte and two-byte header extensions; an answer keeps it only when the offer carried it.
    /// </summary>
    public ReadOnlyMemory<SdpAttribute> Attributes { get; init; }

    /// <summary>Gets the restriction identifiers written as <c>a=rid</c> lines (RFC 8851), or none. Nothing writes them unless set.</summary>
    public ReadOnlyMemory<SdpRid> Rids { get; init; }

    /// <summary>Gets the <c>a=simulcast</c> value (RFC 8853) or null. It requires <see cref="Rids"/> that name every identifier it uses.</summary>
    public SdpSimulcast? Simulcast { get; init; }
}

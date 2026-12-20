#nullable enable

namespace HPD.Media.Sdp;

/// <summary>The congestion feedback mechanisms a section lists (design sections 3.9 and 8).</summary>
[Flags]
public enum SdpCongestionMechanisms
{
    /// <summary>None.</summary>
    None = 0,

    /// <summary>Transport-wide congestion control feedback: <c>a=rtcp-fb:&lt;pt&gt; transport-cc</c> with a transport-wide sequence number extension.</summary>
    TransportCc = 1,

    /// <summary>RTP congestion control feedback (RFC 8888): <c>a=rtcp-fb:&lt;pt&gt; ack ccfb</c>.</summary>
    CongestionControlFeedback = 2
}

/// <summary>
/// The rules that keep one congestion feedback mechanism for a whole BUNDLE group (RFC 8888 section 6: an endpoint uses one mechanism per
/// session) and one transport-wide sequence number extension (design decisions R3 and R12). The negotiator keeps what an answer shares with an
/// offer; these functions choose between the mechanisms the answer could keep and strip the rest, so a group never carries two.
/// </summary>
/// <remarks>
/// <b>Order.</b> The mechanism the group already negotiated stays while a section still offers it, so a re-offer does not flip it. With nothing to
/// keep, <c>transport-cc</c> wins over RFC 8888 when both are offered (R3). Of the two transport-wide sequence number extensions, the draft-01 form
/// wins over <c>transport-wide-cc-02</c> when both are offered (R12), and <c>transport-wide-cc-02</c> is kept only when it is offered alone.
/// </remarks>
public static class SdpCongestionControl
{
    /// <summary>The URI of the transport-wide sequence number of draft-holmer-rmcat-transport-wide-cc-extensions-01.</summary>
    public const string TransportSequenceNumberUri = "http://www.ietf.org/id/draft-holmer-rmcat-transport-wide-cc-extensions-01";

    /// <summary>The URI of the <c>transport-wide-cc-02</c> sequence number.</summary>
    public const string TransportSequenceNumberV2Uri = "http://www.webrtc.org/experiments/rtp-hdrext/transport-wide-cc-02";

    /// <summary>The RTCP feedback type of transport-wide congestion control feedback.</summary>
    public const string TransportCcFeedbackType = "transport-cc";

    /// <summary>The RTCP feedback type of RFC 8888 (<c>ack</c> with the parameter <c>ccfb</c>).</summary>
    public const string AckFeedbackType = "ack";

    /// <summary>The parameter of <c>ack</c> that names RFC 8888.</summary>
    public const string CongestionControlFeedbackParameter = "ccfb";

    /// <summary>
    /// Gets the mechanisms a section lists. Transport-wide feedback counts only with a transport-wide sequence number extension in the section: the
    /// feedback is built from it.
    /// </summary>
    /// <param name="section">An offered or answered section.</param>
    public static SdpCongestionMechanisms Of(in SdpMediaSection section)
    {
        SdpCongestionMechanisms found = SdpCongestionMechanisms.None;
        bool transportFeedback = false;
        foreach (SdpRtcpFeedback item in section.RtcpFeedback.Span)
        {
            transportFeedback |= IsTransportCc(item);
            if (IsCongestionControlFeedback(item))
            {
                found |= SdpCongestionMechanisms.CongestionControlFeedback;
            }
        }

        if (transportFeedback && HasSequenceNumber(section.ExtMaps.Span))
        {
            found |= SdpCongestionMechanisms.TransportCc;
        }

        return found;
    }

    /// <summary>
    /// Chooses the mechanism of a group from the mechanisms its sections list: <paramref name="previous"/> when it is still listed, else
    /// transport-wide feedback when listed, else RFC 8888, else none.
    /// </summary>
    /// <param name="listed">The union of <see cref="Of"/> over the group's sections.</param>
    /// <param name="previous">The mechanism the group negotiated before, or <see cref="SdpCongestionMechanisms.None"/>.</param>
    public static SdpCongestionMechanisms Choose(SdpCongestionMechanisms listed, SdpCongestionMechanisms previous)
    {
        if (previous != SdpCongestionMechanisms.None && (listed & previous) == previous)
        {
            return previous;
        }

        if ((listed & SdpCongestionMechanisms.TransportCc) != 0)
        {
            return SdpCongestionMechanisms.TransportCc;
        }

        return (listed & SdpCongestionMechanisms.CongestionControlFeedback) != 0
            ? SdpCongestionMechanisms.CongestionControlFeedback
            : SdpCongestionMechanisms.None;
    }

    /// <summary>
    /// Gets whether a section lists the draft-01 transport-wide sequence number extension. A group that has it anywhere drops
    /// <c>transport-wide-cc-02</c> everywhere (<see cref="Restrict"/>).
    /// </summary>
    /// <param name="section">An answered section.</param>
    public static bool HasDraft01SequenceNumber(in SdpMediaSection section)
    {
        foreach (SdpExtMap map in section.ExtMaps.Span)
        {
            if (map.Uri.Equals(TransportSequenceNumberUri, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Strips what the group's chosen mechanism does not use from an answered section: with transport-wide feedback the RFC 8888 feedback goes, and
    /// <c>transport-wide-cc-02</c> goes when <paramref name="groupHasDraft01"/>; with RFC 8888 the transport-wide feedback and both sequence number
    /// extensions go. Nothing else of the section changes.
    /// </summary>
    /// <param name="answer">The answered section.</param>
    /// <param name="chosen">The group's mechanism (<see cref="Choose"/>).</param>
    /// <param name="groupHasDraft01">Whether any section of the group lists the draft-01 extension.</param>
    public static SdpMediaSection Restrict(in SdpMediaSection answer, SdpCongestionMechanisms chosen, bool groupHasDraft01)
    {
        if (chosen == SdpCongestionMechanisms.None)
        {
            return answer;
        }

        bool transportCc = chosen == SdpCongestionMechanisms.TransportCc;
        var feedback = new List<SdpRtcpFeedback>(answer.RtcpFeedback.Length);
        foreach (SdpRtcpFeedback item in answer.RtcpFeedback.Span)
        {
            if (transportCc ? IsCongestionControlFeedback(item) : IsTransportCc(item))
            {
                continue;
            }

            feedback.Add(item);
        }

        var extensions = new List<SdpExtMap>(answer.ExtMaps.Length);
        foreach (SdpExtMap map in answer.ExtMaps.Span)
        {
            bool v2 = map.Uri.Equals(TransportSequenceNumberV2Uri, StringComparison.Ordinal);
            bool draft01 = map.Uri.Equals(TransportSequenceNumberUri, StringComparison.Ordinal);
            if (transportCc ? v2 && groupHasDraft01 : v2 || draft01)
            {
                continue;
            }

            extensions.Add(map);
        }

        return answer with { RtcpFeedback = feedback.ToArray(), ExtMaps = extensions.ToArray() };
    }

    private static bool HasSequenceNumber(ReadOnlySpan<SdpExtMap> maps)
    {
        foreach (SdpExtMap map in maps)
        {
            if (map.Uri.Equals(TransportSequenceNumberUri, StringComparison.Ordinal) ||
                map.Uri.Equals(TransportSequenceNumberV2Uri, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsTransportCc(in SdpRtcpFeedback item) =>
        item.Type.Equals(TransportCcFeedbackType, StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(item.Parameters);

    private static bool IsCongestionControlFeedback(in SdpRtcpFeedback item) =>
        item.Type.Equals(AckFeedbackType, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(item.Parameters, CongestionControlFeedbackParameter, StringComparison.OrdinalIgnoreCase);
}

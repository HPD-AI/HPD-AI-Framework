#nullable enable

namespace HPD.Media.RtpTransport;

/// <summary>The feedback mechanisms one codec negotiated (<c>a=rtcp-fb</c>, RFC 4585 section 4.2), as flags.</summary>
internal readonly record struct RtpCodecFeedback(
    bool Nack,
    bool PictureLossIndication,
    bool FullIntraRequest,
    bool TransportCc,
    bool ReceiverEstimatedMaximumBitrate,
    bool CongestionControlFeedback)
{
    /// <summary>
    /// Reads the feedback of a codec. This is the only place the feedback tokens of a codec are interpreted.
    /// </summary>
    /// <param name="codec">The codec, or null (no feedback).</param>
    public static RtpCodecFeedback Of(RtpCodecParameters? codec)
    {
        if (codec is null)
        {
            return default;
        }

        bool nack = false, pli = false, fir = false, transportCc = false, remb = false, ccfb = false;
        foreach (RtpRtcpFeedback feedback in codec.RtcpFeedback)
        {
            if (feedback == RtpRtcpFeedback.Nack)
            {
                nack = true;
            }
            else if (feedback == RtpRtcpFeedback.PictureLossIndication)
            {
                pli = true;
            }
            else if (feedback == RtpRtcpFeedback.FullIntraRequest)
            {
                fir = true;
            }
            else if (feedback == RtpRtcpFeedback.TransportCc)
            {
                transportCc = true;
            }
            else if (feedback == RtpRtcpFeedback.ReceiverEstimatedMaximumBitrate)
            {
                remb = true;
            }
            else if (feedback == RtpRtcpFeedback.CongestionControlFeedback)
            {
                ccfb = true;
            }
        }

        return new RtpCodecFeedback(nack, pli, fir, transportCc, remb, ccfb);
    }
}

/// <summary>The congestion feedback mechanism a transport uses (design 3.2): at most one, for the whole BUNDLE group.</summary>
internal enum RtpCongestionMechanism
{
    /// <summary>No congestion feedback.</summary>
    None = 0,

    /// <summary>Transport-wide congestion control feedback (RTPFB FMT 15, draft-holmer-rmcat-transport-wide-cc-extensions-01).</summary>
    TransportCc = 1,

    /// <summary>RTP congestion control feedback (RFC 8888).</summary>
    CongestionControlFeedback = 2
}

/// <summary>
/// Which feedback loops a transport runs, derived from the negotiated codecs and extensions in one place
/// (<see cref="RtpTransport.Apply"/>, design 3.2); immutable, swapped whole. Nothing else interprets feedback tokens: the transport never sends a
/// feedback type the answer's <c>rtcp-fb</c> did not include (RFC 4585 section 4.2).
/// </summary>
/// <param name="GenerateNack">A receiving codec has <c>nack</c>: the transport requests lost packets (RFC 4585 section 4.2).</param>
/// <param name="ResendOnNack">A sending codec has <c>nack</c>: the transport resends on request (the retransmission store).</param>
/// <param name="RequestPictureLoss">A receiving codec has <c>nack pli</c>: the transport may send a picture loss indication.</param>
/// <param name="RequestFullIntra">A receiving codec has <c>ccm fir</c>: the transport may send a full intra request.</param>
/// <param name="AnswerPictureLoss">A sending codec has <c>nack pli</c>: a received indication is acted on.</param>
/// <param name="AnswerFullIntra">A sending codec has <c>ccm fir</c>: a received request is acted on.</param>
/// <param name="Mechanism">The congestion feedback mechanism, kept across renegotiations.</param>
/// <param name="GenerateCongestionFeedback">The transport sends congestion feedback for the packets it receives.</param>
/// <param name="ConsumeCongestionFeedback">The transport uses congestion feedback for the packets it sends.</param>
/// <param name="ReceiverEstimatedMaximumBitrateCap">A sending codec has <c>goog-remb</c>: a received REMB caps the rate.</param>
/// <param name="TransportSequenceKind">The transport-wide sequence number extension in use, or null.</param>
/// <param name="SendRtx">A sending codec has <c>nack</c> and an RTX format is paired with it (<see cref="RtpSenderParameters.Rtx"/>): the transport answers a NACK with an RTX packet on its own SSRC (RFC 4588).</param>
/// <param name="GenerateRemb">A receiving codec has <c>goog-remb</c> and the absolute send time may be received: the transport estimates what it can receive and says so (V-S6 group video design section 5).</param>
internal sealed record RtpFeedbackSet(
    bool GenerateNack,
    bool ResendOnNack,
    bool RequestPictureLoss,
    bool RequestFullIntra,
    bool AnswerPictureLoss,
    bool AnswerFullIntra,
    RtpCongestionMechanism Mechanism,
    bool GenerateCongestionFeedback,
    bool ConsumeCongestionFeedback,
    bool ReceiverEstimatedMaximumBitrateCap,
    RtpHeaderExtensionKind? TransportSequenceKind,
    bool SendRtx,
    bool GenerateRemb)
{
    /// <summary>The set of a transport that negotiated nothing.</summary>
    public static RtpFeedbackSet None { get; } = new(false, false, false, false, false, false, RtpCongestionMechanism.None, false, false, false, null, false, false);

    /// <summary>
    /// Derives the set from the codecs of the sections that send and receive, the extension map, and the previous mechanism.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Transport-cc</b> is available when a codec of the BUNDLE group lists <c>transport-cc</c> and a transport-wide sequence
    /// number extension is negotiated: libwebrtc enables send-side estimation only with both, and the draft has no SDP section of
    /// its own. The extension's direction decides each way (RFC 8285 section 6): the transport generates feedback only when it
    /// may receive the extension, and uses feedback only when it may send it.
    /// </para>
    /// <para>
    /// <b>RFC 8888</b> is available when a codec lists <c>ack ccfb</c> (its wildcard payload type, RFC 8888 section 6, is carried by
    /// every codec the negotiation lists it for).
    /// </para>
    /// <para>
    /// <b>One mechanism per transport.</b> The choice is made for the group, not per section (RFC 8888 section 6; the
    /// <c>transport-wide-cc-02</c> text says the same). The previous mechanism stays while the negotiation still offers it, so a
    /// re-offer does not flip it; it changes only when the negotiation no longer has it. With nothing to keep, transport-cc is
    /// chosen when available, else RFC 8888.
    /// </para>
    /// </remarks>
    /// <param name="sending">The codecs of the senders that can send.</param>
    /// <param name="receiving">The codecs of the receivers that can receive.</param>
    /// <param name="map">The negotiated header extensions.</param>
    /// <param name="previous">The mechanism of the previous negotiation.</param>
    /// <param name="rtxPaired">A sender that can send has an RTX stream: <see cref="RtpSenderParameters.Rtx"/> was given and its codec has <c>nack</c>. RTX is the second half of resend on NACK, so it counts only with <see cref="ResendOnNack"/>.</param>
    public static RtpFeedbackSet Derive(
        IReadOnlyList<RtpCodecParameters> sending,
        IReadOnlyList<RtpCodecParameters> receiving,
        RtpHeaderExtensionMap map,
        RtpCongestionMechanism previous,
        bool rtxPaired)
    {
        RtpCodecFeedback send = Union(sending);
        RtpCodecFeedback receive = Union(receiving);
        RtpHeaderExtensionKind? sequenceKind = map.TransportSequenceKind;
        bool transportCcConsume = send.TransportCc && sequenceKind is { } sendKind && map.CanSend(sendKind);
        bool transportCcGenerate = receive.TransportCc && sequenceKind is { } receiveKind && map.CanReceive(receiveKind);
        bool transportCcAvailable = transportCcConsume || transportCcGenerate;
        bool ccfbAvailable = send.CongestionControlFeedback || receive.CongestionControlFeedback;

        RtpCongestionMechanism mechanism =
            previous == RtpCongestionMechanism.TransportCc && transportCcAvailable ? RtpCongestionMechanism.TransportCc :
            previous == RtpCongestionMechanism.CongestionControlFeedback && ccfbAvailable ? RtpCongestionMechanism.CongestionControlFeedback :
            transportCcAvailable ? RtpCongestionMechanism.TransportCc :
            ccfbAvailable ? RtpCongestionMechanism.CongestionControlFeedback :
            RtpCongestionMechanism.None;

        bool generate = mechanism switch
        {
            RtpCongestionMechanism.TransportCc => transportCcGenerate,
            RtpCongestionMechanism.CongestionControlFeedback => receive.CongestionControlFeedback,
            _ => false
        };
        bool consume = mechanism switch
        {
            RtpCongestionMechanism.TransportCc => transportCcConsume,
            RtpCongestionMechanism.CongestionControlFeedback => send.CongestionControlFeedback,
            _ => false
        };

        return new RtpFeedbackSet(
            GenerateNack: receive.Nack,
            ResendOnNack: send.Nack,
            RequestPictureLoss: receive.PictureLossIndication,
            RequestFullIntra: receive.FullIntraRequest,
            AnswerPictureLoss: send.PictureLossIndication,
            AnswerFullIntra: send.FullIntraRequest,
            Mechanism: mechanism,
            GenerateCongestionFeedback: generate,
            ConsumeCongestionFeedback: consume,
            ReceiverEstimatedMaximumBitrateCap: send.ReceiverEstimatedMaximumBitrate,
            TransportSequenceKind: sequenceKind,
            SendRtx: rtxPaired && send.Nack,
            // RFC 8888 states every packet's arrival to the sender, which then judges the path itself: no estimate of ours beside it.
            GenerateRemb: receive.ReceiverEstimatedMaximumBitrate && map.CanReceive(RtpHeaderExtensionKind.AbsoluteSendTime) &&
                mechanism != RtpCongestionMechanism.CongestionControlFeedback);
    }

    /// <summary>
    /// Whether the peer reports the arrival of what is sent with <paramref name="codec"/>. A peer may take the mechanism for one codec of the group and not for
    /// another: LiveKit's server has <c>transport-cc</c> for video only, and a number on an audio packet is a gap in its reports. While the
    /// transport uses no congestion feedback the answer is true: nothing is concluded from what stays unreported.
    /// </summary>
    /// <param name="codec">The codec a sender negotiated, or null.</param>
    public bool Reports(RtpCodecParameters? codec) => !ConsumeCongestionFeedback || Mechanism switch
    {
        RtpCongestionMechanism.TransportCc => RtpCodecFeedback.Of(codec).TransportCc,
        RtpCongestionMechanism.CongestionControlFeedback => RtpCodecFeedback.Of(codec).CongestionControlFeedback,
        _ => true
    };

    private static RtpCodecFeedback Union(IReadOnlyList<RtpCodecParameters> codecs)
    {
        var all = default(RtpCodecFeedback);
        foreach (RtpCodecParameters codec in codecs)
        {
            RtpCodecFeedback one = RtpCodecFeedback.Of(codec);
            all = new RtpCodecFeedback(
                all.Nack || one.Nack,
                all.PictureLossIndication || one.PictureLossIndication,
                all.FullIntraRequest || one.FullIntraRequest,
                all.TransportCc || one.TransportCc,
                all.ReceiverEstimatedMaximumBitrate || one.ReceiverEstimatedMaximumBitrate,
                all.CongestionControlFeedback || one.CongestionControlFeedback);
        }

        return all;
    }
}

#nullable enable

using HPD.Media.RtpTransport;

namespace HPD.Video.Pipeline;

public sealed partial class RtpVideoMediaMap
{
    // What the pipeline uses of RTCP feedback (RFC 4585, RFC 5104, transport-wide congestion control). REMB says what this side can receive,
    // so only the received formats take it.
    private static readonly RtpRtcpFeedback[] UsedFeedback =
    [
        RtpRtcpFeedback.Nack,
        RtpRtcpFeedback.PictureLossIndication,
        RtpRtcpFeedback.FullIntraRequest,
        RtpRtcpFeedback.TransportCc
    ];

    /// <summary>
    /// Returns what <see cref="RtpTransport.Apply"/> needs for the sender and receiver: the codecs, RTX where both sides list
    /// it, and the feedback both sides list.
    /// </summary>
    /// <param name="sender">The video sender, or null.</param>
    /// <param name="receiver">The video receiver, or null.</param>
    /// <param name="rtcpMux">Whether RTCP is multiplexed with RTP.</param>
    public RtpTransportParameters CreateTransportParameters(RtpSender? sender, RtpReceiver? receiver, bool rtcpMux = true)
    {
        var senders = new List<RtpSenderParameters>(1);
        if (sender is not null)
        {
            Entry ours = Find([.. local], send)!;
            RtpCodecParameters? peerRtx = FindRtx(remote, remoteRtx, send);
            senders.Add(new RtpSenderParameters
            {
                Sender = sender,
                CanSend = CanSend,
                Codec = send.Codec with { RtcpFeedback = CommonFeedback(ours, send) },
                Rtx = peerRtx is not null && FindRtx(local, localRtx, ours) is not null
                    ? new RtpRtxParameters(peerRtx.PayloadType, RtxTime(peerRtx))
                    : null
            });
        }

        var receivers = new List<RtpReceiverParameters>(1);
        if (receiver is not null)
        {
            var codecs = new List<RtpCodecParameters>();
            var repairs = new List<RtpCodecParameters>();
            foreach (Entry ours in local)
            {
                Entry? peer = Find([.. remote], ours);
                RtpRtcpFeedback remb = RtpRtcpFeedback.ReceiverEstimatedMaximumBitrate;
                codecs.Add(ours.Codec with
                {
                    RtcpFeedback = peer is null ? []
                        : Lists(ours.Codec, remb) && Lists(peer.Codec, remb) ? [.. CommonFeedback(ours, peer), remb]
                        : CommonFeedback(ours, peer)
                });
                if (peer is not null && FindRtx(local, localRtx, ours) is { } rtx && FindRtx(remote, remoteRtx, peer) is not null)
                {
                    repairs.Add(rtx);
                }
            }

            codecs.AddRange(repairs);
            receivers.Add(new RtpReceiverParameters { Receiver = receiver, CanReceive = CanReceive, Codecs = codecs });
        }

        return new RtpTransportParameters { RtcpMux = rtcpMux, Senders = senders, Receivers = receivers };
    }

    // Whether both sides list nack pli for a payload type this side receives (RFC 4585 section 6.3.1).
    internal bool NegotiatesPictureLoss(byte payloadType)
    {
        foreach (Entry ours in local)
        {
            if (ours.Codec.PayloadType == payloadType)
            {
                return Find([.. remote], ours) is { } peer &&
                    Lists(ours.Codec, RtpRtcpFeedback.PictureLossIndication) &&
                    Lists(peer.Codec, RtpRtcpFeedback.PictureLossIndication);
            }
        }

        return false;
    }

    private static RtpRtcpFeedback[] CommonFeedback(Entry ours, Entry peer) =>
        [.. UsedFeedback.Where(wanted => Lists(ours.Codec, wanted) && Lists(peer.Codec, wanted))];

    private static bool Lists(RtpCodecParameters codec, RtpRtcpFeedback wanted) =>
        codec.RtcpFeedback.Any(feedback =>
            string.Equals(feedback.Type, wanted.Type, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(feedback.Parameter, wanted.Parameter, StringComparison.OrdinalIgnoreCase));

    private static RtpCodecParameters? FindRtx(Entry[] entries, RtpCodecParameters[] repairs, Entry primary)
    {
        foreach (RtpCodecParameters rtx in repairs)
        {
            // A repair format on a number a media format has is neither.
            if (rtx.TryGetRtxParameters(out byte apt, out _) && apt == primary.Codec.PayloadType &&
                !entries.Any(entry => entry.Codec.PayloadType == rtx.PayloadType))
            {
                return rtx;
            }
        }

        return null;
    }

    private static TimeSpan? RtxTime(RtpCodecParameters rtx) =>
        rtx.TryGetRtxParameters(out _, out TimeSpan? time) ? time : null;
}

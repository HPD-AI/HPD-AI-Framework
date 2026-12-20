#nullable enable

namespace HPD.Media.RtpTransport.Tests;

/// <summary>
/// The feedback loops a transport runs, derived in one place from the negotiated codecs and extensions (design 3.2). The rules:
/// RFC 4585 section 4.2 (feedback is used only if the answer negotiated it), RFC 8285 section 6 (the extension's direction),
/// RFC 8888 section 6 (one mechanism; kept across re-offers), and the transport-cc rule of design 3.2.
/// </summary>
public sealed class FeedbackSetTests
{
    private const string SequenceUri = RtpHeaderExtension.TransportSequenceNumberUri;
    private const string SequenceV2Uri = RtpHeaderExtension.TransportSequenceNumberV2Uri;

    private static RtpCodecParameters Opus(params RtpRtcpFeedback[] feedback) => Codecs.Opus(nack: false) with { RtcpFeedback = feedback };

    private static RtpHeaderExtensionMap Map(params (int Id, string Uri, RtpHeaderExtensionDirection Direction)[] entries) =>
        RtpHeaderExtensionMap.Create(
            [.. entries.Select(static e => new RtpHeaderExtension { Id = e.Id, Uri = e.Uri, Direction = e.Direction })],
            allowMixed: false);

    private static RtpHeaderExtensionMap Sequence(RtpHeaderExtensionDirection direction = RtpHeaderExtensionDirection.SendReceive, string uri = SequenceUri) =>
        Map((3, uri, direction));

    private static RtpFeedbackSet Derive(RtpCodecParameters[] sending, RtpCodecParameters[] receiving, RtpHeaderExtensionMap? map = null, RtpCongestionMechanism previous = RtpCongestionMechanism.None, bool rtxPaired = false) =>
        RtpFeedbackSet.Derive(sending, receiving, map ?? RtpHeaderExtensionMap.Empty, previous, rtxPaired);

    [Fact]
    public void Rtx_IsSentOnlyWhenResendIsOn_AndAnRtxFormatIsPaired()
    {
        // The sending codec has nack and an RTX format is paired (design section 3.2 and handover from Q1): the transport answers with RTX.
        Assert.True(Derive([Opus(RtpRtcpFeedback.Nack)], [], rtxPaired: true).SendRtx);

        // RTX without nack on the codec is no resend at all; nack without a paired format is a resend on the media SSRC.
        Assert.False(Derive([Opus()], [], rtxPaired: true).SendRtx);
        Assert.False(Derive([Opus(RtpRtcpFeedback.Nack)], [], rtxPaired: false).SendRtx);
        Assert.True(Derive([Opus(RtpRtcpFeedback.Nack)], [], rtxPaired: false).ResendOnNack);
    }

    [Fact]
    public void TheSdpTokens_AreTheTypedConstants()
    {
        Assert.Equal(new RtpRtcpFeedback("nack"), RtpRtcpFeedback.Nack);
        Assert.Equal(new RtpRtcpFeedback("nack", "pli"), RtpRtcpFeedback.PictureLossIndication);
        Assert.Equal(new RtpRtcpFeedback("ccm", "fir"), RtpRtcpFeedback.FullIntraRequest);
        Assert.Equal(new RtpRtcpFeedback("transport-cc"), RtpRtcpFeedback.TransportCc);
        Assert.Equal(new RtpRtcpFeedback("goog-remb"), RtpRtcpFeedback.ReceiverEstimatedMaximumBitrate);
        Assert.Equal(new RtpRtcpFeedback("ack", "ccfb"), RtpRtcpFeedback.CongestionControlFeedback);
    }

    [Fact]
    public void ACodecsFeedback_IsReadByItsExactTokens()
    {
        Assert.Equal(default, RtpCodecFeedback.Of(null));
        Assert.Equal(default, RtpCodecFeedback.Of(Opus()));
        Assert.Equal(new RtpCodecFeedback(true, false, false, false, false, false), RtpCodecFeedback.Of(Opus(RtpRtcpFeedback.Nack)));
        Assert.Equal(new RtpCodecFeedback(false, true, false, false, false, false), RtpCodecFeedback.Of(Opus(RtpRtcpFeedback.PictureLossIndication)));     // "nack pli" is not "nack"
        Assert.Equal(new RtpCodecFeedback(false, false, true, false, false, false), RtpCodecFeedback.Of(Opus(RtpRtcpFeedback.FullIntraRequest)));
        Assert.Equal(new RtpCodecFeedback(false, false, false, true, false, false), RtpCodecFeedback.Of(Opus(RtpRtcpFeedback.TransportCc)));
        Assert.Equal(new RtpCodecFeedback(false, false, false, false, true, false), RtpCodecFeedback.Of(Opus(RtpRtcpFeedback.ReceiverEstimatedMaximumBitrate)));
        Assert.Equal(new RtpCodecFeedback(false, false, false, false, false, true), RtpCodecFeedback.Of(Opus(RtpRtcpFeedback.CongestionControlFeedback)));
        Assert.Equal(default, RtpCodecFeedback.Of(Opus(new RtpRtcpFeedback("ack"), new RtpRtcpFeedback("ccm"), new RtpRtcpFeedback("nack", "sli"), new RtpRtcpFeedback("NACK"))));
    }

    [Fact]
    public void NothingNegotiated_RunsNoLoop()
    {
        Assert.Equal(RtpFeedbackSet.None, Derive([], []));
        Assert.Equal(RtpCongestionMechanism.None, RtpFeedbackSet.None.Mechanism);
    }

    [Fact]
    public void Nack_GeneratesFromAReceivingCodec_AndResendsFromASendingCodec()
    {
        RtpFeedbackSet receiveOnly = Derive([Opus()], [Opus(RtpRtcpFeedback.Nack)]);
        Assert.True(receiveOnly.GenerateNack);
        Assert.False(receiveOnly.ResendOnNack);

        RtpFeedbackSet sendOnly = Derive([Opus(RtpRtcpFeedback.Nack)], [Opus()]);
        Assert.False(sendOnly.GenerateNack);
        Assert.True(sendOnly.ResendOnNack);
    }

    [Fact]
    public void PictureLossAndFullIntraRequests_FollowTheirDirection()
    {
        RtpFeedbackSet set = Derive([Opus(RtpRtcpFeedback.PictureLossIndication)], [Opus(RtpRtcpFeedback.FullIntraRequest)]);

        Assert.True(set.AnswerPictureLoss);
        Assert.False(set.AnswerFullIntra);
        Assert.False(set.RequestPictureLoss);
        Assert.True(set.RequestFullIntra);
    }

    [Fact]
    public void TransportCc_NeedsBothTheCodecFeedback_AndATransportSequenceExtension()
    {
        RtpCodecParameters[] with = [Opus(RtpRtcpFeedback.TransportCc)];

        Assert.Equal(RtpCongestionMechanism.None, Derive(with, with).Mechanism);                              // feedback without the extension
        Assert.Equal(RtpCongestionMechanism.None, Derive([Opus()], [Opus()], Sequence()).Mechanism);          // the extension without feedback

        RtpFeedbackSet both = Derive(with, with, Sequence());
        Assert.Equal(RtpCongestionMechanism.TransportCc, both.Mechanism);
        Assert.True(both.GenerateCongestionFeedback);
        Assert.True(both.ConsumeCongestionFeedback);
        Assert.Equal(RtpHeaderExtensionKind.TransportSequenceNumber, both.TransportSequenceKind);
    }

    [Fact]
    public void TransportCc_FollowsTheExtensionsDirection()
    {
        RtpCodecParameters[] with = [Opus(RtpRtcpFeedback.TransportCc)];

        // The peer may send the extension (we receive it): we generate feedback, and we do not use feedback for what we send.
        RtpFeedbackSet receiveOnly = Derive(with, with, Sequence(RtpHeaderExtensionDirection.ReceiveOnly));
        Assert.True(receiveOnly.GenerateCongestionFeedback);
        Assert.False(receiveOnly.ConsumeCongestionFeedback);

        // We send the extension: we use the peer's feedback, and we generate none.
        RtpFeedbackSet sendOnly = Derive(with, with, Sequence(RtpHeaderExtensionDirection.SendOnly));
        Assert.False(sendOnly.GenerateCongestionFeedback);
        Assert.True(sendOnly.ConsumeCongestionFeedback);
    }

    [Fact]
    public void TransportCc_ASendOnlyCodecListIsEnoughForConsumption_AndAReceiveOnlyOneForGeneration()
    {
        RtpCodecParameters[] with = [Opus(RtpRtcpFeedback.TransportCc)];

        RtpFeedbackSet sending = Derive(with, [Opus()], Sequence());
        Assert.True(sending.ConsumeCongestionFeedback);
        Assert.False(sending.GenerateCongestionFeedback);

        RtpFeedbackSet receiving = Derive([Opus()], with, Sequence());
        Assert.False(receiving.ConsumeCongestionFeedback);
        Assert.True(receiving.GenerateCongestionFeedback);
    }

    [Fact]
    public void Draft01IsPreferred_WhenBothSequenceExtensionsAreNegotiated_AndV02AloneCounts()
    {
        RtpCodecParameters[] with = [Opus(RtpRtcpFeedback.TransportCc)];
        RtpHeaderExtensionMap both = Map((3, SequenceUri, RtpHeaderExtensionDirection.SendReceive), (4, SequenceV2Uri, RtpHeaderExtensionDirection.SendReceive));

        Assert.Equal(RtpHeaderExtensionKind.TransportSequenceNumber, Derive(with, with, both).TransportSequenceKind);
        Assert.Equal(RtpHeaderExtensionKind.TransportSequenceNumberV2, Derive(with, with, Sequence(uri: SequenceV2Uri)).TransportSequenceKind);
        Assert.Equal(RtpCongestionMechanism.TransportCc, Derive(with, with, Sequence(uri: SequenceV2Uri)).Mechanism);
    }

    [Fact]
    public void Rfc8888_IsUsedWhenItIsTheOnlyMechanism_NeedsNoExtension_AndLosesToTransportCc()
    {
        RtpCodecParameters[] ccfb = [Opus(RtpRtcpFeedback.CongestionControlFeedback)];
        RtpFeedbackSet only = Derive(ccfb, ccfb);
        Assert.Equal(RtpCongestionMechanism.CongestionControlFeedback, only.Mechanism);
        Assert.True(only.GenerateCongestionFeedback);
        Assert.True(only.ConsumeCongestionFeedback);
        Assert.Null(only.TransportSequenceKind);

        RtpCodecParameters[] both = [Opus(RtpRtcpFeedback.TransportCc, RtpRtcpFeedback.CongestionControlFeedback)];
        Assert.Equal(RtpCongestionMechanism.TransportCc, Derive(both, both, Sequence()).Mechanism);
        Assert.Equal(RtpCongestionMechanism.CongestionControlFeedback, Derive(both, both).Mechanism);        // transport-cc without its extension is not available
    }

    [Fact]
    public void TheMechanism_IsKeptAcrossReOffers_UnlessTheNegotiationDropsIt()
    {
        RtpCodecParameters[] both = [Opus(RtpRtcpFeedback.TransportCc, RtpRtcpFeedback.CongestionControlFeedback)];
        RtpHeaderExtensionMap sequence = Sequence();

        // Both are offered again; the one in use stays, whichever it is (RFC 8888 section 6).
        Assert.Equal(RtpCongestionMechanism.CongestionControlFeedback, Derive(both, both, sequence, RtpCongestionMechanism.CongestionControlFeedback).Mechanism);
        Assert.Equal(RtpCongestionMechanism.TransportCc, Derive(both, both, sequence, RtpCongestionMechanism.TransportCc).Mechanism);

        // The one in use is gone: the other takes over, or none is left.
        RtpCodecParameters[] ccfbOnly = [Opus(RtpRtcpFeedback.CongestionControlFeedback)];
        RtpCodecParameters[] tccOnly = [Opus(RtpRtcpFeedback.TransportCc)];
        Assert.Equal(RtpCongestionMechanism.CongestionControlFeedback, Derive(ccfbOnly, ccfbOnly, sequence, RtpCongestionMechanism.TransportCc).Mechanism);
        Assert.Equal(RtpCongestionMechanism.TransportCc, Derive(tccOnly, tccOnly, sequence, RtpCongestionMechanism.CongestionControlFeedback).Mechanism);
        Assert.Equal(RtpCongestionMechanism.None, Derive([Opus()], [Opus()], sequence, RtpCongestionMechanism.TransportCc).Mechanism);
    }

    [Fact]
    public void RembCapsTheRate_WhenASendingCodecNegotiatedIt()
    {
        Assert.True(Derive([Opus(RtpRtcpFeedback.ReceiverEstimatedMaximumBitrate)], []).ReceiverEstimatedMaximumBitrateCap);
        Assert.False(Derive([], [Opus(RtpRtcpFeedback.ReceiverEstimatedMaximumBitrate)]).ReceiverEstimatedMaximumBitrateCap);
    }

    [Fact]
    public async Task Apply_DerivesTheSetFromTheLiveSendersAndReceivers_AndKeepsTheOnesItDidNotList()
    {
        await using TransportKit kit = TransportKit.Create(negotiate: false);
        Assert.Equal(RtpFeedbackSet.None, kit.Transport.Feedback);
        RtpSender second = kit.Transport.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Audio, Ssrc = 0x33333333 });
        RtpHeaderExtension[] extensions = [new RtpHeaderExtension { Id = 3, Uri = SequenceUri }];

        kit.Transport.Apply(new RtpTransportParameters
        {
            HeaderExtensions = extensions,
            Senders =
            [
                new RtpSenderParameters { Sender = kit.Sender, Codec = Opus(RtpRtcpFeedback.Nack, RtpRtcpFeedback.TransportCc), Mid = "0" },
                new RtpSenderParameters { Sender = second, Codec = Opus(), Mid = "1" }
            ],
            Receivers = [new RtpReceiverParameters { Receiver = kit.Receiver, Codecs = [Opus(RtpRtcpFeedback.PictureLossIndication)], Mid = "0", RemoteSources = [new RtpRemoteSource(Wire.PeerSsrc)] }]
        });

        RtpFeedbackSet first = kit.Transport.Feedback;
        Assert.True(first.ResendOnNack);
        Assert.False(first.GenerateNack);
        Assert.True(first.RequestPictureLoss);
        Assert.Equal(RtpCongestionMechanism.TransportCc, first.Mechanism);
        Assert.True(first.ConsumeCongestionFeedback);
        Assert.False(first.GenerateCongestionFeedback);                                                    // no receiving codec lists transport-cc

        // A second apply lists only the second sender: the first keeps its codec, so its loops stay on.
        kit.Transport.Apply(new RtpTransportParameters
        {
            HeaderExtensions = extensions,
            Senders = [new RtpSenderParameters { Sender = second, Codec = Opus(), Mid = "1" }]
        });
        Assert.Equal(first, kit.Transport.Feedback);

        // The first sender stops sending: its loops go off.
        kit.Transport.Apply(new RtpTransportParameters
        {
            HeaderExtensions = extensions,
            Senders = [new RtpSenderParameters { Sender = kit.Sender, CanSend = false, Codec = Opus(RtpRtcpFeedback.Nack, RtpRtcpFeedback.TransportCc), Mid = "0" }]
        });
        Assert.False(kit.Transport.Feedback.ResendOnNack);
        Assert.Equal(RtpCongestionMechanism.None, kit.Transport.Feedback.Mechanism);
    }

    [Fact]
    public async Task Apply_KeepsTheCongestionMechanismOfTheTransport_AcrossReOffers()
    {
        await using TransportKit kit = TransportKit.Create(negotiate: false);
        RtpHeaderExtension[] extensions = [new RtpHeaderExtension { Id = 3, Uri = SequenceUri }];
        RtpTransportParameters Offer(params RtpRtcpFeedback[] feedback) => new()
        {
            HeaderExtensions = extensions,
            Senders = [new RtpSenderParameters { Sender = kit.Sender, Codec = Opus(feedback), Mid = "0" }],
            Receivers = [new RtpReceiverParameters { Receiver = kit.Receiver, Codecs = [Opus(feedback)], Mid = "0", RemoteSources = [new RtpRemoteSource(Wire.PeerSsrc)] }]
        };

        kit.Transport.Apply(Offer(RtpRtcpFeedback.CongestionControlFeedback));
        Assert.Equal(RtpCongestionMechanism.CongestionControlFeedback, kit.Transport.Feedback.Mechanism);

        kit.Transport.Apply(Offer(RtpRtcpFeedback.TransportCc, RtpRtcpFeedback.CongestionControlFeedback));
        Assert.Equal(RtpCongestionMechanism.CongestionControlFeedback, kit.Transport.Feedback.Mechanism);         // the re-offer adds transport-cc; the choice stays

        kit.Transport.Apply(Offer(RtpRtcpFeedback.TransportCc));
        Assert.Equal(RtpCongestionMechanism.TransportCc, kit.Transport.Feedback.Mechanism);                        // ccfb is gone
    }

    [Fact]
    public async Task NackNegotiatedOnTheSendingCodec_TurnsTheRetransmissionStoreOn_AndNothingElseDoes()
    {
        (RtpKeying left, RtpKeying right) = Keys.Pair();
        await using TransportKit withNack = TransportKit.Create(left, nack: true);
        await withNack.SendAsync(0);
        ushort sequence = Wire.Sequence((await withNack.Path.WaitForSentAsync(1))[0]);
        withNack.Process(RetransmissionTests.NackFromPeer(right, sequence));
        await withNack.Path.WaitForSentAsync(2);
        Assert.True(withNack.Transport.Feedback.ResendOnNack);

        (RtpKeying left2, RtpKeying right2) = Keys.Pair();
        await using TransportKit receiveNackOnly = TransportKit.Create(left2, nack: false, negotiate: false);
        receiveNackOnly.Transport.Apply(new RtpTransportParameters
        {
            HeaderExtensions = Codecs.Standard(),
            Senders = [new RtpSenderParameters { Sender = receiveNackOnly.Sender, Codec = Opus(), Mid = "0" }],
            Receivers = [new RtpReceiverParameters { Receiver = receiveNackOnly.Receiver, Codecs = [Opus(RtpRtcpFeedback.Nack)], Mid = "0", RemoteSources = [new RtpRemoteSource(Wire.PeerSsrc)] }]
        });
        await receiveNackOnly.SendAsync(0);
        ushort sent = Wire.Sequence((await receiveNackOnly.Path.WaitForSentAsync(1))[0]);
        receiveNackOnly.Process(RetransmissionTests.NackFromPeer(right2, sent));
        await FakePath.SettleAsync();

        Assert.True(receiveNackOnly.Transport.Feedback.GenerateNack);
        Assert.False(receiveNackOnly.Transport.Feedback.ResendOnNack);
        Assert.Equal(1, receiveNackOnly.Path.SentCount);                                                      // no store: nothing resent
    }
}

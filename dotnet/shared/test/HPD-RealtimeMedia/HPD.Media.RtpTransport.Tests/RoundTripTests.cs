#nullable enable

using HPD.Media.Rtcp;

namespace HPD.Media.RtpTransport.Tests;

/// <summary>
/// The round trip of a leg (design section 3.8, R10): SR/RR first, then the ICE check, then RFC 3611 RRTR and DLRR on a receive-only
/// leg, then 100 ms. The RFC 3611 arithmetic is section 4.5: the round trip is <c>A - LRR - DLRR</c>, in 1/65536 s.
/// </summary>
public sealed class RoundTripTests
{
    private static byte[] Xr(uint sender, ulong? rrtr = null, params RtcpDlrrSubBlock[] dlrr)
    {
        byte[] buffer = new byte[RtcpExtendedReportWriter.LengthOf(rrtr is not null, dlrr.Length)];
        Assert.Equal(RtcpPacketStatus.Success, RtcpExtendedReportWriter.TryWrite(
            new RtcpExtendedReport { SenderSsrc = sender, HasReceiverReferenceTime = rrtr is not null, ReceiverReferenceNtpTimestamp = rrtr ?? 0, DelaySinceLastReceiverReports = dlrr },
            buffer,
            out int written));
        return buffer[..written];
    }

    private static RtcpExtendedReport ParseXr(byte[] packet)
    {
        Assert.Equal(RtcpPacketStatus.Success, RtcpExtendedReportReader.TryParse(packet, new RtcpDlrrSubBlock[8], out RtcpExtendedReport report));
        return new RtcpExtendedReport
        {
            SenderSsrc = report.SenderSsrc,
            HasReceiverReferenceTime = report.HasReceiverReferenceTime,
            ReceiverReferenceNtpTimestamp = report.ReceiverReferenceNtpTimestamp,
            DelaySinceLastReceiverReports = report.DelaySinceLastReceiverReports.ToArray()
        };
    }

    private static uint Middle(ulong ntp) => (uint)(ntp >> 16);

    [Fact]
    public async Task AReceiveOnlyLegSendsAnRrtrInItsRegularCompound()
    {
        await using FeedbackKit kit = FeedbackKit.Create();
        kit.ReceivePlain(1);
        kit.Time.Advance(TimeSpan.FromMilliseconds(500));

        ulong ntp = RtpRtcpScheduler.ToNtp(kit.Transport.Rtcp.Now);
        kit.Transport.Rtcp.SendReport();
        await kit.SettleAsync();

        var packets = kit.SentRtcpPackets();
        Assert.Equal(new byte[] { 201, 202, 207 }, packets.Select(static p => p.Type).ToArray());
        RtcpExtendedReport xr = ParseXr(packets[2].Bytes);
        Assert.Equal(Wire.LocalSsrc, xr.SenderSsrc);
        Assert.True(xr.HasReceiverReferenceTime);
        Assert.Equal(ntp, xr.ReceiverReferenceNtpTimestamp);
    }

    [Fact]
    public async Task ALegThatSendsReportsAsASender_SendsNoRrtr()
    {
        // The peer's reception report blocks give a sender its round trip (RFC 3550 section 6.4.1); the extra block is for non-senders.
        await using FeedbackKit kit = FeedbackKit.Create();
        kit.ReceivePlain(1);
        await kit.SendAsync(0);

        kit.Transport.Rtcp.SendReport();
        await kit.SettleAsync();

        var packets = kit.SentRtcpPackets();
        Assert.Equal((byte)200, packets[0].Type);
        Assert.DoesNotContain(packets, static p => p.Type == 207);
    }

    [Fact]
    public async Task NoRrtrIsSentBeforeAnyRemoteSenderIsKnown()
    {
        await using FeedbackKit kit = FeedbackKit.Create();

        kit.Transport.Rtcp.SendReport();
        await kit.SettleAsync();

        Assert.DoesNotContain(kit.SentRtcpPackets(), static p => p.Type == 207);
    }

    [Fact]
    public async Task ADlrrThatAnswersOurRrtrGivesTheRoundTrip_ALRRMinusDlrr()
    {
        await using FeedbackKit kit = FeedbackKit.Create();
        kit.ReceivePlain(1);
        ulong sentNtp = RtpRtcpScheduler.ToNtp(kit.Transport.Rtcp.Now);
        kit.Transport.Rtcp.SendReport();
        await kit.SettleAsync();

        // The block arrives 630 ms later; the peer held it for 0.5 s (DLRR 0x8000 = 32768/65536 s): the round trip is 130 ms.
        kit.Time.Advance(TimeSpan.FromMilliseconds(630));
        byte[] reply = Wire.Join(
            Wire.ReceiverReport(Wire.PeerSsrc),
            Xr(Wire.PeerSsrc, dlrr: new RtcpDlrrSubBlock { Ssrc = Wire.LocalSsrc, LastReceiverReport = Middle(sentNtp), DelaySinceLastReceiverReport = 0x8000 }));
        kit.Transport.ProcessDatagram(reply, reply.Length);

        Assert.Equal(130.0, kit.Transport.RoundTrip.TotalMilliseconds, 0.1);
        Assert.Contains(kit.Sink.RoundTrips, static r => Math.Abs(r.TotalMilliseconds - 130.0) < 0.1);
    }

    [Fact]
    public async Task ADlrrOfAnotherRrtr_OrOfNone_IsIgnored()
    {
        await using FeedbackKit kit = FeedbackKit.Create();
        kit.ReceivePlain(1);
        kit.Transport.Rtcp.SendReport();
        await kit.SettleAsync();
        kit.Time.Advance(TimeSpan.FromMilliseconds(300));

        byte[] reply = Wire.Join(
            Wire.ReceiverReport(Wire.PeerSsrc),
            Xr(
                Wire.PeerSsrc,
                dlrr:
                [
                    new RtcpDlrrSubBlock { Ssrc = Wire.LocalSsrc, LastReceiverReport = 0x12345678, DelaySinceLastReceiverReport = 100 },  // not a block we sent
                    new RtcpDlrrSubBlock { Ssrc = 0x99999999, LastReceiverReport = 1, DelaySinceLastReceiverReport = 0 },                    // not our SSRC
                    new RtcpDlrrSubBlock { Ssrc = Wire.LocalSsrc, LastReceiverReport = 0, DelaySinceLastReceiverReport = 0 }                  // the peer got none
                ]));
        kit.Transport.ProcessDatagram(reply, reply.Length);

        Assert.Equal(RtpTransport.DefaultRoundTrip, kit.Transport.RoundTrip);
        Assert.Empty(kit.Sink.RoundTrips);
    }

    [Fact]
    public async Task APeersRrtrIsAnsweredWithADlrrInTheNextCompound_WithTheDelayItWaited()
    {
        await using FeedbackKit kit = FeedbackKit.Create();
        kit.ReceivePlain(1);
        ulong peerNtp = 0xE1A2B3C4_80000000ul;
        byte[] rrtr = Wire.Join(Wire.ReceiverReport(Wire.PeerSsrc), Xr(Wire.PeerSsrc, rrtr: peerNtp));
        kit.Transport.ProcessDatagram(rrtr, rrtr.Length);

        kit.Time.Advance(TimeSpan.FromMilliseconds(200));
        kit.Transport.Rtcp.SendReport();
        await kit.SettleAsync();

        RtcpExtendedReport xr = ParseXr(kit.SentRtcpPackets().Single(static p => p.Type == 207).Bytes);
        RtcpDlrrSubBlock sub = Assert.Single(xr.DelaySinceLastReceiverReports.ToArray());
        Assert.Equal(Wire.PeerSsrc, sub.Ssrc);
        Assert.Equal(0xB3C48000u, sub.LastReceiverReport);           // the middle 32 bits of the peer's NTP timestamp
        Assert.InRange(sub.DelaySinceLastReceiverReport, 13106u, 13108u);   // 200 ms = 13107.2 / 65536 s

        // Answered once: the next compound carries no DLRR for it.
        kit.Time.Advance(TimeSpan.FromSeconds(1));
        kit.Transport.Rtcp.SendReport();
        await kit.SettleAsync();
        Assert.All(kit.SentRtcpPackets().Where(static p => p.Type == 207).Skip(1), static p => Assert.Empty(ParseXr(p.Bytes).DelaySinceLastReceiverReports.ToArray()));
    }

    [Fact]
    public async Task APeersRrtrFromTheSameSsrcReplacesTheEarlierOne_AndManySendersAreAnsweredTogether()
    {
        await using FeedbackKit kit = FeedbackKit.Create();
        kit.ReceivePlain(1);
        foreach (uint ssrc in new[] { 0xA1u, 0xA2u, 0xA3u })
        {
            byte[] rrtr = Wire.Join(Wire.ReceiverReport(ssrc), Xr(ssrc, rrtr: 0x0000000100000000ul * ssrc));
            kit.Transport.ProcessDatagram(rrtr, rrtr.Length);
        }

        byte[] again = Wire.Join(Wire.ReceiverReport(0xA2), Xr(0xA2, rrtr: 0x0000000700000000ul));
        kit.Transport.ProcessDatagram(again, again.Length);
        kit.Time.Advance(TimeSpan.FromMilliseconds(100));
        kit.Transport.Rtcp.SendReport();
        await kit.SettleAsync();

        RtcpExtendedReport xr = ParseXr(kit.SentRtcpPackets().Single(static p => p.Type == 207).Bytes);
        RtcpDlrrSubBlock[] sub = xr.DelaySinceLastReceiverReports.ToArray();
        Assert.Equal(3, sub.Length);
        // 0xA2 sent twice: the later timestamp 0x00000007.00000000 counts, its middle 32 bits are 0x00070000. 0xA1's is 0x000000A1.00000000.
        Assert.Equal(0x00070000u, sub.Single(static s => s.Ssrc == 0xA2).LastReceiverReport);
        Assert.Equal(0x00A10000u, sub.Single(static s => s.Ssrc == 0xA1).LastReceiverReport);
    }

    [Fact]
    public async Task TheRoundTrip_TakesTheSourcesInOrder_SrRrThenIceThenXrThenTheDefault()
    {
        await using FeedbackKit kit = FeedbackKit.Create();
        kit.ReceivePlain(1);
        Assert.Equal(TimeSpan.FromMilliseconds(100), kit.Transport.RoundTrip);

        // RFC 3611: 60 ms.
        ulong sentNtp = RtpRtcpScheduler.ToNtp(kit.Transport.Rtcp.Now);
        kit.Transport.Rtcp.SendReport();
        await kit.SettleAsync();
        kit.Time.Advance(TimeSpan.FromMilliseconds(60));
        byte[] reply = Wire.Join(Wire.ReceiverReport(Wire.PeerSsrc), Xr(Wire.PeerSsrc, dlrr: new RtcpDlrrSubBlock { Ssrc = Wire.LocalSsrc, LastReceiverReport = Middle(sentNtp), DelaySinceLastReceiverReport = 0 }));
        kit.Transport.ProcessDatagram(reply, reply.Length);
        Assert.Equal(60.0, kit.Transport.RoundTrip.TotalMilliseconds, 0.1);

        // The ICE check of the selected pair: 45 ms, ahead of RFC 3611.
        kit.Transport.ReportIceRoundTrip(TimeSpan.FromMilliseconds(45));
        Assert.Equal(TimeSpan.FromMilliseconds(45), kit.Transport.RoundTrip);

        // SR/RR: our sender's report block comes back with LSR and DLSR: 200 ms. It is ahead of both.
        await kit.SendAsync(0);
        uint lsr = Middle(RtpRtcpScheduler.ToNtp(kit.Transport.Rtcp.Now)) - 13107;
        byte[] rr = Wire.ReceiverReport(Wire.PeerSsrc, Wire.Block(Wire.LocalSsrc, lastSr: lsr, delay: 0));
        kit.Transport.ProcessDatagram(rr, rr.Length);
        Assert.Equal(200.0, kit.Transport.RoundTrip.TotalMilliseconds, 0.1);
        Assert.Contains(kit.Sink.Blocks, static b => Math.Abs(b.RoundTripTime.TotalMilliseconds - 200.0) < 0.1);
    }

    [Fact]
    public async Task ASourceThatWentStale_FallsBackToTheNextOne()
    {
        await using FeedbackKit kit = FeedbackKit.Create();
        kit.Transport.ReportIceRoundTrip(TimeSpan.FromMilliseconds(45));
        Assert.Equal(TimeSpan.FromMilliseconds(45), kit.Transport.RoundTrip);

        kit.Time.Advance(TimeSpan.FromSeconds(11));

        Assert.Equal(RtpTransport.DefaultRoundTrip, kit.Transport.RoundTrip);
    }

    [Fact]
    public async Task ANonPositiveOrUnboundedIceRoundTripIsRefused_AndChangesNothing()
    {
        await using FeedbackKit kit = FeedbackKit.Create();

        Assert.Throws<ArgumentOutOfRangeException>(() => kit.Transport.ReportIceRoundTrip(TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => kit.Transport.ReportIceRoundTrip(TimeSpan.FromMilliseconds(-5)));
        Assert.Throws<ArgumentOutOfRangeException>(() => kit.Transport.ReportIceRoundTrip(TimeSpan.MaxValue));

        Assert.Equal(RtpTransport.DefaultRoundTrip, kit.Transport.RoundTrip);
        Assert.Empty(kit.Sink.RoundTrips);
    }

    [Fact]
    public async Task AMalformedXr_IsCountedUnknown_NotApplied()
    {
        await using FeedbackKit kit = FeedbackKit.Create();
        byte[] bad = Xr(Wire.PeerSsrc, rrtr: 1);
        bad[10] = 0x00;
        bad[11] = 0x09;
        byte[] compound = Wire.Join(Wire.ReceiverReport(Wire.PeerSsrc), bad);

        kit.Transport.ProcessDatagram(compound, compound.Length);

        Assert.Equal(1, kit.Transport.Statistics.UnknownRtcpPackets);
    }
}

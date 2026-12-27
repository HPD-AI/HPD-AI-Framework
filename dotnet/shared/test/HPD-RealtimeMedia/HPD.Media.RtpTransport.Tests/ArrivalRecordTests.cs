#nullable enable

using HPD.Media.Rtcp;
using HPD.Media.Rtcp.Feedback;
using HPD.Media.Srtp;
using HPD.Media.Tests.Shared;

namespace HPD.Media.RtpTransport.Tests;

/// <summary>The arrival record (design section 3.9): two indexes, a 500 ms window, authenticated packets only.</summary>
public sealed class ArrivalRecordTests
{
    private const long Window = 500;

    [Fact]
    public void ArrivalsAreIndexedByTheExtendedSequenceNumber_AcrossTheSixteenBitWrap()
    {
        var ring = new RtpArrivalRing();

        Assert.Equal(ArrivalRecordResult.Recorded, ring.Record(65534, 10, Window));
        Assert.Equal(ArrivalRecordResult.Recorded, ring.Record(65535, 11, Window));
        Assert.Equal(ArrivalRecordResult.Recorded, ring.Record(0, 12, Window));
        Assert.Equal(ArrivalRecordResult.Recorded, ring.Record(2, 14, Window));

        Assert.Equal(65534, ring.Base);
        Assert.Equal(65538, ring.Highest);
        Assert.Equal(12, ring.TicksOf(65536));
        Assert.True(ring.IsReceived(65538));
        Assert.False(ring.IsReceived(65537));
        Assert.Equal(5, ring.Count);
        Assert.Equal(4, ring.UnreportedCount);
    }

    [Fact]
    public void TheFirstArrivalOfADuplicateCounts()
    {
        var ring = new RtpArrivalRing();
        ring.Record(7, 100, Window);

        Assert.Equal(ArrivalRecordResult.Duplicate, ring.Record(7, 200, Window));

        Assert.Equal(100, ring.TicksOf(7));
        Assert.Equal(1, ring.UnreportedCount);
    }

    [Fact]
    public void AReportedEntryIsKeptForTheWindowAndThenDropped_AnUnreportedOneIsNeverDropped()
    {
        var ring = new RtpArrivalRing();
        ring.Record(1, 0, Window);
        ring.Record(2, 100, Window);
        ring.Record(3, 200, Window);
        Assert.True(ring.TryGetPending(out long from, out long to));
        Assert.Equal((1L, 3L), (from, to));
        ring.MarkReported(from, to + 1);

        // At 400 ms the first arrival (0 ms) is inside the 500 ms window; at 700 ms it and the one of 100 ms are not, the one of 200 ms
        // is exactly at the edge and stays.
        ring.Record(4, 400, Window);
        Assert.Equal(1, ring.Base);
        ring.Record(5, 700, Window);
        Assert.Equal(3, ring.Base);
        ring.Record(6, 2000, Window);

        Assert.Equal(4, ring.Base);   // 4 and 5 were never reported: they stay although they are older than the window
        Assert.Equal(3, ring.UnreportedCount);
    }

    [Fact]
    public void ALateArrivalBelowTheReportedMark_StartsTheNextReportAtItsNumber()
    {
        var ring = new RtpArrivalRing();
        ring.Record(10, 0, Window);
        ring.Record(12, 10, Window);
        ring.Record(13, 20, Window);
        Assert.True(ring.TryGetPending(out long from, out long to));
        ring.MarkReported(from, to + 1);
        Assert.False(ring.TryGetPending(out _, out _));

        ring.Record(11, 30, Window);
        ring.Record(14, 40, Window);

        Assert.True(ring.TryGetPending(out from, out to));
        Assert.Equal((11L, 14L), (from, to));
        Assert.True(ring.IsReported(12));
        Assert.False(ring.IsReported(11));
    }

    [Fact]
    public void TooOldAndFarAheadNumbers_ArePolitelyHandled()
    {
        var ring = new RtpArrivalRing();
        ring.Record(100, 0, Window);
        Assert.True(ring.TryGetPending(out long from, out long to));
        ring.MarkReported(from, to + 1);
        ring.Record(101, 10, Window);

        // Below the oldest entry and already past a report: too old to be reported with its neighbours.
        Assert.Equal(ArrivalRecordResult.TooOld, ring.Record(50, 20, Window));

        // A jump of more than the whole ring starts the record over at the new number.
        Assert.Equal(ArrivalRecordResult.Recorded, ring.Record(100 + 20000, 30, Window));
        Assert.Equal(20100, ring.Base);
        Assert.Equal(1, ring.Count);
    }

    [Fact]
    public void TheRingGrowsInStepsToItsLimit_ThenDropsTheOldestUnreportedNumbers()
    {
        var ring = new RtpArrivalRing(maxCapacity: 1024, initialCapacity: 256);
        for (int i = 0; i < 700; i++)
        {
            ring.Record((ushort)i, i, Window * 10_000);
        }

        Assert.Equal(1024, ring.Capacity);
        Assert.Equal(0, ring.Base);
        for (int i = 700; i < 2000; i++)
        {
            ring.Record((ushort)i, i, Window * 10_000);
        }

        Assert.Equal(1024, ring.Capacity);
        Assert.Equal(1999 - 1023, ring.Base);
        Assert.Equal(1024, ring.UnreportedCount);
    }

    [Fact]
    public void ReportingAPartialSpan_LeavesTheRestPending()
    {
        var ring = new RtpArrivalRing();
        for (ushort i = 0; i < 10; i++)
        {
            ring.Record(i, i, Window);
        }

        ring.MarkReported(0, 6);

        Assert.True(ring.TryGetPending(out long from, out long to));
        Assert.Equal((6L, 9L), (from, to));
        Assert.Equal(4, ring.UnreportedCount);
    }

    [Fact]
    public void NoReportCanSpanMoreThanTheMissingNumberLimit_BecauseTheRingIsSmallerThanIt()
    {
        // Design section 3.9: a transport-cc report never spans more than 0x7FFE numbers. The record holds at most RingCapacity.
        Assert.True(RtpReceiveFeedback.RingCapacity < RtpReceiveFeedback.MaximumSpan);
        var ring = new RtpArrivalRing(RtpReceiveFeedback.RingCapacity);
        for (int i = 0; i < 40_000; i += 2)
        {
            ring.Record((ushort)i, i, Window * 1_000_000);
        }

        Assert.True(ring.TryGetPending(out long from, out long to));
        Assert.True(to - from + 1 <= RtpReceiveFeedback.RingCapacity);
        Assert.Equal(RtpReceiveFeedback.RingCapacity, ring.Capacity);
    }

    [Fact]
    public void TheRecordKeepsOneRingPerSsrcForTheRtpSequenceNumbers()
    {
        // The second index (RFC 8888): each SSRC has its own 16-bit space, so the same sequence number of two SSRCs is two arrivals.
        var a = new RtpArrivalRing();
        var b = new RtpArrivalRing();
        a.Record(5, 1, Window);
        b.Record(5, 2, Window);

        Assert.Equal(1, a.TicksOf(5));
        Assert.Equal(2, b.TicksOf(5));
    }

    [Fact]
    public async Task OnlyAuthenticatedPacketsAreRecorded()
    {
        // With real SRTP, a packet whose tag is wrong fails unprotect and must leave no entry in the record.
        (RtpKeying left, RtpKeying right) = Keys.Pair();
        await using FeedbackKit sender = FeedbackKit.Create(keying: left, localSsrc: Wire.LocalSsrc, peerSsrc: Wire.PeerSsrc);
        await using FeedbackKit receiver = FeedbackKit.Create(keying: right, localSsrc: Wire.PeerSsrc, peerSsrc: Wire.LocalSsrc);

        await sender.SendAsync(0);
        await sender.SendAsync(960);
        byte[] good = sender.Path.Sent[0].ToArray();
        byte[] forged = sender.Path.Sent[1].ToArray();
        forged[^1] ^= 0xFF;

        receiver.Transport.ProcessDatagram(good, good.Length);
        receiver.Transport.ProcessDatagram(forged, forged.Length);
        receiver.Transport.ReceiveFeedback.Service();

        Assert.Equal(1, receiver.Transport.Statistics.ReceivedRtpPackets);
        Assert.Equal(1, receiver.Transport.Statistics.RejectedSrtpPackets);
        Assert.Equal(1, receiver.Transport.ReceiveFeedback.PendingArrivals);
    }

    [Fact]
    public async Task TheArrivalTimeIsTheClockAtTheReceiveCall()
    {
        // The receive path stamps the arrival when the datagram is read, before it waits for the receive gate.
        await using FeedbackKit kit = FeedbackKit.Create();
        kit.Time.Advance(TimeSpan.FromMilliseconds(100));
        kit.ReceivePacket(1, 5);

        Assert.Equal(TimeSpan.FromMilliseconds(100).Ticks, kit.Transport.ReceiveFeedback.ArrivalOf(5));
    }
}

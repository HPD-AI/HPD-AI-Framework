#nullable enable

using HPD.Media.Rtcp;
using HPD.Media.Rtcp.Twcc;

namespace HPD.Media.RtpTransport.Tests;

/// <summary>The interval of periodic congestion feedback, and the <c>-02</c> request in the receiving role (design section 3.9).</summary>
public sealed class TransportCcPolicyTests
{
    private static List<byte[]> FeedbackPackets(FeedbackKit kit) =>
        [.. kit.SentRtcpPackets().Where(static p => p.Type == 205 && p.Format == 15).Select(static p => p.Bytes)];

    [Theory]
    [InlineData(60, 0, 1_000_000, 50.0)]       // 5% of 1 Mbit/s is 50 kbit/s: an 88-byte packet every 14 ms, so the floor of 50 ms
    [InlineData(60, 0, 200_000, 70.4)]         // 5% of 200 kbit/s is 10 kbit/s: 704 bits take 70.4 ms
    [InlineData(60, 0, 100_000, 100.0)]        // 5% of 100 kbit/s is 5 kbit/s: 140.8 ms, held at the ceiling of 100 ms
    [InlineData(60, 4_000_000, 100_000, 50.0)] // a received rate above the session bandwidth sets the budget: 200 kbit/s, 3.5 ms, the floor
    [InlineData(60, 3_000_000, 100_000, 50.0)]
    [InlineData(60, 150_000, 100_000, 93.9)]   // the larger of 150 kbit/s and 100 kbit/s: 7.5 kbit/s, 704 / 7500 = 93.9 ms
    public void TheInterval_IsTheFeedbackPacketsBitsOverFivePercentOfTheLargerRate_BetweenFiftyAndOneHundredMilliseconds(double bytes, long received, long session, double expectedMilliseconds)
    {
        TimeSpan interval = RtpReceiveFeedback.IntervalFor(bytes + RtpRtcpScheduler.LowerLayerOverheadBytes, received, session);

        Assert.Equal(expectedMilliseconds, interval.TotalMilliseconds, 0.1);
    }

    [Fact]
    public async Task OnAnAmpleSessionBandwidth_FeedbackGoesOutEveryFiftyMilliseconds()
    {
        await using FeedbackKit kit = FeedbackKit.Create();

        for (ushort i = 0; i < 100; i++)
        {
            kit.ReceivePacket(i, i);
            kit.Time.Advance(TimeSpan.FromMilliseconds(10));
        }

        await kit.SettleAsync();

        Assert.InRange(FeedbackPackets(kit).Count, 18, 21);
        Assert.Equal(TimeSpan.FromMilliseconds(50), kit.Transport.ReceiveFeedback.Interval);
    }

    [Fact]
    public async Task OnALowSessionBandwidth_TheAccountHoldsFeedbackBackBeyondTheInterval()
    {
        // 5% of 100 kbit/s is 625 bytes/s of RTCP, three quarters of it for a receiver: an average packet of about 120 bytes gives
        // T_rr of about 260 ms, and an early packet moves the next allowed one to 2 * T_rr (RFC 4585 section 3.5.2). The interval
        // (100 ms at most) is no longer the limit: the account is.
        await using FeedbackKit kit = FeedbackKit.Create(sessionBandwidth: 100_000);

        for (ushort i = 0; i < 100; i++)
        {
            kit.ReceivePacket(i, i);
            kit.Time.Advance(TimeSpan.FromMilliseconds(10));
        }

        await kit.SettleAsync();

        Assert.InRange(FeedbackPackets(kit).Count, 1, 3);
        Assert.InRange(kit.Transport.ReceiveFeedback.Interval.TotalMilliseconds, 90, 100);

        // Nothing was lost: what the early slots did not carry waits in the record and goes in a later report, with nothing new arriving.
        kit.Time.Advance(TimeSpan.FromSeconds(2));
        await kit.SettleAsync();
        int statuses = 0;
        foreach (byte[] packet in FeedbackPackets(kit))
        {
            Assert.Equal(RtcpPacketStatus.Success, RtcpTwccPacketReader.TryRead(packet, out RtcpTwccFeedbackView view));
            statuses += view.PacketStatusCount;
        }

        Assert.Equal(100, statuses);
    }

    [Fact]
    public async Task NothingIsSentWhenNothingNewArrived()
    {
        await using FeedbackKit kit = FeedbackKit.Create();
        kit.ReceivePacket(1, 1);
        kit.Time.Advance(TimeSpan.FromMilliseconds(60));
        await kit.SettleAsync();
        int after = FeedbackPackets(kit).Count;

        kit.Time.Advance(TimeSpan.FromSeconds(2));
        await kit.SettleAsync();

        Assert.Equal(1, after);
        Assert.Single(FeedbackPackets(kit));
    }

    [Fact]
    public async Task AFeedbackRequestOfTheSecondVersion_IsAnsweredAtOnceForTheRequestedCount_AndPeriodicFeedbackEnds()
    {
        await using FeedbackKit kit = FeedbackKit.Create([RtpRtcpFeedback.TransportCc], FeedbackKit.Extensions(v1: false, v2: true));
        for (ushort i = 0; i < 5; i++)
        {
            kit.ReceiveV2((ushort)(10 + i), (ushort)(100 + i));
            kit.Time.Advance(TimeSpan.FromMilliseconds(4));
        }

        kit.Time.Advance(TimeSpan.FromMilliseconds(100));
        await kit.SettleAsync();
        Assert.Single(FeedbackPackets(kit));

        // Seven packets arrive, the last with a request for the 3 most recent numbers (T set).
        for (ushort i = 0; i < 6; i++)
        {
            kit.ReceiveV2((ushort)(20 + i), (ushort)(105 + i));
        }

        kit.ReceiveV2Request(26, 111, requestCount: 3);
        await kit.SettleAsync();

        List<byte[]> packets = FeedbackPackets(kit);
        Assert.Equal(2, packets.Count);
        Assert.Equal(RtcpPacketStatus.Success, RtcpTwccPacketReader.TryRead(packets[1], out RtcpTwccFeedbackView view));
        Assert.Equal((ushort)109, view.BaseSequenceNumber);
        Assert.Equal(3, view.PacketStatusCount);
        Assert.True(kit.Transport.ReceiveFeedback.PeriodicStopped);

        // Periodic feedback has ended for the session: more arrivals make no report until the next request.
        for (ushort i = 0; i < 20; i++)
        {
            kit.ReceiveV2((ushort)(30 + i), (ushort)(112 + i));
            kit.Time.Advance(TimeSpan.FromMilliseconds(25));
        }

        await kit.SettleAsync();
        Assert.Equal(2, FeedbackPackets(kit).Count);

        kit.ReceiveV2Request(60, 140, requestCount: 3, timing: false);
        await kit.SettleAsync();
        Assert.Equal(3, FeedbackPackets(kit).Count);
    }

    [Fact]
    public async Task ARequestThatArrivesWhileEarlyFeedbackIsNotAllowed_WaitsForTheNextExpiryAndIsNotLost()
    {
        // RFC 4585 section 3.5.2 step 3a and 4: after an early packet allow_early is false until the timer's next expiry; what is
        // due meanwhile is stored and goes then (here the request, which is not dropped).
        await using FeedbackKit kit = FeedbackKit.Create([RtpRtcpFeedback.TransportCc], FeedbackKit.Extensions(v1: false, v2: true));
        kit.ReceiveV2Request(1, 1, requestCount: 1);
        await kit.SettleAsync();
        Assert.Single(FeedbackPackets(kit));

        kit.ReceiveV2Request(2, 2, requestCount: 1);
        await kit.SettleAsync();
        Assert.Single(FeedbackPackets(kit));

        kit.Time.Advance(TimeSpan.FromMilliseconds(120));
        await kit.SettleAsync();

        Assert.Equal(2, FeedbackPackets(kit).Count);
    }

    [Fact]
    public async Task ARequestThatCountsZero_IsNoRequest()
    {
        // webrtc.org transport-wide-cc-02: a count of zero asks for no feedback; it is the two-byte extension in a fixed-size header.
        await using FeedbackKit kit = FeedbackKit.Create([RtpRtcpFeedback.TransportCc], FeedbackKit.Extensions(v1: false, v2: true));

        kit.ReceiveV2Request(1, 1, requestCount: 0);
        kit.Time.Advance(TimeSpan.FromMilliseconds(60));
        await kit.SettleAsync();

        Assert.False(kit.Transport.ReceiveFeedback.PeriodicStopped);
        Assert.Single(FeedbackPackets(kit));
    }

    [Fact]
    public async Task WhenTheFirstVersionIsAlsoNegotiated_ARequestIsIgnored()
    {
        // Design R12: draft-01 wins when both are negotiated, so the -02 request form is not read.
        await using FeedbackKit kit = FeedbackKit.Create([RtpRtcpFeedback.TransportCc], FeedbackKit.Extensions(v1: true, v2: true));

        kit.ReceiveV2Request(1, 1, requestCount: 4);
        kit.ReceivePacket(2, 2);
        kit.Time.Advance(TimeSpan.FromMilliseconds(60));
        await kit.SettleAsync();

        Assert.False(kit.Transport.ReceiveFeedback.PeriodicStopped);
        Assert.Single(FeedbackPackets(kit));
    }

    [Fact]
    public async Task NoCongestionFeedbackIsBuiltWithoutANegotiatedMechanism()
    {
        await using FeedbackKit kit = FeedbackKit.Create([RtpRtcpFeedback.Nack], FeedbackKit.Extensions());

        for (ushort i = 0; i < 20; i++)
        {
            kit.ReceivePacket(i, i);
            kit.Time.Advance(TimeSpan.FromMilliseconds(10));
        }

        await kit.SettleAsync();

        Assert.Empty(FeedbackPackets(kit));
    }

    [Fact]
    public async Task WhenTheExtensionCannotBeReceived_NoFeedbackIsGenerated()
    {
        await using FeedbackKit kit = FeedbackKit.Create(extensions: FeedbackKit.Extensions(direction: RtpHeaderExtensionDirection.SendOnly));

        for (ushort i = 0; i < 20; i++)
        {
            kit.ReceivePacket(i, i);
            kit.Time.Advance(TimeSpan.FromMilliseconds(10));
        }

        await kit.SettleAsync();

        Assert.Empty(FeedbackPackets(kit));
    }
}

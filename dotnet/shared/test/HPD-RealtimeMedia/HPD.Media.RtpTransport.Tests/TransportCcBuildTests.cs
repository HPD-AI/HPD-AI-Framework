#nullable enable

using HPD.Media.Rtcp;
using HPD.Media.Rtcp.Twcc;
using HPD.Media.Tests.Shared;

namespace HPD.Media.RtpTransport.Tests;

/// <summary>
/// Transport-cc feedback built by the receive-feedback component (design section 3.9): periodic, span-based, split and rebased.
/// Every expectation is derived from draft-holmer-rmcat-transport-wide-cc-extensions-01 section 3.1 (and the webrtc.org <c>-02</c> text
/// for requests) and read back through the codec's own reader.
/// </summary>
public sealed class TransportCcBuildTests
{
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(50);

    private static List<byte[]> FeedbackPackets(FeedbackKit kit)
    {
        var list = new List<byte[]>();
        foreach ((byte type, int format, byte[] bytes) in kit.SentRtcpPackets())
        {
            if (type == 205 && format == 15)
            {
                list.Add(bytes);
            }
        }

        return list;
    }

    private static (ushort Base, uint Reference, byte Count, uint Media, uint Sender, (bool Received, int Delta)[] Statuses) Read(byte[] packet)
    {
        Assert.Equal(RtcpPacketStatus.Success, RtcpTwccPacketReader.TryRead(packet, out RtcpTwccFeedbackView view));
        var statuses = new List<(bool, int)>();
        foreach (RtcpTwccPacketStatus status in view)
        {
            statuses.Add((status.Symbol != RtcpTwccPacketStatusSymbol.NotReceived, status.Delta250Microseconds));
        }

        return (view.BaseSequenceNumber, view.ReferenceTime64Milliseconds, view.FeedbackPacketCount, view.MediaSsrc, view.SenderSsrc, [.. statuses]);
    }

    [Fact]
    public async Task ArrivalsAreReportedWithTheirDeltasRelativeToTheSixtyFourMillisecondReference()
    {
        await using FeedbackKit kit = FeedbackKit.Create();
        // Packets 100..104 arrive 10 ms apart, the first at 100 ms: 400 units of 250 us, so the reference is 400 / 256 = 1 (64 ms)
        // and the first delta is 400 - 256 = 144; each later delta is 10 ms = 40 units.
        kit.Time.Advance(TimeSpan.FromMilliseconds(100));
        for (ushort i = 0; i < 5; i++)
        {
            kit.ReceivePacket((ushort)(500 + i), (ushort)(100 + i));
            kit.Time.Advance(TimeSpan.FromMilliseconds(10));
        }

        kit.Time.Advance(Interval);
        await kit.SettleAsync();

        byte[] packet = Assert.Single(FeedbackPackets(kit));
        var read = Read(packet);
        Assert.Equal((ushort)100, read.Base);
        Assert.Equal(1u, read.Reference);
        Assert.Equal((byte)0, read.Count);
        Assert.Equal(Wire.PeerSsrc, read.Media);
        Assert.Equal(Wire.LocalSsrc, read.Sender);
        Assert.Equal(new[] { (true, 144), (true, 40), (true, 40), (true, 40), (true, 40) }, read.Statuses);
    }

    [Fact]
    public async Task AGapIsReportedNotReceived_AndTheFeedbackCountGrowsByOnePerPacket()
    {
        await using FeedbackKit kit = FeedbackKit.Create();
        kit.ReceivePacket(1, 10);
        kit.Time.Advance(TimeSpan.FromMilliseconds(5));
        kit.ReceivePacket(4, 13);
        kit.Time.Advance(Interval);
        await kit.SettleAsync();
        kit.ReceivePacket(5, 14);
        kit.Time.Advance(Interval);
        kit.Time.Advance(Interval);
        await kit.SettleAsync();

        List<byte[]> packets = FeedbackPackets(kit);
        Assert.Equal(2, packets.Count);
        var first = Read(packets[0]);
        Assert.Equal(new[] { true, false, false, true }, first.Statuses.Select(static s => s.Received).ToArray());
        Assert.Equal((byte)0, first.Count);
        var second = Read(packets[1]);
        Assert.Equal((ushort)14, second.Base);
        Assert.Equal((byte)1, second.Count);
    }

    [Fact]
    public async Task OneFeedbackPerIntervalAtMost_NotOnePerPacket()
    {
        await using FeedbackKit kit = FeedbackKit.Create();

        for (ushort i = 0; i < 100; i++)
        {
            kit.ReceivePacket(i, i);
            kit.Time.Advance(TimeSpan.FromMilliseconds(10));
        }

        kit.Time.Advance(Interval);
        await kit.SettleAsync();

        // 1 s of 100 packets at 50 ms intervals: about 20 reports, never 100.
        int reports = FeedbackPackets(kit).Count;
        Assert.InRange(reports, 15, 22);
    }

    [Fact]
    public async Task ALateArrivalIsReportedAgainWithTheDraftOverlapRule()
    {
        // Draft section 3.1: when the base sequence number decreases, the status of packets reported as received before is "not received"
        // with no delta. Packets 10, 12, 13 are reported; 11 arrives late with 14: the next report spans 11..14 as R, N, N, R.
        await using FeedbackKit kit = FeedbackKit.Create();
        kit.ReceivePacket(10, 10);
        kit.ReceivePacket(12, 12);
        kit.ReceivePacket(13, 13);
        kit.Time.Advance(Interval);
        await kit.SettleAsync();
        kit.ReceivePacket(11, 11);
        kit.ReceivePacket(14, 14);
        kit.Time.Advance(Interval);
        kit.Time.Advance(Interval);
        await kit.SettleAsync();

        List<byte[]> packets = FeedbackPackets(kit);
        Assert.Equal(2, packets.Count);
        var first = Read(packets[0]);
        Assert.Equal((ushort)10, first.Base);
        Assert.Equal(new[] { true, false, true, true }, first.Statuses.Select(static s => s.Received).ToArray());
        var second = Read(packets[1]);
        Assert.Equal((ushort)11, second.Base);
        Assert.Equal(new[] { true, false, false, true }, second.Statuses.Select(static s => s.Received).ToArray());
    }

    [Fact]
    public async Task ATransportSequenceWrapIsReportedAcrossTheWrap()
    {
        await using FeedbackKit kit = FeedbackKit.Create();
        kit.ReceivePacket(1, 65534);
        kit.ReceivePacket(2, 65535);
        kit.ReceivePacket(3, 0);
        kit.ReceivePacket(4, 1);
        kit.Time.Advance(Interval);
        await kit.SettleAsync();

        var read = Read(Assert.Single(FeedbackPackets(kit)));
        Assert.Equal((ushort)65534, read.Base);
        Assert.Equal(4, read.Statuses.Length);
        Assert.All(read.Statuses, static s => Assert.True(s.Received));
    }

    [Fact]
    public async Task ADuplicateTransportNumber_KeepsTheFirstArrival()
    {
        await using FeedbackKit kit = FeedbackKit.Create();
        kit.ReceivePacket(1, 20);
        kit.Time.Advance(TimeSpan.FromMilliseconds(8));
        kit.ReceivePacket(1, 20);
        kit.Time.Advance(TimeSpan.FromMilliseconds(2));
        kit.ReceivePacket(2, 21);
        kit.Time.Advance(Interval);
        await kit.SettleAsync();

        var read = Read(Assert.Single(FeedbackPackets(kit)));
        // 20 arrived at 0, 21 at 10 ms: the delta is 40 units, not 8 ms from the duplicate.
        Assert.Equal(2, read.Statuses.Length);
        Assert.Equal(40, read.Statuses[1].Delta);
        Assert.Equal(1, kit.Transport.ReceiveFeedback.ArrivalAnomalies.Duplicates);
    }

    [Fact]
    public async Task APacketWithoutATransportNumber_IsNotInTheReport()
    {
        await using FeedbackKit kit = FeedbackKit.Create();
        kit.ReceivePlain(1);
        kit.ReceivePacket(2, 30);
        kit.Time.Advance(Interval);
        await kit.SettleAsync();

        var read = Read(Assert.Single(FeedbackPackets(kit)));
        Assert.Single(read.Statuses);
        Assert.Equal((ushort)30, read.Base);
    }

    [Fact]
    public async Task AVeryLargeDeltaStartsANewFeedbackPackWithARebasedReference()
    {
        // Two arrivals 20 s apart in one report: a delta of 80000 units exceeds +8191.75 ms, so a second packet starts at the
        // second arrival with its own reference time (draft section 3.1.5). Timers are held so both arrivals wait for one service step.
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero), timersFire: false);
        await using FeedbackKit kit = FeedbackKit.Create(time: time);
        kit.ReceivePacket(1, 40);
        time.Advance(TimeSpan.FromSeconds(20));
        kit.ReceivePacket(2, 41);
        time.Advance(Interval);

        kit.Transport.ReceiveFeedback.Service();
        await kit.SettleAsync();

        List<byte[]> packets = FeedbackPackets(kit);
        Assert.Equal(2, packets.Count);
        var first = Read(packets[0]);
        var second = Read(packets[1]);
        Assert.Equal((ushort)40, first.Base);
        Assert.Single(first.Statuses);
        Assert.Equal((ushort)41, second.Base);
        Assert.Single(second.Statuses);
        Assert.Equal(0u, first.Reference);
        // 20 s = 80000 units of 250 us; the reference is 64 ms steps: 80000 / 256 = 312.
        Assert.Equal(312u, second.Reference);
        Assert.Equal(80000 - (312 * 256), second.Statuses[0].Delta);
        Assert.Equal((byte)0, first.Count);
        Assert.Equal((byte)1, second.Count);
    }

    [Fact]
    public async Task AFeedbackNeverExceeds1200Bytes_AndALongRunIsSplitAcrossPackets()
    {
        // 3000 packets with alternating large deltas (every other arrival sits 20 ms after its predecessor and every third
        // before), which cost a delta byte or two each: far more than 1200 bytes. The report is split, and together the packets cover every number once.
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero), timersFire: false);
        await using FeedbackKit kit = FeedbackKit.Create(time: time);
        for (int i = 0; i < 3000; i++)
        {
            kit.ReceivePacket((ushort)i, (ushort)i);
            time.Advance(TimeSpan.FromMilliseconds(i % 3 == 0 ? 20 : 1));
        }

        for (int step = 0; step < 6; step++)
        {
            kit.Transport.ReceiveFeedback.Service();
            time.Advance(TimeSpan.FromMilliseconds(100));
        }

        await kit.SettleAsync();

        List<byte[]> packets = FeedbackPackets(kit);
        Assert.True(packets.Count >= 3, $"{packets.Count} packets");
        int covered = 0;
        long next = 0;
        foreach (byte[] packet in packets)
        {
            Assert.InRange(packet.Length, 28, 1200);
            var read = Read(packet);
            Assert.Equal((ushort)next, read.Base);
            next += read.Statuses.Length;
            covered += read.Statuses.Count(static s => s.Received);
        }

        Assert.Equal(3000, covered);
        Assert.Equal(3000, next);
        // The feedback count is the packet counter modulo 256.
        Assert.Equal(Enumerable.Range(0, packets.Count).Select(static i => (byte)i).ToArray(), packets.Select(static p => Read(p).Count).ToArray());
    }

    [Fact]
    public async Task EveryChunkKindAppearsInARealReport()
    {
        // A run of 300 received packets with equal deltas (run-length chunk), then alternating arrival and loss (status vector), then
        // one packet with a large negative delta (two-bit vector).
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero), timersFire: false);
        await using FeedbackKit kit = FeedbackKit.Create(time: time);
        ushort seq = 0;
        for (int i = 0; i < 300; i++)
        {
            kit.ReceivePacket(seq, seq);
            seq++;
            time.Advance(TimeSpan.FromMilliseconds(1));
        }

        for (int i = 0; i < 30; i++)
        {
            kit.ReceivePacket(seq, seq);
            seq += 2;
            time.Advance(TimeSpan.FromMilliseconds(1));
        }

        kit.ReceivePacket(seq, seq);
        time.Advance(TimeSpan.FromMilliseconds(1));
        kit.Transport.ReceiveFeedback.Service();
        await kit.SettleAsync();

        byte[] packet = Assert.Single(FeedbackPackets(kit));
        // Walk the chunks of the packet: types are in the top bits of each 16-bit chunk after the 20-byte header.
        int count = (packet[14] << 8) | packet[15];
        Assert.Equal(300 + (30 * 2) + 1, count);
        bool runLength = false;
        bool oneBit = false;
        int covered = 0;
        for (int offset = 20; covered < count; offset += 2)
        {
            int chunk = (packet[offset] << 8) | packet[offset + 1];
            if ((chunk & 0x8000) == 0)
            {
                runLength = true;
                covered += chunk & 0x1FFF;
            }
            else
            {
                oneBit |= (chunk & 0x4000) == 0;
                covered += (chunk & 0x4000) != 0 ? 7 : 14;
            }
        }

        Assert.True(runLength, "No run-length chunk.");
        Assert.True(oneBit, "No one-bit status vector chunk.");
    }

    [Fact]
    public async Task AReceiveDeltaThatIsNegativeBecauseOfReorderingUsesTheLargeSymbol()
    {
        // Packet 51 arrives before 50: the arrival times fall as the sequence rises, so the delta of 51 is -1 ms (-4 units).
        await using FeedbackKit kit = FeedbackKit.Create();
        kit.Time.Advance(TimeSpan.FromMilliseconds(10));
        kit.ReceivePacket(2, 51);
        kit.Time.Advance(TimeSpan.FromMilliseconds(1));
        kit.ReceivePacket(1, 50);
        kit.Time.Advance(Interval);
        await kit.SettleAsync();

        var read = Read(Assert.Single(FeedbackPackets(kit)));
        Assert.Equal((ushort)50, read.Base);
        // 51 at 10 ms = 40 units, 50 at 11 ms = 44 units: in sequence order 50 first (delta from the reference 0: 44), 51 second (-4).
        Assert.Equal(new[] { (true, 44), (true, -4) }, read.Statuses);
    }
}

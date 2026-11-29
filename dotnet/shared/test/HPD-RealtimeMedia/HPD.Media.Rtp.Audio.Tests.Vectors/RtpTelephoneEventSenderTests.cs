#nullable enable

namespace HPD.Media.Rtp.Audio.Tests.Vectors;

public sealed class RtpTelephoneEventSenderTests
{
    private const byte EventPayloadType = 101;
    private const uint Ssrc = 0x5EED0001;

    // RFC 4733 section 5, Table 5 (event reporting only): "9" from 0 ms for 200 ms (1600 units), "1" from 880 ms
    // for 250 ms (2000 units), "1" from 1400 ms for 220 ms (1760 units), 50 ms (400-unit) updates, timestamps from
    // 0 and sequence numbers from 1. Each row: arrival time (ms), sequence, timestamp, M, event, duration, E. The rows
    // the table elides ("...") are the 50 ms updates between the rows it prints (sequence 8-10 and 15-17).
    private static readonly (int TimeMs, ushort Sequence, uint Timestamp, bool Marker, byte Code, ushort Duration, bool End)[] Rfc4733Table5 =
    [
        (50, 1, 0, true, 9, 400, false),
        (100, 2, 0, false, 9, 800, false),
        (150, 3, 0, false, 9, 1200, false),
        (200, 4, 0, false, 9, 1600, false),
        (250, 5, 0, false, 9, 1600, true),
        (300, 6, 0, false, 9, 1600, true),
        (930, 7, 7040, true, 1, 400, false),
        (980, 8, 7040, false, 1, 800, false),
        (1030, 9, 7040, false, 1, 1200, false),
        (1080, 10, 7040, false, 1, 1600, false),
        (1130, 11, 7040, false, 1, 2000, false),
        (1180, 12, 7040, false, 1, 2000, true),
        (1230, 13, 7040, false, 1, 2000, true),
        (1450, 14, 11200, true, 1, 400, false),
        (1500, 15, 11200, false, 1, 800, false),
        (1550, 16, 11200, false, 1, 1200, false),
        (1600, 17, 11200, false, 1, 1600, false),
        (1650, 18, 11200, false, 1, 1760, true),
        (1700, 19, 11200, false, 1, 1760, true),
        (1750, 20, 11200, false, 1, 1760, true)
    ];

    // RFC 4733 section 5, Figure 3 assumptions: payload type 100 (a=rtpmap:100 telephone-event/8000), SSRC 0x5234a8,
    // volume 20 (the table omits volume; the figure shows 20).
    private const byte Rfc4733PayloadType = 100;
    private const uint Rfc4733Ssrc = 0x005234A8;
    private const byte Rfc4733Volume = 20;

    /// <summary>
    /// RFC 4733 section 5, Figure 3: "RTP packet 14" of Table 5 (sequence 18), byte for byte, as this sender
    /// writes it for the third digit.
    /// </summary>
    [Fact]
    public void Rfc4733Section5Figure3_ByteForByte()
    {
        byte[] figure3 =
        [
            0x80, 0x64, 0x00, 0x12, // V=2 P=0 X=0 CC=0, M=0 PT=100, sequence 18
            0x00, 0x00, 0x2B, 0xC0, // timestamp 11200
            0x00, 0x52, 0x34, 0xA8, // SSRC 0x5234a8
            0x01, 0x94, 0x06, 0xE0  // event 1, E=1 R=0 volume 20, duration 1760
        ];

        List<byte[]> packets = SendRfc4733Table5();

        Assert.Equal(figure3, packets[17]);
        Assert.Equal(figure3, Rfc4733Packet(Rfc4733Table5[17]));
    }

    /// <summary>
    /// RFC 4733 section 5, Table 5, byte for byte as this sender writes it: every sequence number, timestamp, marker,
    /// event code, duration, and volume matches the table, and so does every E bit except two. The table reports
    /// the update that reaches the full duration at the instant the tone ends (200 ms for "9", 1130 ms for the
    /// first "1") with E clear, before the gateway knows the tone has ended, and sets E only on the two
    /// retransmissions. This sender is given the tone's duration up front, so it sets E on the update that reaches
    /// that duration and sends it three times in all, as pjmedia (<c>stream.c:863-933</c>) and libre
    /// (<c>telev.c:282-341</c>) do; that is also what the table shows for the third digit, whose end falls between
    /// updates. The table's own E bits are checked as a receiver vector in
    /// <see cref="Rfc4733Section5Table5_ReceiverReportsEachDigitOnce"/>.
    /// </summary>
    [Fact]
    public void Rfc4733Section5Table5_ByteForByte()
    {
        List<byte[]> packets = SendRfc4733Table5();

        Assert.Equal(Rfc4733Table5.Length, packets.Count);
        for (int i = 0; i < Rfc4733Table5.Length; i++)
        {
            var row = Rfc4733Table5[i];
            bool senderSetsEnd = row.End || row.Sequence is 4 or 11;
            Assert.Equal(Rfc4733Packet(row with { End = senderSetsEnd }), packets[i]);
        }
    }

    /// <summary>
    /// RFC 4733 section 5, Table 5 with the table's own E bits, arriving at the table's times: the receiver reports
    /// "9" (200 ms from 0 ms), "1" (250 ms from 880 ms), and "1" (220 ms from 1400 ms), each once, with the end seen,
    /// and counts the retransmitted end packets as duplicates.
    /// </summary>
    [Fact]
    public void Rfc4733Section5Table5_ReceiverReportsEachDigitOnce()
    {
        var observations = new List<RtpTelephoneEventObservation>();
        var time = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        using var receiver = new RtpTelephoneEventReceiver(observations.Add, timeProvider: time);
        var results = new List<RtpTelephoneEventPacketResult>();
        int elapsed = 0;
        foreach (var row in Rfc4733Table5)
        {
            time.Advance(TimeSpan.FromMilliseconds(row.TimeMs - elapsed));
            elapsed = row.TimeMs;
            byte[] packet = Rfc4733Packet(row);
            Assert.Equal(RtpPacketStatus.Success, RtpPacketReader.TryParse(packet, out RtpPacketView parsed));
            results.Add(receiver.Receive(parsed.Header, 8000, parsed.Payload));
        }

        Assert.Equal(
            [
                (byte)9, (byte)1, (byte)1
            ],
            observations.Select(observation => observation.Code));
        Assert.Equal([TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(220)], observations.Select(observation => observation.Duration));
        Assert.Equal([0u, 7040u, 11200u], observations.Select(observation => observation.RtpTimestamp));
        Assert.Equal(
            [DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddMilliseconds(880), DateTimeOffset.UnixEpoch.AddMilliseconds(1400)],
            observations.Select(observation => observation.StartedAt));
        Assert.All(observations, observation =>
        {
            Assert.True(observation.EndSeen);
            Assert.Equal(Rfc4733Ssrc, observation.Ssrc);
            Assert.Equal(Rfc4733Volume, observation.Volume);
        });
        Assert.Equal(RtpTelephoneEventPacketResult.Ended, results[4]);
        Assert.Equal(RtpTelephoneEventPacketResult.Duplicate, results[5]);
        Assert.Equal(RtpTelephoneEventPacketResult.Ended, results[11]);
        Assert.Equal(RtpTelephoneEventPacketResult.Ended, results[17]);
        Assert.Equal([RtpTelephoneEventPacketResult.Duplicate, RtpTelephoneEventPacketResult.Duplicate], results.Skip(18));
        Assert.Equal(4, receiver.Counters.DuplicatePackets);
        Assert.False(receiver.HasOpenEvent);
    }

    /// <summary>
    /// pjmedia's sequence (<c>stream.c:863-933</c>, <c>tx_dtmf_ebit_rep_cnt = 3</c>, default
    /// <c>PJMEDIA_DTMF_DURATION</c> 1600 at 8 kHz, 20 ms packets): marked first packet of 160, growth by
    /// 160, E at 1600, then three more E packets (four in all), and the next audio packet at
    /// start + 1600 + 3 x 160 (<c>stream.c:1183-1190</c>).
    /// </summary>
    [Fact]
    public void PjmediaShapedSequence_WithFourEndPackets()
    {
        var sender = new RtpTelephoneEventSender();
        sender.Start(eventCode: 5, startTimestamp: 1000, packetUnits: 160, durationUnits: 1600, volume: 10, endPacketCount: 4);

        List<RtpTelephoneEventPacket> packets = Collect(sender);

        Assert.Equal(13, packets.Count);
        for (int i = 0; i < 10; i++)
        {
            Assert.Equal((ushort)(160 * (i + 1)), packets[i].Event.Duration);
            Assert.Equal(i == 9, packets[i].Event.End);
            Assert.Equal(i == 0, packets[i].Marker);
        }

        Assert.All(packets.Skip(9), packet => Assert.Equal(new RtpTelephoneEvent(5, true, 10, 1600), packet.Event));
        Assert.All(packets, packet => Assert.Equal(1000u, packet.Timestamp));
        Assert.Equal([false, false, false, true], packets.Skip(9).Select(packet => packet.IsLast));
        Assert.Equal(1000u + 1600 + (3 * 160), sender.NextTimestamp);
        Assert.False(sender.IsActive);
    }

    /// <summary>
    /// libre's end phase (<c>telev.c:282-341</c>, <c>TXC_END = 3</c>, 20 ms at 8 kHz, at least nine
    /// updates): three E packets at the final duration, one slot apart.
    /// </summary>
    [Fact]
    public void LibreShapedEndPhase_ThreeEndPacketsAtTheFinalDuration()
    {
        var sender = new RtpTelephoneEventSender();
        sender.Start(eventCode: 11, startTimestamp: 0xFFFF_FF00, packetUnits: 160, durationUnits: 9 * 160);

        List<RtpTelephoneEventPacket> packets = Collect(sender);

        Assert.Equal(11, packets.Count);
        Assert.Equal(Enumerable.Range(1, 9).Select(i => (ushort)(i * 160)), packets.Take(9).Select(packet => packet.Event.Duration));
        Assert.All(packets.Skip(8), packet => Assert.Equal(new RtpTelephoneEvent(11, true, RtpTelephoneEventSender.DefaultVolume, 1440), packet.Event));
        Assert.All(packets, packet => Assert.Equal(0xFFFF_FF00u, packet.Timestamp));
        Assert.Equal(unchecked(0xFFFF_FF00u + (11 * 160)), sender.NextTimestamp);
    }

    [Fact]
    public void ToneShorterThanOnePacket_IsClampedAndEndsInTheFirstPacket()
    {
        var sender = new RtpTelephoneEventSender();
        sender.Start(eventCode: 1, startTimestamp: 50, packetUnits: 160, durationUnits: 100);

        List<RtpTelephoneEventPacket> packets = Collect(sender);

        Assert.Equal(3, packets.Count);
        Assert.True(packets[0].Marker);
        Assert.All(packets, packet => Assert.Equal(new RtpTelephoneEvent(1, true, 10, 100), packet.Event));
        Assert.Equal(50u + (3 * 160), sender.NextTimestamp);
    }

    [Fact]
    public void DurationNotAMultipleOfThePacketTime_IsClampedOnTheLastUpdate()
    {
        var sender = new RtpTelephoneEventSender();
        sender.Start(eventCode: 2, startTimestamp: 0, packetUnits: 160, durationUnits: 1000);

        List<RtpTelephoneEventPacket> packets = Collect(sender);

        Assert.Equal([160, 320, 480, 640, 800, 960, 1000, 1000, 1000], packets.Select(packet => (int)packet.Event.Duration));
        Assert.Equal([false, false, false, false, false, false, true, true, true], packets.Select(packet => packet.Event.End));
        Assert.Equal(9u * 160, sender.NextTimestamp);
    }

    [Theory]
    [InlineData(8000, 160, 10.0)]
    [InlineData(48000, 960, 5.0)]
    [InlineData(48000, 2880, 3.0)]
    public void LongEvent_SplitsIntoSegmentsOf0xFFFF(int clockRate, int packetUnits, double seconds)
    {
        long duration = (long)(seconds * clockRate);
        var sender = new RtpTelephoneEventSender();
        sender.Start(eventCode: 0, startTimestamp: 0xFFFF_0000, packetUnits: packetUnits, durationUnits: duration);

        List<RtpTelephoneEventPacket> packets = Collect(sender);

        long segments = (duration - 1) / ushort.MaxValue + 1;
        uint[] timestamps = packets.Select(packet => packet.Timestamp).Distinct().ToArray();
        Assert.Equal(segments, timestamps.Length);
        for (int segment = 0; segment < segments; segment++)
        {
            Assert.Equal(unchecked(0xFFFF_0000u + (uint)(segment * ushort.MaxValue)), timestamps[segment]);
            RtpTelephoneEventPacket[] inSegment = packets.Where(packet => packet.Timestamp == timestamps[segment]).ToArray();
            Assert.Equal(segment == 0, inSegment[0].Marker);
            Assert.All(inSegment.Skip(1), packet => Assert.False(packet.Marker));
            if (segment < segments - 1)
            {
                // A full segment reports 0xFFFF exactly once, without E, as its last packet.
                Assert.Equal(ushort.MaxValue, inSegment[^1].Event.Duration);
                Assert.Single(inSegment, packet => packet.Event.Duration == ushort.MaxValue);
                Assert.All(inSegment, packet => Assert.False(packet.Event.End));
            }
        }

        long finalSegment = duration - ((segments - 1) * ushort.MaxValue);
        Assert.All(packets.TakeLast(3), packet => Assert.Equal(new RtpTelephoneEvent(0, true, 10, (ushort)finalSegment), packet.Event));
        int slots = (int)((duration + packetUnits - 1) / packetUnits) + 2;
        Assert.Equal(slots, packets.Count);
        Assert.Equal(unchecked(0xFFFF_0000u + (uint)(slots * packetUnits)), sender.NextTimestamp);

        // Durations never decrease within a segment.
        foreach (IGrouping<uint, RtpTelephoneEventPacket> group in packets.GroupBy(packet => packet.Timestamp))
        {
            ushort[] durations = group.Select(packet => packet.Event.Duration).ToArray();
            Assert.Equal(durations.Order().ToArray(), durations);
        }
    }

    [Fact]
    public void DurationOfExactly0xFFFF_EndsWithoutANewSegment()
    {
        var sender = new RtpTelephoneEventSender();
        sender.Start(eventCode: 4, startTimestamp: 0, packetUnits: 21845, durationUnits: ushort.MaxValue);

        List<RtpTelephoneEventPacket> packets = Collect(sender);

        Assert.Equal([21845, 43690, 65535, 65535, 65535], packets.Select(packet => (int)packet.Event.Duration));
        Assert.All(packets, packet => Assert.Equal(0u, packet.Timestamp));
        Assert.Equal([false, false, true, true, true], packets.Select(packet => packet.Event.End));
    }

    [Fact]
    public void EndNow_SendsTheEndPacketsAtTheDurationAlreadyReported()
    {
        var sender = new RtpTelephoneEventSender();
        sender.Start(eventCode: 7, startTimestamp: 100, packetUnits: 160, durationUnits: 8000);
        Assert.True(sender.TryGetNextPacket(out _));
        Assert.True(sender.TryGetNextPacket(out _));
        Assert.True(sender.TryGetNextPacket(out RtpTelephoneEventPacket third));
        Assert.Equal(480, third.Event.Duration);

        sender.EndNow();
        List<RtpTelephoneEventPacket> rest = Collect(sender);

        Assert.Equal(3, rest.Count);
        Assert.All(rest, packet => Assert.Equal(new RtpTelephoneEvent(7, true, 10, 480), packet.Event));
        Assert.True(rest[^1].IsLast);
        Assert.Equal(100u + (6 * 160), sender.NextTimestamp);
    }

    [Fact]
    public void EndNow_BeforeTheFirstPacket_DropsTheEvent()
    {
        var sender = new RtpTelephoneEventSender();
        sender.Start(eventCode: 7, startTimestamp: 100, packetUnits: 160, durationUnits: 800);

        sender.EndNow();

        Assert.False(sender.IsActive);
        Assert.False(sender.TryGetNextPacket(out _));
        Assert.Equal(100u, sender.NextTimestamp);
    }

    [Fact]
    public void Start_ValidatesArguments()
    {
        var sender = new RtpTelephoneEventSender();

        Assert.Throws<ArgumentOutOfRangeException>(() => sender.Start(1, 0, 0, 100));
        Assert.Throws<ArgumentOutOfRangeException>(() => sender.Start(1, 0, 65536, 100));
        Assert.Throws<ArgumentOutOfRangeException>(() => sender.Start(1, 0, 160, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => sender.Start(1, 0, 160, 100, volume: 64));
        Assert.Throws<ArgumentOutOfRangeException>(() => sender.Start(1, 0, 160, 100, endPacketCount: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => sender.Start(1, 0, 160, 100, endPacketCount: 17));

        sender.Start(1, 0, 160, 800);
        Assert.Throws<InvalidOperationException>(() => sender.Start(2, 0, 160, 800));
        sender.Cancel();
        sender.Start(2, 0, 160, 800);
        Assert.Equal(2, sender.EventCode);
    }

    [Fact]
    public void ToUnits_RoundsToTheNearestUnit()
    {
        Assert.Equal(800, RtpTelephoneEventSender.ToUnits(TimeSpan.FromMilliseconds(100), 8000));
        Assert.Equal(4800, RtpTelephoneEventSender.ToUnits(TimeSpan.FromMilliseconds(100), 48000));
        Assert.Equal(1, RtpTelephoneEventSender.ToUnits(TimeSpan.FromTicks(625), 8000));
    }

    [Fact]
    public void SenderOutput_DecodesToOneDigitPerEventInTheReceiver()
    {
        var observations = new List<RtpTelephoneEventObservation>();
        var time = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        using var receiver = new RtpTelephoneEventReceiver(observations.Add, timeProvider: time);
        var sender = new RtpTelephoneEventSender();
        ushort sequence = 0;
        uint timestamp = 0;
        foreach (byte code in new byte[] { 1, 2, 3, 4, 10, 11, 0 })
        {
            sender.Start(code, timestamp, 160, 800);
            byte[] payload = new byte[4];
            while (sender.TryGetNextPacket(out RtpTelephoneEventPacket packet))
            {
                time.Advance(TimeSpan.FromMilliseconds(20));
                Assert.True(packet.Event.TryWrite(payload));
                var header = new RtpHeader { PayloadType = EventPayloadType, SequenceNumber = sequence++, Timestamp = packet.Timestamp, Ssrc = Ssrc, Marker = packet.Marker };
                receiver.Receive(header, 8000, payload);
            }

            timestamp = sender.NextTimestamp + 400;
        }

        Assert.Equal(new byte[] { 1, 2, 3, 4, 10, 11, 0 }, observations.Select(observation => observation.Code));
        Assert.All(observations, observation =>
        {
            Assert.True(observation.EndSeen);
            Assert.Equal(TimeSpan.FromMilliseconds(100), observation.Duration);
        });
    }

    [Fact]
    public void Sender_DoesNotAllocate()
    {
        var sender = new RtpTelephoneEventSender();
        byte[] payload = new byte[RtpTelephoneEvent.Size];
        sender.Start(1, 0, 960, 240_000);
        while (sender.TryGetNextPacket(out RtpTelephoneEventPacket warm))
        {
            warm.Event.TryWrite(payload);
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        int packets = 0;
        for (int digit = 0; digit < 200; digit++)
        {
            sender.Start((byte)(digit % 16), sender.NextTimestamp, 160, 800 + digit);
            while (sender.TryGetNextPacket(out RtpTelephoneEventPacket packet))
            {
                packet.Event.TryWrite(payload);
                packets++;
            }
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.True(packets > 200 * 8);
    }

    private static List<byte[]> SendRfc4733Table5()
    {
        var sender = new RtpTelephoneEventSender();
        var packets = new List<byte[]>();
        ushort sequence = 1;
        foreach ((byte code, uint start, long duration) in new (byte, uint, long)[] { (9, 0, 1600), (1, 7040, 2000), (1, 11200, 1760) })
        {
            sender.Start(code, start, packetUnits: 400, durationUnits: duration, volume: Rfc4733Volume, endPacketCount: 3);
            Drain(sender, packets, ref sequence, Rfc4733PayloadType, Rfc4733Ssrc);
        }

        return packets;
    }

    // The packet a Table 5 row describes, assembled field by field (RFC 3550 section 5.1, RFC 4733 section 2.3).
    private static byte[] Rfc4733Packet((int TimeMs, ushort Sequence, uint Timestamp, bool Marker, byte Code, ushort Duration, bool End) row) =>
    [
        0x80,
        (byte)((row.Marker ? 0x80 : 0x00) | Rfc4733PayloadType),
        (byte)(row.Sequence >> 8), (byte)row.Sequence,
        (byte)(row.Timestamp >> 24), (byte)(row.Timestamp >> 16), (byte)(row.Timestamp >> 8), (byte)row.Timestamp,
        0x00, 0x52, 0x34, 0xA8, // SSRC 0x5234a8
        row.Code,
        (byte)((row.End ? 0x80 : 0x00) | Rfc4733Volume),
        (byte)(row.Duration >> 8), (byte)row.Duration
    ];

    private static void Drain(RtpTelephoneEventSender sender, List<byte[]> packets, ref ushort sequence, byte payloadType, uint ssrc)
    {
        byte[] payload = new byte[RtpTelephoneEvent.Size];
        while (sender.TryGetNextPacket(out RtpTelephoneEventPacket packet))
        {
            Assert.True(packet.Event.TryWrite(payload));
            var header = new RtpHeader
            {
                PayloadType = payloadType,
                SequenceNumber = sequence++,
                Timestamp = packet.Timestamp,
                Ssrc = ssrc,
                Marker = packet.Marker
            };
            byte[] bytes = new byte[12 + RtpTelephoneEvent.Size];
            Assert.Equal(RtpPacketStatus.Success, RtpPacketWriter.TryWrite(header, [], payload, [], bytes, out int written));
            Assert.Equal(bytes.Length, written);
            packets.Add(bytes);
        }
    }

    private static List<RtpTelephoneEventPacket> Collect(RtpTelephoneEventSender sender)
    {
        var packets = new List<RtpTelephoneEventPacket>();
        while (sender.TryGetNextPacket(out RtpTelephoneEventPacket packet))
        {
            packets.Add(packet);
        }

        return packets;
    }
}

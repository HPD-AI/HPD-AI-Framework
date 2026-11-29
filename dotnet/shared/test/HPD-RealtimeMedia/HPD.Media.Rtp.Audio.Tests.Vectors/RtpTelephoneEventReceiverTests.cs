#nullable enable

namespace HPD.Media.Rtp.Audio.Tests.Vectors;

public sealed class RtpTelephoneEventReceiverTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void CleanSequence_ReportsOneDigitAtTheEnd()
    {
        var peer = new Peer();
        peer.Send(9, ts: 0, 160);
        peer.Send(9, 0, 320);
        peer.Send(9, 0, 480);
        Assert.Empty(peer.Observations);
        Assert.True(peer.Receiver.HasOpenEvent);

        Assert.Equal(RtpTelephoneEventPacketResult.Ended, peer.Send(9, 0, 640, end: true));
        Assert.Equal(RtpTelephoneEventPacketResult.Duplicate, peer.Send(9, 0, 640, end: true));
        Assert.Equal(RtpTelephoneEventPacketResult.Duplicate, peer.Send(9, 0, 640, end: true));

        RtpTelephoneEventObservation digit = Assert.Single(peer.Observations);
        Assert.Equal(9, digit.Code);
        Assert.True(digit.EndSeen);
        Assert.Equal(TimeSpan.FromMilliseconds(80), digit.Duration);
        Assert.Equal(Peer.Ssrc, digit.Ssrc);
        Assert.Equal(0u, digit.RtpTimestamp);
        Assert.Equal(10, digit.Volume);
        // The first packet arrived 20 ms after the start and reported 20 ms: the tone started at the epoch.
        Assert.Equal(Start, digit.StartedAt);
        Assert.False(peer.Receiver.HasOpenEvent);
        Assert.Equal(new RtpTelephoneEventReceiverCounters(6, 0, 0, 2, 0, 1, 0, 0), peer.Receiver.Counters);
    }

    [Fact]
    public void LostStart_KeepsTheFullDurationAndTheStartTime()
    {
        var peer = new Peer();
        peer.Skip(2);
        peer.Send(3, 8000, 480);
        peer.Send(3, 8000, 640);
        peer.Send(3, 8000, 800, end: true);

        RtpTelephoneEventObservation digit = Assert.Single(peer.Observations);
        Assert.Equal(TimeSpan.FromMilliseconds(100), digit.Duration);
        // Arrival at 60 ms minus the 60 ms the first packet seen reported.
        Assert.Equal(Start, digit.StartedAt);
    }

    [Fact]
    public void AllEndPacketsLost_TheTimerCompletesTheEventWithoutAnEnd()
    {
        var peer = new Peer();
        peer.Send(5, 0, 160);
        peer.Send(5, 0, 320);
        Assert.Equal(1, peer.Time.ArmedTimers);

        // The last packet came at 40 ms; the 50 ms timer (from 20 ms) sees 250 ms of silence at 320 ms.
        peer.Time.Advance(TimeSpan.FromMilliseconds(250));
        Assert.Empty(peer.Observations);
        peer.Time.Advance(TimeSpan.FromMilliseconds(30));

        RtpTelephoneEventObservation digit = Assert.Single(peer.Observations);
        Assert.False(digit.EndSeen);
        Assert.Equal(TimeSpan.FromMilliseconds(40), digit.Duration);
        Assert.Equal(0, peer.Time.ArmedTimers);
        Assert.Equal(1, peer.Receiver.Counters.EventsWithoutEnd);

        // Late end packets of the timed-out event are duplicates, not a second digit.
        Assert.Equal(RtpTelephoneEventPacketResult.Duplicate, peer.Send(5, 0, 480, end: true));
        Assert.Single(peer.Observations);
    }

    [Fact]
    public void Timer_IsCreatedOnceAndRunsOnlyWhileAnEventIsOpen()
    {
        var peer = new Peer();
        Assert.Equal(0, peer.Time.TimersCreated);

        for (int digit = 0; digit < 5; digit++)
        {
            uint ts = (uint)(digit * 4000);
            peer.Send((byte)digit, ts, 160);
            Assert.Equal(1, peer.Time.ArmedTimers);
            peer.Send((byte)digit, ts, 320, end: true);
            Assert.Equal(0, peer.Time.ArmedTimers);
        }

        Assert.Equal(1, peer.Time.TimersCreated);
        Assert.Equal(5, peer.Observations.Count);
    }

    [Fact]
    public void EndTimeout_IsAlsoCheckedOnEachPacket()
    {
        var peer = new Peer(timersFire: false);
        peer.Send(6, 0, 160);
        peer.Send(6, 0, 320);
        peer.Time.Advance(TimeSpan.FromMilliseconds(400));
        Assert.Empty(peer.Observations);

        // A stray non-end packet of the expired event arrives: the timeout completes the event first.
        Assert.Equal(RtpTelephoneEventPacketResult.Late, peer.Send(6, 0, 320));

        RtpTelephoneEventObservation digit = Assert.Single(peer.Observations);
        Assert.False(digit.EndSeen);
        Assert.Equal(TimeSpan.FromMilliseconds(40), digit.Duration);
    }

    [Fact]
    public void Poll_CompletesAnExpiredEvent()
    {
        var peer = new Peer(timersFire: false);
        peer.Send(6, 0, 160);
        peer.Time.Advance(TimeSpan.FromMilliseconds(249));
        peer.Receiver.Poll();
        Assert.Empty(peer.Observations);

        peer.Time.Advance(TimeSpan.FromMilliseconds(1));
        peer.Receiver.Poll();

        Assert.Single(peer.Observations);
    }

    [Fact]
    public void DuplicateEndsAndDuplicatedPackets_AreReportedOnce()
    {
        var peer = new Peer();
        peer.Send(1, 0, 160);
        peer.Resend();
        peer.Send(1, 0, 320, end: true);
        peer.Resend();
        peer.Send(1, 0, 320, end: true);
        peer.Send(1, 0, 320, end: true);

        Assert.Single(peer.Observations);
        Assert.Equal(4, peer.Receiver.Counters.DuplicatePackets);
    }

    [Fact]
    public void ReorderedLatePackets_AreDropped()
    {
        var peer = new Peer();
        ushort first = peer.Send(8, 0, 160, out _);
        _ = peer.Send(8, 0, 320, out _);
        ushort third = peer.Send(8, 0, 480, out _);
        peer.Send(8, 0, 640, end: true);
        peer.Send(8, 0, 640, end: true);

        // Packets 1 and 3 delivered again after the end (as a reordering network would): no new press.
        Assert.Equal(RtpTelephoneEventPacketResult.Late, peer.SendAt(first, 8, 0, 160));
        Assert.Equal(RtpTelephoneEventPacketResult.Late, peer.SendAt(third, 8, 0, 480));

        RtpTelephoneEventObservation digit = Assert.Single(peer.Observations);
        Assert.Equal(TimeSpan.FromMilliseconds(80), digit.Duration);
        Assert.Equal(2, peer.Receiver.Counters.LatePackets);
    }

    [Fact]
    public void ReorderingWithinAnEvent_KeepsTheLargestDuration()
    {
        var peer = new Peer();
        ushort first = peer.Send(2, 0, 160, out _);
        peer.Skip(1);
        peer.Send(2, 0, 480);
        Assert.Equal(RtpTelephoneEventPacketResult.Late, peer.SendAt((ushort)(first + 1), 2, 0, 320));
        peer.Send(2, 0, 640, end: true);

        Assert.Equal(TimeSpan.FromMilliseconds(80), Assert.Single(peer.Observations).Duration);
    }

    [Fact]
    public void OlderTimestamp_IsDropped()
    {
        var peer = new Peer();
        peer.Send(4, 1600, 160);
        peer.Send(4, 1600, 320, end: true);

        Assert.Equal(RtpTelephoneEventPacketResult.Late, peer.Send(7, 800, 160));
        Assert.Equal(RtpTelephoneEventPacketResult.Late, peer.Send(7, 800, 320, end: true));

        Assert.Single(peer.Observations);
    }

    [Fact]
    public void SameDigitTwiceAtTheSameTimestamp_IsTwoPresses()
    {
        // A device that sends no audio between digits keeps the timestamp; the duration going down
        // after the end is a new press (pjmedia stream.c:1538-1547).
        var peer = new Peer();
        peer.Send(5, 4000, 160);
        peer.Send(5, 4000, 320);
        peer.Send(5, 4000, 480, end: true);
        peer.Send(5, 4000, 480, end: true);
        peer.Send(5, 4000, 480, end: true);

        Assert.Equal(RtpTelephoneEventPacketResult.Started, peer.Send(5, 4000, 160));
        peer.Send(5, 4000, 320, end: true);

        Assert.Equal(2, peer.Observations.Count);
        Assert.Equal(TimeSpan.FromMilliseconds(60), peer.Observations[0].Duration);
        Assert.Equal(TimeSpan.FromMilliseconds(40), peer.Observations[1].Duration);
    }

    [Fact]
    public void TwoDigitsReusingATimestamp_AreSeparatedByCode()
    {
        var peer = new Peer();
        peer.Send(1, 4000, 160);
        peer.Send(1, 4000, 320, end: true);
        peer.Send(1, 4000, 320, end: true);

        Assert.Equal(RtpTelephoneEventPacketResult.Started, peer.Send(2, 4000, 160));
        peer.Send(2, 4000, 320);
        peer.Send(2, 4000, 480, end: true);

        Assert.Equal(new byte[] { 1, 2 }, peer.Observations.Select(digit => digit.Code));
        Assert.All(peer.Observations, digit => Assert.True(digit.EndSeen));
    }

    [Fact]
    public void NewDigitWhileOneIsOpen_CompletesTheOpenOneWithoutAnEnd()
    {
        var peer = new Peer();
        peer.Send(1, 0, 160);
        peer.Send(1, 0, 320);
        // All of digit 1's end packets lost; digit 2 starts at a newer timestamp.
        peer.Send(2, 4000, 160);

        RtpTelephoneEventObservation first = Assert.Single(peer.Observations);
        Assert.Equal(1, first.Code);
        Assert.False(first.EndSeen);
        Assert.Equal(TimeSpan.FromMilliseconds(40), first.Duration);

        peer.Send(2, 4000, 320, end: true);
        Assert.Equal(2, peer.Observations.Count);
    }

    [Fact]
    public void NewSsrc_CompletesTheOpenEventAndStartsOver()
    {
        var peer = new Peer();
        peer.Send(1, 50_000, 160);
        peer.Send(1, 50_000, 320);

        peer.Ssrc2 = true;
        Assert.Equal(RtpTelephoneEventPacketResult.Started, peer.Send(1, 10, 160));
        peer.Send(1, 10, 320, end: true);

        Assert.Equal(2, peer.Observations.Count);
        Assert.False(peer.Observations[0].EndSeen);
        Assert.Equal(Peer.Ssrc, peer.Observations[0].Ssrc);
        Assert.True(peer.Observations[1].EndSeen);
        Assert.Equal(Peer.OtherSsrc, peer.Observations[1].Ssrc);
    }

    [Theory]
    [InlineData(8000, 160, 10.0)]
    [InlineData(48000, 960, 5.0)]
    public void LongEventAcrossSegments_IsOneDigitWithTheTotalDuration(int clockRate, int packetUnits, double seconds)
    {
        var peer = new Peer();
        var sender = new RtpTelephoneEventSender();
        sender.Start(eventCode: 0, startTimestamp: 0xFFFF_F000, packetUnits, durationUnits: (long)(seconds * clockRate));
        int continued = 0;
        while (sender.TryGetNextPacket(out RtpTelephoneEventPacket packet))
        {
            RtpTelephoneEventPacketResult result = peer.Send(packet, clockRate);
            continued += result == RtpTelephoneEventPacketResult.SegmentContinued ? 1 : 0;
        }

        RtpTelephoneEventObservation digit = Assert.Single(peer.Observations);
        Assert.True(digit.EndSeen);
        Assert.Equal(TimeSpan.FromSeconds(seconds), digit.Duration);
        Assert.Equal(0xFFFF_F000u, digit.RtpTimestamp);
        Assert.Equal((long)(seconds * clockRate - 1) / ushort.MaxValue, continued);
    }

    [Fact]
    public void LongEvent_WhoseSegmentEndPacketWasLost_StillContinues()
    {
        var peer = new Peer();
        peer.Send(0, 0, 64_000);
        // The 0xFFFF packet of the first segment is lost; the next segment starts at 0 + 0xFFFF.
        Assert.Equal(RtpTelephoneEventPacketResult.SegmentContinued, peer.Send(0, ushort.MaxValue, 1000));
        peer.Send(0, ushort.MaxValue, 1465, end: true);

        RtpTelephoneEventObservation digit = Assert.Single(peer.Observations);
        Assert.Equal(TimeSpan.FromTicks((65535L + 1465) * TimeSpan.TicksPerSecond / 8000), digit.Duration);
    }

    [Fact]
    public void SameToneAt8000And48000_HasTheSameDuration()
    {
        var narrow = new Peer();
        narrow.Send(4, 0, 800, end: true, clockRate: 8000);
        var wide = new Peer();
        wide.Send(4, 0, 4800, end: true, clockRate: 48000);

        Assert.Equal(TimeSpan.FromMilliseconds(100), Assert.Single(narrow.Observations).Duration);
        Assert.Equal(TimeSpan.FromMilliseconds(100), Assert.Single(wide.Observations).Duration);
    }

    [Fact]
    public void EventCodesAbove15_AreCountedAndIgnored()
    {
        var peer = new Peer();
        peer.Send(3, 0, 160);
        Assert.Equal(RtpTelephoneEventPacketResult.UnsupportedEvent, peer.Send(16, 0, 160));
        Assert.Equal(RtpTelephoneEventPacketResult.UnsupportedEvent, peer.Send(66, 800, 160, end: true));
        peer.Send(3, 0, 320, end: true);

        RtpTelephoneEventObservation digit = Assert.Single(peer.Observations);
        Assert.Equal(3, digit.Code);
        Assert.True(digit.EndSeen);
        Assert.Equal(2, peer.Receiver.Counters.UnsupportedEventPackets);
    }

    [Fact]
    public void EventWithoutEndShorterThan10Ms_IsDropped()
    {
        var peer = new Peer();
        peer.Send(7, 0, 40);
        peer.Time.Advance(TimeSpan.FromMilliseconds(300));

        Assert.Empty(peer.Observations);
        Assert.Equal(1, peer.Receiver.Counters.ShortEventsDropped);

        // With an end, even a short event is a digit.
        peer.Send(7, 4000, 40, end: true);
        Assert.Single(peer.Observations);
    }

    [Fact]
    public void MalformedPayload_IsCounted()
    {
        var peer = new Peer();

        Assert.Equal(RtpTelephoneEventPacketResult.Malformed, peer.Receiver.Receive(Peer.Header(1, 0), 8000, [0x01, 0x0A]));
        Assert.Equal(1, peer.Receiver.Counters.MalformedPackets);
    }

    [Fact]
    public void SequenceNumberWrap_InsideAnEvent_IsInOrder()
    {
        var peer = new Peer(firstSequence: 65534);
        peer.Send(9, 0, 160);
        peer.Send(9, 0, 320);
        peer.Send(9, 0, 480);
        peer.Send(9, 0, 640, end: true);

        Assert.Equal(TimeSpan.FromMilliseconds(80), Assert.Single(peer.Observations).Duration);
        Assert.Equal(0, peer.Receiver.Counters.LatePackets);
    }

    [Fact]
    public void TimestampWrap_BetweenDigits_IsNewer()
    {
        var peer = new Peer();
        peer.Send(1, 0xFFFF_FF00, 160, end: true);
        Assert.Equal(RtpTelephoneEventPacketResult.Ended, peer.Send(2, 0x0000_0100, 160, end: true));

        Assert.Equal(2, peer.Observations.Count);
    }

    [Fact]
    public void Flush_ReportsTheOpenEvent_AndResetForgetsIt()
    {
        var peer = new Peer();
        peer.Send(1, 0, 160);
        peer.Send(1, 0, 320);
        peer.Receiver.Flush();
        Assert.False(Assert.Single(peer.Observations).EndSeen);

        peer.Send(2, 4000, 160);
        peer.Receiver.Reset();
        peer.Time.Advance(TimeSpan.FromSeconds(1));
        Assert.Single(peer.Observations);
        Assert.False(peer.Receiver.HasOpenEvent);
        Assert.Equal(0, peer.Time.ArmedTimers);
    }

    [Fact]
    public void Options_AreValidated()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new RtpTelephoneEventReceiver(_ => { }, new RtpTelephoneEventReceiverOptions { EndTimeout = TimeSpan.Zero }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RtpTelephoneEventReceiver(_ => { }, new RtpTelephoneEventReceiverOptions { PollInterval = TimeSpan.FromSeconds(1) }));
        Assert.Equal(TimeSpan.FromMilliseconds(250), RtpTelephoneEventReceiverOptions.GetDefaultEndTimeout(TimeSpan.FromMilliseconds(20)));
        Assert.Equal(TimeSpan.FromMilliseconds(300), RtpTelephoneEventReceiverOptions.GetDefaultEndTimeout(TimeSpan.FromMilliseconds(60)));
        Assert.Equal(TimeSpan.FromMilliseconds(250), RtpTelephoneEventReceiverOptions.GetDefaultEndTimeout(TimeSpan.Zero));
    }

    [Fact]
    public void Dispose_StopsTheTimer()
    {
        var peer = new Peer();
        peer.Send(1, 0, 160);
        peer.Receiver.Dispose();

        peer.Time.Advance(TimeSpan.FromSeconds(1));

        Assert.Empty(peer.Observations);
        Assert.Throws<ObjectDisposedException>(() => peer.Send(1, 0, 320));
    }

    [Fact]
    public void Receive_DoesNotAllocate()
    {
        long count = 0;
        using var receiver = new RtpTelephoneEventReceiver(_ => count++);
        byte[] payload = new byte[4];
        ushort sequence = 0;

        void Digit(uint ts, byte code)
        {
            for (int i = 1; i <= 8; i++)
            {
                bool end = i >= 6;
                new RtpTelephoneEvent(code, end, 10, (ushort)(Math.Min(i, 6) * 160)).TryWrite(payload);
                var header = new RtpHeader { PayloadType = 101, SequenceNumber = sequence++, Timestamp = ts, Ssrc = 7 };
                receiver.Receive(header, 8000, payload);
            }
        }

        Digit(0, 1);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int digit = 1; digit <= 500; digit++)
        {
            Digit((uint)(digit * 2000), (byte)(digit % 16));
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, allocated);
        Assert.Equal(501, count);
    }

    private sealed class Peer
    {
        public const uint Ssrc = 0x1234_5678;
        public const uint OtherSsrc = 0x0BAD_F00D;

        private ushort sequence;
        private ushort lastSequence;
        private byte[] lastPayload = [];
        private uint lastTimestamp;

        public Peer(bool timersFire = true, ushort firstSequence = 100)
        {
            Time = new ManualTimeProvider(Start, timersFire);
            Receiver = new RtpTelephoneEventReceiver(Observations.Add, timeProvider: Time);
            sequence = firstSequence;
        }

        public ManualTimeProvider Time { get; }

        public RtpTelephoneEventReceiver Receiver { get; }

        public List<RtpTelephoneEventObservation> Observations { get; } = [];

        public bool Ssrc2 { get; set; }

        public static RtpHeader Header(ushort sequence, uint timestamp, uint ssrc = Ssrc) =>
            new() { PayloadType = 101, SequenceNumber = sequence, Timestamp = timestamp, Ssrc = ssrc };

        public void Skip(int packets)
        {
            for (int i = 0; i < packets; i++)
            {
                sequence++;
                Time.Advance(TimeSpan.FromMilliseconds(20));
            }
        }

        public RtpTelephoneEventPacketResult Send(byte code, uint ts, ushort duration, bool end = false, int clockRate = 8000)
        {
            _ = Send(code, ts, duration, out RtpTelephoneEventPacketResult result, end, clockRate);
            return result;
        }

        public ushort Send(byte code, uint ts, ushort duration, out RtpTelephoneEventPacketResult result, bool end = false, int clockRate = 8000)
        {
            ushort used = sequence++;
            Time.Advance(TimeSpan.FromMilliseconds(20));
            result = Deliver(used, code, ts, duration, end, clockRate);
            return used;
        }

        public RtpTelephoneEventPacketResult Send(RtpTelephoneEventPacket packet, int clockRate) =>
            Send(packet.Event.Event, packet.Timestamp, packet.Event.Duration, packet.Event.End, clockRate);

        public RtpTelephoneEventPacketResult SendAt(ushort at, byte code, uint ts, ushort duration, bool end = false) =>
            Deliver(at, code, ts, duration, end, 8000);

        public RtpTelephoneEventPacketResult Resend() =>
            Receiver.Receive(Header(lastSequence, lastTimestamp, Ssrc2 ? OtherSsrc : Ssrc), 8000, lastPayload);

        private RtpTelephoneEventPacketResult Deliver(ushort at, byte code, uint ts, ushort duration, bool end, int clockRate)
        {
            byte[] payload = new byte[4];
            Assert.True(new RtpTelephoneEvent(code, end, 10, duration).TryWrite(payload));
            lastSequence = at;
            lastPayload = payload;
            lastTimestamp = ts;
            return Receiver.Receive(Header(at, ts, Ssrc2 ? OtherSsrc : Ssrc), clockRate, payload);
        }
    }
}

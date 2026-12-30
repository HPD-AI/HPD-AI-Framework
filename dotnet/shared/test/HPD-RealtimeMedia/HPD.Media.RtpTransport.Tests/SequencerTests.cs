#nullable enable

using System.Buffers.Binary;
using HPD.Media.Rtcp;
using HPD.Media.Rtcp.Feedback;

namespace HPD.Media.RtpTransport.Tests;

/// <summary>The transport-wide sequencer (design section 3.3): every RTP packet but a same-SSRC resend takes the next number.</summary>
public sealed class SequencerTests
{
    [Fact]
    public async Task EveryPacketCarriesTheNextTransportSequenceNumber_AndTheSinkHearsEachOnceItLeft()
    {
        await using FeedbackKit kit = FeedbackKit.Create();

        for (uint i = 0; i < 5; i++)
        {
            kit.Time.Advance(TimeSpan.FromMilliseconds(20));
            await kit.SendAsync(i * 960);
        }

        Assert.Equal<ushort>([0, 1, 2, 3, 4], kit.SentTransportSequences());
        SentPacket[] sent = kit.Sink.SentSnapshot();
        Assert.Equal(5, sent.Length);
        for (int i = 0; i < sent.Length; i++)
        {
            Assert.Equal(i, sent[i].TransportSequence);
            Assert.Equal(Wire.LocalSsrc, sent[i].Ssrc);
            Assert.Equal(Wire.Sequence(kit.Path.Sent[i]), sent[i].RtpSequence);
            Assert.Equal(kit.Path.Sent[i].Length, sent[i].SizeBytes);
            Assert.Equal(SentPacketClass.Audio, sent[i].Class);
            Assert.Equal(TimeSpan.FromMilliseconds(20 * (i + 1)).Ticks, sent[i].SendTicks);
        }

        Assert.Empty(kit.Sink.NotSent);
    }

    [Fact]
    public async Task TheSixteenBitNumberWrapsAndTheSinkSeesTheExtendedNumber()
    {
        await using FeedbackKit kit = FeedbackKit.Create();
        kit.Transport.Sequencer.StartAt(65534);

        for (uint i = 0; i < 4; i++)
        {
            await kit.SendAsync(i * 960);
        }

        Assert.Equal<ushort>([65534, 65535, 0, 1], kit.SentTransportSequences());
        Assert.Equal<long>([65534, 65535, 65536, 65537], kit.Sink.SentSnapshot().Select(static p => p.TransportSequence).ToArray());
    }

    [Fact]
    public async Task AFailedSend_IsReportedNotSent_AndTheNextPacketTakesTheNextNumber()
    {
        await using FeedbackKit kit = FeedbackKit.Create();
        await kit.SendAsync(0);
        kit.Path.SendFailure = new InvalidOperationException("path down");
        kit.Sender.Send(0, new RtpOutgoingPayload { Payload = new byte[20], Timestamp = 960 });
        await WaitUntilAsync(() => kit.Sink.NotSent.Count == 1);
        kit.Path.SendFailure = null;

        await kit.SendAsync(1920);

        Assert.Equal<long>([1], kit.Sink.NotSent.ToArray());
        Assert.Equal<long>([0, 2], kit.Sink.SentSnapshot().Select(static p => p.TransportSequence).ToArray());
        Assert.Equal<ushort>([0, 2], kit.SentTransportSequences());
    }

    [Fact]
    public async Task AProtectionFailureAfterTheNumberWasTaken_IsReportedNotSentToo()
    {
        // No SRTP context can be made without keys: the packet is dropped before it leaves, after it took its number.
        (RtpKeying left, _) = Keys.Pair();
        await using FeedbackKit kit = FeedbackKit.Create(keying: RtpKeying.None);
        kit.Transport.Sequencer.StartAt(10);
        var item = new PacerItem
        {
            Buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(64),
            Length = 12 + 4,
            Ssrc = Wire.LocalSsrc,
            Priority = RtpPacketPriority.Audio
        };
        // A header that is not ours to rewrite (CSRC count 1): the extension writer refuses it, and the number must not be lost.
        item.Buffer[0] = 0x81;
        item.Buffer[1] = 111;
        kit.Transport.Enqueue(item);

        await WaitUntilAsync(() => kit.Sink.NotSent.Count == 1);

        Assert.Equal<long>([10], kit.Sink.NotSent.ToArray());
        Assert.Empty(kit.Sink.SentSnapshot());
    }

    [Fact]
    public async Task ASameSsrcResend_KeepsItsNumberAndIsNoNewSendToTheController()
    {
        await using FeedbackKit kit = FeedbackKit.Create([RtpRtcpFeedback.Nack, RtpRtcpFeedback.TransportCc]);
        for (uint i = 0; i < 3; i++)
        {
            await kit.SendAsync(i * 960);
        }

        await kit.Path.WaitForSentAsync(3);
        ushort lostSequence = Wire.Sequence(kit.Path.Sent[1]);
        kit.Time.Advance(TimeSpan.FromMilliseconds(500));
        int before = kit.Path.SentCount;
        byte[] nack = Wire.Join(Wire.ReceiverReport(Wire.PeerSsrc), Wire.Nack(Wire.PeerSsrc, Wire.LocalSsrc, lostSequence));
        kit.Transport.ProcessDatagram(nack, nack.Length);
        await kit.Path.WaitForSentAsync(before + 1);

        byte[] original = kit.Path.Sent[1];
        byte[] resend = kit.Path.Sent[before];
        Assert.Equal(original, resend);
        Assert.Equal<ushort>([0, 1, 2, 1], kit.SentTransportSequences());
        Assert.Equal(3, kit.Sink.SentSnapshot().Length);
        Assert.Equal(3, kit.Transport.Sequencer.NextToAssign);
    }

    [Fact]
    public async Task WithoutAnExtensionTheCounterStillNumbersEveryPacketForTheController()
    {
        // RFC 8888 has no transport-wide number on the wire; the controller's history is indexed by the counter all the same.
        await using FeedbackKit kit = FeedbackKit.Create([RtpRtcpFeedback.CongestionControlFeedback], FeedbackKit.Extensions(v1: false));

        for (uint i = 0; i < 3; i++)
        {
            await kit.SendAsync(i * 960);
        }

        Assert.Empty(kit.SentTransportSequences());
        Assert.Equal<long>([0, 1, 2], kit.Sink.SentSnapshot().Select(static p => p.TransportSequence).ToArray());
        Assert.Equal(Wire.LocalSsrc, kit.Sink.SentSnapshot()[2].Ssrc);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASenderWhoseCodecHasNoFeedback_TakesNoNumber_AndLeavesNoGap(bool transportCc)
    {
        // LiveKit's server negotiates transport-cc for video only and reports video only: a number on an audio packet would be a loss in its reports.
        RtpRtcpFeedback mechanism = transportCc ? RtpRtcpFeedback.TransportCc : RtpRtcpFeedback.CongestionControlFeedback;
        await using FeedbackKit kit = FeedbackKit.Create([mechanism], FeedbackKit.Extensions(v1: transportCc));
        const uint VideoSsrc = 0x0E0E0E0E;
        RtpSender video = kit.Transport.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Video, Ssrc = VideoSsrc });
        var codec = new RtpCodecParameters { PayloadType = 96, MimeType = "video/VP8", ClockRate = 90000, RtcpFeedback = [mechanism] };
        RtpTransportParameters Negotiated(params RtpRtcpFeedback[] audio)
        {
            RtpTransportParameters both = FeedbackKit.Parameters(kit.Sender, kit.Receiver, audio, FeedbackKit.Extensions(v1: transportCc));
            return both with { Senders = [.. both.Senders, new RtpSenderParameters { Sender = video, Codec = codec, Mid = "1" }] };
        }

        async Task SendBothAsync(uint index)
        {
            await kit.SendAsync(index * 960);
            int before = kit.Sink.SentSnapshot().Length;
            video.Send(0, new RtpOutgoingPayload { Payload = new byte[100], Timestamp = index * 3000, Marker = true });
            await WaitUntilAsync(() => kit.Sink.SentSnapshot().Length > before);
        }

        kit.Transport.Apply(Negotiated());
        for (uint i = 0; i < 3; i++)
        {
            await SendBothAsync(i);
        }

        // Every packet is heard of, for the rate and the circuit breaker; only the video has numbers, one after the other.
        SentPacket[] sent = kit.Sink.SentSnapshot();
        Assert.Equal<long>([-1, 0, -1, 1, -1, 2], sent.Select(static p => p.TransportSequence).ToArray());
        Assert.Equal([Wire.LocalSsrc, VideoSsrc, Wire.LocalSsrc, VideoSsrc, Wire.LocalSsrc, VideoSsrc], sent.Select(static p => p.Ssrc).ToArray());
        Assert.Equal<ushort>(transportCc ? [0, 1, 2] : [], kit.SentTransportSequences());
        Assert.Empty(kit.Sink.NotSent);

        // A renegotiation that adds the feedback to the audio takes effect at the next packet.
        kit.Transport.Apply(Negotiated(mechanism));
        await SendBothAsync(3);

        Assert.Equal<long>([3, 4], kit.Sink.SentSnapshot().Skip(6).Select(static p => p.TransportSequence).ToArray());
    }

    [Fact]
    public async Task APacketOfAnyPriorityThatIsNotAResendIsNumbered_RtxAndPaddingToo()
    {
        await using FeedbackKit kit = FeedbackKit.Create();
        int expectedDatagrams = 0;
        foreach (RtpPacketPriority priority in new[] { RtpPacketPriority.Retransmission, RtpPacketPriority.Padding, RtpPacketPriority.Video })
        {
            var item = new PacerItem
            {
                Buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(64),
                Length = 12 + 4,
                Ssrc = Wire.LocalSsrc,
                Priority = priority,
                Retransmission = priority == RtpPacketPriority.Retransmission
            };
            item.Buffer[0] = 0x80;
            item.Buffer[1] = 111;
            kit.Transport.Enqueue(item);
            expectedDatagrams++;
            int expected = expectedDatagrams;
            await WaitUntilAsync(() => kit.Sink.SentSnapshot().Length >= expected);
        }

        SentPacket[] sent = kit.Sink.SentSnapshot();
        Assert.Equal(3, sent.Length);
        Assert.Equal([SentPacketClass.Retransmission, SentPacketClass.Padding, SentPacketClass.Video], sent.Select(static p => p.Class).ToArray());
        Assert.Equal<long>([0, 1, 2], sent.Select(static p => p.TransportSequence).ToArray());
    }

    [Fact]
    public async Task AbsoluteSendTime_IsStampedInSixPointEighteenFixedPointWhenNegotiated()
    {
        await using FeedbackKit kit = FeedbackKit.Create([RtpRtcpFeedback.TransportCc], FeedbackKit.Extensions(absoluteSendTime: true));
        // 12:00:00.5 UTC on 2026-12-19: the seconds of the NTP era 0 are the Unix seconds plus 2208988800; the extension keeps the
        // seconds modulo 64 in the top 6 bits and the fraction in 18 bits: (seconds % 64) * 2^18 + 0.5 * 2^18.
        kit.Time.Advance(TimeSpan.FromMilliseconds(500));
        await kit.SendAsync(0);

        byte[] datagram = kit.Path.Sent[0];
        Assert.True(RtpWire.TryParse(datagram, out RtpWireView view));
        RtpReceivedExtensions extensions = RtpHeaderExtensionReader.Read(kit.Transport.ExtensionMap, datagram, view);
        long unixSeconds = new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
        long ntpSeconds = unixSeconds + 2_208_988_800L;
        uint expected = (uint)(((ntpSeconds % 64) << 18) | (1 << 17));

        Assert.True(extensions.HasAbsoluteSendTime);
        Assert.Equal(expected, extensions.AbsoluteSendTime);
    }

    [Fact]
    public async Task NoExtensionIsWrittenForADirectionThatCannotSend()
    {
        await using FeedbackKit kit = FeedbackKit.Create([RtpRtcpFeedback.TransportCc], FeedbackKit.Extensions(direction: RtpHeaderExtensionDirection.ReceiveOnly));

        await kit.SendAsync(0);

        Assert.Empty(kit.SentTransportSequences());
        Assert.Single(kit.Sink.SentSnapshot());
    }

    [Fact]
    public async Task OnlyTheSecondVersionNegotiated_WritesAFeedbackRequestAboutEveryHundredMilliseconds()
    {
        // transport-wide-cc-02: feedback goes only on request, so a sender that wants it writes the four-byte form: the T bit and the
        // count of packets sent since the previous request (design section 3.9).
        await using FeedbackKit kit = FeedbackKit.Create([RtpRtcpFeedback.TransportCc], FeedbackKit.Extensions(v1: false, v2: true));
        var requests = new List<(ushort Sequence, ushort Count, bool Timing)>();

        for (int i = 0; i < 25; i++)
        {
            await kit.SendAsync((uint)i * 960);
            kit.Time.Advance(TimeSpan.FromMilliseconds(20));
        }

        foreach (byte[] datagram in kit.Path.Sent.Where(static d => !Wire.IsRtcp(d)))
        {
            Assert.True(RtpWire.TryParse(datagram, out RtpWireView view));
            RtpReceivedExtensions e = RtpHeaderExtensionReader.Read(kit.Transport.ExtensionMap, datagram, view);
            Assert.True(e.HasTransportSequence);
            if (e.FeedbackRequestCount > 0)
            {
                requests.Add((e.TransportSequence, e.FeedbackRequestCount, e.FeedbackRequestWithTiming));
            }
        }

        // The first packet requests at once for itself; then every fifth packet (100 ms at 20 ms spacing) asks for the five since.
        Assert.Equal(new (ushort, ushort, bool)[] { (0, 1, true), (5, 5, true), (10, 5, true), (15, 5, true), (20, 5, true) }, requests.ToArray());
    }

    [Fact]
    public async Task WhenBothVersionsAreNegotiated_ThePlainFirstVersionIsWrittenAndNoRequest()
    {
        await using FeedbackKit kit = FeedbackKit.Create([RtpRtcpFeedback.TransportCc], FeedbackKit.Extensions(v1: true, v2: true));

        await kit.SendAsync(0);

        byte[] datagram = kit.Path.Sent[0];
        Assert.True(RtpWire.TryParse(datagram, out RtpWireView view));
        // One element, id 3, two bytes: draft-01. Element id 6 (-02) is absent.
        Assert.Equal(0xBEDE, view.ExtensionProfile);
        RtpReceivedExtensions extensions = RtpHeaderExtensionReader.Read(kit.Transport.ExtensionMap, datagram, view);
        Assert.True(extensions.HasTransportSequence);
        Assert.Equal(0, extensions.FeedbackRequestCount);
    }

    internal static async Task WaitUntilAsync(Func<bool> condition, int timeoutMilliseconds = 10000)
    {
        long start = Environment.TickCount64;
        while (!condition())
        {
            if (Environment.TickCount64 - start > timeoutMilliseconds)
            {
                throw new TimeoutException("The condition did not become true.");
            }

            await Task.Delay(5);
        }
    }
}

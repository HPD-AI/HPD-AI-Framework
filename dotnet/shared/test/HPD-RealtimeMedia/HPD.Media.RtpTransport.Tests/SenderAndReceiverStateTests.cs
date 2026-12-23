#nullable enable

using HPD.Media.Rtcp;

namespace HPD.Media.RtpTransport.Tests;

/// <summary>
/// What the audio pipeline and the peer connection read from a sender and a receiver: the lost count that survives the receiver, the
/// clock a sender takes after it is created, whether it sends the audio level, and the codec it is negotiated with.
/// </summary>
public sealed class SenderAndReceiverStateTests
{
    [Fact]
    public async Task PacketsLost_CountsTheGapsOfTheRemoteSource()
    {
        await using TransportKit kit = TransportKit.Create();
        for (ushort sequence = 100; sequence < 110; sequence++)
        {
            if (sequence is not (104 or 105))
            {
                kit.Process(Wire.Rtp(Wire.PeerSsrc, sequence, sequence * 960u));
            }
        }

        Assert.Equal(2, kit.Receiver.Statistics.PacketsLost);
        Assert.Equal(8, kit.Receiver.Statistics.PacketsReceived);
    }

    [Fact]
    public async Task PacketsLost_IsKeptAfterTheReceiverIsRemoved()
    {
        await using TransportKit kit = TransportKit.Create();
        for (ushort sequence = 100; sequence < 110; sequence++)
        {
            if (sequence != 104)
            {
                kit.Process(Wire.Rtp(Wire.PeerSsrc, sequence, sequence * 960u));
            }
        }

        Assert.Equal(1, kit.Receiver.Statistics.PacketsLost);
        Assert.True(kit.Transport.RemoveReceiver(kit.Receiver));

        // The sources are forgotten with the receiver; what it counted stays on it.
        Assert.Equal(1, kit.Receiver.Statistics.PacketsLost);
    }

    [Fact]
    public async Task PacketsLost_IsKeptAfterTheTransportIsDisposed()
    {
        TransportKit kit = TransportKit.Create();
        for (ushort sequence = 100; sequence < 110; sequence++)
        {
            if (sequence is 103 or 106)
            {
                continue;
            }

            kit.Process(Wire.Rtp(Wire.PeerSsrc, sequence, sequence * 960u));
        }

        RtpReceiver receiver = kit.Receiver;
        Assert.Equal(2, receiver.Statistics.PacketsLost);
        await kit.DisposeAsync();

        Assert.Equal(2, receiver.Statistics.PacketsLost);
    }

    [Fact]
    public async Task PacketsLost_OfASourceThatLeftWithABye_StaysCounted()
    {
        await using TransportKit kit = TransportKit.Create();
        for (ushort sequence = 100; sequence < 110; sequence++)
        {
            if (sequence != 104)
            {
                kit.Process(Wire.Rtp(Wire.PeerSsrc, sequence, sequence * 960u));
            }
        }

        kit.Process(Wire.Join(Wire.ReceiverReport(Wire.PeerSsrc), Wire.Bye(Wire.PeerSsrc)));
        kit.Time.Advance(TimeSpan.FromSeconds(10));
        await Task.Delay(50);

        Assert.Equal(1, kit.Receiver.Statistics.PacketsLost);
    }

    [Fact]
    public async Task SetClock_ReplacesTheSenderClock_AndNullGoesBackToTheLastPacket()
    {
        await using TransportKit kit = TransportKit.Create();
        kit.Sender.SetClock(new FixedClock(777_000));
        await kit.SendAsync(0);
        await kit.Path.WaitForSentAsync(1);                                        // a sender reports once a packet left
        kit.Time.Advance(TimeSpan.FromSeconds(2.2));
        await SendPathTests.WaitUntilAsync(() => kit.Path.Sent.Count(Wire.IsRtcp) >= 1);
        Assert.Equal(777_000u, SenderReport(kit.Path.Sent.First(Wire.IsRtcp)).RtpTimestamp);

        kit.Sender.SetClock(null);
        await kit.SendAsync(960);
        await SendPathTests.WaitUntilAsync(() => kit.Sender.Statistics.PacketCount == 2);   // extrapolation starts when it left
        kit.Time.Advance(TimeSpan.FromSeconds(5));
        await SendPathTests.WaitUntilAsync(() => kit.Path.Sent.Count(Wire.IsRtcp) >= 2);
        uint extrapolated = SenderReport(kit.Path.Sent.Where(Wire.IsRtcp).Last()).RtpTimestamp;
        Assert.NotEqual(777_000u, extrapolated);
        Assert.True(extrapolated >= 960u);
    }

    [Fact]
    public async Task TheSenderClock_IsAskedOutsideTheSendersLock_SoItMaySendThroughTheSender()
    {
        // The audio pipeline's clock takes the pipeline's lock, and the pipeline sends through the sender while holding it: the
        // transport must not hold the sender's lock while it asks, or the two wait for each other. This clock sends through the sender
        // from another thread while the transport is inside the question, and only completes when that send is not blocked.
        await using TransportKit kit = TransportKit.Create();
        var clock = new SendingClock(kit.Sender);
        kit.Sender.SetClock(clock);
        await kit.SendAsync(0);
        await kit.Path.WaitForSentAsync(1);                                        // a sender reports once a packet left

        kit.Time.Advance(TimeSpan.FromSeconds(2.2));
        await SendPathTests.WaitUntilAsync(() => clock.Asked);

        Assert.True(clock.SendCompleted, "The clock's send through the sender did not complete while the transport asked it for a timestamp.");
    }

    [Fact]
    public async Task TheSenderObserver_HearsAStopBeforeItTakesEffect_OutsideTheLock_AndOnlyWhenSendingStops()
    {
        await using TransportKit kit = TransportKit.Create();
        var observer = new StoppingObserver(kit);
        kit.Sender.SetObserver(observer);

        // Staying active, or already stopped, says nothing; a send direction removed while sending says it once.
        kit.Transport.Apply(TransportKit.Parameters(kit.Sender, kit.Receiver));
        Assert.Equal(0, observer.Calls);
        kit.Transport.Apply(Stopped(kit));
        Assert.Equal(1, observer.Calls);
        Assert.True(observer.SentWhileStopping, "The sender did not accept a packet while the observer was told it stops.");
        Assert.True(observer.ThrewNothing);
        kit.Transport.Apply(Stopped(kit));
        Assert.Equal(1, observer.Calls);
        await SendPathTests.WaitUntilAsync(() => kit.Path.Sent.Count >= 1);
    }

    private static RtpTransportParameters Stopped(TransportKit kit) => new()
    {
        HeaderExtensions = Codecs.Standard(),
        Senders = [new RtpSenderParameters { Sender = kit.Sender, CanSend = false, Codec = Codecs.Opus(true), Mid = "0" }],
        Receivers = [new RtpReceiverParameters { Receiver = kit.Receiver, Codecs = [Codecs.Opus(true)], Mid = "0", RemoteSources = [new RtpRemoteSource(Wire.PeerSsrc)] }]
    };

    private sealed class StoppingObserver(TransportKit kit) : IRtpSenderObserver
    {
        public int Calls { get; private set; }

        public bool SentWhileStopping { get; private set; }

        public bool ThrewNothing { get; private set; }

        public void SendingStopping()
        {
            Calls++;
            long before = kit.Sender.Statistics.PacketsSuppressed;
            kit.SendAsync(1920).GetAwaiter().GetResult();
            SentWhileStopping = kit.Sender.Statistics.PacketsSuppressed == before;     // queued, not dropped; the wait below sees it leave
            ThrewNothing = true;
        }
    }

    [Fact]
    public async Task SendsAudioLevel_IsTrueOnlyWhenTheAudioLevelExtensionIsNegotiatedForSending()
    {
        await using TransportKit with = TransportKit.Create();
        await using TransportKit without = TransportKit.Create(extensions: false);
        await using TransportKit unnegotiated = TransportKit.Create(negotiate: false);

        Assert.True(with.Sender.SendsAudioLevel);
        Assert.False(without.Sender.SendsAudioLevel);
        Assert.False(unnegotiated.Sender.SendsAudioLevel);
    }

    [Fact]
    public async Task NegotiatedCodec_IsTheCodecTheSenderIsAppliedWith_AndNullBeforeThat()
    {
        await using TransportKit unnegotiated = TransportKit.Create(negotiate: false);
        Assert.Null(unnegotiated.Sender.NegotiatedCodec);

        await using TransportKit kit = TransportKit.Create();
        RtpCodecParameters codec = Assert.IsType<RtpCodecParameters>(kit.Sender.NegotiatedCodec);
        Assert.Equal(111, codec.PayloadType);
        Assert.Equal("audio/opus", codec.MimeType);
    }

    private static RtcpSenderReport SenderReport(byte[] compound)
    {
        int first = (((compound[2] << 8) | compound[3]) + 1) * 4;
        Assert.Equal(RtcpPacketStatus.Success, RtcpPacketReader.TryParseSenderReport(compound.AsSpan(0, first), out RtcpSenderReport report));
        return report;
    }

    private sealed class FixedClock(uint timestamp) : IRtpSenderClock
    {
        public bool TryGetRtpTimestamp(DateTimeOffset at, out uint rtpTimestamp)
        {
            rtpTimestamp = timestamp;
            return true;
        }
    }

    private sealed class SendingClock(RtpSender sender) : IRtpSenderClock
    {
        private volatile bool asked;
        private volatile bool sendCompleted;

        public bool Asked => asked;

        public bool SendCompleted => sendCompleted;

        public bool TryGetRtpTimestamp(DateTimeOffset at, out uint rtpTimestamp)
        {
            if (!asked)
            {
                Task send = Task.Run(async () => await sender.SendAsync(new RtpOutgoingPayload { Payload = new byte[10], Timestamp = 1920 }));
                sendCompleted = send.Wait(TimeSpan.FromSeconds(3));
                asked = true;
            }

            rtpTimestamp = 4242;
            return true;
        }
    }
}

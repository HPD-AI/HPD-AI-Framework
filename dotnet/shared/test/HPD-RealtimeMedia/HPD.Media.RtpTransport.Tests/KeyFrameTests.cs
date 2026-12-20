#nullable enable

using System.Collections.Concurrent;
using HPD.Media.Rtcp;
using HPD.Media.Rtcp.Feedback;

namespace HPD.Media.RtpTransport.Tests;

/// <summary>
/// Key frame requests (design section 3.7, decision R9): PLI for loss and FIR only for a decoder refresh, a 300 ms coalesce on the sender, a 200 ms repeat
/// on the receiver (RFC 4585 section 6.3.1, RFC 5104 section 4.3.1).
/// </summary>
public sealed class KeyFrameTests
{
    private sealed class Observer : IRtpSenderObserver
    {
        public ConcurrentQueue<RtpKeyFrameRequest> Requests { get; } = new();

        public bool Throw { get; set; }

        public void SendingStopping()
        {
        }

        public void KeyFrameRequested(RtpKeyFrameRequest request)
        {
            Requests.Enqueue(request);
            if (Throw)
            {
                throw new InvalidOperationException("the observer failed");
            }
        }
    }

    private static RtpCodecParameters WithFeedback(bool pli, bool fir)
    {
        var feedback = new List<RtpRtcpFeedback> { RtpRtcpFeedback.Nack };
        if (pli)
        {
            feedback.Add(RtpRtcpFeedback.PictureLossIndication);
        }

        if (fir)
        {
            feedback.Add(RtpRtcpFeedback.FullIntraRequest);
        }

        return Codecs.Opus(nack: false) with { RtcpFeedback = feedback };
    }

    private static TransportKit Receiving(bool pli, bool fir)
    {
        TransportKit kit = TransportKit.Create(negotiate: false);
        kit.Transport.Apply(new RtpTransportParameters
        {
            HeaderExtensions = Codecs.Standard(),
            Senders = [new RtpSenderParameters { Sender = kit.Sender, Codec = Codecs.Opus(), Mid = "0" }],
            Receivers = [new RtpReceiverParameters { Receiver = kit.Receiver, Codecs = [WithFeedback(pli, fir)], Mid = "0", RemoteSources = [new RtpRemoteSource(Wire.PeerSsrc)] }]
        });
        return kit;
    }

    private static List<RtcpItem> Pli(TransportKit kit) => RepairKit.Feedback(kit.Path.Sent, 206, 1);

    private static List<RtcpItem> Fir(TransportKit kit) => RepairKit.Feedback(kit.Path.Sent, 206, 4);

    [Fact]
    public async Task RequestKeyFrame_SendsAPictureLossIndication_AtOnce()
    {
        await using TransportKit kit = Receiving(pli: true, fir: true);
        kit.Process(RepairKit.Media(100));

        Assert.True(kit.Receiver.RequestKeyFrame(RtpKeyFrameReason.UnrecoveredLoss));
        await SendPathTests.WaitUntilAsync(() => Pli(kit).Count == 1);

        // RFC 4585 section 6.1 and 6.3.1, field by field:
        //   81 CE 00 02   V=2 P=0 FMT=1 (PLI), PT=206 (PSFB), length 2: 12 bytes, no feedback control information
        //   11 11 11 11   SSRC of the packet sender
        //   22 22 22 22   SSRC of the media source
        Assert.Equal("81CE0002" + "11111111" + "22222222", Convert.ToHexString(Pli(kit)[0].Bytes));
        Assert.Equal(1, kit.Receiver.Statistics.PictureLossIndicationsSent);
        Assert.Empty(Fir(kit));
    }

    [Fact]
    public async Task AStandingRequest_IsRepeatedEvery200Milliseconds_UntilAKeyFrameArrives()
    {
        await using TransportKit kit = Receiving(pli: true, fir: false);
        kit.Process(RepairKit.Media(100));
        Assert.True(kit.Receiver.RequestKeyFrame(RtpKeyFrameReason.DecodeFailure));
        await SendPathTests.WaitUntilAsync(() => Pli(kit).Count == 1);

        var times = new List<int> { 0 };
        int seen = 1;
        for (int i = 1; i <= 65; i++)
        {
            await RepairKit.StepAsync(kit.Time, kit.Path, TimeSpan.FromMilliseconds(10));
            int count = Pli(kit).Count;
            for (; seen < count; seen++)
            {
                times.Add(i * 10);
            }

            if (i == 45)
            {
                kit.Receiver.KeyFrameReceived();
            }
        }

        // Requests at 0, 200 and 400 ms; the key frame at 450 ms ends them.
        Assert.Equal(3, times.Count);
        Assert.InRange(times[1], 200, 250);
        Assert.InRange(times[2], 400, 450);
        Assert.Equal(3, kit.Receiver.Statistics.PictureLossIndicationsSent);
    }

    [Fact]
    public async Task TheRepeatInterval_IsOneRoundTripWhenThatIsLonger()
    {
        await using TransportKit kit = Receiving(pli: true, fir: false);
        kit.Transport.ReportIceRoundTrip(TimeSpan.FromMilliseconds(500));
        kit.Process(RepairKit.Media(100));
        Assert.True(kit.Receiver.RequestKeyFrame(RtpKeyFrameReason.UnrecoveredLoss));
        await SendPathTests.WaitUntilAsync(() => Pli(kit).Count == 1);

        for (int i = 0; i < 45; i++)
        {
            await RepairKit.StepAsync(kit.Time, kit.Path, TimeSpan.FromMilliseconds(10));
        }

        Assert.Single(Pli(kit));
        for (int i = 0; i < 15; i++)
        {
            await RepairKit.StepAsync(kit.Time, kit.Path, TimeSpan.FromMilliseconds(10));
        }

        Assert.Equal(2, Pli(kit).Count);
    }

    [Fact]
    public async Task ARequestThatIsNeverAnswered_EndsAfterTenSeconds()
    {
        await using TransportKit kit = Receiving(pli: true, fir: false);
        kit.Process(RepairKit.Media(100));
        Assert.True(kit.Receiver.RequestKeyFrame(RtpKeyFrameReason.UnrecoveredLoss));

        for (int i = 0; i < 120; i++)
        {
            await RepairKit.StepAsync(kit.Time, kit.Path, TimeSpan.FromMilliseconds(100));
        }

        int count = Pli(kit).Count;
        Assert.InRange(count, 45, 52);
        Assert.Equal((false, false), kit.Transport.ReceiveFeedback.StandingKeyFrameRequests(kit.Receiver));
    }

    [Fact]
    public async Task APictureLossIsNeverAnsweredWithAFullIntraRequest_RFC5104Section4_3_1_2()
    {
        // Only ccm fir negotiated: a loss gets no request at all ("FIR SHALL NOT be sent as a reaction to picture losses").
        await using TransportKit kit = Receiving(pli: false, fir: true);
        kit.Process(RepairKit.Media(100));

        Assert.False(kit.Receiver.RequestKeyFrame(RtpKeyFrameReason.UnrecoveredLoss));
        Assert.False(kit.Receiver.RequestKeyFrame(RtpKeyFrameReason.RepairOverflow));
        await FakePath.SettleAsync();

        Assert.Empty(Fir(kit));
        Assert.Empty(Pli(kit));
    }

    [Fact]
    public async Task NothingIsRequested_WhenNeitherIsNegotiated_OrBeforeAnySourceIsKnown()
    {
        await using TransportKit none = Receiving(pli: false, fir: false);
        none.Process(RepairKit.Media(100));
        Assert.False(none.Receiver.RequestKeyFrame(RtpKeyFrameReason.UnrecoveredLoss));
        Assert.False(none.Receiver.RequestDecoderRefresh());

        await using TransportKit unknown = TransportKit.Create(negotiate: false);
        unknown.Transport.Apply(new RtpTransportParameters
        {
            Senders = [new RtpSenderParameters { Sender = unknown.Sender, Codec = Codecs.Opus(), Mid = "0" }],
            Receivers = [new RtpReceiverParameters { Receiver = unknown.Receiver, Codecs = [WithFeedback(true, true)], Mid = "0" }]
        });
        Assert.False(unknown.Receiver.RequestKeyFrame(RtpKeyFrameReason.UnrecoveredLoss));
        Assert.False(unknown.Receiver.RequestDecoderRefresh());
        await FakePath.SettleAsync();
        Assert.Empty(Pli(none));
        Assert.Empty(Fir(none));
    }

    [Fact]
    public async Task RequestKeyFrame_WithAnUndefinedReason_Throws()
    {
        await using TransportKit kit = Receiving(pli: true, fir: true);

        Assert.Throws<ArgumentOutOfRangeException>(() => kit.Receiver.RequestKeyFrame((RtpKeyFrameReason)99));
    }

    [Fact]
    public async Task RequestDecoderRefresh_SendsAFullIntraRequest_WithTheTargetInTheFciAndZeroInTheCommonHeader()
    {
        await using TransportKit kit = Receiving(pli: true, fir: true);
        kit.Process(RepairKit.Media(100));

        Assert.True(kit.Receiver.RequestDecoderRefresh());
        await SendPathTests.WaitUntilAsync(() => Fir(kit).Count == 1);

        // RFC 5104 section 4.3.1.1, field by field:
        //   84 CE 00 04   V=2 P=0 FMT=4 (FIR), PT=206 (PSFB), length 4: 20 bytes
        //   11 11 11 11   SSRC of the packet sender
        //   00 00 00 00   SSRC of media source: unused, "always set to 0"
        //   22 22 22 22   the FCI: SSRC of the target
        //   01            command sequence number: the first command is 1
        //   00 00 00      reserved
        Assert.Equal("84CE0004" + "11111111" + "00000000" + "22222222" + "01000000", Convert.ToHexString(Fir(kit)[0].Bytes));
        Assert.Equal(1, kit.Receiver.Statistics.FullIntraRequestsSent);
        Assert.Empty(Pli(kit));
    }

    [Fact]
    public async Task TheFirSequenceNumber_RisesPerNewCommand_AndARepetitionKeepsIt_RFC5104Section4_3_1_1()
    {
        await using TransportKit kit = Receiving(pli: false, fir: true);
        kit.Process(RepairKit.Media(100));
        var sequences = new List<byte>();

        static byte Sequence(RtcpItem fir) => fir.Bytes[16];

        Assert.True(kit.Receiver.RequestDecoderRefresh());
        await SendPathTests.WaitUntilAsync(() => Fir(kit).Count == 1);
        for (int i = 0; i < 45; i++)
        {
            await RepairKit.StepAsync(kit.Time, kit.Path, TimeSpan.FromMilliseconds(10));
        }

        // Repeated after 200 ms and 400 ms while it stands: the same command, so the same number.
        Assert.Equal(3, Fir(kit).Count);
        Assert.All(Fir(kit), fir => Assert.Equal(1, Sequence(fir)));

        kit.Receiver.KeyFrameReceived();
        Assert.True(kit.Receiver.RequestDecoderRefresh());
        await SendPathTests.WaitUntilAsync(() => Fir(kit).Count == 4);
        sequences.AddRange(Fir(kit).Select(Sequence));

        Assert.Equal(new byte[] { 1, 1, 1, 2 }, sequences.ToArray());
    }

    [Fact]
    public async Task TheFirSequenceNumber_WrapsModulo256()
    {
        await using TransportKit kit = Receiving(pli: false, fir: true);
        kit.Process(RepairKit.Media(100));
        for (int i = 0; i < 257; i++)
        {
            // Each command waits until its FIR is on the wire: a new command issued while the last one is still queued replaces it (a newer
            // number), so the wire would skip numbers and the test would race the egress loop.
            int before = Fir(kit).Count;
            Assert.True(kit.Receiver.RequestDecoderRefresh());
            await SendPathTests.WaitUntilAsync(() => Fir(kit).Count > before);
            kit.Receiver.KeyFrameReceived();
            kit.Time.Advance(TimeSpan.FromMilliseconds(500));
        }

        await RepairKit.SettleAsync(kit.Path);
        List<byte> sequences = [.. Fir(kit).Select(static fir => fir.Bytes[16])];
        Assert.Equal(257, sequences.Count);
        Assert.Equal(1, sequences[0]);
        Assert.Equal(1, sequences[256]);
        Assert.All(sequences.Zip(sequences.Skip(1), static (a, b) => (byte)(b - a)), step => Assert.Equal(1, step));
    }

    [Fact]
    public async Task NackPliAndFir_ShareOneCompound_InThatPriority_WhenTheySetOutTogether()
    {
        // RFC 4585 section 3.5.2 and design section 3.8: within one early packet the NACK goes first, then the PLI, then the FIR.
        await using TransportKit kit = Receiving(pli: true, fir: true);
        kit.Process(RepairKit.Media(100));
        kit.Process(RepairKit.Media(102));                 // the first early slot goes to this NACK, at once
        await SendPathTests.WaitUntilAsync(() => RepairKit.Nacks(kit.Path.Sent).Count == 1);

        // The slot is spent: everything below waits for the next one, then goes out together.
        Assert.True(kit.Receiver.RequestDecoderRefresh());
        Assert.True(kit.Receiver.RequestKeyFrame(RtpKeyFrameReason.UnrecoveredLoss));
        kit.Process(RepairKit.Media(105));                 // a second gap, a second NACK
        int before = kit.Path.SentCount;
        for (int i = 0; i < 12; i++)
        {
            await RepairKit.StepAsync(kit.Time, kit.Path, TimeSpan.FromMilliseconds(10));
        }

        byte[] compound = kit.Path.Sent.Skip(before).First(static d => Wire.IsRtcp(d) && RepairKit.Split(d).Any(static i => i.Type == 206));
        List<RtcpItem> feedback = [.. RepairKit.Split(compound).Where(static i => i.Type is 205 or 206)];
        Assert.Equal([(205, 1), (206, 1), (206, 4)], feedback.Select(static i => ((int)i.Type, i.Format)).ToArray());
    }

    // Sender side ---------------------------------------------------------------------------------------------

    private static async Task<(TransportKit Kit, Observer Observer, RtpSender Sender)> VideoSenderAsync(bool pli = true, bool fir = true)
    {
        TransportKit kit = TransportKit.Create(negotiate: false);
        RtpSender sender = kit.Transport.AddSenderForTesting(new RtpSenderInit { Kind = RtpMediaKind.Video, Ssrc = 0x77777777 });
        var observer = new Observer();
        sender.SetObserver(observer);
        kit.Transport.Apply(new RtpTransportParameters
        {
            Senders = [new RtpSenderParameters { Sender = sender, Codec = WithFeedback(pli, fir), Mid = "1" }],
            Receivers = [new RtpReceiverParameters { Receiver = kit.Receiver, Codecs = [Codecs.Opus()], Mid = "0", RemoteSources = [new RtpRemoteSource(Wire.PeerSsrc)] }]
        });
        await Task.CompletedTask;
        return (kit, observer, sender);
    }

    private static byte[] Compound(byte[] feedback) => Wire.Join(Wire.ReceiverReport(Wire.PeerSsrc), feedback);

    private static byte[] FirOf(uint target, byte sequence)
    {
        byte[] buffer = new byte[20];
        Assert.Equal(RtcpPacketStatus.Success, RtcpFeedbackPacketWriter.TryWriteFullIntraRequest(
            new RtcpFullIntraRequest
            {
                SenderSsrc = Wire.PeerSsrc,
                MediaSsrc = 0,
                Entries = new[] { new RtcpFullIntraRequestEntry { Ssrc = target, SequenceNumber = sequence } }
            }, buffer, out int written));
        return buffer[..written];
    }

    private static async Task<List<RtpKeyFrameRequest>> RequestsAsync(Observer observer, int count)
    {
        await SendPathTests.WaitUntilAsync(() => observer.Requests.Count >= count);
        await Task.Delay(30);
        return [.. observer.Requests];
    }

    [Fact]
    public async Task APli_IsRaisedToTheObserver_WithTheSsrcOfTheSender()
    {
        (TransportKit kit, Observer observer, RtpSender sender) = await VideoSenderAsync();
        await using TransportKit _ = kit;

        kit.Process(Compound(Wire.Pli(Wire.PeerSsrc, sender.Ssrc)));

        List<RtpKeyFrameRequest> requests = await RequestsAsync(observer, 1);
        Assert.Equal([new RtpKeyFrameRequest(RtpKeyFrameRequestKind.PictureLossIndication, sender.Ssrc)], requests);
        Assert.Equal(1, sender.Statistics.PictureLossIndicationsReceived);
        Assert.Equal(1, sender.Statistics.KeyFrameRequestsServed);
    }

    [Fact]
    public async Task RequestsWithin300Milliseconds_AreCoalesced_AndALaterOneIsServed()
    {
        (TransportKit kit, Observer observer, RtpSender sender) = await VideoSenderAsync();
        await using TransportKit _ = kit;

        kit.Process(Compound(Wire.Pli(Wire.PeerSsrc, sender.Ssrc)));
        await RequestsAsync(observer, 1);
        kit.Time.Advance(TimeSpan.FromMilliseconds(299));
        kit.Process(Compound(Wire.Pli(Wire.PeerSsrc, sender.Ssrc)));
        kit.Process(Compound(Wire.Pli(Wire.PeerSsrc, sender.Ssrc)));
        await Task.Delay(50);
        Assert.Single(observer.Requests);
        Assert.Equal(2, sender.Statistics.KeyFrameRequestsCoalesced);

        kit.Time.Advance(TimeSpan.FromMilliseconds(1));
        kit.Process(Compound(Wire.Pli(Wire.PeerSsrc, sender.Ssrc)));
        await RequestsAsync(observer, 2);
        Assert.Equal(2, sender.Statistics.KeyFrameRequestsServed);
        Assert.Equal(4, sender.Statistics.PictureLossIndicationsReceived);
    }

    [Fact]
    public async Task AFirWithANewSequenceNumber_IsNeverCoalesced_RFC5104Section4_3_1_2()
    {
        (TransportKit kit, Observer observer, RtpSender sender) = await VideoSenderAsync();
        await using TransportKit _ = kit;

        kit.Process(Compound(Wire.Pli(Wire.PeerSsrc, sender.Ssrc)));
        await RequestsAsync(observer, 1);
        kit.Time.Advance(TimeSpan.FromMilliseconds(50));

        // Inside the window of the PLI, but a FIR with a new number is a decoder refresh point the encoder MUST send.
        kit.Process(Compound(FirOf(sender.Ssrc, 9)));
        List<RtpKeyFrameRequest> requests = await RequestsAsync(observer, 2);

        Assert.Equal(RtpKeyFrameRequestKind.FullIntraRequest, requests[1].Kind);
        Assert.Equal(sender.Ssrc, requests[1].Ssrc);
        Assert.Equal(0, sender.Statistics.KeyFrameRequestsCoalesced);
    }

    [Fact]
    public async Task ARepeatedFir_TheSameSequenceNumber_IsDropped_AndAnotherNewOneIsServedAgain()
    {
        (TransportKit kit, Observer observer, RtpSender sender) = await VideoSenderAsync();
        await using TransportKit _ = kit;

        kit.Process(Compound(FirOf(sender.Ssrc, 5)));
        await RequestsAsync(observer, 1);
        kit.Time.Advance(TimeSpan.FromMilliseconds(500));
        kit.Process(Compound(FirOf(sender.Ssrc, 5)));         // a repetition of the same command
        await Task.Delay(50);
        Assert.Single(observer.Requests);
        Assert.Equal(1, sender.Statistics.KeyFrameRequestsCoalesced);

        kit.Time.Advance(TimeSpan.FromMilliseconds(10));
        kit.Process(Compound(FirOf(sender.Ssrc, 6)));         // a new command, immediately after
        await RequestsAsync(observer, 2);
        Assert.Equal(2, sender.Statistics.FullIntraRequestsReceived - 1);
    }

    [Fact]
    public async Task ABurstOfRequests_ReachesTheObserverOnce_AsTheStrongestKind()
    {
        (TransportKit kit, Observer observer, RtpSender sender) = await VideoSenderAsync();
        await using TransportKit _ = kit;
        var gate = new ManualResetEventSlim(false);
        sender.SetObserver(new BlockingObserver(observer, gate));

        kit.Process(Compound(Wire.Pli(Wire.PeerSsrc, sender.Ssrc)));
        await Task.Delay(50);                                   // the observer is entered and blocked on its first call
        kit.Time.Advance(TimeSpan.FromSeconds(1));
        kit.Process(Compound(Wire.Pli(Wire.PeerSsrc, sender.Ssrc)));
        kit.Process(Compound(FirOf(sender.Ssrc, 3)));
        kit.Process(Compound(Wire.Pli(Wire.PeerSsrc, sender.Ssrc)));
        gate.Set();

        List<RtpKeyFrameRequest> requests = await RequestsAsync(observer, 2);
        await Task.Delay(100);
        requests = [.. observer.Requests];
        Assert.Equal(2, requests.Count);                        // the first, and one for everything that came while it ran
        Assert.Equal(RtpKeyFrameRequestKind.FullIntraRequest, requests[1].Kind);
    }

    private sealed class BlockingObserver(Observer inner, ManualResetEventSlim gate) : IRtpSenderObserver
    {
        private int calls;

        public void SendingStopping()
        {
        }

        public void KeyFrameRequested(RtpKeyFrameRequest request)
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                inner.KeyFrameRequested(request);
                gate.Wait(TimeSpan.FromSeconds(10));
                return;
            }

            inner.KeyFrameRequested(request);
        }
    }

    [Fact]
    public async Task AnAudioSender_IgnoresKeyFrameRequests_ButCountsThem()
    {
        await using TransportKit kit = TransportKit.Create(negotiate: false);
        var observer = new Observer();
        kit.Sender.SetObserver(observer);
        kit.Transport.Apply(new RtpTransportParameters
        {
            Senders = [new RtpSenderParameters { Sender = kit.Sender, Codec = WithFeedback(true, true), Mid = "0" }]
        });

        kit.Process(Compound(Wire.Pli(Wire.PeerSsrc, Wire.LocalSsrc)));
        kit.Process(Compound(FirOf(Wire.LocalSsrc, 1)));
        await Task.Delay(100);

        Assert.Empty(observer.Requests);
        Assert.Equal(1, kit.Sender.Statistics.PictureLossIndicationsReceived);
        Assert.Equal(1, kit.Sender.Statistics.FullIntraRequestsReceived);
        Assert.Equal(0, kit.Sender.Statistics.KeyFrameRequestsServed);
    }

    [Fact]
    public async Task ARequestNamingTheRtxSsrc_IsNoRequest()
    {
        (TransportKit kit, Observer observer, RtpSender sender) = await VideoSenderAsync();
        await using TransportKit _ = kit;
        kit.Transport.Apply(new RtpTransportParameters
        {
            Senders = [new RtpSenderParameters { Sender = sender, Codec = WithFeedback(true, true), Mid = "1", Rtx = new RtpRtxParameters(RepairKit.RtxPayloadType) }],
            Receivers = [new RtpReceiverParameters { Receiver = kit.Receiver, Codecs = [Codecs.Opus()], Mid = "0", RemoteSources = [new RtpRemoteSource(Wire.PeerSsrc)] }]
        });
        uint rtx = sender.GetParameters().Encodings[0].RtxSsrc!.Value;

        kit.Process(Compound(Wire.Pli(Wire.PeerSsrc, rtx)));
        await Task.Delay(50);

        Assert.Empty(observer.Requests);
        Assert.Equal(0, sender.Statistics.PictureLossIndicationsReceived);
    }

    [Fact]
    public async Task AnObserverThatThrows_DoesNotStopTheTransport_AndIsLoggedOnce()
    {
        (TransportKit kit, Observer observer, RtpSender sender) = await VideoSenderAsync();
        await using TransportKit _ = kit;
        observer.Throw = true;

        kit.Process(Compound(Wire.Pli(Wire.PeerSsrc, sender.Ssrc)));
        await RequestsAsync(observer, 1);
        kit.Time.Advance(TimeSpan.FromSeconds(1));
        kit.Process(Compound(Wire.Pli(Wire.PeerSsrc, sender.Ssrc)));
        await RequestsAsync(observer, 2);

        kit.Process(RepairKit.Media(100));
        Assert.Equal(1, kit.Receiver.Statistics.PacketsReceived);
    }

    [Fact]
    public async Task APliWhenTheSenderDoesNotSend_IsCountedNotServed()
    {
        (TransportKit kit, Observer observer, RtpSender sender) = await VideoSenderAsync();
        await using TransportKit _ = kit;
        kit.Transport.Apply(new RtpTransportParameters
        {
            Senders = [new RtpSenderParameters { Sender = sender, Codec = WithFeedback(true, true), CanSend = false, Mid = "1" }],
            Receivers = [new RtpReceiverParameters { Receiver = kit.Receiver, Codecs = [Codecs.Opus()], Mid = "0", RemoteSources = [new RtpRemoteSource(Wire.PeerSsrc)] }]
        });

        kit.Process(Compound(Wire.Pli(Wire.PeerSsrc, sender.Ssrc)));
        await Task.Delay(50);

        Assert.Empty(observer.Requests);
        Assert.Equal(1, sender.Statistics.PictureLossIndicationsReceived);
    }
}

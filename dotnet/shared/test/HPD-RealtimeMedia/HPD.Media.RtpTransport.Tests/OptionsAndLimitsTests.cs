#nullable enable

using System.Buffers.Binary;
using HPD.Media.Rtcp;

namespace HPD.Media.RtpTransport.Tests;

/// <summary>Option validation up front, the named limits, and the remaining RTCP details.</summary>
public sealed class OptionsAndLimitsTests
{
    private static RtpTransportOptions Valid() => new() { Path = new FakePath() };

    [Fact]
    public void Defaults_MatchTheDesign()
    {
        RtpTransportOptions options = Valid();

        Assert.Equal(1200, RtpTransportOptions.DefaultMaxPacketSize);
        Assert.Equal(1200, options.MaxPacketSize);
        Assert.Equal(256, options.AudioReceiveCapacity);
        Assert.Equal(2048, options.VideoReceiveCapacity);
        Assert.Equal(64, options.EarlyMediaCapacity);
        Assert.Equal(TimeSpan.FromSeconds(1), options.UnknownSsrc.HoldTime);
        Assert.Equal(64, options.UnknownSsrc.MaxHeldPackets);
        Assert.Equal(TimeSpan.FromSeconds(5), options.Rtcp.Interval);
        Assert.Equal(TimeSpan.FromSeconds(2), options.Pacer.MaxQueueTime);
        Assert.Equal(300_000, options.Congestion.StartBitrate);
        Assert.Equal(5_000, options.Congestion.MinBitrate);
        Assert.Null(options.Congestion.MaxBitrate);
        Assert.Equal(HPD.Media.Congestion.CircuitBreakerArming.FirstMediaPacket, options.Congestion.CircuitBreaker.Arming);
        Assert.Same(TimeProvider.System, options.TimeProvider);
        Assert.True(options.ReadPath);
        Assert.Null(options.Keying);
        options.Validate();
    }

    [Theory]
    [InlineData(255)]
    [InlineData(9001)]
    public void MaxPacketSize_MustBeSane(int size) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => (Valid() with { MaxPacketSize = size }).Validate());

    [Fact]
    public void Options_AreValidatedUpFront()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => (Valid() with { AudioReceiveCapacity = 0 }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (Valid() with { VideoReceiveCapacity = 0 }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (Valid() with { EarlyMediaCapacity = -1 }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (Valid() with { UnknownSsrc = new RtpUnknownSsrcOptions { HoldTime = TimeSpan.FromMinutes(2) } }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (Valid() with { UnknownSsrc = new RtpUnknownSsrcOptions { MaxHeldPackets = 5000 } }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (Valid() with { Inactivity = new RtpInactivityOptions { Initial = TimeSpan.Zero } }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (Valid() with { Latching = new RtpLatchingOptions { LiveWindow = TimeSpan.Zero } }).Validate());
        Assert.Throws<ArgumentNullException>(() => (Valid() with { TimeProvider = null! }).Validate());
        Assert.Throws<ArgumentNullException>(() => RtpTransport.Create(null!));
        Assert.Throws<ArgumentNullException>(() => (Valid() with { Path = null! }).Validate());
    }

    [Fact]
    public void RetransmissionOptions_AreBoundedByTheRolloverLimit()
    {
        Assert.Equal(4096, RtpTransportLimits.MaxRetransmissionPackets);
        Assert.Throws<ArgumentOutOfRangeException>(() => (Valid() with { AudioRetransmission = new RtpRetransmissionOptions { MaxAge = TimeSpan.FromSeconds(1), MaxPackets = 4097 } }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (Valid() with { VideoRetransmission = new RtpRetransmissionOptions { MaxAge = TimeSpan.Zero, MaxPackets = 10 } }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (Valid() with { AudioRetransmission = new RtpRetransmissionOptions { MaxAge = TimeSpan.FromSeconds(1), MaxPackets = 0 } }).Validate());
        (Valid() with { AudioRetransmission = new RtpRetransmissionOptions { MaxAge = TimeSpan.FromSeconds(1), MaxPackets = 4096 } }).Validate();
    }

    [Fact]
    public async Task RetransmissionStore_FollowsTheOptionsOfTheSendersKind()
    {
        (RtpKeying left, RtpKeying right) = Keys.Pair();
        await using TransportKit kit = TransportKit.Create(
            left,
            configure: o => o with { AudioRetransmission = new RtpRetransmissionOptions { MaxAge = TimeSpan.FromSeconds(1), MaxPackets = 4 } });
        for (uint i = 0; i < 6; i++)
        {
            await kit.SendAsync(i * 960);
        }

        IReadOnlyList<byte[]> sent = await kit.Path.WaitForSentAsync(6);
        kit.Process(RetransmissionTests.NackFromPeer(right, Wire.Sequence(sent[0]), Wire.Sequence(sent[5])));
        await kit.Path.WaitForSentAsync(7);
        await FakePath.SettleAsync();

        Assert.Equal(7, kit.Path.SentCount);                      // only the newest of four stored packets is still there
        Assert.Equal(1, kit.Sender.GetStatistics(0).RetransmissionsSkipped);
    }

    [Fact]
    public void TheNamedLimits_HaveTheDocumentedValues()
    {
        Assert.Equal(64, RtpTransportLimits.MaxRemoteSources);
        Assert.Equal(31, RtpTransportLimits.MaxReportBlocksPerReport);
        Assert.Equal(256, RtpTransportLimits.MaxInboundContexts);
        Assert.Equal(384, RtpTransportLimits.MaxOutboundContexts);      // three encodings, each with an RTX stream, of 64 senders
        Assert.Equal(64, RtpTransportLimits.MaxSendersAndReceivers);
        Assert.Equal(TimeSpan.FromMilliseconds(250), RtpTransportLimits.ByeSendTimeout);
        Assert.Equal(TimeSpan.FromSeconds(2), RtpTransportLimits.RekeyGrace);
    }

    [Fact]
    public void TheCodecParameters_AreValidated_AndNackIsTheOnlyParameterlessNackFeedback()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new RtpCodecParameters { PayloadType = 200, MimeType = "audio/opus", ClockRate = 48000 }.Validate("c"));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RtpCodecParameters { PayloadType = 1, MimeType = "audio/opus", ClockRate = 0 }.Validate("c"));
        Assert.Throws<ArgumentException>(() => new RtpCodecParameters { PayloadType = 1, MimeType = " ", ClockRate = 8000 }.Validate("c"));
        Assert.True(RtpCodecFeedback.Of(Codecs.Opus(nack: true)).Nack);
        Assert.False(RtpCodecFeedback.Of(Codecs.Opus(nack: false)).Nack);
        Assert.False(RtpCodecFeedback.Of(Codecs.Opus() with { RtcpFeedback = [new RtpRtcpFeedback("nack", "pli")] }).Nack);
        Assert.False(Codecs.TelephoneEvent().CountsForJitter);
        Assert.False(Codecs.ComfortNoise().CountsForJitter);
        Assert.True(Codecs.Opus().CountsForJitter);
        Assert.True(Codecs.Opus().Matches(Codecs.Opus(nack: false)));
        Assert.False(Codecs.Opus().Matches(Codecs.Pcmu()));
    }

    [Fact]
    public async Task AnInactiveEncoding_SendsNoByeAndKeepsReporting()
    {
        // W3C: active=false does not remove the SSRC, so no RTCP BYE is sent; RTCP continues (RFC 9429 section 5.11).
        await using TransportKit kit = TransportKit.Create();
        await kit.SendAsync(0);
        RtpSendParameters parameters = kit.Sender.GetParameters();
        kit.Sender.SetParameters(parameters with { Encodings = [parameters.Encodings[0] with { Active = false }] });
        await kit.Path.WaitForSentAsync(1);

        kit.Time.Advance(TimeSpan.FromSeconds(2.2));
        await SendPathTests.WaitUntilAsync(() => kit.Path.Sent.Any(Wire.IsRtcp));

        Assert.DoesNotContain(kit.Path.Sent, p => Wire.IsRtcp(p) && SendPathTests.ContainsByeFor(p, Wire.LocalSsrc));
    }

    [Fact]
    public async Task AReportBlock_CarriesTheLastSenderReportAndTheDelaySinceIt()
    {
        await using TransportKit kit = TransportKit.Create();
        for (ushort seq = 1; seq <= 3; seq++)
        {
            kit.Process(Wire.Rtp(Wire.PeerSsrc, seq, seq * 960u));
        }

        byte[] senderReport = Wire.SenderReport(Wire.PeerSsrc);
        ulong ntp = BinaryPrimitives.ReadUInt64BigEndian(senderReport.AsSpan(8, 8));
        kit.Process(senderReport);
        kit.Time.Advance(TimeSpan.FromSeconds(2.2));
        await SendPathTests.WaitUntilAsync(() => kit.Path.Sent.Any(Wire.IsRtcp));

        byte[] compound = kit.Path.Sent.First(Wire.IsRtcp);
        byte[] report = compound[..((BinaryPrimitives.ReadUInt16BigEndian(compound.AsSpan(2)) + 1) * 4)];
        Assert.Equal(RtcpPacketStatus.Success, RtcpPacketReader.TryParseReceiverReport(report, new RtcpReceptionReportBlock[31], out RtcpReceiverReport rr));
        RtcpReceptionReportBlock block = Assert.Single(rr.Reports.ToArray());
        // RFC 3550 section 6.4.1: LSR is the middle 32 bits of the NTP timestamp; DLSR is the delay since it arrived, in 1/65536 s.
        Assert.Equal((uint)(ntp >> 16), block.LastSenderReport);
        Assert.InRange(block.DelaySinceLastSenderReport / 65536.0, 2.0, 2.1);
    }

    [Fact]
    public async Task AReceiveOnlyTransport_NeedsNoSenders_AndReceivesAndReports()
    {
        var path = new FakePath();
        var time = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        await using RtpTransport transport = RtpTransport.Create(TransportKit.Options(path, time));
        RtpReceiver receiver = transport.AddReceiver(new RtpReceiverInit { Kind = RtpMediaKind.Audio });
        transport.Apply(new RtpTransportParameters { Receivers = [new RtpReceiverParameters { Receiver = receiver, Codecs = [Codecs.Opus()] }] });
        byte[] packet = Wire.Rtp(Wire.PeerSsrc, 1, 1);

        transport.ProcessDatagram(packet, packet.Length);

        Assert.Equal(1, receiver.Statistics.PacketsReceived);
        Assert.Empty(transport.Senders);
    }
}

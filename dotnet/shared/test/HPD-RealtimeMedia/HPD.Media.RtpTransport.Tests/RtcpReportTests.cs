#nullable enable

using System.Buffers.Binary;
using HPD.Media.Rtcp;
using HPD.Media.Rtcp.Feedback;
using HPD.Media.Transport;

namespace HPD.Media.RtpTransport.Tests;

/// <summary>RTCP scheduling, the compound packets, and what is routed from received RTCP (design section 3.6).</summary>
public sealed class RtcpReportTests
{
    private sealed record Packet(byte Type, byte[] Bytes)
    {
        public int Count => Bytes[0] & 0x1F;

        public uint FirstSsrc => BinaryPrimitives.ReadUInt32BigEndian(Bytes.AsSpan(4, 4));
    }

    private static List<Packet> Parse(byte[] compound)
    {
        Assert.Equal(RtcpPacketStatus.Success, RtcpPacketReader.TryReadCompound(compound, out _));
        var packets = new List<Packet>();
        int cursor = 0;
        while (cursor < compound.Length)
        {
            int length = (BinaryPrimitives.ReadUInt16BigEndian(compound.AsSpan(cursor + 2)) + 1) * 4;
            packets.Add(new Packet(compound[cursor + 1], compound[cursor..(cursor + length)]));
            cursor += length;
        }

        return packets;
    }

    private static List<byte[]> Reports(TransportKit kit) => [.. kit.Path.Sent.Where(Wire.IsRtcp)];

    private static async Task<byte[]> NextReportAsync(TransportKit kit, int index)
    {
        await SendPathTests.WaitUntilAsync(() => Reports(kit).Count > index);
        return Reports(kit)[index];
    }

    private static List<(uint Ssrc, string? Cname, string? Mid)> Chunks(Packet sdes)
    {
        var result = new List<(uint Ssrc, string? Cname, string? Mid)>();
        var chunks = new RtcpSdesChunkEnumerator(sdes.Bytes);
        while (chunks.MoveNext())
        {
            string? cname = null;
            string? mid = null;
            RtcpSdesItemEnumerator items = chunks.Current.GetItems();
            while (items.MoveNext())
            {
                string text = System.Text.Encoding.UTF8.GetString(items.Current.Utf8Value);
                if (items.Current.Type == 1)
                {
                    cname = text;
                }
                else if (items.Current.Type == 15)
                {
                    mid = text;
                }
            }

            result.Add((chunks.Current.Ssrc, cname, mid));
        }

        return result;
    }

    private static async Task AdvanceAsync(TransportKit kit, TimeSpan total, int steps = 20)
    {
        for (int i = 0; i < steps; i++)
        {
            kit.Time.Advance(total / steps);
            await Task.Delay(5);
        }
    }

    [Fact]
    public async Task TheFirstReport_ComesAfterHalfTheMinimumInterval_AndLaterOnesEveryIntervalOrSo()
    {
        await using TransportKit kit = TransportKit.Create();

        await AdvanceAsync(kit, TimeSpan.FromSeconds(2.0));
        await FakePath.SettleAsync();
        Assert.Empty(Reports(kit));

        await AdvanceAsync(kit, TimeSpan.FromSeconds(0.2));
        await NextReportAsync(kit, 0);

        // With the random source at 0.5 each interval is Td / 1.21828: 2.5 s before the first packet, then 5 s.
        await AdvanceAsync(kit, TimeSpan.FromSeconds(3.9));
        await FakePath.SettleAsync();
        Assert.Single(Reports(kit));
        await AdvanceAsync(kit, TimeSpan.FromSeconds(0.4));
        await NextReportAsync(kit, 1);
    }

    [Fact]
    public async Task WhenSending_TheReportIsASenderReportWithTheCountsAndTheCnameAndMid()
    {
        await using TransportKit kit = TransportKit.Create();
        for (uint i = 0; i < 5; i++)
        {
            await kit.SendAsync(i * 960, length: 40);
        }

        await SendPathTests.WaitUntilAsync(() => kit.Transport.Statistics.SentRtpPackets == 5);    // a report counts what left
        kit.Time.Advance(TimeSpan.FromSeconds(2.2));
        List<Packet> report = Parse(await NextReportAsync(kit, 0));

        Assert.Equal([(byte)200, (byte)202], report.Select(static p => p.Type).ToArray());
        Assert.Equal(RtcpPacketStatus.Success, RtcpPacketReader.TryParseSenderReport(report[0].Bytes, out RtcpSenderReport sr));
        Assert.Equal(Wire.LocalSsrc, sr.SenderSsrc);
        Assert.Equal(5u, sr.SenderPacketCount);
        Assert.Equal(200u, sr.SenderOctetCount);
        // RFC 3550 section 6.4.1: the RTP timestamp is extrapolated from the last packet by the elapsed time at the codec's clock rate.
        // The first report is due after 2.5 s / 1.21828 with the random source at 0.5.
        double elapsed = (long)(2.5 / 1.21828 * TimeSpan.TicksPerSecond) / (double)TimeSpan.TicksPerSecond;
        Assert.Equal((uint)((4 * 960) + (long)(elapsed * 48000)), sr.RtpTimestamp);
        (uint ssrc, string? cname, string? mid) = Assert.Single(Chunks(report[1]));
        Assert.Equal(Wire.LocalSsrc, ssrc);
        Assert.Equal("hpd-test", cname);
        Assert.Equal("0", mid);
    }

    [Fact]
    public async Task TheSenderClock_SuppliesTheRtpTimestampOfTheReport()
    {
        var path = new FakePath();
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero));
        await using RtpTransport transport = RtpTransport.Create(TransportKit.Options(path, time));
        var clock = new FixedClock(123456);
        RtpSender sender = transport.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Audio, Ssrc = Wire.LocalSsrc, Clock = clock });
        RtpReceiver receiver = transport.AddReceiver(new RtpReceiverInit { Kind = RtpMediaKind.Audio });
        transport.Apply(TransportKit.Parameters(sender, receiver));
        sender.Send(0, new RtpOutgoingPayload { Payload = new byte[10], Timestamp = 5 });
        await path.WaitForSentAsync(1);                                            // a sender reports once a packet left

        time.Advance(TimeSpan.FromSeconds(2.2));
        await SendPathTests.WaitUntilAsync(() => path.Sent.Any(Wire.IsRtcp));

        List<Packet> report = Parse(path.Sent.First(Wire.IsRtcp));
        Assert.Equal(RtcpPacketStatus.Success, RtcpPacketReader.TryParseSenderReport(report[0].Bytes, out RtcpSenderReport sr));
        Assert.Equal(123456u, sr.RtpTimestamp);
        // The instant is a timestamp of the transport's clock, here 2 s after it started; never a wall-clock time.
        Assert.InRange(time.GetElapsedTime(0, clock.LastAsked).TotalSeconds, 2.0, 2.1);
    }

    /// <summary>A timeline that moved asks for a report: it goes at once, at most four times a second, and the regular ones keep their times.</summary>
    [Fact]
    public async Task ARequestedReport_GoesAtOnce_AndNoMoreThanFourASecond()
    {
        await using TransportKit kit = TransportKit.Create();
        await kit.SendAsync(0);
        await SendPathTests.WaitUntilAsync(() => kit.Transport.Statistics.SentRtpPackets == 1);

        // The regular one is due after 2.05 s.
        kit.Time.Advance(TimeSpan.FromSeconds(0.1));
        kit.Sender.RequestSenderReport();
        kit.Sender.RequestSenderReport();
        kit.Time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(200, Parse(await NextReportAsync(kit, 0))[0].Type);

        kit.Sender.RequestSenderReport();
        await AdvanceAsync(kit, TimeSpan.FromSeconds(0.2));
        await FakePath.SettleAsync();
        Assert.Single(Reports(kit));
        await AdvanceAsync(kit, TimeSpan.FromSeconds(0.1));
        await NextReportAsync(kit, 1);

        // Nothing more until 1.9 s. Of the two requests then, the first goes at once and the regular report answers the second.
        await AdvanceAsync(kit, TimeSpan.FromSeconds(1.5));
        Assert.Equal(2, Reports(kit).Count);
        kit.Sender.RequestSenderReport();
        kit.Time.Advance(TimeSpan.FromMilliseconds(1));
        await NextReportAsync(kit, 2);
        kit.Sender.RequestSenderReport();
        await AdvanceAsync(kit, TimeSpan.FromSeconds(0.2));
        await NextReportAsync(kit, 3);
        await AdvanceAsync(kit, TimeSpan.FromSeconds(1.5));
        await FakePath.SettleAsync();
        Assert.Equal(4, Reports(kit).Count);
    }

    private sealed class FixedClock(uint timestamp) : IRtpSenderClock
    {
        public long LastAsked { get; private set; }

        public bool TryGetRtpTimestamp(long at, out uint rtpTimestamp)
        {
            LastAsked = at;
            rtpTimestamp = timestamp;
            return true;
        }
    }

    // Design V-S5 section 5.1: with the reduced minimum of RFC 3550 section 6.2 every stream reports within its first second,
    // one that starts long after the transport too.
    [Fact]
    public async Task WithTheReducedMinimum_EveryStreamIsReportedWithinItsFirstSecond_ALaterOneToo()
    {
        const uint Later = 0x2B2B2B2B;
        // No peer answers here, so the RTCP timeout of RFC 8083 (which keeps its own 5 s minimum) is switched off.
        await using TransportKit kit = TransportKit.Create(configure: o => o with
        {
            Rtcp = new RtpRtcpOptions { ReducedMinimum = true },
            Congestion = new RtpCongestionOptions { CircuitBreaker = new RtpCircuitBreakerOptions { DisabledForTesting = true } },
        });

        // Advances in steps until a sender report of an SSRC left, and says how long it took.
        async Task<double> ReportedWithinAsync(uint ssrc)
        {
            int from = kit.Path.Sent.Count();
            for (double waited = 0.05; waited <= 1.0001; waited += 0.05)
            {
                kit.Time.Advance(TimeSpan.FromSeconds(0.05));
                await SendPathTests.WaitUntilAsync(() => kit.Transport.EgressIdle);
                if (kit.Path.Sent.Skip(from).Where(Wire.IsRtcp).SelectMany(Parse).Any(p => p.Type == 200 && p.FirstSsrc == ssrc))
                {
                    return waited;
                }
            }

            return double.PositiveInfinity;
        }

        await kit.SendAsync(0);
        Assert.InRange(await ReportedWithinAsync(Wire.LocalSsrc), 0, 1.0001);

        kit.Time.Advance(TimeSpan.FromSeconds(30));
        RtpSender second = kit.Transport.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Audio, Ssrc = Later });
        RtpTransportParameters parameters = TransportKit.Parameters(kit.Sender, kit.Receiver);
        kit.Transport.Apply(parameters with { Senders = [.. parameters.Senders, parameters.Senders[0] with { Sender = second, Mid = "1" }] });
        second.Send(0, new RtpOutgoingPayload { Payload = new byte[10], Timestamp = 0 });
        await SendPathTests.WaitUntilAsync(() => kit.Transport.Statistics.SentRtpPackets == 2);

        Assert.InRange(await ReportedWithinAsync(Later), 0, 1.0001);
    }

    [Fact]
    public async Task WhenNothingWasSent_TheReportIsAReceiverReportFromTheTransportSsrc()
    {
        await using TransportKit kit = TransportKit.Create();

        kit.Time.Advance(TimeSpan.FromSeconds(2.2));
        List<Packet> report = Parse(await NextReportAsync(kit, 0));

        Assert.Equal([(byte)201, (byte)202], report.Select(static p => p.Type).ToArray());
        Assert.Equal(Wire.LocalSsrc, report[0].FirstSsrc);          // the transport reports with its first sender's SSRC
        Assert.Equal(0, report[0].Count);
    }

    [Fact]
    public async Task AReceiveOnlyTransport_ReportsWithItsOwnRandomSsrc()
    {
        var path = new FakePath();
        var time = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        await using RtpTransport transport = RtpTransport.Create(TransportKit.Options(path, time));

        time.Advance(TimeSpan.FromSeconds(2.2));
        await SendPathTests.WaitUntilAsync(() => path.Sent.Any(Wire.IsRtcp));

        List<Packet> report = Parse(path.Sent.First(Wire.IsRtcp));
        Assert.Equal((byte)201, report[0].Type);
        Assert.NotEqual(0u, report[0].FirstSsrc);
        (uint ssrc, string? cname, _) = Assert.Single(Chunks(report[1]));
        Assert.Equal(report[0].FirstSsrc, ssrc);
        Assert.Equal("hpd-test", cname);
    }

    [Fact]
    public async Task ASenderThatWentSilent_ReportsAsAReceiverAfterTwoReports()
    {
        await using TransportKit kit = TransportKit.Create();
        await kit.SendAsync(0);
        await kit.Path.WaitForSentAsync(1);                                        // it sent once the packet left

        await AdvanceAsync(kit, TimeSpan.FromSeconds(2.2));
        await NextReportAsync(kit, 0);
        await AdvanceAsync(kit, TimeSpan.FromSeconds(4.2));
        await NextReportAsync(kit, 1);
        await AdvanceAsync(kit, TimeSpan.FromSeconds(4.2));
        await NextReportAsync(kit, 2);

        // RFC 3550 section 6.3.8: we_sent is true only when data was sent since the second previous report.
        Assert.Equal([(byte)200, (byte)200, (byte)201], Reports(kit).Take(3).Select(static r => Parse(r)[0].Type).ToArray());
    }

    [Fact]
    public async Task ReceiverReportBlocks_DescribeTheRemoteSources_WithLossAndHighestSequence()
    {
        // Without nack: the gap would be requested at once, and the first packet on the path would be the early NACK, not the report.
        await using TransportKit kit = TransportKit.Create(nack: false);
        for (ushort seq = 100; seq < 110; seq++)
        {
            if (seq != 104)
            {
                kit.Process(Wire.Rtp(Wire.PeerSsrc, seq, seq * 960u));
            }
        }

        kit.Time.Advance(TimeSpan.FromSeconds(2.2));
        List<Packet> report = Parse(await NextReportAsync(kit, 0));

        Assert.Equal(RtcpPacketStatus.Success, RtcpPacketReader.TryParseReceiverReport(report[0].Bytes, new RtcpReceptionReportBlock[31], out RtcpReceiverReport rr));
        RtcpReceptionReportBlock block = Assert.Single(rr.Reports.ToArray());
        Assert.Equal(Wire.PeerSsrc, block.Ssrc);
        Assert.Equal(109u, block.ExtendedHighestSequenceNumberReceived);
        Assert.Equal(1, block.CumulativePacketsLost);
    }

    [Fact]
    public async Task AMultiSenderCompound_HasASenderReportForEachSendingSsrc_AndOneSdesWithAChunkForEach()
    {
        await using TransportKit kit = TransportKit.Create();
        RtpSender second = kit.Transport.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Audio, Ssrc = 0x33333333 });
        kit.Transport.Apply(new RtpTransportParameters
        {
            HeaderExtensions = Codecs.Standard(),
            Senders =
            [
                new RtpSenderParameters { Sender = kit.Sender, Codec = Codecs.Opus(), Mid = "0" },
                new RtpSenderParameters { Sender = second, Codec = Codecs.Opus(), Mid = "1" }
            ]
        });
        await kit.SendAsync(0);
        second.Send(0, new RtpOutgoingPayload { Payload = new byte[30], Timestamp = 10 });
        await kit.Path.WaitForSentAsync(2);                                        // a sender reports once a packet left
        kit.Process(Wire.Rtp(Wire.PeerSsrc, 1, 960));
        kit.Process(Wire.Rtp(Wire.PeerSsrc, 2, 1920));

        kit.Time.Advance(TimeSpan.FromSeconds(2.2));
        List<Packet> report = Parse(await NextReportAsync(kit, 0));

        Assert.Equal([(byte)200, (byte)200, (byte)202], report.Select(static p => p.Type).ToArray());
        Assert.Equal(Wire.LocalSsrc, report[0].FirstSsrc);
        Assert.Equal(0x33333333u, report[1].FirstSsrc);
        Assert.Equal(1, report[0].Count);                           // the report block of the remote source rides on the first report
        (uint, string?, string?)[] chunks = [.. Chunks(report[2])];
        Assert.Equal([(Wire.LocalSsrc, "hpd-test", "0"), (0x33333333u, "hpd-test", "1")], chunks);
    }

    [Fact]
    public async Task MoreThan31Sources_NeedMoreThanOneReport_NeverMoreThan31BlocksEach()
    {
        await using TransportKit kit = TransportKit.Create();
        for (uint source = 0; source < 40; source++)
        {
            kit.Process(Wire.Rtp(0x1000 + source, 1, 960));
            kit.Process(Wire.Rtp(0x1000 + source, 2, 1920));
        }

        kit.Time.Advance(TimeSpan.FromSeconds(2.2));
        List<Packet> report = Parse(await NextReportAsync(kit, 0));

        Assert.Equal(31, RtpTransportLimits.MaxReportBlocksPerReport);
        Assert.All(report.Where(static p => p.Type is 200 or 201), static p => Assert.True(p.Count <= 31));
        Assert.Equal(40, report.Where(static p => p.Type is 200 or 201).Sum(static p => p.Count));
        Assert.Equal(2, report.Count(static p => p.Type is 200 or 201));
    }

    [Fact]
    public async Task ASmallPacketSize_SplitsTheReportIntoSeveralCompounds_EachWithItsOwnSdes()
    {
        await using TransportKit kit = TransportKit.Create(configure: o => o with { MaxPacketSize = 256 });
        for (uint source = 0; source < 20; source++)
        {
            kit.Process(Wire.Rtp(0x1000 + source, 1, 960));
            kit.Process(Wire.Rtp(0x1000 + source, 2, 1920));
        }

        kit.Time.Advance(TimeSpan.FromSeconds(2.2));
        await SendPathTests.WaitUntilAsync(() => Reports(kit).Count >= 2);

        List<byte[]> compounds = Reports(kit);
        Assert.All(compounds, static c => Assert.True(c.Length <= 256));
        Assert.All(compounds, static c => Assert.Contains(Parse(c), static p => p.Type == 202));
        Assert.Equal(20, compounds.SelectMany(static c => Parse(c)).Where(static p => p.Type is 200 or 201).Sum(static p => p.Count));
    }

    [Fact]
    public async Task OneCnamePerTransport_IsCarriedForEverySsrc_AndRandomWhenNotConfigured()
    {
        var path = new FakePath();
        var time = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        await using RtpTransport transport = RtpTransport.Create(new RtpTransportOptions { Path = path, ReadPath = false, TimeProvider = time, Keying = RtpKeying.None });
        await using RtpTransport other = RtpTransport.Create(new RtpTransportOptions { Path = new FakePath(), ReadPath = false, TimeProvider = time, Keying = RtpKeying.None });

        Assert.NotEmpty(transport.CanonicalName);
        Assert.NotEqual(transport.CanonicalName, other.CanonicalName);
        Assert.Throws<ArgumentException>(() => RtpTransport.Create(new RtpTransportOptions { Path = path, CanonicalName = "has space" }));
        Assert.Throws<ArgumentException>(() => RtpTransport.Create(new RtpTransportOptions { Path = path, CanonicalName = new string('c', 256) }));
    }

    [Fact]
    public async Task Dispose_SendsAByeForEverySsrc_AfterTheReport_WhenSomethingWasSent()
    {
        await using TransportKit kit = TransportKit.Create();
        RtpSender second = kit.Transport.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Audio, Ssrc = 0x33333333 });
        kit.Transport.Apply(new RtpTransportParameters
        {
            Senders =
            [
                new RtpSenderParameters { Sender = kit.Sender, Codec = Codecs.Opus() },
                new RtpSenderParameters { Sender = second, Codec = Codecs.Opus() }
            ]
        });
        await kit.SendAsync(0);
        await kit.Path.WaitForSentAsync(1);                                        // the report counts what left

        await kit.Transport.DisposeAsync();

        byte[] bye = Reports(kit).Last();
        List<Packet> packets = Parse(bye);
        Assert.Equal((byte)203, packets[^1].Type);
        Assert.Equal(2, packets[^1].Count);
        Assert.True(SendPathTests.ContainsByeFor(bye, Wire.LocalSsrc));
        Assert.True(SendPathTests.ContainsByeFor(bye, 0x33333333));
        Assert.Equal((byte)200, packets[0].Type);
    }

    [Fact]
    public async Task Dispose_SendsNoByeWhenNothingWasEverSent()
    {
        var path = new FakePath();
        var time = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        RtpTransport transport = RtpTransport.Create(TransportKit.Options(path, time));
        transport.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Audio });

        await transport.DisposeAsync();

        // RFC 3550 section 6.3.7: a participant that never sent an RTP or RTCP packet MUST NOT send a BYE.
        Assert.Equal(0, path.SentCount);
    }

    [Fact]
    public async Task Dispose_WithReducedSizeRtcp_LeavesTheSdesOutOfTheByeCompound()
    {
        await using TransportKit kit = TransportKit.Create();
        kit.Transport.Apply(TransportKit.Parameters(kit.Sender, kit.Receiver, reducedSize: true));
        await kit.SendAsync(0);
        await kit.Path.WaitForSentAsync(1);                                        // the report counts what left

        await kit.Transport.DisposeAsync();

        List<Packet> packets = Parse(Reports(kit).Last());
        Assert.Equal([(byte)200, (byte)203], packets.Select(static p => p.Type).ToArray());
    }

    [Fact]
    public async Task Dispose_WithoutReducedSize_KeepsTheCnameInTheByeCompound()
    {
        await using TransportKit kit = TransportKit.Create();
        await kit.SendAsync(0);
        await kit.Path.WaitForSentAsync(1);                                        // the report counts what left

        await kit.Transport.DisposeAsync();

        Assert.Equal([(byte)200, (byte)202, (byte)203], Parse(Reports(kit).Last()).Select(static p => p.Type).ToArray());
    }

    [Fact]
    public async Task Dispose_WaitsNoLongerThan250Milliseconds_ForAPathThatDoesNotTheByeIn()
    {
        var gate = new TaskCompletionSource();
        var path = new FakePath();
        await using TransportKit kit = TransportKit.Create(path: path);
        await kit.SendAsync(0);
        await path.WaitForSentAsync(1);
        path.SendGate = gate.Task;

        var watch = System.Diagnostics.Stopwatch.StartNew();
        await kit.Transport.DisposeAsync();
        watch.Stop();

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3), $"Dispose took {watch.Elapsed}.");
        Assert.Equal(TimeSpan.FromMilliseconds(250), RtpTransportLimits.ByeSendTimeout);
    }

    [Fact]
    public async Task ReceivedSenderReport_GoesToTheReceiverOfThatSsrc_ForSyncAndRoundTrip()
    {
        await using TransportKit kit = TransportKit.Create();

        kit.Process(Wire.Join(Wire.SenderReport(Wire.PeerSsrc, rtp: 4242, packets: 7, octets: 560), Wire.Sdes(Wire.PeerSsrc, "peer")));

        RtpRemoteSenderReport report = kit.Receiver.RemoteSenderReport!.Value;
        Assert.Equal(Wire.PeerSsrc, report.Ssrc);
        Assert.Equal(4242u, report.RtpTimestamp);
        Assert.Equal(7u, report.PacketCount);
        Assert.Equal(560u, report.OctetCount);
        Assert.Equal(RtpRtcpScheduler.ToNtp(new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero)), report.NtpTimestamp);
        Assert.Equal(1, kit.Receiver.Statistics.SenderReportsReceived);
        Assert.Equal(1, kit.Transport.Statistics.ReceivedRtcpPackets);
    }

    [Fact]
    public async Task ReceivedReportBlock_GoesToTheSenderItIsAbout_WithTheRoundTripTime()
    {
        await using TransportKit kit = TransportKit.Create();
        await kit.SendAsync(0);
        kit.Time.Advance(TimeSpan.FromSeconds(10));
        uint nowCompact = (uint)(RtpRtcpScheduler.ToNtp(kit.Transport.Rtcp.Now) >> 16);

        // Sent at now - 0.30 s (LSR), held by the peer for 0.10 s (DLSR): the round trip is 0.20 s (RFC 3550 section 6.4.1).
        kit.Process(Wire.ReceiverReport(Wire.PeerSsrc, Wire.Block(Wire.LocalSsrc, lastSr: nowCompact - (uint)(0.30 * 65536), delay: (uint)(0.10 * 65536), highest: 4000)));

        RtpSenderStatistics statistics = kit.Sender.GetStatistics(0);
        Assert.Equal(4000u, statistics.RemoteReport!.Value.ExtendedHighestSequenceNumberReceived);
        Assert.InRange(statistics.RoundTripTime!.Value.TotalSeconds, 0.19, 0.21);
    }

    [Theory]
    [InlineData(0.10)] // DLSR says the peer held the report for as long as it was away: a round trip of zero.
    [InlineData(0.105)] // The peer's clock overstates DLSR: the difference is negative.
    public async Task ReceivedReportBlock_OnAPathShorterThanThePeersClockError_GivesARoundTripOfOneMillisecond(double delay)
    {
        await using TransportKit kit = TransportKit.Create();
        await kit.SendAsync(0);
        kit.Time.Advance(TimeSpan.FromSeconds(10));
        uint nowCompact = (uint)(RtpRtcpScheduler.ToNtp(kit.Transport.Rtcp.Now) >> 16);

        kit.Process(Wire.ReceiverReport(Wire.PeerSsrc, Wire.Block(Wire.LocalSsrc, lastSr: nowCompact - (uint)(0.10 * 65536), delay: (uint)(delay * 65536))));

        Assert.Equal(TimeSpan.FromMilliseconds(1), kit.Sender.GetStatistics(0).RoundTripTime);
    }

    [Fact]
    public async Task ReceivedReportBlock_AboutAnotherSsrc_IsIgnored_AndOneWithoutAnLsrGivesNoRoundTrip()
    {
        await using TransportKit kit = TransportKit.Create();
        kit.Process(Wire.ReceiverReport(Wire.PeerSsrc, Wire.Block(0x99999999)));
        kit.Process(Wire.ReceiverReport(Wire.PeerSsrc, Wire.Block(Wire.LocalSsrc)));

        Assert.NotNull(kit.Sender.GetStatistics(0).RemoteReport);
        Assert.Null(kit.Sender.GetStatistics(0).RoundTripTime);
    }

    [Fact]
    public async Task FeedbackIsParsedAndCountedPerSender_PliFirAndRemb()
    {
        await using TransportKit kit = TransportKit.Create();

        kit.Process(Wire.Join(Wire.ReceiverReport(Wire.PeerSsrc), Wire.Pli(Wire.PeerSsrc, Wire.LocalSsrc), Wire.Pli(Wire.PeerSsrc, 0x99999999)));
        kit.Process(Wire.Join(Wire.ReceiverReport(Wire.PeerSsrc), Wire.Fir(Wire.PeerSsrc, Wire.LocalSsrc)));
        kit.Process(Wire.Join(Wire.ReceiverReport(Wire.PeerSsrc), Wire.Remb(Wire.PeerSsrc, Wire.LocalSsrc, 300_000)));

        RtpSenderStatistics statistics = kit.Sender.GetStatistics(0);
        Assert.Equal(1, statistics.PictureLossIndicationsReceived);
        Assert.Equal(1, statistics.FullIntraRequestsReceived);
        Assert.Equal(1, statistics.RembReceived);
    }

    [Fact]
    public async Task UnknownRtcpPacketTypes_AreIgnored_AndTheKnownPartsOfTheCompoundStillApply()
    {
        // RFC 8834 section 4.1: unknown types are discarded; a compound with known and unknown types has the known ones processed.
        await using TransportKit kit = TransportKit.Create();

        kit.Process(Wire.Join(Wire.Unknown(), Wire.ReceiverReport(Wire.PeerSsrc, Wire.Block(Wire.LocalSsrc, highest: 777)), Wire.Unknown(211)));

        Assert.Equal(777u, kit.Sender.GetStatistics(0).RemoteReport!.Value.ExtendedHighestSequenceNumberReceived);
        Assert.Equal(2, kit.Transport.Statistics.UnknownRtcpPackets);
        Assert.Equal(1, kit.Transport.Statistics.ReceivedRtcpPackets);
    }

    [Fact]
    public async Task RemoteMembers_AreTrackedFromRtpAndRtcp_AndLeaveWithTheirBye()
    {
        await using TransportKit kit = TransportKit.Create();
        kit.Process(Wire.Rtp(Wire.PeerSsrc, 1, 960));
        kit.Process(Wire.SenderReport(0x77777777));
        Assert.Equal(2, kit.Transport.Rtcp.RemoteSourceCount);

        kit.Process(Wire.Join(Wire.ReceiverReport(Wire.PeerSsrc), Wire.Bye(0x77777777)));

        Assert.Equal(1, kit.Transport.Rtcp.RemoteSourceCount);
    }

    [Fact]
    public async Task SilentMembers_TimeOutAfterFiveIntervals()
    {
        // RFC 3550 section 6.3.5: a member that sent nothing for M * Td (M = 5) is removed.
        await using TransportKit kit = TransportKit.Create();
        kit.Process(Wire.Rtp(Wire.PeerSsrc, 1, 960));
        Assert.Equal(1, kit.Transport.Rtcp.RemoteSourceCount);

        await AdvanceAsync(kit, TimeSpan.FromSeconds(40), steps: 40);

        Assert.Equal(0, kit.Transport.Rtcp.RemoteSourceCount);
    }

    [Fact]
    public async Task OnlyMaxRemoteSourcesAreTracked_ButTheirPacketsStillReachTheReceivers()
    {
        await using TransportKit kit = TransportKit.Create(logs: true);
        kit.Transport.MapRemoteSsrc(0x5000, kit.Receiver);
        for (uint source = 0; source < 70; source++)
        {
            kit.Transport.MapRemoteSsrc(0x5000 + source, kit.Receiver);
            kit.Process(Wire.Rtp(0x5000 + source, 1, 960));
        }

        Assert.Equal(64, RtpTransportLimits.MaxRemoteSources);
        Assert.Equal(64, kit.Transport.Rtcp.RemoteSourceCount);
        Assert.Equal(70, kit.Receiver.Statistics.PacketsReceived);
        Assert.Contains(kit.Logs!.Logs, static log => log.Id.Id == 5831);
    }

    [Fact]
    public async Task AbyeFromRtcpIsDeliveredWithoutAffectingTheLocalSenders()
    {
        await using TransportKit kit = TransportKit.Create();

        kit.Process(Wire.Join(Wire.ReceiverReport(Wire.PeerSsrc), Wire.Bye(Wire.PeerSsrc)));

        Assert.Single(kit.Transport.Senders);
        Assert.Equal(Wire.LocalSsrc, kit.Sender.CurrentEncoding(0).Ssrc.GetValueOrDefault());
    }

    [Fact]
    public async Task Reports_AreProtectedAsSrtcp_AndThePeerReadsThem()
    {
        await using LoopbackPair pair = LoopbackPair.Create();
        for (uint i = 0; i < 3; i++)
        {
            await pair.Left.SendAsync(i * 960);
            await pair.Right.SendAsync(i * 960);
        }

        await SendPathTests.WaitUntilAsync(() => pair.Right.Receiver.Statistics.PacketsReceived == 3 && pair.Left.Receiver.Statistics.PacketsReceived == 3);
        pair.Left.Time.Advance(TimeSpan.FromSeconds(2.2));
        pair.Right.Time.Advance(TimeSpan.FromSeconds(2.2));
        await SendPathTests.WaitUntilAsync(() => pair.Right.Transport.Statistics.ReceivedRtcpPackets > 0 && pair.Left.Transport.Statistics.ReceivedRtcpPackets > 0);

        Assert.NotNull(pair.Right.Receiver.RemoteSenderReport);
        Assert.Equal(Wire.LocalSsrc, pair.Right.Receiver.RemoteSenderReport!.Value.Ssrc);
        Assert.Equal(0, pair.Right.Transport.Statistics.RejectedSrtpPackets);
        Assert.NotNull(pair.Left.Sender.GetStatistics(0).RemoteReport);
    }

    [Fact]
    public async Task Reports_GoOnTheSeparateRtcpPath_WhenThereIsOne()
    {
        var rtcp = new FakePath();
        await using TransportKit kit = TransportKit.Create(configure: o => o with { RtcpPath = rtcp, ReadPath = true });
        kit.Transport.Apply(TransportKit.Parameters(kit.Sender, kit.Receiver) with { RtcpMux = false });
        await kit.SendAsync(0);

        kit.Time.Advance(TimeSpan.FromSeconds(2.2));
        await rtcp.WaitForSentAsync(1);

        Assert.True(Wire.IsRtcp(rtcp.Sent[0]));
        Assert.DoesNotContain(kit.Path.Sent, Wire.IsRtcp);
    }
}

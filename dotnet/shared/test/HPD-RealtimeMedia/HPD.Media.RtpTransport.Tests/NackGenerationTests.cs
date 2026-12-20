#nullable enable

using HPD.Media.Rtcp;

namespace HPD.Media.RtpTransport.Tests;

/// <summary>
/// NACK generation on a receiver whose codec negotiated <c>nack</c> (design section 3.4, RFC 4585 sections 4.2 and 6.2.1, RFC 4588 section 6.3),
/// on fake time.
/// </summary>
public sealed class NackGenerationTests
{
    private static string Hex(byte[] bytes) => Convert.ToHexString(bytes);

    private static List<(TimeSpan At, List<ushort> Sequences)> Log(TransportKit kit, ref int seen, TimeSpan now, List<(TimeSpan, List<ushort>)>? into = null)
    {
        var fresh = new List<(TimeSpan, List<ushort>)>();
        IReadOnlyList<byte[]> sent = kit.Path.Sent;
        List<(uint MediaSsrc, List<ushort> Sequences)> all = RepairKit.Nacks(sent);
        for (int i = seen; i < all.Count; i++)
        {
            fresh.Add((now, all[i].Sequences));
        }

        seen = all.Count;
        into?.AddRange(fresh);
        return fresh;
    }

    [Fact]
    public async Task AGap_IsRequestedAtOnce_OnThePacketThatRevealsIt_AsOneGenericNack()
    {
        await using TransportKit kit = TransportKit.Create();
        kit.Process(RepairKit.Media(100));
        kit.Process(RepairKit.Media(101));
        Assert.Empty(RepairKit.Nacks(kit.Path.Sent));

        kit.Process(RepairKit.Media(103));
        await SendPathTests.WaitUntilAsync(() => RepairKit.Nacks(kit.Path.Sent).Count == 1);

        // RFC 4585 section 6.2.1, built field by field:
        //   81            V=2, P=0, FMT=1 (generic NACK)
        //   CD            PT=205 (RTPFB)
        //   00 03         length: 3 words after the first, 16 bytes in all
        //   11 11 11 11   SSRC of the packet sender: our sender, the reporter
        //   22 22 22 22   SSRC of the media source: the peer's stream
        //   00 66         PID: 102, the number that was missing
        //   00 00         BLP: no other number lost
        RtcpItem nack = RepairKit.Feedback(kit.Path.Sent, 205, 1).Single();
        Assert.Equal("81CD0003" + "11111111" + "22222222" + "00660000", Hex(nack.Bytes));
        Assert.Equal(1, kit.Receiver.Statistics.NacksSent);
        Assert.Equal(1, kit.Receiver.Statistics.NackRequests);
    }

    [Fact]
    public async Task ManyMissingNumbers_ShareEntries_OfOnePidAndSixteenBitmaskBits()
    {
        await using TransportKit kit = TransportKit.Create();
        kit.Process(RepairKit.Media(100));
        kit.Process(RepairKit.Media(101));

        // 102..119 are missing (18 numbers). RFC 4585 section 6.2.1: an entry holds PID and the 16 numbers after it, so 102 with all 16 bits covers
        // 102..118, and 119 starts a second entry.
        kit.Process(RepairKit.Media(120));
        await SendPathTests.WaitUntilAsync(() => RepairKit.Nacks(kit.Path.Sent).Count == 1);

        //   81 CD 00 04   length 4: 20 bytes, two entries
        //   00 66 FF FF   PID 102, BLP all 16 bits set: 103..118
        //   00 77 00 00   PID 119, BLP empty
        RtcpItem nack = RepairKit.Feedback(kit.Path.Sent, 205, 1).Single();
        Assert.Equal("81CD0004" + "11111111" + "22222222" + "0066FFFF" + "00770000", Hex(nack.Bytes));
        Assert.Equal(Enumerable.Range(102, 18).Select(static i => (ushort)i), RepairKit.Requested(nack));
        Assert.Equal(1, kit.Receiver.Statistics.NacksSent);
        Assert.Equal(18, kit.Receiver.Statistics.NackRequests);
    }

    [Fact]
    public async Task SeparatedGaps_ShareOnePacket_SortedAcrossTheWrap()
    {
        await using TransportKit kit = TransportKit.Create();
        kit.Process(RepairKit.Media(65530));
        kit.Process(RepairKit.Media(65532));      // 65531 missing
        kit.Process(RepairKit.Media(2));          // 65533, 65534, 65535, 0, 1 missing

        // The first request leaves at once; the second waits for the next early slot of the RTCP account (RFC 4585 section 3.5.2), which time brings.
        for (int i = 0; i < 20; i++)
        {
            await RepairKit.StepAsync(kit.Time, kit.Path, TimeSpan.FromMilliseconds(10));
        }

        List<ushort> requested = RepairKit.Nacks(kit.Path.Sent).SelectMany(static n => n.Sequences).Distinct().ToList();

        Assert.Equal(new ushort[] { 65531, 65533, 65534, 65535, 0, 1 }, requested.Order().Select(static n => n).OrderBy(static n => n < 32768 ? n + 65536 : n).ToArray());
    }

    [Fact]
    public async Task NothingIsRequested_WhenNackWasNotNegotiated()
    {
        await using TransportKit kit = TransportKit.Create(nack: false);
        kit.Process(RepairKit.Media(100));
        kit.Process(RepairKit.Media(105));
        await FakePath.SettleAsync();

        Assert.Empty(RepairKit.Nacks(kit.Path.Sent));
        Assert.Equal(0, kit.Receiver.Statistics.NacksSent);
    }

    [Fact]
    public async Task AnAuxiliaryPayloadType_TakesASequenceNumberToo_SoItIsNoLoss()
    {
        await using TransportKit kit = TransportKit.Create();
        kit.Process(RepairKit.Media(100));
        kit.Process(RepairKit.Media(101, payloadType: 101));      // a telephone event: another payload type of the same SSRC and sequence space
        kit.Process(RepairKit.Media(102));
        await FakePath.SettleAsync();

        Assert.Empty(RepairKit.Nacks(kit.Path.Sent));
    }

    [Fact]
    public async Task ARecoveredNumber_IsNotRequestedAgain()
    {
        await using TransportKit kit = TransportKit.Create();
        kit.Process(RepairKit.Media(100));
        kit.Process(RepairKit.Media(102));
        await SendPathTests.WaitUntilAsync(() => RepairKit.Nacks(kit.Path.Sent).Count == 1);

        kit.Process(RepairKit.Media(101));       // the original arrived late
        int seen = RepairKit.Nacks(kit.Path.Sent).Count;
        for (int i = 0; i < 20; i++)
        {
            await RepairKit.StepAsync(kit.Time, kit.Path, TimeSpan.FromMilliseconds(50));
        }

        Assert.Equal(seen, RepairKit.Nacks(kit.Path.Sent).Count);
    }

    [Fact]
    public async Task ARequestIsRepeated_EveryRoundTrip_WithAHundredMillisecondsBeforeAnyIsKnown()
    {
        await using TransportKit kit = TransportKit.Create();
        kit.Process(RepairKit.Media(100));
        kit.Process(RepairKit.Media(102));
        var log = new List<(TimeSpan, List<ushort>)>();
        int seen = 0;
        TimeSpan elapsed = TimeSpan.Zero;
        await SendPathTests.WaitUntilAsync(() => RepairKit.Nacks(kit.Path.Sent).Count == 1);
        _ = Log(kit, ref seen, elapsed, log);

        for (int i = 0; i < 40; i++)
        {
            await RepairKit.StepAsync(kit.Time, kit.Path, TimeSpan.FromMilliseconds(10));
            elapsed += TimeSpan.FromMilliseconds(10);
            _ = Log(kit, ref seen, elapsed, log);
        }

        // 400 ms with the default round trip of 100 ms: at 0, 100, 200, 300 (and 400 is not reached yet by the loop's last step).
        List<int> at = [.. log.Select(static l => (int)l.Item1.TotalMilliseconds)];
        Assert.Equal(4, at.Count(a => a <= 390));
        Assert.All(at.Zip(at.Skip(1), static (a, b) => b - a), gap => Assert.InRange(gap, 100, 120));
        Assert.All(log, static l => Assert.Equal(new ushort[] { 101 }, l.Item2));
    }

    [Fact]
    public async Task TheRetryInterval_IsTheRoundTrip_AboveFortyMilliseconds_AndFortyBelow()
    {
        foreach ((int rttMilliseconds, int expected) in new[] { (2, 40), (25, 40), (250, 250) })
        {
            await using TransportKit kit = TransportKit.Create();
            kit.Transport.ReportIceRoundTrip(TimeSpan.FromMilliseconds(rttMilliseconds));
            kit.Process(RepairKit.Media(100));
            kit.Process(RepairKit.Media(102));
            var log = new List<(TimeSpan, List<ushort>)>();
            int seen = 0;
            TimeSpan elapsed = TimeSpan.Zero;
            await SendPathTests.WaitUntilAsync(() => RepairKit.Nacks(kit.Path.Sent).Count == 1);
            _ = Log(kit, ref seen, elapsed, log);
            for (int i = 0; i < 100; i++)
            {
                await RepairKit.StepAsync(kit.Time, kit.Path, TimeSpan.FromMilliseconds(10));
                elapsed += TimeSpan.FromMilliseconds(10);
                _ = Log(kit, ref seen, elapsed, log);
            }

            List<int> at = [.. log.Select(static l => (int)l.Item1.TotalMilliseconds)];
            Assert.True(at.Count >= 3, $"rtt {rttMilliseconds}: {string.Join(",", at)}");

            // A request leaves at the next early slot of the RTCP account (an AVPF interval of a few tens of milliseconds, RFC 4585 section 3.5.2), so single
            // gaps vary by that much; the average spacing is the retry interval.
            double average = (at[^1] - at[0]) / (double)(at.Count - 1);
            Assert.InRange(average, expected - 5, expected + 25);
        }
    }

    [Fact]
    public async Task RequestsEnd_AtTheRepairHorizon_AndNothingIsRequestedPastIt()
    {
        await using TransportKit kit = TransportKit.Create();
        kit.Receiver.RepairHorizon = TimeSpan.FromMilliseconds(300);
        kit.Transport.ReportIceRoundTrip(TimeSpan.FromMilliseconds(20));
        kit.Process(RepairKit.Media(100));
        kit.Process(RepairKit.Media(102));
        await SendPathTests.WaitUntilAsync(() => RepairKit.Nacks(kit.Path.Sent).Count == 1);

        var times = new List<int> { 0 };
        int seen = 1;
        for (int i = 1; i <= 100; i++)
        {
            await RepairKit.StepAsync(kit.Time, kit.Path, TimeSpan.FromMilliseconds(10));
            int count = RepairKit.Nacks(kit.Path.Sent).Count;
            for (; seen < count; seen++)
            {
                times.Add(i * 10);
            }
        }

        // A request is decided before the horizon and leaves at the next early slot of the RTCP account (one AVPF interval, tens of milliseconds).
        Assert.True(times.Count >= 5, string.Join(",", times));
        Assert.True(times.Max() < 300 + 60, $"a request was sent at {times.Max()} ms: {string.Join(",", times)}");
        Assert.Equal(0, kit.Transport.ReceiveFeedback.MissingCount(Wire.PeerSsrc));
    }

    [Fact]
    public async Task ARequestIsSentAtMost25Times_WhateverTheHorizon()
    {
        await using TransportKit kit = TransportKit.Create();
        kit.Receiver.RepairHorizon = TimeSpan.FromSeconds(60);
        kit.Transport.ReportIceRoundTrip(TimeSpan.FromMilliseconds(2));
        kit.Process(RepairKit.Media(100));
        kit.Process(RepairKit.Media(102));
        await SendPathTests.WaitUntilAsync(() => RepairKit.Nacks(kit.Path.Sent).Count == 1);

        for (int i = 0; i < 300; i++)
        {
            await RepairKit.StepAsync(kit.Time, kit.Path, TimeSpan.FromMilliseconds(20));
        }

        // 25 requests are decided; one decided while the previous still waits for its early slot merges into it on the wire.
        Assert.Equal(25, kit.Receiver.Statistics.NackRequests);
        Assert.InRange(RepairKit.Nacks(kit.Path.Sent).Count, 20, 25);
    }

    [Fact]
    public async Task ALongListOverflows_ClearsTheList_AndRaisesKeyFrameNeededOnce()
    {
        await using TransportKit kit = TransportKit.Create();
        var raised = new TaskCompletionSource<RtpKeyFrameReason>(TaskCreationOptions.RunContinuationsAsynchronously);
        int raises = 0;
        kit.Receiver.KeyFrameNeeded += reason =>
        {
            Interlocked.Increment(ref raises);
            raised.TrySetResult(reason);
        };
        kit.Process(RepairKit.Media(100));

        kit.Process(RepairKit.Media(1200));      // 1099 missing: more than 1000

        Assert.Equal(RtpKeyFrameReason.RepairOverflow, await raised.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        await FakePath.SettleAsync();
        Assert.Equal(1, Volatile.Read(ref raises));
        Assert.Equal(0, kit.Transport.ReceiveFeedback.MissingCount(Wire.PeerSsrc));
        Assert.Empty(RepairKit.Nacks(kit.Path.Sent));
    }

    [Fact]
    public async Task AByeOfTheSource_StopsTheRequests_RFC4588Section5_3()
    {
        await using TransportKit kit = TransportKit.Create();
        kit.Transport.ReportIceRoundTrip(TimeSpan.FromMilliseconds(20));
        kit.Process(RepairKit.Media(100));
        kit.Process(RepairKit.Media(102));
        await SendPathTests.WaitUntilAsync(() => RepairKit.Nacks(kit.Path.Sent).Count == 1);

        kit.Process(Wire.Bye(Wire.PeerSsrc));
        int seen = RepairKit.Nacks(kit.Path.Sent).Count;
        for (int i = 0; i < 20; i++)
        {
            await RepairKit.StepAsync(kit.Time, kit.Path, TimeSpan.FromMilliseconds(50));
        }

        Assert.Equal(seen, RepairKit.Nacks(kit.Path.Sent).Count);
        Assert.Equal(0, kit.Transport.ReceiveFeedback.TrackerCount);
    }

    [Fact]
    public async Task APacketThatDoesNotCountForTheStream_RtxPackets_AreNeverTracked()
    {
        // RFC 4588 section 6.3: NACKs go only for the original stream. The RTX stream's own sequence numbers have gaps that are no loss.
        await using TransportKit kit = TransportKit.Create();
        TransportKit.Parameters(kit.Sender, kit.Receiver);
        kit.Transport.Apply(RtxParameters(kit, rtxSsrc: RepairKit.RtxPeerSsrc));

        kit.Process(RepairKit.Media(500, RepairKit.RtxPeerSsrc, RepairKit.RtxPayloadType));
        kit.Process(RepairKit.Media(505, RepairKit.RtxPeerSsrc, RepairKit.RtxPayloadType));
        await FakePath.SettleAsync();

        Assert.Empty(RepairKit.Nacks(kit.Path.Sent));
        Assert.Equal(0, kit.Transport.ReceiveFeedback.TrackerCount);
    }

    internal static RtpTransportParameters RtxParameters(TransportKit kit, uint? rtxSsrc, bool nack = true, bool rtxSend = false)
    {
        RtpTransportParameters baseline = TransportKit.Parameters(kit.Sender, kit.Receiver, nack);
        return baseline with
        {
            Senders =
            [
                new RtpSenderParameters
                {
                    Sender = kit.Sender,
                    Codec = Codecs.Opus(nack),
                    AuxiliaryCodecs = [Codecs.TelephoneEvent()],
                    Mid = "0",
                    Rtx = rtxSend ? new RtpRtxParameters(RepairKit.RtxPayloadType) : null
                }
            ],
            Receivers =
            [
                new RtpReceiverParameters
                {
                    Receiver = kit.Receiver,
                    Codecs = [Codecs.Opus(nack), Codecs.TelephoneEvent(), RepairKit.RtxCodec()],
                    Mid = "0",
                    RemoteSources = [new RtpRemoteSource(Wire.PeerSsrc, rtxSsrc)]
                }
            ]
        };
    }

    [Fact]
    public async Task TheRepairHorizon_DefaultsToOneSecond_AndRefusesZeroAndMoreThanAMinute()
    {
        await using TransportKit kit = TransportKit.Create();

        Assert.Equal(TimeSpan.FromSeconds(1), kit.Receiver.RepairHorizon);
        kit.Receiver.RepairHorizon = TimeSpan.FromMilliseconds(250);
        Assert.Equal(TimeSpan.FromMilliseconds(250), kit.Receiver.RepairHorizon);
        Assert.Throws<ArgumentOutOfRangeException>(() => kit.Receiver.RepairHorizon = TimeSpan.Zero);
        Assert.Throws<ArgumentOutOfRangeException>(() => kit.Receiver.RepairHorizon = TimeSpan.FromSeconds(61));
        Assert.Equal(TimeSpan.FromMilliseconds(250), kit.Receiver.RepairHorizon);
    }

    [Fact]
    public async Task AHandlerThatWasRemoved_HearsNoKeyFrameNeeded_WhileAnotherStillDoes()
    {
        await using TransportKit kit = TransportKit.Create();
        int removed = 0;
        var heard = new TaskCompletionSource<RtpKeyFrameReason>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Removed(RtpKeyFrameReason reason) => Interlocked.Increment(ref removed);
        kit.Receiver.KeyFrameNeeded += Removed;
        kit.Receiver.KeyFrameNeeded -= Removed;
        kit.Receiver.KeyFrameNeeded += reason => heard.TrySetResult(reason);
        kit.Process(RepairKit.Media(100));

        kit.Process(RepairKit.Media(1300));

        Assert.Equal(RtpKeyFrameReason.RepairOverflow, await heard.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(0, Volatile.Read(ref removed));
    }

    [Fact]
    public async Task TheRetryHorizon_OfTheLanCase_SpreadsTheRequests_AcrossTheWholeHorizon()
    {
        // RTT 2 ms (a LAN or loopback): with the retry clock at the round trip, ten retries would be spent in 20 ms (review behaviour R6). The retry is
        // max(RTT, 40 ms) up to the horizon of one second, so the requests spread over it. A peer that never answers makes every request visible.
        await using TransportKit kit = TransportKit.Create();
        kit.Transport.ReportIceRoundTrip(TimeSpan.FromMilliseconds(2));
        kit.Process(RepairKit.Media(100));
        kit.Process(RepairKit.Media(102));
        await SendPathTests.WaitUntilAsync(() => RepairKit.Nacks(kit.Path.Sent).Count == 1);

        var times = new List<int> { 0 };
        int seen = 1;
        for (int i = 1; i <= 120; i++)
        {
            await RepairKit.StepAsync(kit.Time, kit.Path, TimeSpan.FromMilliseconds(10));
            int count = RepairKit.Nacks(kit.Path.Sent).Count;
            for (; seen < count; seen++)
            {
                times.Add(i * 10);
            }
        }

        int inFirst200 = times.Count(static t => t < 200);
        Assert.Equal(25, kit.Receiver.Statistics.NackRequests);
        Assert.InRange(times.Count, 20, 25);
        Assert.InRange(inFirst200, 3, 6);
        Assert.True(times.Max() >= 900, $"the last request was at {times.Max()} ms: {string.Join(",", times)}");
        Assert.True(times.Max() < 1000, $"past the horizon: {string.Join(",", times)}");
    }
}

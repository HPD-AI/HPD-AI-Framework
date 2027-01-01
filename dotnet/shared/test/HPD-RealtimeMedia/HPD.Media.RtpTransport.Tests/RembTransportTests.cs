#nullable enable

using System.Buffers.Binary;
using System.Net;
using HPD.Media.Rtcp;

namespace HPD.Media.RtpTransport.Tests;

/// <summary>
/// REMB on the receive side (V-S6 group video design section 5): which packets the estimate takes, what the transport sends and names, what
/// makes a packet a probe, and what the statistics say. The rules of the estimate and of when to send have their own tests in the congestion
/// package.
/// </summary>
public sealed class RembTransportTests
{
    private const int SendTimeId = 5;
    private const int SequenceId = 3;
    private const uint OtherSsrc = 0x0BADCAFE;

    // One transport with goog-remb, abs-send-time and transport-cc negotiated; packets are delivered with a chosen send time.
    private sealed class Kit(TransportKit inner) : IAsyncDisposable
    {
        private readonly long start = inner.Time.GetTimestamp();
        private ushort rtpSequence;
        private ushort rtxSequence;
        private ushort transportSequence;

        public TransportKit Inner => inner;

        public ushort NextSequence => rtpSequence;

        public static Kit Create(bool remb = true, bool sendTime = true, RtpRtcpFeedback? also = null, bool paired = true, bool latching = false)
        {
            TransportKit inner = latching
                ? TransportKit.Create(path: new LatchingFakePath(), configure: static o => o with { Latching = new RtpLatchingOptions() }, negotiate: false)
                : TransportKit.Create(negotiate: false);
            RtpRtcpFeedback[] feedback =
            [
                RtpRtcpFeedback.Nack,
                .. remb ? [RtpRtcpFeedback.ReceiverEstimatedMaximumBitrate] : Array.Empty<RtpRtcpFeedback>(),
                also ?? RtpRtcpFeedback.TransportCc
            ];
            RtpCodecParameters codec = Codecs.Opus() with { RtcpFeedback = feedback };
            var extensions = new List<RtpHeaderExtension> { new() { Id = SequenceId, Uri = RtpHeaderExtension.TransportSequenceNumberUri } };
            if (sendTime)
            {
                extensions.Add(new RtpHeaderExtension { Id = SendTimeId, Uri = RtpHeaderExtension.AbsoluteSendTimeUri });
            }

            inner.Transport.Apply(new RtpTransportParameters
            {
                HeaderExtensions = [.. extensions],
                Senders = [new RtpSenderParameters { Sender = inner.Sender, Codec = codec, Mid = "0" }],
                Receivers =
                [
                    new RtpReceiverParameters
                    {
                        Receiver = inner.Receiver,
                        Codecs = [codec, RepairKit.RtxCodec()],
                        Mid = "0",
                        RemoteSources = [paired ? new RtpRemoteSource(Wire.PeerSsrc, RepairKit.RtxPeerSsrc) : new RtpRemoteSource(Wire.PeerSsrc)]
                    }
                ]
            });
            return new Kit(inner);
        }

        /// <summary>The time since the kit was made, which the sender's clock is taken to share.</summary>
        public TimeSpan Now => inner.Time.GetElapsedTime(start);

        private static (int Id, byte[] Value) SendTime(TimeSpan sent)
        {
            uint units = (uint)((long)(sent.TotalSeconds * (1 << 18)) & 0xFF_FFFF);
            return (SendTimeId, [(byte)(units >> 16), (byte)(units >> 8), (byte)units]);
        }

        private static byte[] SendTimeExtension(TimeSpan sent) => Wire.OneByteExtension(SendTime(sent));

        public void Media(TimeSpan sent, int payload = 1000, bool numbered = false)
        {
            // A sender with transport-wide numbers stamps the send time beside them.
            byte[] extension = numbered
                ? Wire.OneByteExtension((SequenceId, [(byte)(transportSequence >> 8), (byte)transportSequence++]), SendTime(sent))
                : SendTimeExtension(sent);
            byte[] packet = Wire.Rtp(Wire.PeerSsrc, rtpSequence, rtpSequence * 960u, payloadLength: payload, extension: extension);
            rtpSequence++;
            inner.Transport.ProcessDatagram(packet, packet.Length);
        }

        public void Skip(int packets) => rtpSequence += (ushort)packets;

        /// <summary>A media packet of a second stream of the same receiver.</summary>
        public void Other(ushort sequence)
        {
            byte[] extension = SendTimeExtension(Now);
            byte[] packet = Wire.Rtp(OtherSsrc, sequence, sequence * 960u, payloadLength: 100, extension: extension);
            inner.Transport.ProcessDatagram(packet, packet.Length);
        }

        /// <summary>An RTX packet with the send time: of an original, or padding only.</summary>
        public void Rtx(TimeSpan sent, ushort? original, int payload = 1000)
        {
            byte[] extension = SendTimeExtension(sent);
            byte[] packet = Wire.Rtp(RepairKit.RtxPeerSsrc, rtxSequence++, 960, RepairKit.RtxPayloadType, original is null ? 0 : payload + 2, extension: extension);
            if (original is { } osn)
            {
                BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(12 + 4 + extension.Length), osn);
            }

            inner.Transport.ProcessDatagram(packet, packet.Length);
        }

        public async Task StepAsync(int milliseconds)
        {
            inner.Time.Advance(TimeSpan.FromMilliseconds(milliseconds));
            await inner.Path.WaitForSenderIdleAsync();
        }

        /// <summary>Delivers a packet every 10 ms for a time, each sent <paramref name="spacing"/> ms after the one before.</summary>
        public async Task RunAsync(int milliseconds, double spacing = 10, bool numbered = false)
        {
            TimeSpan sent = sentClock;
            for (int at = 0; at < milliseconds; at += 10)
            {
                await StepAsync(10);
                sent += TimeSpan.FromMilliseconds(spacing);
                Media(sent, numbered: numbered);
            }

            sentClock = sent;
        }

        private TimeSpan sentClock;

        public List<(TimeSpan At, long Bitrate, uint[] Ssrcs)> Rembs { get; } = [];

        private int seen;

        /// <summary>Reads the REMB packets sent since the last call.</summary>
        public List<(long Bitrate, uint[] Ssrcs)> ReadRembs()
        {
            var found = new List<(long, uint[])>();
            byte[][] all = [.. inner.Path.Sent];
            for (; seen < all.Length; seen++)
            {
                if (!Wire.IsRtcp(all[seen]))
                {
                    continue;
                }

                var enumerator = new RtcpCompoundPacketEnumerator(all[seen]);
                while (enumerator.MoveNext())
                {
                    ReadOnlySpan<byte> packet = enumerator.Current.Packet;
                    if (packet[1] != 206 || (packet[0] & 0x1F) != 15 || !packet.Slice(12, 4).SequenceEqual("REMB"u8))
                    {
                        continue;
                    }

                    // draft-alvestrand-rmcat-remb-03 section 2.2: count, 6-bit exponent, 18-bit mantissa, then the SSRCs.
                    int count = packet[16];
                    long mantissa = ((packet[17] & 3) << 16) | (packet[18] << 8) | packet[19];
                    var ssrcs = new uint[count];
                    for (int i = 0; i < count; i++)
                    {
                        ssrcs[i] = BinaryPrimitives.ReadUInt32BigEndian(packet[(20 + (i * 4))..]);
                    }

                    found.Add((mantissa << (packet[17] >> 2), ssrcs));
                }
            }

            return found;
        }

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    [Fact]
    public async Task AHealthyPath_GetsTheHighValue_ForTheMediaStream_AboutEvery200Ms()
    {
        await using Kit kit = Kit.Create();

        await kit.RunAsync(2000);

        List<(long Bitrate, uint[] Ssrcs)> rembs = kit.ReadRembs();
        Assert.InRange(rembs.Count, 9, 12);
        // 50 Mbit/s as the 18-bit mantissa carries it.
        Assert.All(rembs, static r => Assert.Equal(49_999_872, r.Bitrate));
        Assert.All(rembs, static r => Assert.Equal([Wire.PeerSsrc], r.Ssrcs));
        Assert.False(kit.Inner.Transport.Statistics.IsReceiveBandwidthLimited);
    }

    [Fact]
    public async Task AQueueThatGrows_BringsAMeasuredValue_AndTheStatisticsSayLimited()
    {
        await using Kit kit = Kit.Create();
        await kit.RunAsync(1000);
        kit.ReadRembs();

        // Sent every 8 ms, arriving every 10 ms: the queue grows by 2 ms a packet. What arrives is about 830 kbit/s.
        await kit.RunAsync(4000, spacing: 8);

        List<(long Bitrate, uint[] Ssrcs)> rembs = kit.ReadRembs();
        Assert.InRange(rembs[^1].Bitrate, 300_000, 900_000);
        Assert.True(kit.Inner.Transport.Statistics.IsReceiveBandwidthLimited);
        Assert.InRange(kit.Inner.Transport.Statistics.ReceiveBandwidthEstimate!.Value, 300_000, 900_000);
    }

    [Fact]
    public async Task PacketsWithATransportSequenceNumber_GetTransportCc_AndNoRemb()
    {
        await using Kit kit = Kit.Create();

        await kit.RunAsync(1000, numbered: true);

        Assert.Empty(kit.ReadRembs());
        Assert.Null(kit.Inner.Transport.Statistics.ReceiveBandwidthEstimate);
        Assert.Contains(kit.Inner.Path.Sent, static d => Wire.IsRtcp(d) && HasTransportFeedback(d));
    }

    private static bool HasTransportFeedback(byte[] datagram)
    {
        var enumerator = new RtcpCompoundPacketEnumerator(datagram);
        while (enumerator.MoveNext())
        {
            if (enumerator.Current.Packet[1] == 205 && (enumerator.Current.Packet[0] & 0x1F) == 15)
            {
                return true;
            }
        }

        return false;
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task WithoutGoogRembOrTheSendTime_NoRembIsSent(bool remb, bool sendTime)
    {
        await using Kit kit = Kit.Create(remb, sendTime);

        await kit.RunAsync(1000);

        Assert.Empty(kit.ReadRembs());
    }

    [Fact]
    public async Task WithRfc8888_NoRembIsSent()
    {
        await using Kit kit = Kit.Create(also: RtpRtcpFeedback.CongestionControlFeedback);
        Kit plain = kit;

        await plain.RunAsync(1000);

        Assert.Empty(plain.ReadRembs());
    }

    [Fact]
    public async Task AfterTwoSecondsOfNothing_NothingIsRepeated()
    {
        await using Kit kit = Kit.Create();
        await kit.RunAsync(1000);
        for (int i = 0; i < 40; i++)
        {
            await kit.StepAsync(50);
        }

        Assert.NotEmpty(kit.ReadRembs());
        for (int i = 0; i < 60; i++)
        {
            await kit.StepAsync(50);
        }

        Assert.Empty(kit.ReadRembs());
    }

    [Fact]
    public async Task PaddingOnTheRtxStream_IsAProbe_AndTheValueIsRepeatedEvery100Ms()
    {
        await using Kit kit = Kit.Create();
        await kit.RunAsync(1000);
        kit.ReadRembs();

        for (int at = 0; at < 1000; at += 10)
        {
            await kit.StepAsync(10);
            kit.Rtx(kit.Now, original: null);
        }

        Assert.InRange(kit.ReadRembs().Count, 9, 11);
    }

    [Fact]
    public async Task ARetransmissionNobodyAskedFor_IsAProbe()
    {
        await using Kit kit = Kit.Create();
        await kit.RunAsync(1000);
        kit.ReadRembs();

        for (int at = 0; at < 1000; at += 10)
        {
            await kit.StepAsync(10);
            kit.Rtx(kit.Now, original: 1);
        }

        Assert.InRange(kit.ReadRembs().Count, 9, 11);
    }

    [Fact]
    public async Task ARetransmissionANackAskedFor_IsNoProbe()
    {
        await using Kit kit = Kit.Create();
        await kit.RunAsync(1000);
        ushort first = kit.NextSequence;
        kit.Skip(60);
        int waited = 0;
        do
        {
            await kit.RunAsync(10);
            waited += 10;
        }
        while (RepairKit.Nacks(kit.Inner.Path.Sent).Count == 0 && waited < 2000);

        Assert.NotEmpty(RepairKit.Nacks(kit.Inner.Path.Sent));
        kit.ReadRembs();

        // Each answers a number that is asked for, every 10 ms for 600 ms.
        for (int i = 0; i < 60; i++)
        {
            await kit.StepAsync(10);
            kit.Rtx(kit.Now, original: (ushort)(first + i));
        }

        Assert.InRange(kit.ReadRembs().Count, 2, 4);
    }

    // Runs until the transport has asked for what is missing as many times as said.
    private static async Task UntilNackedAsync(Kit kit, int times)
    {
        int waited = 0;
        while (RepairKit.Nacks(kit.Inner.Path.Sent).Count < times && waited < 2000)
        {
            await kit.RunAsync(10);
            waited += 10;
        }

        Assert.True(RepairKit.Nacks(kit.Inner.Path.Sent).Count >= times);
    }

    [Fact]
    public async Task ARetransmissionAskedForTwice_ThatArrivesTwice_IsNoProbeEitherTime()
    {
        await using Kit kit = Kit.Create();
        await kit.RunAsync(1000);
        ushort first = kit.NextSequence;
        kit.Skip(60);
        await UntilNackedAsync(kit, 2);
        kit.ReadRembs();

        // The first copy takes the number off the list; the second one answers the second request.
        for (int i = 0; i < 60; i++)
        {
            await kit.StepAsync(10);
            kit.Rtx(kit.Now, original: (ushort)(first + i));
            kit.Rtx(kit.Now, original: (ushort)(first + i));
        }

        Assert.InRange(kit.ReadRembs().Count, 2, 4);
    }

    [Fact]
    public async Task ARetransmissionThatComesAfterRepairWasStopped_IsNoProbe()
    {
        await using Kit kit = Kit.Create();
        await kit.RunAsync(1000);
        ushort first = kit.NextSequence;
        kit.Skip(60);
        await UntilNackedAsync(kit, 1);
        kit.Inner.Receiver.StopRepairBefore(Wire.PeerSsrc, (ushort)(first + 60));
        kit.ReadRembs();

        for (int i = 0; i < 60; i++)
        {
            await kit.StepAsync(10);
            kit.Rtx(kit.Now, original: (ushort)(first + i));
        }

        Assert.InRange(kit.ReadRembs().Count, 2, 4);
    }

    // While no repair stream is paired, one that carries a number some stream asked for may be that stream's answer.
    [Fact]
    public async Task ARepairStreamOfAnUnknownOriginal_ThatCarriesANumberAnotherStreamAskedFor_IsNoProbe()
    {
        await using Kit kit = Kit.Create(paired: false);
        await kit.RunAsync(1000);
        kit.Other(20_000);
        kit.Other(20_002);
        await UntilNackedAsync(kit, 1);
        kit.ReadRembs();

        for (int i = 0; i < 60; i++)
        {
            await kit.StepAsync(10);
            kit.Rtx(kit.Now, original: 20_001);
        }

        Assert.InRange(kit.ReadRembs().Count, 2, 4);
    }

    [Fact]
    public async Task ARepairStreamOfAKnownOriginal_ThatCarriesANumberOnlyAnotherStreamAskedFor_IsAProbe()
    {
        await using Kit kit = Kit.Create();
        await kit.RunAsync(1000);
        kit.Other(20_000);
        kit.Other(20_002);
        await UntilNackedAsync(kit, 1);
        kit.ReadRembs();

        for (int i = 0; i < 100; i++)
        {
            await kit.StepAsync(10);
            kit.Rtx(kit.Now, original: 20_001);
        }

        Assert.InRange(kit.ReadRembs().Count, 9, 11);
    }

    // Both streams deliver a packet every 20 ms.
    private static async Task BothAsync(Kit kit, int milliseconds)
    {
        for (int at = 0; at < milliseconds; at += 20)
        {
            await kit.RunAsync(20, spacing: 20);
            kit.Other((ushort)(30_000 + (kit.Now.TotalMilliseconds / 20)));
        }
    }

    [Fact]
    public async Task AStreamThatIsSilentForTwoSeconds_IsNoLongerNamed()
    {
        await using Kit kit = Kit.Create();
        await BothAsync(kit, 1000);
        Assert.Equal([Wire.PeerSsrc, OtherSsrc], kit.ReadRembs()[^1].Ssrcs.Order().Reverse());

        await kit.RunAsync(1500);
        Assert.Equal(2, kit.ReadRembs()[^1].Ssrcs.Length);

        await kit.RunAsync(1000);
        Assert.Equal([Wire.PeerSsrc], kit.ReadRembs()[^1].Ssrcs);
    }

    // A server that stopped the video probes with padding on the repair stream, and starts it again only on what is said meanwhile.
    [Fact]
    public async Task WhenOnlyProbePaddingArrives_TheStoppedStreamIsStillNamed()
    {
        await using Kit kit = Kit.Create();
        await kit.RunAsync(1000);
        kit.ReadRembs();

        for (int at = 0; at < 6000; at += 100)
        {
            await kit.StepAsync(100);
            kit.Rtx(kit.Now, original: null);
        }

        List<(long Bitrate, uint[] Ssrcs)> rembs = kit.ReadRembs();
        Assert.InRange(rembs.Count, 55, 61);
        Assert.All(rembs, static r => Assert.Equal([Wire.PeerSsrc], r.Ssrcs));
    }

    // The values the policy settles with go out only when the media stops; padding that probes is not media. In the 7 s after a limit
    // nothing else makes a value rise.
    [Theory]
    [InlineData(true, 6)]
    [InlineData(false, 0)]
    public async Task OnALimitedPath_TheSettlingValuesGoOut_OnlyWhenTheMediaStops_ProbePaddingOrNot(bool stops, int rises)
    {
        await using Kit kit = Kit.Create();
        await kit.RunAsync(1000);
        await kit.RunAsync(4000, spacing: 8);
        Assert.True(kit.Inner.Transport.Statistics.IsReceiveBandwidthLimited);
        await kit.RunAsync(1600);
        kit.ReadRembs();

        for (int at = 0; at < 3000; at += 100)
        {
            if (stops)
            {
                await kit.StepAsync(100);
                kit.Rtx(kit.Now, original: null);
            }
            else
            {
                await kit.RunAsync(100);
            }
        }

        long[] values = [.. kit.ReadRembs().Select(static r => r.Bitrate)];
        Assert.Equal(rises, values.Zip(values.Skip(1)).Count(static pair => pair.Second > pair.First));
    }

    [Fact]
    public async Task AStreamThatSaidBye_IsNoLongerNamed()
    {
        await using Kit kit = Kit.Create();
        await BothAsync(kit, 1000);
        Assert.Equal(2, kit.ReadRembs()[^1].Ssrcs.Length);

        // An empty receiver report and the BYE (RFC 3550 section 6.6).
        byte[] bye = [0x80, 201, 0, 1, 0x0B, 0xAD, 0xCA, 0xFE, .. Wire.Bye(OtherSsrc)];
        kit.Inner.Transport.ProcessDatagram(bye, bye.Length);
        await kit.RunAsync(500);

        Assert.Equal([Wire.PeerSsrc], kit.ReadRembs()[^1].Ssrcs);
    }

    [Fact]
    public async Task ForANewRemote_TheValueIsTheHighOneAgain_AndNothingSaysLimited()
    {
        await using Kit kit = Kit.Create(latching: true);
        await kit.RunAsync(1000);
        await kit.RunAsync(4000, spacing: 8);
        Assert.True(kit.Inner.Transport.Statistics.IsReceiveBandwidthLimited);
        kit.ReadRembs();

        Assert.True(kit.Inner.Transport.UpdateRemote(new IPEndPoint(IPAddress.Loopback, 30000), null));

        Assert.False(kit.Inner.Transport.Statistics.IsReceiveBandwidthLimited);
        Assert.Null(kit.Inner.Transport.Statistics.ReceiveBandwidthEstimate);
        await kit.RunAsync(1000);
        Assert.All(kit.ReadRembs(), static r => Assert.Equal(49_999_872, r.Bitrate));
        Assert.False(kit.Inner.Transport.Statistics.IsReceiveBandwidthLimited);
    }

    // A packet with both a transport-wide number and a send time is the sender's to judge: the estimate here does not take it.
    [Fact]
    public async Task PacketsWithATransportSequenceNumber_AreNoPartOfTheEstimate_AlsoBesideOnesThatAre()
    {
        await using Kit kit = Kit.Create();
        await kit.RunAsync(1000);

        // A queue that grows, seen only on numbered packets.
        await kit.RunAsync(4000, spacing: 8, numbered: true);

        Assert.False(kit.Inner.Transport.Statistics.IsReceiveBandwidthLimited);
        Assert.All(kit.ReadRembs(), static r => Assert.Equal(49_999_872, r.Bitrate));
    }
}

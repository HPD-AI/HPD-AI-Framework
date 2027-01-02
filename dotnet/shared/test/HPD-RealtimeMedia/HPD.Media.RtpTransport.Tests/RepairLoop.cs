#nullable enable

using System.Collections.Concurrent;
using HPD.Media.Tests.Shared;

namespace HPD.Media.RtpTransport.Tests;

/// <summary>
/// Two real transports on one fake clock with real SRTP, joined by a path that delays and loses datagrams (design section 12.2): A sends 20 ms audio, B
/// receives it, and each datagram one sends reaches the other after the one-way delay unless the seeded random loss drops it. Time moves in steps; after each,
/// the egress loops catch up and the datagrams that are due are delivered.
/// </summary>
internal sealed class RepairLoop : IAsyncDisposable
{
    private const uint AMedia = 0xA0A0A0A0;
    private const uint BMedia = 0xB0B0B0B0;

    private readonly CancellationTokenSource stop = new();
    private readonly Random random;
    private readonly List<(long Due, byte[] Datagram, bool ToB)> inflight = [];
    private readonly Dictionary<ushort, long> sentAt = [];
    private readonly HashSet<ushort> lost = [];
    private readonly HashSet<ushort> seenOnWire = [];
    private readonly ConcurrentDictionary<ushort, long> delivered = new();
    private readonly ConcurrentDictionary<ushort, bool> deliveredRecovered = new();
    private readonly Task reader;
    private int aIndex;
    private int bIndex;
    private uint timestamp;

    private RepairLoop(RtpTransport a, RtpTransport b, FakePath aPath, FakePath bPath, RtpSender sender, RtpReceiver receiver, ManualTimeProvider time, TimeSpan oneWay, double mediaLoss, double otherLoss, int seed)
    {
        A = a;
        B = b;
        APath = aPath;
        BPath = bPath;
        Sender = sender;
        Receiver = receiver;
        Time = time;
        OneWay = oneWay;
        MediaLoss = mediaLoss;
        OtherLoss = otherLoss;
        random = new Random(seed);
        reader = ReadAsync();
    }

    public RtpTransport A { get; }

    public RtpTransport B { get; }

    public FakePath APath { get; }

    public FakePath BPath { get; }

    public RtpSender Sender { get; }

    public RtpReceiver Receiver { get; }

    public ManualTimeProvider Time { get; }

    public TimeSpan OneWay { get; }

    /// <summary>Gets the chance that an original media packet is lost on its way to B.</summary>
    public double MediaLoss { get; }

    private bool lossEnabled = true;

    /// <summary>Gets the chance that any other datagram (a retransmission, an RTX packet, RTCP, in either direction) is lost.</summary>
    public double OtherLoss { get; }

    /// <summary>Gets or sets whether every retransmission is lost (a peer that never answers).</summary>
    public bool Blackhole { get; set; }

    /// <summary>Gets or sets whether the path is gone: nothing arrives, either way.</summary>
    public bool Cut { get; set; }

    /// <summary>Gets or sets which original media packets are lost, in place of the random loss, or null.</summary>
    public Func<ushort, bool>? DropOriginal { get; set; }

    public uint RtxSsrc { get; private set; }

    /// <summary>Gets the RTCP datagrams B sent, with the fake time each was sent at, and whether it carried a NACK (the receiver's NACK count rose with it).</summary>
    public List<(long At, bool Nack)> BRtcp { get; } = [];

    private long nacksSeen;

    public int OriginalsSent => sentAt.Count;

    public IReadOnlyCollection<ushort> LostOriginals => lost;

    public IReadOnlyDictionary<ushort, long> SentAt => sentAt;

    public IReadOnlyDictionary<ushort, long> DeliveredAt => delivered;

    public IReadOnlyDictionary<ushort, bool> DeliveredRecovered => deliveredRecovered;

    public static async Task<RepairLoop> CreateAsync(bool rtx, TimeSpan oneWay, double mediaLoss, double otherLoss, int seed, bool reducedSize = false, TimeSpan? repairHorizon = null, Func<RtpTransportOptions, RtpTransportOptions>? configure = null)
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero));
        (RtpKeying aKeys, RtpKeying bKeys) = Keys.Pair();
        var aPath = new FakePath();
        var bPath = new FakePath();
        RtpTransport a = RtpTransport.Create(TransportKit.Options(aPath, time, aKeys, configure));
        RtpTransport b = RtpTransport.Create(TransportKit.Options(bPath, time, bKeys, configure));
        RtpSender sender = a.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Audio, Ssrc = AMedia });
        RtpReceiver aReceiver = a.AddReceiver(new RtpReceiverInit { Kind = RtpMediaKind.Audio });
        RtpSender bSender = b.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Audio, Ssrc = BMedia });
        RtpReceiver receiver = b.AddReceiver(new RtpReceiverInit { Kind = RtpMediaKind.Audio });
        if (repairHorizon is { } horizon)
        {
            receiver.RepairHorizon = horizon;
        }

        a.Apply(new RtpTransportParameters
        {
            HeaderExtensions = Codecs.Standard(),
            ReducedSizeRtcp = reducedSize,
            Senders = [new RtpSenderParameters { Sender = sender, Codec = Codecs.Opus(true), Mid = "0", Rtx = rtx ? new RtpRtxParameters(RepairKit.RtxPayloadType) : null }],
            Receivers = [new RtpReceiverParameters { Receiver = aReceiver, Codecs = [Codecs.Opus(true)], Mid = "0", RemoteSources = [new RtpRemoteSource(BMedia)] }]
        });
        uint rtxSsrc = sender.GetParameters().Encodings[0].RtxSsrc ?? 0;
        b.Apply(new RtpTransportParameters
        {
            HeaderExtensions = Codecs.Standard(),
            ReducedSizeRtcp = reducedSize,
            Senders = [new RtpSenderParameters { Sender = bSender, Codec = Codecs.Opus(true), Mid = "0" }],
            Receivers =
            [
                new RtpReceiverParameters
                {
                    Receiver = receiver,
                    Codecs = rtx ? [Codecs.Opus(true), RepairKit.RtxCodec()] : [Codecs.Opus(true)],
                    Mid = "0",
                    RemoteSources = [new RtpRemoteSource(AMedia, rtx ? rtxSsrc : null)]
                }
            ]
        });
        var loop = new RepairLoop(a, b, aPath, bPath, sender, receiver, time, oneWay, mediaLoss, otherLoss, seed) { RtxSsrc = rtxSsrc };
        sender.SetNextSequenceNumberForTesting(1000);
        await Task.CompletedTask;
        return loop;
    }

    private async Task ReadAsync()
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                RtpIncomingPacket? next = await Receiver.ReadAsync(stop.Token).ConfigureAwait(false);
                if (next is not { } packet)
                {
                    return;
                }

                using (packet)
                {
                    ushort sequence = packet.Header.SequenceNumber;
                    long ticks = packet.ArrivalTime.UtcTicks - Time.GetUtcNow().UtcTicks + Time.GetTimestamp();
                    delivered.TryAdd(sequence, ticks);
                    deliveredRecovered.TryAdd(sequence, packet.IsRecovered);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>
    /// Waits until both transports have done everything the last step of fake time asked of them: both egress loops parked with no wake-up pending, and
    /// no datagram sent for a moment. The quiet check alone can return under load before an egress loop has run, and the next step then stamps its
    /// packets late, which inflates the measured round trip and makes recoveries look slow.
    /// </summary>
    private async Task SettleAsync()
    {
        long started = Environment.TickCount64;
        var spin = new SpinWait();
        while (!(A.EgressIdle && B.EgressIdle))
        {
            spin.SpinOnce(sleep1Threshold: -1);
            if (Environment.TickCount64 - started > 20_000)
            {
                throw new TimeoutException("An egress loop did not park.");
            }
        }

        await RepairKit.SettleAsync(() => APath.SentCount + (long)BPath.SentCount);
    }

    private bool IsRtcp(byte[] datagram) => Wire.IsRtcp(datagram);

    private void Collect()
    {
        long now = Time.GetTimestamp();
        IReadOnlyList<byte[]> sentByA = APath.Sent;
        for (; aIndex < sentByA.Count; aIndex++)
        {
            byte[] datagram = sentByA[aIndex];
            bool drop;
            if (IsRtcp(datagram))
            {
                drop = OtherLoss > 0 && random.NextDouble() < OtherLoss;
            }
            else
            {
                // SRTP leaves the header in the clear: the SSRC and sequence number tell an original from a repeat.
                ushort sequence = Wire.Sequence(datagram);
                uint ssrc = Wire.Ssrc(datagram);
                bool original = ssrc == AMedia && seenOnWire.Add(sequence);
                if (original)
                {
                    sentAt[sequence] = now;
                    drop = lossEnabled && (DropOriginal is { } chosen ? chosen(sequence) : MediaLoss > 0 && random.NextDouble() < MediaLoss);
                    if (drop)
                    {
                        lost.Add(sequence);
                    }
                }
                else
                {
                    drop = Blackhole || (OtherLoss > 0 && random.NextDouble() < OtherLoss);
                }
            }

            if (!drop && !Cut)
            {
                inflight.Add((now + OneWay.Ticks, datagram, true));
            }
        }

        IReadOnlyList<byte[]> sentByB = BPath.Sent;
        for (; bIndex < sentByB.Count; bIndex++)
        {
            if (Wire.IsRtcp(sentByB[bIndex]))
            {
                long nacks = Receiver.Statistics.NacksSent;
                BRtcp.Add((now, nacks > nacksSeen));
                nacksSeen = nacks;
            }

            if (Cut || (OtherLoss > 0 && random.NextDouble() < OtherLoss))
            {
                continue;
            }

            inflight.Add((now + OneWay.Ticks, sentByB[bIndex], false));
        }
    }

    /// <summary>Moves fake time by <paramref name="step"/>, lets the egress loops catch up, and delivers what is due.</summary>
    public async Task StepAsync(TimeSpan step)
    {
        Time.Advance(step);
        await SettleAsync();
        Collect();
        long now = Time.GetTimestamp();
        List<(long Due, byte[] Datagram, bool ToB)> due = [.. inflight.Where(d => d.Due <= now).OrderBy(static d => d.Due)];
        inflight.RemoveAll(d => d.Due <= now);
        foreach ((long _, byte[] datagram, bool toB) in due)
        {
            byte[] copy = datagram.ToArray();
            (toB ? B : A).ProcessDatagram(copy, copy.Length);
        }

        if (due.Count > 0)
        {
            await SettleAsync();
            Collect();
        }
    }

    /// <summary>Sends one 20 ms audio packet on A, at the current fake time.</summary>
    public async Task SendMediaAsync()
    {
        Sender.Send(0, new RtpOutgoingPayload { Payload = new byte[60], Timestamp = timestamp += 960 });
        await SettleAsync();
        Collect();
    }

    /// <summary>Runs <paramref name="packets"/> packets, one every 20 ms, in steps of <paramref name="step"/>, then lets the last repairs finish.</summary>
    public async Task RunAsync(int packets, TimeSpan step, TimeSpan drain)
    {
        int perPacket = (int)(TimeSpan.FromMilliseconds(20) / step);
        for (int i = 0; i < packets; i++)
        {
            await SendMediaAsync();
            for (int s = 0; s < perPacket; s++)
            {
                await StepAsync(step);
            }
        }

        // Two more packets that are never lost: a loss at the very end of a stream is seen only by the packet that follows it.
        lossEnabled = false;
        for (int i = 0; i < 2; i++)
        {
            await SendMediaAsync();
            for (int s = 0; s < perPacket; s++)
            {
                await StepAsync(step);
            }
        }

        int drainSteps = (int)(drain / step);
        for (int s = 0; s < drainSteps; s++)
        {
            await StepAsync(step);
        }
    }

    /// <summary>Recovery times, in milliseconds from the send of each original that was lost on the way to B; null for one never delivered.</summary>
    public List<double?> RecoveryTimes()
    {
        var times = new List<double?>();
        foreach (ushort sequence in lost.OrderBy(static s => s))
        {
            times.Add(delivered.TryGetValue(sequence, out long at) ? (at - sentAt[sequence]) * 1000.0 / TimeSpan.TicksPerSecond : null);
        }

        return times;
    }

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();
        try
        {
            await reader;
        }
        catch (OperationCanceledException)
        {
        }

        await A.DisposeAsync();
        await B.DisposeAsync();
        stop.Dispose();
    }
}

#nullable enable

using System.Buffers.Binary;

namespace HPD.Media.Sctp.Tests;

/// <summary>
/// Two associations of this stack over the deterministic network simulator, with property checks: reliable channels
/// deliver every message exactly once (in order when ordered), lossy ones never retransmit and FORWARD TSN keeps the
/// association moving, lifetimes are honored, large messages survive fragmentation, and back-pressure holds.
/// </summary>
public sealed class SctpSimulationTests
{
    private static readonly TimeSpan Long = TimeSpan.FromMinutes(20);

    public static TheoryData<int, double> LossMatrix()
    {
        var data = new TheoryData<int, double>();
        foreach (double loss in new[] { 0.0, 0.05, 0.15, 0.30 })
        {
            foreach (int seed in new[] { 11, 23, 37 })
            {
                data.Add(seed, loss);
            }
        }

        return data;
    }

    private static Func<SctpAssociationOptions, SctpAssociationOptions> Fast => o => o with { RtoMin = TimeSpan.FromMilliseconds(400), RemoteMaxMessageSize = 262144 };

    private static NetworkConditions Lossy(double loss) => new()
    {
        Loss = loss,
        Duplication = loss / 3,
        Reordering = loss,
        Delay = TimeSpan.FromMilliseconds(15),
        ReorderSpread = TimeSpan.FromMilliseconds(40)
    };

    internal static byte[] Message(int index, int size)
    {
        size = Math.Max(size, 8);
        byte[] message = new byte[size];
        BinaryPrimitives.WriteInt32BigEndian(message, index);
        BinaryPrimitives.WriteInt32BigEndian(message.AsSpan(4), size);
        for (int i = 8; i < size; i++)
        {
            message[i] = (byte)(index + i);
        }

        return message;
    }

    internal static int Check(ReadOnlyMemory<byte> data)
    {
        ReadOnlySpan<byte> span = data.Span;
        int index = BinaryPrimitives.ReadInt32BigEndian(span);
        Assert.Equal(BinaryPrimitives.ReadInt32BigEndian(span[4..]), span.Length);
        for (int i = 8; i < span.Length; i++)
        {
            Assert.Equal((byte)(index + i), span[i]);
        }

        return index;
    }

    private static void Drain(DataChannel channel, List<int> into)
    {
        while (channel.TryRead(out DataChannelMessage message))
        {
            into.Add(Check(message.Data));
        }
    }

    [Theory]
    [MemberData(nameof(LossMatrix))]
    public void ReliableOrdered_DeliversEveryMessageOnceInOrder_BothWays(int seed, double loss)
    {
        var sim = new SctpSimulator(seed, Lossy(loss), Fast);
        sim.Start();
        DataChannel a = SctpAssociationStateTests.Open(sim.A.Association, 100);
        DataChannel b = SctpAssociationStateTests.Open(sim.B.Association, 100);
        var random = new Random(seed);
        const int Count = 200;
        for (int i = 0; i < Count; i++)
        {
            Assert.True(a.SendAsync(Message(i, random.Next(1, 4000))).IsCompletedSuccessfully);
            Assert.True(b.SendAsync(Message(i, random.Next(1, 4000))).IsCompletedSuccessfully);
        }

        var atA = new List<int>();
        var atB = new List<int>();
        Assert.True(sim.RunUntil(() =>
        {
            Drain(a, atA);
            Drain(b, atB);
            return atA.Count >= Count && atB.Count >= Count;
        }, Long), $"A got {atA.Count}, B got {atB.Count}; A {sim.A.Association.State} {sim.A.Association.CloseReason}");
        sim.Run(TimeSpan.FromSeconds(5));
        Drain(a, atA);
        Drain(b, atB);
        Assert.Equal(Enumerable.Range(0, Count), atA);
        Assert.Equal(Enumerable.Range(0, Count), atB);
        if (loss == 0)
        {
            Assert.Equal(0, sim.A.Association.RetransmittedChunks);
            Assert.Equal(0, sim.B.Association.RetransmittedChunks);
        }
    }

    [Theory]
    [MemberData(nameof(LossMatrix))]
    public void ReliableUnordered_DeliversEveryMessageExactlyOnce(int seed, double loss)
    {
        var sim = new SctpSimulator(seed, Lossy(loss), Fast);
        sim.Start();
        DataChannel a = SctpAssociationStateTests.Open(sim.A.Association, 7, o => o with { Ordered = false });
        DataChannel b = SctpAssociationStateTests.Open(sim.B.Association, 7, o => o with { Ordered = false });
        var random = new Random(seed);
        const int Count = 200;
        for (int i = 0; i < Count; i++)
        {
            Assert.True(a.SendAsync(Message(i, random.Next(1, 3000))).IsCompletedSuccessfully);
        }

        var received = new List<int>();
        Assert.True(sim.RunUntil(() =>
        {
            Drain(b, received);
            return received.Count >= Count;
        }, Long));
        sim.Run(TimeSpan.FromSeconds(5));
        Drain(b, received);
        Assert.Equal(Enumerable.Range(0, Count), received.Order());
        if (loss > 0.1)
        {
            // With reordering on the wire, unordered delivery does not wait for gaps.
            Assert.NotEqual(Enumerable.Range(0, Count), received);
        }
    }

    [Theory]
    [InlineData(41, 0.10)]
    [InlineData(42, 0.20)]
    [InlineData(43, 0.30)]
    public void LossyNoRetransmits_NeverRetransmitsAndForwardTsnKeepsTheAssociationMoving(int seed, double loss)
    {
        var sim = new SctpSimulator(seed, Lossy(loss), Fast);
        sim.Start();
        DataChannel a = SctpAssociationStateTests.Open(sim.A.Association, 101, o => o with { Ordered = false, MaxRetransmits = 0 });
        DataChannel b = SctpAssociationStateTests.Open(sim.B.Association, 101, o => o with { Ordered = false, MaxRetransmits = 0 });
        sim.Establish();
        var random = new Random(seed);
        var received = new List<int>();
        const int Count = 300;
        for (int i = 0; i < Count; i++)
        {
            _ = a.SendAsync(Message(i, random.Next(1, 2500)));
            sim.RunUntil(() =>
            {
                Drain(b, received);
                return false;
            }, TimeSpan.FromMilliseconds(2));
        }

        // Every TSN the sender used is eventually behind the receiver's cumulative ack: lost ones were skipped.
        Assert.True(sim.RunUntil(() =>
        {
            Drain(b, received);
            return sim.B.Association.ReceivedCumulativeTsn == sim.A.Association.NextTsn - 1 &&
                sim.A.Association.CumulativeAckPoint == sim.A.Association.NextTsn - 1;
        }, Long), $"B cum {sim.B.Association.ReceivedCumulativeTsn}, A next {sim.A.Association.NextTsn}, A cum ack {sim.A.Association.CumulativeAckPoint}, A {sim.A.Association.State} {sim.A.Association.CloseReason}, flight {sim.A.Association.FlightSize}");
        Assert.Equal(0, sim.A.Association.RetransmittedChunks);
        Assert.Equal(received.Count, received.Distinct().Count());
        Assert.All(received, index => Assert.InRange(index, 0, Count - 1));
        Assert.True(received.Count > Count / 3, $"Only {received.Count} of {Count} arrived.");
        if (loss > 0)
        {
            Assert.True(Packets.Count(sim.A.Sent, SctpChunkType.ForwardTsn) > 0);
            Assert.True(a.DroppedSentMessages > 0);
        }

        // A reliable channel on the same association still works afterwards.
        DataChannel ra = SctpAssociationStateTests.Open(sim.A.Association, 100);
        DataChannel rb = SctpAssociationStateTests.Open(sim.B.Association, 100);
        _ = ra.SendAsync(Message(9999, 50));
        var reliable = new List<int>();
        Assert.True(sim.RunUntil(() =>
        {
            Drain(rb, reliable);
            return reliable.Count == 1;
        }, Long));
    }

    [Theory]
    [InlineData(51, 0.2)]
    [InlineData(52, 0.3)]
    public void MaxPacketLifeTime_NothingIsTransmittedPastItsLifetime(int seed, double loss)
    {
        NetworkConditions conditions = Lossy(loss);
        var sim = new SctpSimulator(seed, conditions, Fast);
        sim.Start();
        TimeSpan lifetime = TimeSpan.FromMilliseconds(300);
        DataChannel a = SctpAssociationStateTests.Open(sim.A.Association, 102, o => o with { MaxPacketLifeTime = lifetime });
        DataChannel b = SctpAssociationStateTests.Open(sim.B.Association, 102, o => o with { MaxPacketLifeTime = lifetime });
        sim.Establish();
        int firstDataPacket = sim.A.Sent.Count;
        var sentAt = new Dictionary<int, long>();
        var delivered = new List<int>();
        var random = new Random(seed);
        for (int i = 0; i < 200; i++)
        {
            sentAt[i] = sim.Time.GetTimestamp();
            _ = a.SendAsync(Message(i, random.Next(8, 3000)));
            sim.RunUntil(() =>
            {
                Drain(b, delivered);
                return false;
            }, TimeSpan.FromMilliseconds(25));
        }

        Assert.True(sim.RunUntil(() =>
        {
            Drain(b, delivered);
            return sim.B.Association.ReceivedCumulativeTsn == sim.A.Association.NextTsn - 1;
        }, Long), "FORWARD TSN never moved the receiver past every abandoned message.");

        // Every transmission of a message's chunks, first or repeated, happened within its lifetime.
        var messageOfTsn = new Dictionary<uint, int>();
        int currentMessage = -1;
        int checkedChunks = 0;
        for (int p = firstDataPacket; p < sim.A.Sent.Count; p++)
        {
            foreach ((byte type, byte flags, byte[] value) in Packets.Chunks(sim.A.Sent[p]))
            {
                if (type != (byte)SctpChunkType.Data)
                {
                    continue;
                }

                uint tsn = BinaryPrimitives.ReadUInt32BigEndian(value);
                if (!messageOfTsn.TryGetValue(tsn, out int index))
                {
                    if ((flags & DataChunkView.FlagBeginning) != 0)
                    {
                        currentMessage = BinaryPrimitives.ReadInt32BigEndian(value.AsSpan(12));
                    }

                    index = currentMessage;
                    messageOfTsn[tsn] = index;
                }

                long age = sim.A.SentTimes[p] - sentAt[index];
                Assert.True(age <= lifetime.Ticks, $"A chunk of message {index} went out {TimeSpan.FromTicks(age).TotalMilliseconds} ms after it was queued.");
                checkedChunks++;
            }
        }

        Assert.True(checkedChunks > 50, $"Only {checkedChunks} chunks were sent.");
        Assert.NotEmpty(delivered);
        Assert.Equal(delivered.Count, delivered.Distinct().Count());

        // Ordered with skips: indexes only increase.
        Assert.Equal(delivered.Order(), delivered);
        // A message abandoned after its last chunk went out may still arrive, so the two can overlap.
        Assert.True(a.DroppedSentMessages + delivered.Count >= 200, $"{a.DroppedSentMessages} abandoned + {delivered.Count} delivered");
    }

    [Theory]
    [InlineData(61, 0.0)]
    [InlineData(62, 0.05)]
    public void LargeMessages_UpToTheMaximum_SurviveFragmentation(int seed, double loss)
    {
        var sim = new SctpSimulator(seed, Lossy(loss), Fast);
        sim.Start();
        DataChannel a = SctpAssociationStateTests.Open(sim.A.Association, 100);
        DataChannel b = SctpAssociationStateTests.Open(sim.B.Association, 100);
        sim.Establish();
        int[] sizes = [262144, 65536, 1, 150000, 262144, 1199, 1200, 1201, 100000, 262144];
        var received = new List<int>();
        for (int i = 0; i < sizes.Length; i++)
        {
            Assert.True(sim.RunUntil(() =>
            {
                Drain(b, received);
                return a.BufferedAmount <= a.BufferedAmountHighWater;
            }, Long));
            Assert.True(a.SendAsync(Message(i, sizes[i])).IsCompletedSuccessfully);
        }

        Assert.True(sim.RunUntil(() =>
        {
            Drain(b, received);
            return received.Count == sizes.Length;
        }, Long));
        Assert.Equal(Enumerable.Range(0, sizes.Length), received);
        Assert.Throws<ArgumentException>(() => a.SendAsync(new byte[262145]).AsTask().GetAwaiter().GetResult());
    }

    [Fact]
    public void AMessageLargerThanThisSideAccepts_IsDroppedAndTheStreamGoesOn()
    {
        var sim = new SctpSimulator(63, configure: o => o with { MaxMessageSize = 4000, RemoteMaxMessageSize = 0 });
        sim.Start();
        DataChannel a = SctpAssociationStateTests.Open(sim.A.Association, 100);
        DataChannel b = SctpAssociationStateTests.Open(sim.B.Association, 100);
        sim.Establish();
        _ = a.SendAsync(Message(0, 100));
        _ = a.SendAsync(Message(1, 5000));
        _ = a.SendAsync(Message(2, 100));
        var received = new List<int>();
        Assert.True(sim.RunUntil(() =>
        {
            Drain(b, received);
            return received.Count == 2;
        }, Long));
        Assert.Equal([0, 2], received);
        Assert.Equal(1, b.DroppedReceivedMessages);
        Assert.Equal(0, sim.B.Association.ReceiveBufferedBytes);
    }

    [Fact]
    public async Task ReliableSend_WaitsAboveHighWater_AndReceiverBackPressureClosesTheWindow()
    {
        var sim = new SctpSimulator(71, configure: o => o with { ReceiveBufferSize = 64 * 1024 });
        sim.Start();
        DataChannel a = SctpAssociationStateTests.Open(sim.A.Association, 100, o => o with { BufferedAmountHighWater = 16 * 1024 });
        DataChannel b = SctpAssociationStateTests.Open(sim.B.Association, 100, o => o with { ReceiveCapacity = 8 });
        sim.Establish();

        ValueTask pending = default;
        int sent = 0;
        while (true)
        {
            ValueTask send = a.SendAsync(Message(sent++, 4000));
            if (!send.IsCompleted)
            {
                pending = send;
                break;
            }

            sim.Run(TimeSpan.FromMilliseconds(50));
            Assert.True(sent < 500, "The sender never had to wait.");
        }

        Assert.True(a.BufferedAmount > a.BufferedAmountHighWater);
        Assert.Equal(0, sim.B.Association.CurrentReceiveWindow);
        Assert.True(b.Reader.Count >= 8);
        sim.Run(TimeSpan.FromSeconds(5));
        Assert.False(pending.IsCompleted);

        var received = new List<int>();
        // Reading lets the sender's buffer fall to its limit, which releases the waiting send. The send then finishes on a pool
        // thread, so it is awaited, not polled: 20 minutes of simulated time pass in well under a second of real time.
        Assert.True(sim.RunUntil(() =>
        {
            Drain(b, received);
            return pending.IsCompleted || a.BufferedAmount <= a.BufferedAmountHighWater;
        }, Long));
        await pending.AsTask().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(sim.RunUntil(() =>
        {
            Drain(b, received);
            return received.Count == sent;
        }, Long));
        Assert.Equal(Enumerable.Range(0, sent), received);
        Assert.Equal(0, b.DroppedReceivedMessages);
    }

    [Fact]
    public void LossySend_DropsTheOldestUnsentMessage()
    {
        var sim = new SctpSimulator(72);
        DataChannel a = SctpAssociationStateTests.Open(sim.A.Association, 101, o => o with { Ordered = false, MaxRetransmits = 0, BufferedAmountHighWater = 1000 });
        DataChannel b = SctpAssociationStateTests.Open(sim.B.Association, 101, o => o with { Ordered = false, MaxRetransmits = 0 });
        for (int i = 0; i < 10; i++)
        {
            Assert.True(a.SendAsync(Message(i, 300)).IsCompletedSuccessfully);
        }

        Assert.Equal(900, a.BufferedAmount);
        Assert.Equal(7, a.DroppedSentMessages);
        sim.Start();
        var received = new List<int>();
        Assert.True(sim.RunUntil(() =>
        {
            Drain(b, received);
            return received.Count == 3;
        }, Long));
        Assert.Equal([7, 8, 9], received.Order());
    }

    [Fact]
    public void LossyReceive_DropsTheOldestUnreadMessage()
    {
        var sim = new SctpSimulator(73);
        sim.Start();
        DataChannel a = SctpAssociationStateTests.Open(sim.A.Association, 101, o => o with { MaxRetransmits = 0 });
        DataChannel b = SctpAssociationStateTests.Open(sim.B.Association, 101, o => o with { MaxRetransmits = 0, ReceiveCapacity = 4 });
        sim.Establish();
        for (int i = 0; i < 20; i++)
        {
            _ = a.SendAsync(Message(i, 64));
        }

        Assert.True(sim.RunUntil(() => b.DroppedReceivedMessages == 16, Long));
        var received = new List<int>();
        Drain(b, received);
        Assert.Equal([16, 17, 18, 19], received);
        Assert.Equal(0, sim.B.Association.ReceiveBufferedBytes);
    }

    [Theory]
    [InlineData(81, 0.0)]
    [InlineData(82, 0.2)]
    public async Task Close_ResetsTheStreamOnBothSides_AndTheIdIsReusable(int seed, double loss)
    {
        var sim = new SctpSimulator(seed, Lossy(loss), Fast);
        sim.Start();
        DataChannel a = SctpAssociationStateTests.Open(sim.A.Association, 5);
        DataChannel b = SctpAssociationStateTests.Open(sim.B.Association, 5);
        sim.Establish();
        for (int i = 0; i < 3; i++)
        {
            _ = a.SendAsync(Message(i, 2000));
        }

        Task closing = a.CloseAsync();
        Assert.Equal(DataChannelState.Closing, a.State);
        await Assert.ThrowsAsync<InvalidOperationException>(() => a.SendAsync(new byte[1]).AsTask());
        var received = new List<int>();
        Assert.True(sim.RunUntil(() =>
        {
            Drain(b, received);
            return a.State == DataChannelState.Closed && b.State == DataChannelState.Closed;
        }, Long), $"A {a.State}, B {b.State}");
        Assert.True(closing.IsCompletedSuccessfully);
        Drain(b, received);
        Assert.Equal([0, 1, 2], received);
        Assert.True(b.Reader.Completion.IsCompleted);
        Assert.True(Packets.Count(sim.A.Sent, SctpChunkType.ReConfig) >= 1);
        Assert.True(Packets.Count(sim.B.Sent, SctpChunkType.ReConfig) >= 1);

        // The id is free again on both sides, and its sequence numbers start over.
        DataChannel a2 = SctpAssociationStateTests.Open(sim.A.Association, 5);
        DataChannel b2 = SctpAssociationStateTests.Open(sim.B.Association, 5);
        _ = a2.SendAsync(Message(10, 10));
        _ = b2.SendAsync(Message(20, 10));
        var atA = new List<int>();
        var atB = new List<int>();
        Assert.True(sim.RunUntil(() =>
        {
            Drain(a2, atA);
            Drain(b2, atB);
            return atA.Count == 1 && atB.Count == 1;
        }, Long));
        Assert.Equal([20], atA);
        Assert.Equal([10], atB);
    }

    [Fact]
    public void Congestion_WindowGrowsWithoutLoss_CollapsesOnTimeout_AndHalvesOnFastRetransmit()
    {
        bool blackout = false;
        int dataPackets = 0;
        var sim = new SctpSimulator(91, new NetworkConditions
        {
            Drop = (from, packet) =>
            {
                if (blackout)
                {
                    return true;
                }

                // Drop exactly the 40th DATA packet A sends: three later SACKs report the gap.
                return from.Name == "A" && Packets.Has(packet, SctpChunkType.Data) && ++dataPackets == 40;
            }
        }, Fast);
        sim.Start();
        DataChannel a = SctpAssociationStateTests.Open(sim.A.Association, 100);
        DataChannel b = SctpAssociationStateTests.Open(sim.B.Association, 100);
        sim.Establish();
        long initial = sim.A.Association.CongestionWindow;
        for (int i = 0; i < 300; i++)
        {
            _ = a.SendAsync(Message(i, 1100));
        }

        var received = new List<int>();
        Assert.True(sim.RunUntil(() =>
        {
            Drain(b, received);
            return received.Count == 300;
        }, Long));
        Assert.True(sim.A.Association.FastRetransmitCount >= 1);
        Assert.Equal(0, sim.A.Association.TimeoutCount);
        Assert.True(sim.A.Association.CongestionWindow > initial, $"cwnd {sim.A.Association.CongestionWindow} vs initial {initial}");

        long before = sim.A.Association.CongestionWindow;
        blackout = true;
        for (int i = 300; i < 320; i++)
        {
            _ = a.SendAsync(Message(i, 1100));
        }

        Assert.True(sim.RunUntil(() => sim.A.Association.TimeoutCount >= 1, Long));
        Assert.Equal(sim.A.Association.PacketSize, sim.A.Association.CongestionWindow);
        Assert.True(sim.A.Association.SlowStartThreshold >= 4L * sim.A.Association.PacketSize);
        // A SACK already on its way when the blackout started may still grow the window by one packet.
        Assert.True(sim.A.Association.SlowStartThreshold <= Math.Max((before + sim.A.Association.PacketSize) / 2, 4L * sim.A.Association.PacketSize),
            $"ssthresh {sim.A.Association.SlowStartThreshold}, cwnd before {before}, packet {sim.A.Association.PacketSize}");
        Assert.True(sim.A.Association.RetransmissionTimeout >= TimeSpan.FromMilliseconds(400));
        blackout = false;
        Assert.True(sim.RunUntil(() =>
        {
            Drain(b, received);
            return received.Count == 320;
        }, Long));
        Assert.Equal(Enumerable.Range(0, 320), received);

        sim.A.Association.OnPathChanged();
        Assert.Equal(initial, sim.A.Association.CongestionWindow);
    }

    [Fact]
    public void Streams_AreServedRoundRobin()
    {
        var sim = new SctpSimulator(92);
        sim.Start();
        DataChannel a1 = SctpAssociationStateTests.Open(sim.A.Association, 1);
        DataChannel a2 = SctpAssociationStateTests.Open(sim.A.Association, 2);
        DataChannel b1 = SctpAssociationStateTests.Open(sim.B.Association, 1);
        DataChannel b2 = SctpAssociationStateTests.Open(sim.B.Association, 2);
        for (int i = 0; i < 40; i++)
        {
            _ = a1.SendAsync(Message(i, 1000));
        }

        for (int i = 0; i < 40; i++)
        {
            _ = a2.SendAsync(Message(100 + i, 1000));
        }

        var order = new List<int>();
        Assert.True(sim.RunUntil(() =>
        {
            Drain(b1, order);
            Drain(b2, order);
            return order.Count == 80;
        }, Long));
        int firstOfTwo = order.FindIndex(index => index >= 100);
        Assert.InRange(firstOfTwo, 0, 5);

        // The TSN order on the wire alternates between the streams.
        var streams = sim.A.Sent.SelectMany(Packets.Chunks).Where(c => c.Type == 0).Select(c => BinaryPrimitives.ReadUInt16BigEndian(c.Value.AsSpan(4))).Take(20).ToList();
        Assert.True(streams.Zip(streams.Skip(1)).Count(pair => pair.First != pair.Second) >= 15);
    }

    [Fact]
    public void EmptyMessages_UseTheEmptyPpids()
    {
        var sim = new SctpSimulator(93);
        sim.Start();
        DataChannel a = SctpAssociationStateTests.Open(sim.A.Association, 3);
        DataChannel b = SctpAssociationStateTests.Open(sim.B.Association, 3);
        sim.Establish();
        _ = a.SendAsync(ReadOnlyMemory<byte>.Empty, DataChannelMessageKind.Text);
        _ = a.SendAsync(ReadOnlyMemory<byte>.Empty, DataChannelMessageKind.Binary);
        _ = a.SendAsync("hé");
        Assert.True(sim.RunUntil(() => b.Reader.Count == 3, Long));
        Assert.True(b.TryRead(out DataChannelMessage first));
        Assert.True(b.TryRead(out DataChannelMessage second));
        Assert.True(b.TryRead(out DataChannelMessage third));
        Assert.Equal(DataChannelMessageKind.Text, first.Kind);
        Assert.True(first.Data.IsEmpty);
        Assert.Equal(DataChannelMessageKind.Binary, second.Kind);
        Assert.True(second.Data.IsEmpty);
        Assert.Equal("hé", third.GetText());
        uint[] ppids = sim.A.Sent.SelectMany(Packets.Chunks).Where(c => c.Type == 0).Select(c => BinaryPrimitives.ReadUInt32BigEndian(c.Value.AsSpan(8))).ToArray();
        Assert.Equal([56u, 57u, 51u], ppids);
        Assert.Equal(0, sim.B.Association.ReceiveBufferedBytes);
    }

    [Fact]
    public void Duplicates_AreReportedInSacks()
    {
        var sim = new SctpSimulator(94, new NetworkConditions { Duplication = 0.5 });
        sim.Start();
        DataChannel a = SctpAssociationStateTests.Open(sim.A.Association, 3);
        DataChannel b = SctpAssociationStateTests.Open(sim.B.Association, 3);
        for (int i = 0; i < 50; i++)
        {
            _ = a.SendAsync(Message(i, 100));
        }

        var received = new List<int>();
        Assert.True(sim.RunUntil(() =>
        {
            Drain(b, received);
            return received.Count == 50;
        }, Long));
        sim.Run(TimeSpan.FromSeconds(1));
        Assert.Equal(Enumerable.Range(0, 50), received);
        bool reported = sim.B.Sent.SelectMany(Packets.Chunks)
            .Where(c => c.Type == (byte)SctpChunkType.Sack)
            .Any(c => BinaryPrimitives.ReadUInt16BigEndian(c.Value.AsSpan(10)) > 0);
        Assert.True(reported);
    }

    [Fact]
    public void TheSimulation_IsDeterministicForASeed()
    {
        static (long, string) RunOnce()
        {
            var sim = new SctpSimulator(95, new NetworkConditions { Loss = 0.2, Reordering = 0.2, Duplication = 0.05 }, o => o with { RtoMin = TimeSpan.FromMilliseconds(400) });
            sim.Start();
            DataChannel a = SctpAssociationStateTests.Open(sim.A.Association, 100);
            DataChannel b = SctpAssociationStateTests.Open(sim.B.Association, 100);
            for (int i = 0; i < 50; i++)
            {
                _ = a.SendAsync(Message(i, 1500));
            }

            var received = new List<int>();
            sim.RunUntil(() =>
            {
                Drain(b, received);
                return received.Count == 50;
            }, Long);
            return (sim.PacketsSent, string.Join(',', received));
        }

        // Tags, initial TSNs and cookie keys are random, so the bytes differ; the packet counts and delivery do not.
        Assert.Equal(RunOnce(), RunOnce());
    }
}

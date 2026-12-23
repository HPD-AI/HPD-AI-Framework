#nullable enable

using HPD.Media.Tests.Shared;

namespace HPD.Media.Sctp.Tests;

/// <summary>What the simulated network does to packets.</summary>
internal sealed record NetworkConditions
{
    public double Loss { get; init; }

    public double Duplication { get; init; }

    public double Reordering { get; init; }

    public TimeSpan Delay { get; init; } = TimeSpan.FromMilliseconds(10);

    /// <summary>Gets the most a reordered packet is held back beyond <see cref="Delay"/>.</summary>
    public TimeSpan ReorderSpread { get; init; } = TimeSpan.FromMilliseconds(30);

    /// <summary>Gets a filter that drops a packet when it returns true (in addition to random loss).</summary>
    public Func<SimulatedEndpoint, byte[], bool>? Drop { get; init; }
}

/// <summary>
/// A deterministic network between two associations: a seeded random source decides loss, duplication and reordering,
/// a manual clock moves time, and packets are delivered in due order on the test's thread.
/// </summary>
internal sealed class SctpSimulator
{
    private readonly PriorityQueue<(SimulatedEndpoint Target, byte[] Packet), (long Due, long Sequence)> inFlight = new();
    private readonly Random random;

    // An association transmits from the thread that calls it: a send that waited for buffer room resumes on a pool thread, while the
    // test's thread may still be delivering. The network's own state is guarded; associations are never called under this lock.
    private readonly object gate = new();
    private long sequence;

    public SctpSimulator(int seed, NetworkConditions? conditions = null, Func<SctpAssociationOptions, SctpAssociationOptions>? configure = null)
    {
        random = new Random(seed);
        Conditions = conditions ?? new NetworkConditions();
        Time = new ManualTimeProvider(new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero));
        SctpAssociationOptions options = new() { TimeProvider = Time };
        options = configure?.Invoke(options) ?? options;
        A = new SimulatedEndpoint(this, "A", new SctpAssociation(options));
        B = new SimulatedEndpoint(this, "B", new SctpAssociation(options));
        A.Peer = B;
        B.Peer = A;
    }

    public ManualTimeProvider Time { get; }

    public NetworkConditions Conditions { get; set; }

    public SimulatedEndpoint A { get; }

    public SimulatedEndpoint B { get; }

    public long PacketsSent { get; private set; }

    public long PacketsDelivered { get; private set; }

    /// <summary>Starts both sides: both initiate by default, as WebRTC stacks do.</summary>
    public void Start(bool aInitiates = true, bool bInitiates = true, int? packetSize = null)
    {
        A.Association.StartForTesting(A, aInitiates, packetSize);
        B.Association.StartForTesting(B, bInitiates, packetSize);
    }

    /// <summary>Moves time in 1 ms steps, delivering due packets, until the condition holds or the time runs out.</summary>
    public bool RunUntil(Func<bool> condition, TimeSpan limit)
    {
        TimeSpan step = TimeSpan.FromMilliseconds(1);
        for (TimeSpan elapsed = TimeSpan.Zero; elapsed <= limit; elapsed += step)
        {
            DeliverDue();
            if (condition())
            {
                return true;
            }

            Time.Advance(step);
        }

        DeliverDue();
        return condition();
    }

    public void Run(TimeSpan duration) => RunUntil(static () => false, duration);

    public void Establish(TimeSpan? limit = null)
    {
        Assert.True(
            RunUntil(() => A.Association.State == SctpAssociationState.Established && B.Association.State == SctpAssociationState.Established, limit ?? TimeSpan.FromSeconds(30)),
            $"Not established: A {A.Association.State} ({A.Association.CloseReason}), B {B.Association.State} ({B.Association.CloseReason}).");
    }

    internal void Transmit(SimulatedEndpoint from, ReadOnlySpan<byte> packet)
    {
        lock (gate)
        {
            PacketsSent++;
            from.Sent.Add(packet.ToArray());
            from.SentTimes.Add(Time.GetTimestamp());
            SimulatedEndpoint target = from.Peer!;
            if (Conditions.Drop?.Invoke(from, packet.ToArray()) == true || random.NextDouble() < Conditions.Loss)
            {
                return;
            }

            int copies = random.NextDouble() < Conditions.Duplication ? 2 : 1;
            for (int i = 0; i < copies; i++)
            {
                TimeSpan delay = Conditions.Delay;
                if (random.NextDouble() < Conditions.Reordering)
                {
                    delay += TimeSpan.FromTicks((long)(random.NextDouble() * Conditions.ReorderSpread.Ticks));
                }

                inFlight.Enqueue((target, packet.ToArray()), (Time.GetTimestamp() + delay.Ticks, sequence++));
            }
        }
    }

    /// <summary>Puts a crafted packet on the wire towards an endpoint, after the usual delay.</summary>
    public void Inject(SimulatedEndpoint target, byte[] packet)
    {
        lock (gate)
        {
            inFlight.Enqueue((target, packet), (Time.GetTimestamp() + Conditions.Delay.Ticks, sequence++));
        }
    }

    private void DeliverDue()
    {
        long now = Time.GetTimestamp();
        while (true)
        {
            (SimulatedEndpoint Target, byte[] Packet) next;
            lock (gate)
            {
                if (!inFlight.TryPeek(out next, out (long Due, long Sequence) priority) || priority.Due > now)
                {
                    return;
                }

                inFlight.Dequeue();
                PacketsDelivered++;
                next.Target.Received.Add(next.Packet);
            }

            next.Target.Association.HandlePacket(next.Packet);
        }
    }
}

/// <summary>One side of the simulation: its association, and the packets it sent and received.</summary>
internal sealed class SimulatedEndpoint(SctpSimulator network, string name, SctpAssociation association) : ISctpPacketSink
{
    public string Name { get; } = name;

    public SctpAssociation Association { get; } = association;

    public SimulatedEndpoint? Peer { get; set; }

    public List<byte[]> Sent { get; } = [];

    /// <summary>Gets when each packet of <see cref="Sent"/> went out (manual clock ticks).</summary>
    public List<long> SentTimes { get; } = [];

    public List<byte[]> Received { get; } = [];

    /// <summary>Gets or sets a value indicating whether outgoing packets are captured only (not put on the network).</summary>
    public bool Muted { get; set; }

    public void Send(ReadOnlySpan<byte> packet)
    {
        if (Muted)
        {
            Sent.Add(packet.ToArray());
            SentTimes.Add(network.Time.GetTimestamp());
            return;
        }

        network.Transmit(this, packet);
    }

    public override string ToString() => Name;
}

/// <summary>Helpers to read packets the simulation captured.</summary>
internal static class Packets
{
    public static IEnumerable<(byte Type, byte Flags, byte[] Value)> Chunks(byte[] packet)
    {
        var list = new List<(byte, byte, byte[])>();
        var reader = new SctpChunkReader(packet);
        while (reader.TryRead(out SctpChunk chunk))
        {
            list.Add((chunk.Type, chunk.Flags, chunk.Value.ToArray()));
        }

        return list;
    }

    public static bool Has(byte[] packet, SctpChunkType type) => Chunks(packet).Any(chunk => chunk.Type == (byte)type);

    public static int Count(IEnumerable<byte[]> packets, SctpChunkType type) => packets.Sum(packet => Chunks(packet).Count(chunk => chunk.Type == (byte)type));

    public static uint Tag(byte[] packet) => System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(packet.AsSpan(4));

    /// <summary>Builds a packet with valid checksum from raw chunks.</summary>
    public static byte[] Build(uint tag, params byte[][] chunks)
    {
        byte[] buffer = new byte[4096];
        var writer = new SctpPacketWriter(buffer, 5000, 5000, tag);
        foreach (byte[] chunk in chunks)
        {
            Assert.True(writer.TryWriteRaw(chunk));
        }

        return buffer.AsSpan(0, writer.Finish()).ToArray();
    }

    public static byte[] Chunk(byte type, byte flags, ReadOnlySpan<byte> value)
    {
        byte[] chunk = new byte[4 + value.Length];
        chunk[0] = type;
        chunk[1] = flags;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(chunk.AsSpan(2), (ushort)chunk.Length);
        value.CopyTo(chunk.AsSpan(4));
        return chunk;
    }
}

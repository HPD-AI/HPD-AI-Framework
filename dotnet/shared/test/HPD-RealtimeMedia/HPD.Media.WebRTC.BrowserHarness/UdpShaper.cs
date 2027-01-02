// The network of the acceptance paths: a UDP relay between the browser and HPD, which the call's candidates point to. Each
// direction is one link: seeded random loss, then a bottleneck of so many bits of IP bytes a second (IPv4 and UDP headers
// counted) with a 300 ms drop-tail queue, then a fixed delay. ShaperTest measures it without WebRTC. A cut link is a network
// that is gone: it takes every datagram and delivers none.

using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

internal sealed record LinkSettings(double Loss = 0, int DelayMs = 0, int Kbps = 0, int Seed = 1)
{
    public const int QueueMs = 300;
    public const int HeaderBytes = 28;
}

/// <summary>One direction of the network.</summary>
internal sealed class Link(LinkSettings settings, int direction)
{
    private readonly object gate = new();
    private readonly Random random = new((settings.Seed * 31) + direction);
    private readonly PriorityQueue<(Socket Socket, byte[] Packet, EndPoint To), (long Due, long Order)> waiting = new();
    private readonly Thread? thread;
    private readonly long origin = Stopwatch.GetTimestamp();
    private readonly List<long> offeredBuckets = [];
    private readonly List<long> packetBuckets = [];
    // Chrome's Opus is payload type 111. The RTP header is not encrypted, and silence makes far smaller packets than a beep, so
    // this says when the sound left the browser whatever HPD makes of it: [arrival (Unix ms), RTP timestamp, length].
    private readonly List<double[]> opus = [];
    private readonly List<double> queueDroppedAt = [];
    private long busyUntil;
    private long order;
    private long offered, offeredBytes, lossDropped, queueDropped, delivered, deliveredBytes;
    private double latest;
    private long cutDropped;
    private bool cut;
    private bool closed;

    public Link(LinkSettings settings, int direction, bool start)
        : this(settings, direction)
    {
        if (start)
        {
            thread = new Thread(Deliver) { IsBackground = true, Name = "shaper" };
            thread.Start();
        }
    }

    /// <summary>Drops everything, also what already waits, until it is set back.</summary>
    public bool Cut
    {
        set
        {
            lock (gate)
            {
                cut = value;
                if (value)
                {
                    cutDropped += waiting.Count;
                    waiting.Clear();
                }
            }
        }
    }

    private static long Ticks(double seconds) => (long)(seconds * Stopwatch.Frequency);

    public void Send(Socket socket, ReadOnlySpan<byte> packet, EndPoint to)
    {
        lock (gate)
        {
            long now = Stopwatch.GetTimestamp();
            int bytes = packet.Length + LinkSettings.HeaderBytes;
            if (packet.Length > 12 && packet[0] >> 6 == 2 && (packet[1] & 0x7f) == 111)
            {
                opus.Add([(DateTime.UtcNow - DateTime.UnixEpoch).TotalMilliseconds, BinaryPrimitives.ReadUInt32BigEndian(packet[4..]), packet.Length]);
            }

            offered++;
            offeredBytes += bytes;
            int bucket = (int)((now - origin) * 10 / Stopwatch.Frequency);
            while (offeredBuckets.Count <= bucket)
            {
                offeredBuckets.Add(0);
                packetBuckets.Add(0);
            }

            offeredBuckets[bucket] += bytes;
            packetBuckets[bucket]++;
            if (cut)
            {
                cutDropped++;
                return;
            }

            if (settings.Loss > 0 && random.NextDouble() < settings.Loss)
            {
                lossDropped++;
                return;
            }

            long due = now;
            if (settings.Kbps > 0)
            {
                long start = Math.Max(now, busyUntil);
                if (start - now > Ticks(LinkSettings.QueueMs / 1000.0))
                {
                    queueDropped++;
                    queueDroppedAt.Add(Math.Round((now - origin) / (double)Stopwatch.Frequency, 2));
                    return;
                }

                busyUntil = start + Ticks(bytes * 8.0 / (settings.Kbps * 1000.0));
                due = busyUntil;
            }

            waiting.Enqueue((socket, packet.ToArray(), to), (due + Ticks(settings.DelayMs / 1000.0), order++));
            Monitor.Pulse(gate);
        }
    }

    private void Deliver()
    {
        lock (gate)
        {
            while (!closed)
            {
                if (!waiting.TryPeek(out _, out (long Due, long Order) next))
                {
                    Monitor.Wait(gate);
                    continue;
                }

                long wait = next.Due - Stopwatch.GetTimestamp();
                if (wait > 0)
                {
                    Monitor.Wait(gate, Math.Max(1, (int)(wait * 1000 / Stopwatch.Frequency)));
                    continue;
                }

                (Socket socket, byte[] packet, EndPoint to) = waiting.Dequeue();
                latest = Math.Max(latest, -wait * 1000.0 / Stopwatch.Frequency);
                delivered++;
                deliveredBytes += packet.Length + LinkSettings.HeaderBytes;
                try
                {
                    socket.SendTo(packet, to);
                }
                catch (Exception exception) when (exception is SocketException or ObjectDisposedException)
                {
                }
            }
        }
    }

    public void Close()
    {
        lock (gate)
        {
            closed = true;
            Monitor.Pulse(gate);
        }

        thread?.Join(1000);
    }

    /// <summary>The counters, and the IP bytes and datagrams offered to the link in each 100 ms since it was made.</summary>
    public object Status()
    {
        lock (gate)
        {
            return new
            {
                offered,
                offeredBytes,
                lossDropped,
                queueDropped,
                cutDropped,
                queueDroppedAtSeconds = queueDroppedAt.ToArray(),
                delivered,
                deliveredBytes,
                latestDeliveryMs = Math.Round(latest, 1),
                opus = opus.ToArray(),
                offeredPer100Ms = offeredBuckets.ToArray(),
                packetsPer100Ms = packetBuckets.ToArray()
            };
        }
    }
}

/// <summary>A relay to one server address: each address that sends to it gets its own socket toward the server, as behind a NAT.</summary>
internal sealed class Relay : IDisposable
{
    private readonly object gate = new();
    private readonly Socket front;
    private readonly Dictionary<EndPoint, Socket> upstream = [];
    private readonly List<Thread> receiving = [];
    private readonly Link up;
    private readonly Link down;
    private IPEndPoint server;
    private volatile bool disposed;

    public Relay(IPAddress address, IPEndPoint server, LinkSettings settings)
    {
        this.server = server;
        Settings = settings;
        up = new Link(settings, 0, start: true);
        down = new Link(settings, 1, start: true);
        front = Bind(address);
        Start(() => Receive(front, (buffer, length, from) => up.Send(Upstream(from), buffer.AsSpan(0, length), this.server)));
    }

    public LinkSettings Settings { get; }

    public IPEndPoint EndPoint => (IPEndPoint)front.LocalEndPoint!;

    public void Target(IPEndPoint target) => server = target;

    /// <summary>Drops everything both ways until it is set back.</summary>
    public bool Cut
    {
        set
        {
            up.Cut = value;
            down.Cut = value;
        }
    }

    public object Status() => new { settings = Settings, up = up.Status(), down = down.Status() };

    private static Socket Bind(IPAddress address)
    {
        var socket = new Socket(address.AddressFamily, SocketType.Dgram, ProtocolType.Udp) { ReceiveBufferSize = 4 << 20, SendBufferSize = 4 << 20 };
        socket.Bind(new IPEndPoint(address, 0));
        return socket;
    }

    private void Start(ThreadStart loop)
    {
        var thread = new Thread(loop) { IsBackground = true, Name = "relay" };
        lock (gate)
        {
            receiving.Add(thread);
        }

        thread.Start();
    }

    private Socket Upstream(EndPoint client)
    {
        lock (gate)
        {
            if (!upstream.TryGetValue(client, out Socket? socket))
            {
                socket = Bind(EndPoint.Address);
                upstream[client] = socket;
                Socket made = socket;
                EndPoint back = client;
                Start(() => Receive(made, (buffer, length, _) => down.Send(front, buffer.AsSpan(0, length), back)));
            }

            return socket;
        }
    }

    private void Receive(Socket socket, Action<byte[], int, EndPoint> forward)
    {
        byte[] buffer = new byte[65536];
        EndPoint any = new IPEndPoint(IPAddress.Any, 0);
        while (!disposed)
        {
            try
            {
                // Closing a UDP socket does not end a receive that waits on it on every system (macOS), so none waits for long.
                if (!socket.Poll(100_000, SelectMode.SelectRead))
                {
                    continue;
                }

                EndPoint from = any;
                int length = socket.ReceiveFrom(buffer, ref from);
                forward(buffer, length, from);
            }
            catch (SocketException) when (!disposed)
            {
            }
            catch (Exception exception) when (exception is ObjectDisposedException or SocketException)
            {
                return;
            }
        }
    }

    public void Dispose()
    {
        disposed = true;
        Thread[] threads;
        lock (gate)
        {
            threads = [.. receiving];
        }

        foreach (Thread thread in threads)
        {
            thread.Join();
        }

        front.Dispose();
        lock (gate)
        {
            foreach (Socket socket in upstream.Values)
            {
                socket.Dispose();
            }
        }

        up.Close();
        down.Close();
    }
}

/// <summary>Measures the relay with plain datagrams between two sockets: its rate, its delay and its loss.</summary>
internal static class ShaperTest
{
    private sealed record Run(int Sent, List<(int Sequence, double DelayMs, double AtSeconds, int IpBytes)> Arrived);

    public static (bool Passed, object Report) Measure()
    {
        var checks = new List<object>();
        bool passed = true;

        void Check(string name, bool ok, object measured)
        {
            passed &= ok;
            checks.Add(new { name, pass = ok, measured });
        }

        foreach (bool reverse in new[] { false, true })
        {
            string way = reverse ? "down" : "up";

            // Twice the rate into the bottleneck for 6 s: what comes out, and how long the last of the queue waited.
            Run rate = Send(new LinkSettings(DelayMs: 100, Kbps: 500), reverse, payload: 1000, everyMs: 8.224, seconds: 6);
            double kbps = rate.Arrived.Where(a => a.AtSeconds is >= 1 and < 5).Sum(a => a.IpBytes) * 8 / 4 / 1000.0;
            double queued = Median([.. rate.Arrived.Where(a => a.AtSeconds >= 2).Select(a => a.DelayMs)]);
            Check($"rate {way}: 1 Mbit/s offered to a 500 kbit/s link with 100 ms delay", Math.Abs(kbps - 500) <= 10 && Math.Abs(queued - 416) <= 30,
                new { offeredKbps = 1000, deliveredKbps = Math.Round(kbps, 1), medianDelayMsWithFullQueue = Math.Round(queued, 1), expectedDelayMs = "100 + 300 queue + 16 serialisation" });

            Run delay = Send(new LinkSettings(DelayMs: 100, Kbps: 500), reverse, payload: 200, everyMs: 20, seconds: 3);
            double[] delays = [.. delay.Arrived.Select(a => a.DelayMs).Order()];
            Check($"delay {way}: 100 ms, lightly loaded", delays.Length == delay.Sent && delays[0] >= 100 && Math.Abs(Median(delays) - 104) <= 5,
                new { delay.Sent, arrived = delays.Length, minMs = Math.Round(delays[0], 1), medianMs = Math.Round(Median(delays), 1), p99Ms = Math.Round(delays[delays.Length * 99 / 100], 1), maxMs = Math.Round(delays[^1], 1), expectedMedianMs = "100 + 3.6 serialisation" });
        }

        Run first = Send(new LinkSettings(Loss: 0.05, Seed: 7), reverse: false, payload: 100, everyMs: 0.25, seconds: 5);
        Run again = Send(new LinkSettings(Loss: 0.05, Seed: 7), reverse: false, payload: 100, everyMs: 0.25, seconds: 5);
        Run other = Send(new LinkSettings(Loss: 0.05, Seed: 8), reverse: false, payload: 100, everyMs: 0.25, seconds: 5);
        double lost = 1 - (first.Arrived.Count / (double)first.Sent);
        HashSet<int> Lost(Run run) => [.. Enumerable.Range(0, run.Sent).Except(run.Arrived.Select(a => a.Sequence))];
        Check("loss: 5 % asked, seeded", Math.Abs(lost - 0.05) <= 0.005 && Lost(first).SetEquals(Lost(again)) && !Lost(first).SetEquals(Lost(other)),
            new { first.Sent, lostFraction = Math.Round(lost, 4), sameSeedSamePackets = Lost(first).SetEquals(Lost(again)), otherSeedOtherPackets = !Lost(first).SetEquals(Lost(other)) });

        return (passed, new { passed, checks });
    }

    private static double Median(double[] values)
    {
        Array.Sort(values);
        return values.Length == 0 ? double.NaN : values[values.Length / 2];
    }

    // Sends from one end to the other through a relay; in reverse, the far end answers a first datagram and then sends back.
    private static Run Send(LinkSettings settings, bool reverse, int payload, double everyMs, int seconds)
    {
        using var client = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var server = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        client.Client.ReceiveBufferSize = server.Client.ReceiveBufferSize = 8 << 20;
        using var relay = new Relay(IPAddress.Loopback, (IPEndPoint)server.Client.LocalEndPoint!, settings);
        UdpClient from = client;
        UdpClient to = server;
        IPEndPoint target = relay.EndPoint;
        if (reverse)
        {
            // The loss links draw for this datagram too, so only the lossless runs go in reverse.
            client.Send([0], 1, relay.EndPoint);
            IPEndPoint back = new(IPAddress.Any, 0);
            server.Client.ReceiveTimeout = 2000;
            server.Receive(ref back);
            (from, to, target) = (server, client, back);
        }

        var arrived = new List<(int, double, double, int)>();
        long origin = Stopwatch.GetTimestamp();
        bool sending = true;
        to.Client.ReceiveTimeout = 1500;
        var receiver = new Thread(() =>
        {
            IPEndPoint any = new(IPAddress.Any, 0);
            while (true)
            {
                try
                {
                    byte[] got = to.Receive(ref any);
                    long now = Stopwatch.GetTimestamp();
                    arrived.Add((BinaryPrimitives.ReadInt32LittleEndian(got), (now - BinaryPrimitives.ReadInt64LittleEndian(got.AsSpan(4))) * 1000.0 / Stopwatch.Frequency,
                        (now - origin) / (double)Stopwatch.Frequency, got.Length + LinkSettings.HeaderBytes));
                }
                catch (SocketException)
                {
                    if (!Volatile.Read(ref sending))
                    {
                        return;
                    }
                }
            }
        });
        receiver.Start();
        byte[] datagram = new byte[payload];
        int sent = 0;
        while (sent * everyMs < seconds * 1000)
        {
            while ((Stopwatch.GetTimestamp() - origin) * 1000.0 / Stopwatch.Frequency < sent * everyMs)
            {
                Thread.Sleep(0);
            }

            BinaryPrimitives.WriteInt32LittleEndian(datagram, sent);
            BinaryPrimitives.WriteInt64LittleEndian(datagram.AsSpan(4), Stopwatch.GetTimestamp());
            from.Send(datagram, datagram.Length, target);
            sent++;
        }

        Volatile.Write(ref sending, false);
        receiver.Join();
        return new Run(sent, arrived);
    }
}

#nullable enable

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;

namespace HPD.Media.LiveKit.Interop.Tests;

/// <summary>
/// Runs its own <c>livekit/livekit-server:v1.14.1 --dev</c> in Docker for the reconnection tests, with media through a
/// UDP relay in this process that a test can cut (<see cref="BlockMedia"/>), and a server that a test can kill and start
/// again (<see cref="KillAsync"/>, <see cref="StartAsync"/>).
/// </summary>
/// <remarks>
/// As in <see cref="LiveKitServerFixture"/>, Docker Desktop's UDP port forwarding does not carry ICE from the host to the
/// SFU's host candidates; media goes through the server's built-in TURN, which relays to the SFU inside the container. The
/// server advertises its TURN port on <c>127.0.0.1</c>; the relay here listens on that port and forwards each client's flow
/// to the container's TURN port, published on another loopback port. The SFU's UDP ports are not published and the tests'
/// clients gather relay candidates only, so the relay carries all media and cutting it cuts all media while the signal
/// connection stays up. The SFU uses its loopback address only (<c>rtc.ips</c>): otherwise its UDP mux sometimes answers
/// the relay from the container's own address, which the TURN server has no permission for and drops, and ICE fails.
/// </remarks>
public sealed class LiveKitReconnectServerFixture : IAsyncLifetime
{
    private const int RtcPorts = 4;
    private const int RelayPorts = 10;
    private readonly List<UdpRelay> relays = [];
    private string? container;
    private Uri http = null!;
    private int turnPort;

    /// <summary>Gets the signal URL.</summary>
    public Uri Url { get; private set; } = null!;

    /// <summary>Gets or sets a value indicating whether the relay drops every media datagram, both ways.</summary>
    public bool BlockMedia
    {
        get => relays.Count > 0 && relays[0].Blocked;
        set
        {
            foreach (UdpRelay relay in relays)
            {
                relay.Blocked = value;
            }
        }
    }

    /// <summary>Gets the media flows the relay has seen, one per client socket.</summary>
    public IReadOnlyList<IPEndPoint> MediaFlows => [.. relays.SelectMany(relay => relay.Flows)];

    /// <summary>
    /// Makes the relay a bottleneck of <paramref name="bitsPerSecond"/> with a 300 ms queue for the flows of <paramref name="clients"/>,
    /// towards them or from them; zero lifts it.
    /// </summary>
    public void Limit(IReadOnlyCollection<IPEndPoint> clients, long bitsPerSecond, bool towardsClient)
    {
        foreach (UdpRelay relay in relays)
        {
            relay.Limit(clients, bitsPerSecond, towardsClient);
        }
    }

    public async Task InitializeAsync()
    {
        if (DockerFactAttribute.Unavailable is not null)
        {
            return;
        }

        if ((await Docker.RunAsync(["image", "inspect", LiveKitServerFixture.Image], TimeSpan.FromSeconds(30))).ExitCode != 0)
        {
            (int pulled, string pullOutput) = await Docker.RunAsync(["pull", LiveKitServerFixture.Image], TimeSpan.FromMinutes(10));
            if (pulled != 0)
            {
                throw new InvalidOperationException($"docker pull {LiveKitServerFixture.Image} failed: {pullOutput}");
            }
        }

        int signal = FreeTcpPort();
        int rtcStart = FreeUdpRange(RtcPorts, avoidStart: -1, avoidCount: 0);
        int turn = FreeUdpRange(1, avoidStart: rtcStart, avoidCount: RtcPorts);
        int publishedTurn = FreeUdpRange(1, avoidStart: rtcStart, avoidCount: RtcPorts, avoidPort: turn);
        int relayStart = FreeUdpRange(RelayPorts, avoidStart: rtcStart, avoidCount: RtcPorts, avoidPort: turn, alsoAvoid: publishedTurn);
        string config = $"""
            port: 7880
            rtc:
              udp_port: {rtcStart}-{rtcStart + RtcPorts - 1}
              use_external_ip: false
              node_ip: 127.0.0.1
              enable_loopback_candidate: true
              ips:
                includes:
                  - 127.0.0.0/8
            turn:
              enabled: true
              udp_port: {turn}
              relay_range_start: {relayStart}
              relay_range_end: {relayStart + RelayPorts - 1}
              allow_restricted_peer_cidrs:
                - 127.0.0.0/8
                - 172.16.0.0/12
                - 192.168.0.0/16
                - 10.0.0.0/8
            logging:
              level: debug
              pion_level: warn
            """;

        string name = "hpd-livekit-reconnect-" + Guid.NewGuid().ToString("N")[..8];
        var arguments = new List<string>
        {
            "run", "-d", "--name", name,

            "-p", $"127.0.0.1:{signal}:7880/tcp",
            "-p", $"127.0.0.1:{publishedTurn}:{turn}/udp",
            "-p", $"127.0.0.1:{relayStart}-{relayStart + RelayPorts - 1}:{relayStart}-{relayStart + RelayPorts - 1}/udp",
            "-e", "LIVEKIT_CONFIG=" + config,
            LiveKitServerFixture.Image,
            "--dev", "--bind", "0.0.0.0"
        };
        (int exit, string output) = await Docker.RunAsync(arguments, TimeSpan.FromMinutes(2));
        if (exit != 0)
        {
            throw new InvalidOperationException($"docker run failed: {output}");
        }

        container = name;
        turnPort = turn;
        relays.Add(new UdpRelay(new IPEndPoint(IPAddress.Loopback, turn), new IPEndPoint(IPAddress.Loopback, publishedTurn)));
        Url = new Uri($"ws://127.0.0.1:{signal}");
        http = new Uri($"http://127.0.0.1:{signal}");
        await WaitUntilReadyAsync();
    }

    /// <summary>Kills the server (no leave requests, connections reset), as a crashed server or a lost network would look.</summary>
    public async Task KillAsync()
    {
        (int exit, string output) = await Docker.RunAsync(["kill", container!], TimeSpan.FromSeconds(60));
        Assert.True(exit == 0, $"docker kill failed: {output}");
    }

    /// <summary>Starts the killed server again (same ports and configuration, no rooms) and waits until it serves.</summary>
    public async Task StartAsync()
    {
        (int exit, string output) = await Docker.RunAsync(["start", container!], TimeSpan.FromSeconds(60));
        Assert.True(exit == 0, $"docker start failed: {output}");
        await WaitUntilReadyAsync();
    }

    public async Task DisposeAsync()
    {
        foreach (UdpRelay relay in relays)
        {
            relay.Dispose();
        }

        if (container is null)
        {
            return;
        }

        (_, string logs) = await Docker.RunAsync(["logs", container], TimeSpan.FromSeconds(30));
        await File.WriteAllTextAsync(Path.Combine(AppContext.BaseDirectory, $"livekit-server-reconnect-{Environment.Version.Major}.log"), logs);
        await Docker.RunAsync(["rm", "-f", container], TimeSpan.FromSeconds(60));
        container = null;
    }

    private async Task WaitUntilReadyAsync()
    {
        await WaitForSignalAsync();
        await WaitForTurnAsync();
    }

    /// <summary>Waits until the TURN server answers a STUN binding request through the relay (Docker's UDP forwarding can lag the HTTP port).</summary>
    private async Task WaitForTurnAsync()
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        byte[] request = new byte[20];
        request[1] = 0x01;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(request.AsSpan(4), 0x2112A442);
        Random.Shared.NextBytes(request.AsSpan(8, 12));
        byte[] response = new byte[1024];
        var started = Stopwatch.StartNew();
        while (started.Elapsed < TimeSpan.FromSeconds(30))
        {
            await socket.SendToAsync(request, SocketFlags.None, new IPEndPoint(IPAddress.Loopback, turnPort));
            using var wait = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
            try
            {
                SocketReceiveFromResult received = await socket.ReceiveFromAsync(response, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), wait.Token);
                if (received.ReceivedBytes >= 20 && response.AsSpan(8, 12).SequenceEqual(request.AsSpan(8, 12)))
                {
                    return;
                }
            }
            catch (Exception exception) when (exception is OperationCanceledException or SocketException)
            {
            }
        }

        throw new TimeoutException("The LiveKit server's TURN did not answer through the relay.");
    }

    private async Task WaitForSignalAsync()
    {
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        var started = Stopwatch.StartNew();
        while (started.Elapsed < TimeSpan.FromSeconds(60))
        {
            try
            {
                using HttpResponseMessage response = await client.GetAsync(http);
                if (response.IsSuccessStatusCode)
                {
                    return;
                }
            }
            catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
            {
            }

            await Task.Delay(250);
        }

        (_, string logs) = await Docker.RunAsync(["logs", container!], TimeSpan.FromSeconds(30));
        throw new TimeoutException($"The LiveKit server did not become ready: {logs}");
    }

    private static int FreeTcpPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static int FreeUdpRange(int count, int avoidStart, int avoidCount, int avoidPort = -1, int alsoAvoid = -1)
    {
        for (int attempt = 0; attempt < 200; attempt++)
        {
            int start = Random.Shared.Next(41000, 59000);
            if ((avoidStart >= 0 && start < avoidStart + avoidCount && avoidStart < start + count) ||
                (avoidPort >= start && avoidPort < start + count) ||
                (alsoAvoid >= start && alsoAvoid < start + count))
            {
                continue;
            }

            var sockets = new List<Socket>();
            try
            {
                for (int port = start; port < start + count; port++)
                {
                    var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                    sockets.Add(socket);
                    socket.Bind(new IPEndPoint(IPAddress.Loopback, port));
                }

                return start;
            }
            catch (SocketException)
            {
            }
            finally
            {
                foreach (Socket socket in sockets)
                {
                    socket.Dispose();
                }
            }
        }

        throw new InvalidOperationException($"No {count} consecutive free UDP ports.");
    }

    // A link of a fixed rate with a queue of at most 300 ms: datagrams leave in order, each after the ones before it were
    // serialized; one that would wait longer is lost.
    private sealed class Bottleneck : IDisposable
    {
        private static readonly TimeSpan Queue = TimeSpan.FromMilliseconds(300);
        private readonly HashSet<IPEndPoint> clients;
        private readonly long bitsPerSecond;
        private readonly Channel<(Socket Socket, byte[] Datagram, IPEndPoint To, long Due)> queued =
            Channel.CreateUnbounded<(Socket, byte[], IPEndPoint, long)>();
        private readonly Lock gate = new();
        private long free;

        public Bottleneck(IEnumerable<IPEndPoint> clients, long bitsPerSecond)
        {
            this.clients = [.. clients];
            this.bitsPerSecond = bitsPerSecond;
            _ = Task.Run(DrainAsync);
        }

        public bool Applies(IPEndPoint client) => clients.Contains(client);

        public void Send(Socket socket, ReadOnlySpan<byte> datagram, IPEndPoint to)
        {
            long now = Stopwatch.GetTimestamp();
            long due;
            lock (gate)
            {
                long start = Math.Max(now, free);
                if (Stopwatch.GetElapsedTime(now, start) > Queue)
                {
                    return;
                }

                // 28 bytes of IPv4 and UDP headers go over the link too.
                free = due = start + (long)((datagram.Length + 28) * 8.0 / bitsPerSecond * Stopwatch.Frequency);
                queued.Writer.TryWrite((socket, datagram.ToArray(), to, due));
            }
        }

        public void Dispose() => queued.Writer.TryComplete();

        private async Task DrainAsync()
        {
            await foreach ((Socket socket, byte[] datagram, IPEndPoint to, long due) in queued.Reader.ReadAllAsync())
            {
                TimeSpan wait = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), due);
                if (wait > TimeSpan.FromMilliseconds(1))
                {
                    await Task.Delay(wait);
                }

                try
                {
                    await socket.SendToAsync(datagram, SocketFlags.None, to);
                }
                catch (Exception exception) when (exception is SocketException or ObjectDisposedException)
                {
                }
            }
        }
    }

    /// <summary>
    /// Relays the datagrams of one advertised RTC port: each client flow (by its source endpoint) gets its own upstream
    /// socket to the container's published port, so the server tells the clients apart; replies go back the same way.
    /// </summary>
    private sealed class UdpRelay : IDisposable
    {
        private readonly Socket listener = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        private readonly IPEndPoint upstream;
        private readonly ConcurrentDictionary<IPEndPoint, Socket> flows = new();
        private readonly CancellationTokenSource stop = new();
        private volatile bool blocked;

        public UdpRelay(IPEndPoint listen, IPEndPoint upstream)
        {
            this.upstream = upstream;
            listener.Bind(listen);
            _ = ReceiveFromClientsAsync();
        }

        private Bottleneck? towardsClients;
        private Bottleneck? fromClients;

        public IEnumerable<IPEndPoint> Flows => flows.Keys;

        public void Limit(IReadOnlyCollection<IPEndPoint> clients, long bitsPerSecond, bool towardsClient)
        {
            Bottleneck? next = bitsPerSecond > 0 ? new Bottleneck([.. clients], bitsPerSecond) : null;
            Bottleneck? before = Interlocked.Exchange(ref towardsClient ? ref towardsClients : ref fromClients, next);
            before?.Dispose();
        }

        public bool Blocked
        {
            get => blocked;
            set => blocked = value;
        }

        public void Dispose()
        {
            stop.Cancel();
            towardsClients?.Dispose();
            fromClients?.Dispose();
            listener.Dispose();
            foreach (Socket flow in flows.Values)
            {
                flow.Dispose();
            }
        }

        private async Task ReceiveFromClientsAsync()
        {
            byte[] buffer = new byte[2048];
            EndPoint any = new IPEndPoint(IPAddress.Any, 0);
            while (!stop.IsCancellationRequested)
            {
                SocketReceiveFromResult received;
                try
                {
                    received = await listener.ReceiveFromAsync(buffer, SocketFlags.None, any, stop.Token);
                }
                catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException)
                {
                    return;
                }
                catch (SocketException)
                {
                    continue;
                }

                var client = (IPEndPoint)received.RemoteEndPoint;
                if (blocked)
                {
                    continue;
                }

                Socket flow = flows.GetOrAdd(client, Open);
                try
                {
                    if (Volatile.Read(ref fromClients) is { } limit && limit.Applies(client))
                    {
                        limit.Send(flow, buffer.AsSpan(0, received.ReceivedBytes), upstream);
                        continue;
                    }

                    await flow.SendToAsync(buffer.AsMemory(0, received.ReceivedBytes), SocketFlags.None, upstream);
                }
                catch (Exception exception) when (exception is SocketException or ObjectDisposedException)
                {
                }
            }
        }

        private Socket Open(IPEndPoint client)
        {
            var flow = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            flow.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            _ = ReceiveFromServerAsync(flow, client);
            return flow;
        }

        private async Task ReceiveFromServerAsync(Socket flow, IPEndPoint client)
        {
            byte[] buffer = new byte[2048];
            EndPoint any = new IPEndPoint(IPAddress.Any, 0);
            while (!stop.IsCancellationRequested)
            {
                SocketReceiveFromResult received;
                try
                {
                    received = await flow.ReceiveFromAsync(buffer, SocketFlags.None, any, stop.Token);
                }
                catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException)
                {
                    return;
                }
                catch (SocketException)
                {
                    // The container's port is closed while the server is down; the flow waits for it to come back.
                    continue;
                }

                if (blocked)
                {
                    continue;
                }

                try
                {
                    if (Volatile.Read(ref towardsClients) is { } limit && limit.Applies(client))
                    {
                        limit.Send(listener, buffer.AsSpan(0, received.ReceivedBytes), client);
                        continue;
                    }

                    await listener.SendToAsync(buffer.AsMemory(0, received.ReceivedBytes), SocketFlags.None, client);
                }
                catch (Exception exception) when (exception is SocketException or ObjectDisposedException)
                {
                }
            }
        }
    }
}

[CollectionDefinition(Name)]
public sealed class LiveKitReconnectServerCollection : ICollectionFixture<LiveKitReconnectServerFixture>
{
    public const string Name = "LiveKit server, reconnection";
}

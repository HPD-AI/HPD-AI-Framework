#nullable enable

using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using HPD.Media.Stun;
using HPD.Media.WebRTC;
using Microsoft.Extensions.Logging;

namespace HPD.Media.WebRTC.Tests.AotSmoke;

/// <summary>
/// An ICE-lite peer that listens for ICE over TCP the way a LiveKit server's TCP mux does (RFC 6544 passive side): it
/// accepts connections, reads RFC 4571 frames, answers authenticated Binding requests on the connection they came on, and
/// never sends a check of its own. It can also answer checks on a UDP socket, optionally only from some sources (a network
/// where direct UDP is blocked but a relay's traffic arrives). Non-STUN frames and datagrams are collected for the test.
/// </summary>
internal sealed class IcePassiveTcpPeer : IAsyncDisposable
{
    private readonly TcpListener listener;
    private readonly Socket udp;
    private readonly Func<IPEndPoint, bool> udpSources;
    private readonly CancellationTokenSource stop = new();
    private readonly List<Task> loops = [];
    private readonly ConcurrentQueue<Connection> connections = new();
    private readonly Channel<(Connection? Connection, byte[] Payload)> received = Channel.CreateUnbounded<(Connection?, byte[])>();
    private volatile Keys keys;
    private volatile bool closeOnAccept;
    private volatile bool listening = true;
    private IPEndPoint? nominatedUdp;
    private Connection? nominated;

    public IcePassiveTcpPeer(IceCredentials local, IceCredentials remote, Func<IPEndPoint, bool>? udpSources = null)
    {
        keys = new Keys(local, remote);
        this.udpSources = udpSources ?? (_ => true);
        listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        udp.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        loops.Add(Task.Run(() => AcceptAsync(stop.Token)));
        loops.Add(Task.Run(() => ReceiveUdpAsync(stop.Token)));
    }

    public static IceCredentials NewCredentials(string tag) => new() { UsernameFragment = tag + "ufrag", Password = tag + "-password-0123456789" };

    public IPEndPoint TcpEndPoint => (IPEndPoint)listener.LocalEndpoint;

    public IPEndPoint UdpEndPoint => (IPEndPoint)udp.LocalEndPoint!;

    /// <summary>Gets the peer's <c>tcp passive</c> host candidate, as LiveKit offers on <c>rtc.tcp_port</c>.</summary>
    public IceCandidate TcpCandidate => new()
    {
        Foundation = "4",
        ComponentId = 1,
        Transport = "TCP",
        TcpType = IceTcpType.Passive,
        Priority = 1_671_430_143,
        EndPoint = TcpEndPoint,
        CandidateType = IceCandidateType.Host
    };

    /// <summary>Gets the peer's UDP host candidate.</summary>
    public IceCandidate UdpCandidate => new()
    {
        Foundation = "1",
        ComponentId = 1,
        Transport = "UDP",
        Priority = 2_130_706_431,
        EndPoint = UdpEndPoint,
        CandidateType = IceCandidateType.Host
    };

    /// <summary>Gets every connection accepted so far.</summary>
    public Connection[] Connections => [.. connections];

    /// <summary>Gets the connection the last USE-CANDIDATE check came on, or null.</summary>
    public Connection? Nominated => Volatile.Read(ref nominated);

    /// <summary>Gets the UDP source the last USE-CANDIDATE check came from, or null.</summary>
    public IPEndPoint? NominatedUdp => Volatile.Read(ref nominatedUdp);

    /// <summary>Gets or sets a value indicating whether accepted connections are closed at once (a server that hangs up).</summary>
    public bool CloseOnAccept
    {
        get => closeOnAccept;
        set => closeOnAccept = value;
    }

    /// <summary>Stops accepting: connects are refused from now on.</summary>
    public void StopListening()
    {
        listening = false;
        listener.Stop();
    }

    /// <summary>Changes the credentials, as an ICE restart does; connections stay open.</summary>
    public void Restart(IceCredentials local, IceCredentials remote) => keys = new Keys(local, remote);

    /// <summary>Reads the next non-STUN frame or datagram the peer received.</summary>
    public async Task<(Connection? Connection, byte[] Payload)> ReceiveAsync(TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        return await received.Reader.ReadAsync(cts.Token);
    }

    /// <summary>Sends a payload as one UDP datagram to <paramref name="target"/>.</summary>
    public async Task SendUdpAsync(IPEndPoint target, byte[] payload) =>
        await udp.SendToAsync(payload, SocketFlags.None, target);

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();
        if (listening)
        {
            listener.Stop();
        }

        udp.Dispose();
        foreach (Connection connection in connections)
        {
            connection.Close();
        }

        try
        {
            await Task.WhenAll(loops).WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception)
        {
        }
    }

    private async Task AcceptAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            Socket socket;
            try
            {
                socket = await listener.AcceptSocketAsync(cancellationToken);
            }
            catch (Exception)
            {
                return;
            }

            var connection = new Connection(socket);
            connections.Enqueue(connection);
            if (closeOnAccept)
            {
                connection.Close();
                continue;
            }

            lock (loops)
            {
                loops.Add(Task.Run(() => ReadAsync(connection, cancellationToken)));
            }
        }
    }

    private async Task ReadAsync(Connection connection, CancellationToken cancellationToken)
    {
        byte[] header = new byte[2];
        byte[] response = new byte[IceStunMessage.MaxMessageLength];
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                await connection.WaitUntilReadingAsync(cancellationToken);
                if (!await ReadExactlyAsync(connection.Stream, header, cancellationToken))
                {
                    break;
                }

                byte[] payload = new byte[BinaryPrimitives.ReadUInt16BigEndian(header)];
                if (!await ReadExactlyAsync(connection.Stream, payload, cancellationToken))
                {
                    break;
                }

                if (TryAnswer(payload, connection.RemoteEndPoint, response, out int length, out bool useCandidate))
                {
                    if (useCandidate)
                    {
                        Volatile.Write(ref nominated, connection);
                    }

                    await connection.SendAsync(response.AsMemory(0, length).ToArray());
                }
                else if (!IceStunMessage.TryParse(payload, out _))
                {
                    Interlocked.Increment(ref connection.FramesReceived);
                    received.Writer.TryWrite((connection, payload));
                }
            }
        }
        catch (Exception)
        {
        }
        finally
        {
            connection.EndOfStream.TrySetResult();
        }
    }

    private async Task ReceiveUdpAsync(CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[2048];
        byte[] response = new byte[IceStunMessage.MaxMessageLength];
        while (!cancellationToken.IsCancellationRequested)
        {
            SocketReceiveFromResult result;
            try
            {
                result = await udp.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), cancellationToken);
            }
            catch (SocketException)
            {
                continue;
            }
            catch (Exception)
            {
                return;
            }

            var source = (IPEndPoint)result.RemoteEndPoint;
            if (!udpSources(source))
            {
                continue;
            }

            byte[] payload = buffer.AsSpan(0, result.ReceivedBytes).ToArray();
            if (TryAnswer(payload, source, response, out int length, out bool useCandidate))
            {
                if (useCandidate)
                {
                    Volatile.Write(ref nominatedUdp, source);
                }

                await udp.SendToAsync(response.AsMemory(0, length), SocketFlags.None, source, cancellationToken);
            }
            else if (!IceStunMessage.TryParse(payload, out _))
            {
                received.Writer.TryWrite((null, payload));
            }
        }
    }

    private bool TryAnswer(byte[] packet, IPEndPoint source, byte[] response, out int length, out bool useCandidate)
    {
        length = 0;
        useCandidate = false;
        Keys current = keys;
        if (!IceStunMessage.TryParse(packet, out IceStunMessageView message) ||
            message.Class != StunMessageClass.Request ||
            message.Username != current.ExpectedUsername ||
            !IceStunMessage.VerifyIntegrity(packet, message, current.LocalKey))
        {
            return false;
        }

        useCandidate = message.UseCandidate;
        return IceStunMessage.TryWriteBindingSuccessResponse(response, message.TransactionId, source, current.LocalKey, out length);
    }

    private static async Task<bool> ReadExactlyAsync(Stream stream, byte[] buffer, CancellationToken cancellationToken)
    {
        int read = 0;
        while (read < buffer.Length)
        {
            int count = await stream.ReadAsync(buffer.AsMemory(read), cancellationToken);
            if (count == 0)
            {
                return false;
            }

            read += count;
        }

        return true;
    }

    private sealed record Keys(IceCredentials Local, IceCredentials Remote)
    {
        public byte[] LocalKey { get; } = IceStunMessage.CreateShortTermKey(Local.Password);

        public string ExpectedUsername { get; } = Local.UsernameFragment + ":" + Remote.UsernameFragment;
    }

    /// <summary>One accepted connection.</summary>
    internal sealed class Connection
    {
        private readonly Socket socket;
        private readonly SemaphoreSlim sendGate = new(1, 1);
        private volatile TaskCompletionSource resumed = CompletedSource();
        public int FramesReceived;

        public Connection(Socket socket)
        {
            this.socket = socket;
            Stream = new NetworkStream(socket, ownsSocket: true);
            RemoteEndPoint = (IPEndPoint)socket.RemoteEndPoint!;
        }

        public NetworkStream Stream { get; }

        public IPEndPoint RemoteEndPoint { get; }

        /// <summary>Gets a source completed when the client closed the connection (or it failed).</summary>
        public TaskCompletionSource EndOfStream { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Sets the receive buffer, before reading stops, so a stalled reader backs the sender up sooner.</summary>
        public void ShrinkReceiveBuffer() => socket.ReceiveBufferSize = 4096;

        /// <summary>Stops reading, so the client's writes back up.</summary>
        public void PauseReading() => resumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        public void ResumeReading() => resumed.TrySetResult();

        public Task WaitUntilReadingAsync(CancellationToken cancellationToken) => resumed.Task.WaitAsync(cancellationToken);

        /// <summary>Sends one RFC 4571 frame.</summary>
        public async Task SendAsync(byte[] payload)
        {
            byte[] frame = new byte[2 + payload.Length];
            BinaryPrimitives.WriteUInt16BigEndian(frame, (ushort)payload.Length);
            payload.CopyTo(frame, 2);
            await sendGate.WaitAsync();
            try
            {
                await Stream.WriteAsync(frame);
            }
            finally
            {
                sendGate.Release();
            }
        }

        public void Close()
        {
            try
            {
                socket.Shutdown(SocketShutdown.Both);
            }
            catch (Exception)
            {
            }

            Stream.Dispose();
        }

        private static TaskCompletionSource CompletedSource()
        {
            var source = new TaskCompletionSource();
            source.SetResult();
            return source;
        }
    }
}

/// <summary>A meter factory whose meters a test listens to alone, so parallel tests never mix their measurements.</summary>
internal sealed class TestMeterFactory : IMeterFactory
{
    private readonly List<Meter> meters = [];

    public Meter Create(MeterOptions options)
    {
        var meter = new Meter(options.Name, options.Version, options.Tags, scope: this);
        lock (meters)
        {
            meters.Add(meter);
        }

        return meter;
    }

    public void Dispose()
    {
        lock (meters)
        {
            foreach (Meter meter in meters)
            {
                meter.Dispose();
            }
        }
    }
}

/// <summary>Collects the <c>outcome</c> tags of <c>hpd.webrtc.ice_tcp.pairs</c> measured by meters of one factory.</summary>
internal sealed class IceTcpPairOutcomes : IDisposable
{
    private readonly MeterListener listener = new();
    private readonly ConcurrentQueue<string> outcomes = new();

    public IceTcpPairOutcomes(IMeterFactory factory)
    {
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name == "hpd.webrtc.ice_tcp.pairs" && ReferenceEquals(instrument.Meter.Scope, factory))
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            foreach (KeyValuePair<string, object?> tag in tags)
            {
                if (tag.Key == "outcome")
                {
                    for (long i = 0; i < value; i++)
                    {
                        outcomes.Enqueue((string)tag.Value!);
                    }
                }
            }
        });
        listener.Start();
    }

    public string[] All => [.. outcomes];

    public void Dispose() => listener.Dispose();
}

/// <summary>A logger factory that keeps every event id written at any level, for assertions.</summary>
internal sealed class EventIdLoggerFactory : ILoggerFactory
{
    private readonly ConcurrentQueue<(int Id, LogLevel Level, string Message)> entries = new();

    public (int Id, LogLevel Level, string Message)[] Entries => [.. entries];

    public int Count(int id) => entries.Count(entry => entry.Id == id);

    public void AddProvider(ILoggerProvider provider)
    {
    }

    public ILogger CreateLogger(string categoryName) => new Logger(this);

    public void Dispose()
    {
    }

    private sealed class Logger(EventIdLoggerFactory owner) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            owner.entries.Enqueue((eventId.Id, logLevel, formatter(state, exception)));
    }
}

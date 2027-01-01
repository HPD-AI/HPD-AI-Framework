using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using FluentAssertions;
using HPD.Environment.Sandboxing.Network;
using Xunit;

namespace HPD.Environment.Sandboxing.Tests.Network;

/// <summary>Both ends of the way out of a Windows sandbox, which are the same code. Here they are in one process.</summary>
public sealed class ConnectionCarrierTests : IDisposable
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    private readonly AnonymousPipeServerStream _toOutside = new(PipeDirection.In), _toInside = new(PipeDirection.In);
    private readonly AnonymousPipeClientStream _fromInside, _fromOutside;
    private readonly TcpListener _entrance = new(IPAddress.Loopback, 0), _server = new(IPAddress.Loopback, 0);
    private readonly List<Socket> _sockets = [];

    public ConnectionCarrierTests()
    {
        _fromInside = new(PipeDirection.Out, _toOutside.ClientSafePipeHandle);
        _fromOutside = new(PipeDirection.Out, _toInside.ClientSafePipeHandle);
        _entrance.Start();
        _server.Start();
    }

    public void Dispose()
    {
        foreach (var socket in _sockets)
            socket.Dispose();
        _entrance.Dispose();
        _server.Dispose();
        // Each end stops when the other one's output is closed.
        foreach (var pipe in new Stream[] { _fromInside, _fromOutside, _toOutside, _toInside })
            pipe.Dispose();
    }

    private static Task Run(ConnectionCarrier carrier) => Task.Factory.StartNew(carrier.Run, TaskCreationOptions.LongRunning);

    private async Task<Socket> ToServerAsync()
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await socket.ConnectAsync(_server.LocalEndpoint);
        return socket;
    }

    private Task Start(Func<Task<Socket>>? connect = null)
    {
        var inside = new ConnectionCarrier(_toInside, _fromInside);
        _ = Run(inside);
        _ = Task.Run(async () =>
        {
            while (true)
                inside.Add(await _entrance.AcceptSocketAsync());
        });
        return Run(new ConnectionCarrier(_toOutside, _fromOutside, connect ?? ToServerAsync));
    }

    /// <summary>A connection made in the sandbox, and the same one at the server.</summary>
    private async Task<(NetworkStream Client, NetworkStream Server)> PairAsync()
    {
        var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        _sockets.Add(client);
        await client.ConnectAsync(_entrance.LocalEndpoint);
        await client.SendAsync(new byte[] { 7 });
        var server = await _server.AcceptSocketAsync().WaitAsync(Limit);
        _sockets.Add(server);
        var stream = new NetworkStream(server);
        Assert.Equal(7, await Task.Run(stream.ReadByte).WaitAsync(Limit));
        return (new NetworkStream(client), stream);
    }

    private static async Task<byte[]> ReadAllAsync(Stream stream)
    {
        var all = new MemoryStream();
        await stream.CopyToAsync(all).WaitAsync(Limit);
        return all.ToArray();
    }

    [Fact]
    public async Task ManyAtOnce_ArriveWhole_InBothDirections()
    {
        _ = Start();
        var pairs = new List<(NetworkStream Client, NetworkStream Server)>();
        for (int i = 0; i < 20; i++)
            pairs.Add(await PairAsync());

        await Task.WhenAll(pairs.Select(async pair =>
        {
            byte[] up = RandomNumberGenerator.GetBytes(1_500_000), down = RandomNumberGenerator.GetBytes(2_500_000);
            Task<byte[]> upArrives = ReadAllAsync(pair.Server), downArrives = ReadAllAsync(pair.Client);
            await Task.WhenAll(SendAsync(pair.Client, up), SendAsync(pair.Server, down));
            Assert.True((await upArrives).AsSpan().SequenceEqual(up));
            Assert.True((await downArrives).AsSpan().SequenceEqual(down));
        }));

        static async Task SendAsync(NetworkStream stream, byte[] bytes)
        {
            await stream.WriteAsync(bytes);
            stream.Socket.Shutdown(SocketShutdown.Send);
        }
    }

    [Fact]
    public async Task OneThatNobodyReads_HoldsUpNoOther()
    {
        _ = Start();
        var stuck = await PairAsync();
        var other = await PairAsync();
        using var stop = new CancellationTokenSource();
        long sent = 0;
        var flood = Task.Run(async () =>
        {
            byte[] piece = new byte[64 * 1024];
            while (true)
            {
                await stuck.Server.WriteAsync(piece, stop.Token);
                Interlocked.Add(ref sent, piece.Length);
            }
        });
        for (long before = -1; before != Interlocked.Read(ref sent);)
        {
            before = Interlocked.Read(ref sent);
            await Task.Delay(300);
        }

        sent.Should().BeLessThan(50_000_000, "it has to wait");
        await other.Server.WriteAsync("still"u8.ToArray());
        byte[] answer = new byte[5];
        await other.Client.ReadExactlyAsync(answer).AsTask().WaitAsync(Limit);
        Assert.Equal("still"u8.ToArray(), answer);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => flood);
    }

    [Fact]
    public async Task OneThatBreaks_EndsAtTheOtherSide()
    {
        _ = Start();
        var (client, server) = await PairAsync();
        client.Socket.LingerState = new LingerOption(true, 0);
        client.Socket.Dispose();

        // The end or an error, but not silence.
        try { Assert.Empty(await ReadAllAsync(server)); }
        catch (IOException) { }
    }

    [Fact]
    public async Task WhenTheServerIsNotThere_TheConnectionEnds()
    {
        _ = Start(() => throw new SocketException((int)SocketError.ConnectionRefused));
        using var client = new TcpClient();
        await client.ConnectAsync((IPEndPoint)_entrance.LocalEndpoint);
        await client.GetStream().WriteAsync(new byte[] { 1 });

        try { Assert.Empty(await ReadAllAsync(client.GetStream())); }
        catch (IOException) { }
    }

    [Fact]
    public async Task WhenOneSideEnds_EveryConnectionEnds()
    {
        var outside = Start();
        var (_, server) = await PairAsync();
        _fromInside.Dispose();

        await outside.WaitAsync(Limit);
        try { Assert.Empty(await ReadAllAsync(server)); }
        catch (IOException) { }
    }

    public static TheoryData<int[]> Lies => new()
    {
        new[] { 1, 256 * 1024 + 1 },
        new[] { 1, int.MaxValue },
        new[] { 1, int.MinValue + 1 },
        // It allows more than it has room for.
        new[] { 1, 0, 1, -1 },
        // It goes on after it said that was all.
        new[] { 1, 0, 1, 0 },
    };

    [Theory]
    [MemberData(nameof(Lies))]
    public async Task ASandboxThatBreaksTheRules_IsCutOff(int[] frames)
    {
        // It never connects, so nothing makes room.
        var outside = Run(new ConnectionCarrier(_toOutside, _fromOutside, () => new TaskCompletionSource<Socket>().Task));
        foreach (int number in frames)
            _fromInside.Write(BitConverter.GetBytes(number));

        await Assert.ThrowsAsync<InvalidDataException>(() => outside.WaitAsync(Limit));
    }

    [Fact]
    public async Task ASandboxThatOpensConnectionsWithoutEnd_IsCutOff()
    {
        var outside = Run(new ConnectionCarrier(_toOutside, _fromOutside, () => new TaskCompletionSource<Socket>().Task));
        var writing = Task.Run(() =>
        {
            for (int id = 1; id < 3000; id++)
                _fromInside.Write([.. BitConverter.GetBytes(id), .. BitConverter.GetBytes(0)]);
        });

        await Assert.ThrowsAsync<InvalidDataException>(() => outside.WaitAsync(Limit));
        _toOutside.Dispose();
        try { await writing.WaitAsync(Limit); }
        catch (IOException) { }
    }

    /// <summary>As the page of a browser asks for many things at once: none of them may wait for ever.</summary>
    [Fact]
    public async Task ConnectionsThatStartTogether_AllGetAnAnswer()
    {
        var inside = new ConnectionCarrier(_toInside, _fromInside);
        _ = Run(inside);
        _ = Run(new ConnectionCarrier(_toOutside, _fromOutside, ToServerAsync));
        _ = Task.Run(async () =>
        {
            while (true)
            {
                var client = await _server.AcceptSocketAsync();
                _ = Task.Run(async () => { using (client) { byte[] one = new byte[1]; await client.ReceiveAsync(one); await client.SendAsync(one); } });
            }
        });

        for (int round = 0; round < 40; round++)
        {
            var clients = Enumerable.Range(0, 32).Select(_ => new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)).ToArray();
            try
            {
                foreach (var client in clients)
                {
                    await client.ConnectAsync(_entrance.LocalEndpoint);
                    // What it sends is there before it is carried.
                    await client.SendAsync("x"u8.ToArray());
                }

                foreach (var _ in clients)
                    inside.Add(await _entrance.AcceptSocketAsync());
                byte[][] answers = await Task.WhenAll(clients.Select(static async client =>
                {
                    byte[] one = new byte[1];
                    return await client.ReceiveAsync(one) == 1 ? one : [];
                })).WaitAsync(Limit);
                Assert.All(answers, static answer => Assert.Equal("x"u8.ToArray(), answer));
            }
            finally
            {
                foreach (var client in clients)
                    client.Dispose();
            }
        }
    }

    [Fact]
    public void TheProgramForTheInside_ComesWithTheLibrary()
    {
        using var program = typeof(ConnectionCarrier).Assembly.GetManifestResourceStream("hpd-sandbox-relay.exe");

        program.Should().NotBeNull();
        Assert.Equal("MZ"u8.ToArray(), new[] { (byte)program!.ReadByte(), (byte)program.ReadByte() });
    }
}

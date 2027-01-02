#nullable enable
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace HPD.Environment.Sandboxing.Network;

/// <summary>
/// Carries many connections over one pair of pipes. There is one at each end: the one in the sandbox accepts connections, and the one outside
/// makes each of them again. Neither trusts the other to keep to the rules.
/// </summary>
/// <remarks>
/// A frame is the number of a connection, a length and that many bytes. A length of 0 ends one direction, a negative one says that the other
/// side may send that much more, and <see cref="Gone"/> that the connection has failed. A side sends no more than it was allowed, so a
/// connection that nobody reads holds up only itself. Numbers go up in the order of each connection's first frame: a lower one that is not known
/// has ended.
/// </remarks>
/// <param name="connect">Makes a connection for one the other side has accepted; null for the side that accepts.</param>
internal sealed class ConnectionCarrier(Stream input, Stream output, Func<Task<Socket>>? connect = null)
{
    private const int Window = 256 * 1024, Piece = 32 * 1024, MostConnections = 512, Gone = int.MinValue;

    private readonly ConcurrentDictionary<int, Carried> _connections = new();
    private readonly ConcurrentDictionary<Carried, bool> _all = new();
    private readonly SemaphoreSlim _sending = new(1, 1);
    private int _last;

    /// <summary>Carries one more connection. One too many is closed.</summary>
    public void Add(Socket connection)
    {
        if (_all.Count >= MostConnections)
            connection.Dispose();
        else
            Start(new Carried(this), () => Task.FromResult(connection));
    }

    /// <summary>Works on the calling thread until the other side ends, and closes every connection then.</summary>
    /// <exception cref="InvalidDataException">The other side does not keep to the rules.</exception>
    public void Run()
    {
        byte[] head = new byte[8];
        try
        {
            while (Fill(head))
            {
                int id = BitConverter.ToInt32(head, 0), length = BitConverter.ToInt32(head, 4);
                if (length > Window || length < -Window && length != Gone)
                    throw new InvalidDataException("A frame is too long.");
                byte[] bytes = length > 0 ? new byte[length] : [];
                if (!Fill(bytes))
                    return;

                if (!_connections.TryGetValue(id, out Carried? connection))
                {
                    // Something may still arrive for one that has ended here.
                    if (connect is null || id <= _last)
                        continue;
                    // The other side counts fewer than this one, but for a moment.
                    if (_connections.Count >= 2 * MostConnections)
                        throw new InvalidDataException("There are too many connections.");
                    _last = id;
                    _connections[id] = connection = new Carried(this) { Id = id };
                    Start(connection, connect);
                }

                connection.Receive(length, bytes);
            }
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException)
        {
            // The other side has ended.
        }
        finally
        {
            foreach (Carried connection in _all.Keys)
                connection.End();
        }
    }

    private void Start(Carried connection, Func<Task<Socket>> make)
    {
        _all[connection] = true;
        _ = Task.Run(async () =>
        {
            await connection.CarryAsync(make).ConfigureAwait(false);
            _connections.TryRemove(connection.Id, out _);
            _all.TryRemove(connection, out _);
        });
    }

    private bool Fill(byte[] bytes)
    {
        for (int filled = 0; filled < bytes.Length;)
        {
            int read = input.Read(bytes, filled, bytes.Length - filled);
            if (read == 0)
                return false;
            filled += read;
        }

        return true;
    }

    private async Task SendAsync(Carried connection, int length, byte[]? bytes = null)
    {
        byte[] frame = new byte[8 + Math.Max(0, bytes is null ? 0 : length)];
        BitConverter.GetBytes(length).CopyTo(frame, 4);
        if (bytes is not null)
            Buffer.BlockCopy(bytes, 0, frame, 8, length);

        await _sending.WaitAsync().ConfigureAwait(false);
        try
        {
            // Its number only now: two that start together can come here in either order.
            if (connection.Id == 0)
            {
                connection.Id = ++_last;
                _connections[connection.Id] = connection;
            }

            BitConverter.GetBytes(connection.Id).CopyTo(frame, 0);
            await output.WriteAsync(frame, 0, frame.Length).ConfigureAwait(false);
            await output.FlushAsync().ConfigureAwait(false);
        }
        finally
        {
            _sending.Release();
        }
    }

    private sealed class Carried(ConnectionCarrier owner)
    {
        /// <summary>0 until it has sent something, on the side that accepted it.</summary>
        public int Id { get; set; }

        private readonly ConcurrentQueue<byte[]> _arrived = new();
        private readonly SemaphoreSlim _some = new(0), _mayMore = new(0);
        private int _waiting, _allowed = Window;
        private bool _all;
        private volatile bool _ended;
        private volatile Socket? _socket;

        /// <summary>Takes a frame, without waiting for anything.</summary>
        public void Receive(int length, byte[] bytes)
        {
            if (_ended)
                return;
            if (length == Gone)
            {
                End();
            }
            else if (length < 0)
            {
                if (Interlocked.Add(ref _allowed, -length) > Window)
                    throw new InvalidDataException("More was allowed than there is room for.");
                _mayMore.Release();
            }
            else
            {
                if (_all || Interlocked.Add(ref _waiting, length) > Window)
                    throw new InvalidDataException("More was sent than was allowed.");
                _all = length == 0;
                _arrived.Enqueue(bytes);
                _some.Release();
            }
        }

        public void End()
        {
            _ended = true;
            _socket?.Dispose();
            _some.Release();
            _mayMore.Release();
        }

        /// <summary>Works until both directions have ended. Does not throw.</summary>
        public async Task CarryAsync(Func<Task<Socket>> make)
        {
            await OrFailAsync(async () =>
            {
                Socket socket = _socket = await make().ConfigureAwait(false);
                if (_ended)
                    return;
                socket.NoDelay = true;
                using var stream = new NetworkStream(socket, ownsSocket: false);
                await Task.WhenAll(OrFailAsync(() => GiveAsync(socket, stream)), OrFailAsync(() => TakeAsync(stream))).ConfigureAwait(false);
            }).ConfigureAwait(false);
            End();
        }

        private async Task OrFailAsync(Func<Task> work)
        {
            try
            {
                await work().ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or SocketException or ObjectDisposedException or InvalidOperationException)
            {
                if (_ended)
                    return;
                End();
                try { await owner.SendAsync(this, Gone).ConfigureAwait(false); }
                catch (Exception gone) when (gone is IOException or ObjectDisposedException or InvalidOperationException)
                {
                    // There is nobody to tell.
                }
            }
        }

        private async Task GiveAsync(Socket socket, NetworkStream stream)
        {
            while (true)
            {
                await _some.WaitAsync().ConfigureAwait(false);
                if (_ended || !_arrived.TryDequeue(out byte[]? bytes))
                    return;
                if (bytes.Length == 0)
                {
                    socket.Shutdown(SocketShutdown.Send);
                    return;
                }

                await stream.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
                Interlocked.Add(ref _waiting, -bytes.Length);
                await owner.SendAsync(this, -bytes.Length).ConfigureAwait(false);
            }
        }

        private async Task TakeAsync(NetworkStream stream)
        {
            byte[] buffer = new byte[Piece];
            while (!_ended)
            {
                int allowed = Volatile.Read(ref _allowed);
                if (allowed == 0)
                {
                    await _mayMore.WaitAsync().ConfigureAwait(false);
                    continue;
                }

                int read = await stream.ReadAsync(buffer, 0, Math.Min(Piece, allowed)).ConfigureAwait(false);
                if (read > 0)
                    Interlocked.Add(ref _allowed, -read);
                await owner.SendAsync(this, read, buffer).ConfigureAwait(false);
                if (read == 0)
                    return;
            }
        }
    }
}

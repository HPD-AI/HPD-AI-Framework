#nullable enable

using System.Net.WebSockets;
using System.Threading.Tasks.Sources;

namespace HPD.Audio.Carriers.Twilio.Tests;

/// <summary>
/// An in-memory, allocation-free duplex stream pair for <see cref="WebSocket.CreateFromStream(Stream, WebSocketCreationOptions)"/>:
/// writes complete at once, reads wait on a reused value-task source.
/// </summary>
internal sealed class LoopbackStream : Stream
{
    private readonly Pipe incoming;
    private readonly Pipe outgoing;

    private LoopbackStream(Pipe incoming, Pipe outgoing)
    {
        this.incoming = incoming;
        this.outgoing = outgoing;
    }

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => true;

    public override long Length => throw new NotSupportedException();

    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    /// <summary>Creates a connected pair of sockets: the server side (the application's) and the client side (the carrier's).</summary>
    public static (WebSocket Server, WebSocket Client) CreateSocketPair()
    {
        var toServer = new Pipe();
        var toClient = new Pipe();
        var server = WebSocket.CreateFromStream(new LoopbackStream(toServer, toClient), new WebSocketCreationOptions { IsServer = true, KeepAliveInterval = TimeSpan.Zero });
        var client = WebSocket.CreateFromStream(new LoopbackStream(toClient, toServer), new WebSocketCreationOptions { IsServer = false, KeepAliveInterval = TimeSpan.Zero });
        return (server, client);
    }

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => incoming.ReadAsync(buffer);

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        incoming.ReadAsync(buffer.AsMemory(offset, count)).AsTask();

    public override int Read(byte[] buffer, int offset, int count) => incoming.ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        outgoing.Write(buffer.Span);
        return ValueTask.CompletedTask;
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        outgoing.Write(buffer.AsSpan(offset, count));
        return Task.CompletedTask;
    }

    public override void Write(byte[] buffer, int offset, int count) => outgoing.Write(buffer.AsSpan(offset, count));

    public override void Flush()
    {
    }

    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        incoming.Complete();
        outgoing.Complete();
        base.Dispose(disposing);
    }

    /// <summary>One direction: a growable byte queue with one waiting reader.</summary>
    private sealed class Pipe : IValueTaskSource<int>
    {
        private readonly object gate = new();
        private ManualResetValueTaskSourceCore<int> core = new() { RunContinuationsAsynchronously = true };
        private byte[] buffer = new byte[64 * 1024];
        private int start;
        private int count;
        private bool completed;
        private bool waiting;
        private Memory<byte> destination;

        public void Write(ReadOnlySpan<byte> data)
        {
            lock (gate)
            {
                if (completed)
                {
                    throw new IOException("The loopback stream is closed.");
                }

                if (waiting)
                {
                    int direct = Math.Min(data.Length, destination.Length);
                    data[..direct].CopyTo(destination.Span);
                    data = data[direct..];
                    waiting = false;
                    destination = default;
                    Append(data);
                    core.SetResult(direct);
                    return;
                }

                Append(data);
            }
        }

        public ValueTask<int> ReadAsync(Memory<byte> into)
        {
            lock (gate)
            {
                if (count > 0)
                {
                    int n = Math.Min(count, into.Length);
                    buffer.AsSpan(start, n).CopyTo(into.Span);
                    start += n;
                    count -= n;
                    return new ValueTask<int>(n);
                }

                if (completed)
                {
                    return new ValueTask<int>(0);
                }

                core.Reset();
                waiting = true;
                destination = into;
                return new ValueTask<int>(this, core.Version);
            }
        }

        public void Complete()
        {
            lock (gate)
            {
                completed = true;
                if (waiting)
                {
                    waiting = false;
                    destination = default;
                    core.SetResult(0);
                }
            }
        }

        public int GetResult(short token) => core.GetResult(token);

        public ValueTaskSourceStatus GetStatus(short token) => core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) =>
            core.OnCompleted(continuation, state, token, flags);

        private void Append(ReadOnlySpan<byte> data)
        {
            if (data.IsEmpty)
            {
                return;
            }

            if (start + count + data.Length > buffer.Length)
            {
                if (count + data.Length > buffer.Length)
                {
                    Array.Resize(ref buffer, Math.Max(buffer.Length * 2, count + data.Length));
                }

                buffer.AsSpan(start, count).CopyTo(buffer);
                start = 0;
            }

            data.CopyTo(buffer.AsSpan(start + count));
            count += data.Length;
        }
    }
}

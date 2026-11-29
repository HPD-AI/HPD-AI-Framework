#nullable enable

using System.Net;
using System.Net.Sockets;

namespace HPD.Audio.Sip.Tests.Interop;

/// <summary>
/// A UDP relay between one client and one server over loopback that can drop chosen SIP messages, for retransmission
/// tests. The client sends to <see cref="EndPoint"/>; the relay forwards to the server from its own socket, so the
/// server sees the relay as the source (rport and received then matter), and forwards the server's datagrams back to
/// the last client address.
/// </summary>
internal sealed class LossyUdpRelay : IAsyncDisposable
{
    private readonly Socket socket;
    private readonly IPEndPoint server;
    private readonly Func<SipWireMessage, bool, bool> drop;
    private readonly CancellationTokenSource stopping = new();
    private readonly Task loop;
    private IPEndPoint? client;
    private int dropped;

    /// <param name="server">The server endpoint.</param>
    /// <param name="drop">Called for each parsed SIP message with true for client-to-server; returning true drops it.</param>
    public LossyUdpRelay(IPEndPoint server, Func<SipWireMessage, bool, bool> drop)
    {
        this.server = server;
        this.drop = drop;
        socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        EndPoint = (IPEndPoint)socket.LocalEndPoint!;
        loop = Task.Run(RunAsync);
    }

    public IPEndPoint EndPoint { get; }

    public int Dropped => Volatile.Read(ref dropped);

    public async ValueTask DisposeAsync()
    {
        await stopping.CancelAsync();
        socket.Dispose();
        try
        {
            await loop;
        }
        catch (OperationCanceledException)
        {
        }

        stopping.Dispose();
    }

    private async Task RunAsync()
    {
        byte[] buffer = new byte[65535];
        while (!stopping.IsCancellationRequested)
        {
            SocketReceiveFromResult received;
            try
            {
                received = await socket.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), stopping.Token);
            }
            catch (Exception) when (stopping.IsCancellationRequested)
            {
                return;
            }
            catch (SocketException)
            {
                continue;
            }

            var source = (IPEndPoint)received.RemoteEndPoint;
            bool fromServer = source.Equals(server);
            if (!fromServer)
            {
                client = source;
            }

            if (SipWireMessage.TryParse(buffer.AsSpan(0, received.ReceivedBytes), out SipWireMessage? message, out _) &&
                drop(message!, !fromServer))
            {
                Interlocked.Increment(ref dropped);
                continue;
            }

            IPEndPoint? target = fromServer ? client : server;
            if (target is not null)
            {
                await socket.SendToAsync(buffer.AsMemory(0, received.ReceivedBytes), SocketFlags.None, target);
            }
        }
    }
}

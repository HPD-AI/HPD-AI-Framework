#nullable enable

using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using HPD.Media.Stun;
using HPD.Media.WebRTC;

namespace HPD.Media.Tests.Shared;

/// <summary>
/// A STUN server on loopback that answers Binding requests with a mapped address it chooses (or the
/// real source address when none is given) and the source port it saw.
/// </summary>
internal sealed class LoopbackStunServer : IAsyncDisposable
{
    private readonly Socket socket = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    private readonly CancellationTokenSource stop = new();
    private readonly IPAddress? mappedAddress;
    private readonly Task serving;
    private int dropRemaining;

    public LoopbackStunServer(IPAddress? mappedAddress, int dropFirst = 0)
    {
        this.mappedAddress = mappedAddress;
        dropRemaining = dropFirst;
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        EndPoint = (IPEndPoint)socket.LocalEndPoint!;
        Options = new IceServerOptions { Uri = new Uri($"stun:127.0.0.1:{EndPoint.Port}") };
        serving = ServeAsync();
    }

    public IPEndPoint EndPoint { get; }

    public IceServerOptions Options { get; }

    /// <summary>Gets the source of every Binding request received, including dropped ones.</summary>
    public ConcurrentQueue<IPEndPoint> RequestSources { get; } = new();

    public async ValueTask DisposeAsync()
    {
        stop.Cancel();
        socket.Dispose();
        try
        {
            await serving;
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
        {
        }

        stop.Dispose();
    }

    private async Task ServeAsync()
    {
        byte[] request = new byte[1500];
        byte[] response = new byte[64];
        EndPoint any = new IPEndPoint(IPAddress.Any, 0);
        while (!stop.IsCancellationRequested)
        {
            SocketReceiveFromResult received;
            try
            {
                received = await socket.ReceiveFromAsync(request, SocketFlags.None, any, stop.Token);
            }
            catch (SocketException) when (!stop.IsCancellationRequested)
            {
                continue;
            }

            var source = (IPEndPoint)received.RemoteEndPoint;
            RequestSources.Enqueue(source);
            if (Interlocked.Decrement(ref dropRemaining) >= 0)
            {
                continue;
            }

            if (StunBindingMessage.TryWriteBindingSuccessResponseForRequest(
                    response,
                    request.AsSpan(0, received.ReceivedBytes),
                    new IPEndPoint(mappedAddress ?? source.Address, source.Port),
                    out int length))
            {
                _ = await socket.SendToAsync(response.AsMemory(0, length), SocketFlags.None, source, stop.Token);
            }
        }
    }
}

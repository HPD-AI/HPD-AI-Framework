#nullable enable

using System.Net;
using HPD.Media.Transport;

namespace HPD.Media.Congestion.Simulation;

/// <summary>
/// The datagram path of one simulated endpoint: what the transport sends is kept, with the time it was sent, until the simulation takes it
/// into its model of the network; nothing arrives on it (the simulation hands datagrams to the transport directly, at the time the model says).
/// </summary>
internal sealed class SimulationPath : IDatagramPath
{
    private readonly object gate = new();
    private readonly List<byte[]> sent = [];

    public IPEndPoint LocalEndPoint { get; } = new(IPAddress.Loopback, 10000);

    public IPEndPoint RemoteEndPoint { get; } = new(IPAddress.Loopback, 20000);

    public PathState State => PathState.Ready;

    public ValueTask<PathStateChange?> ReadStateChangeAsync(CancellationToken cancellationToken = default) =>
        ValueTask.FromResult<PathStateChange?>(null);

    public ValueTask<DatagramReceiveResult> ReceiveAsync(Memory<byte> destination, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(new DatagramReceiveResult { HasDatagram = false });

    public ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
    {
        byte[] copy = payload.ToArray();
        lock (gate)
        {
            sent.Add(copy);
        }

        return ValueTask.CompletedTask;
    }

    /// <summary>Takes the datagrams sent since the last call, in the order they were sent.</summary>
    public List<byte[]> Drain()
    {
        lock (gate)
        {
            if (sent.Count == 0)
            {
                return [];
            }

            List<byte[]> taken = [.. sent];
            sent.Clear();
            return taken;
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

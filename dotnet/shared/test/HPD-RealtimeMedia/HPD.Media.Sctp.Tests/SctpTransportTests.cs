#nullable enable

using System.Diagnostics;
using System.Threading.Channels;
using HPD.Media.Transport;

namespace HPD.Media.Sctp.Tests;

/// <summary>Two associations on real time over an in-process secure transport pair: the loops, closing, and throughput.</summary>
public sealed class SctpTransportTests
{
    [Fact]
    public async Task Associations_OverATransportPair_ExchangeAndShutDown()
    {
        (MemoryTransport left, MemoryTransport right) = MemoryTransport.Pair();
        await using var a = new SctpAssociation();
        await using var b = new SctpAssociation(new SctpAssociationOptions());
        ValueTask<DataChannel> openA = a.OpenNegotiatedAsync(new DataChannelOptions { Id = 100, Label = "reliable" });
        ValueTask<DataChannel> openB = b.OpenNegotiatedAsync(new DataChannelOptions { Id = 100, Label = "reliable" });
        a.Start(left);
        b.Start(right);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        DataChannel channelA = await openA.AsTask().WaitAsync(timeout.Token);
        DataChannel channelB = await openB.AsTask().WaitAsync(timeout.Token);
        Assert.Equal(DataChannelState.Open, channelA.State);
        await channelA.SendAsync("hello", timeout.Token);
        await foreach (DataChannelMessage message in channelB.ReadAsync(timeout.Token))
        {
            Assert.Equal("hello", message.GetText());
            break;
        }

        await a.ShutdownAsync(timeout.Token);
        await b.WaitForClosedAsync(timeout.Token);
        Assert.Contains("shut down", b.CloseReason);
        await left.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Theory]
    [InlineData(SecureApplicationDataCloseKind.CloseNotify, "close_notify")]
    [InlineData(SecureApplicationDataCloseKind.Alert, "alert")]
    public async Task TheTransportClosing_EndsTheAssociationWithTheReason(SecureApplicationDataCloseKind kind, string expected)
    {
        (MemoryTransport left, MemoryTransport right) = MemoryTransport.Pair();
        await using var a = new SctpAssociation();
        await using var b = new SctpAssociation();
        a.Start(left);
        b.Start(right);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await a.WaitForEstablishedAsync(timeout.Token);
        DataChannel channel = await a.OpenNegotiatedAsync(new DataChannelOptions { Id = 1, Label = "x" }, timeout.Token);
        left.CloseFromPeer(kind, "bad_record_mac");
        await a.WaitForClosedAsync(timeout.Token);
        Assert.Contains(expected, a.CloseReason);
        Assert.Equal(DataChannelState.Closed, channel.State);
        await Assert.ThrowsAsync<SctpAssociationException>(() => channel.SendAsync(new byte[1], DataChannelMessageKind.Binary, timeout.Token).AsTask());
    }

    [Fact]
    public async Task Dispose_SendsAbort_AndThePeerLearnsWhy()
    {
        (MemoryTransport left, MemoryTransport right) = MemoryTransport.Pair();
        var a = new SctpAssociation();
        await using var b = new SctpAssociation();
        a.Start(left);
        b.Start(right);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await b.WaitForEstablishedAsync(timeout.Token);
        await a.DisposeAsync();
        await b.WaitForClosedAsync(timeout.Token);
        Assert.Contains("user-initiated abort", b.CloseReason);
        Assert.True(left.Disposed.Task.IsCompleted);
    }

    [Fact]
    public async Task ReliableThroughput_OnALosslessTransport_IsAtLeastFiveMegabytesPerSecond()
    {
        (MemoryTransport left, MemoryTransport right) = MemoryTransport.Pair();
        await using var a = new SctpAssociation(new SctpAssociationOptions { RemoteMaxMessageSize = 0 });
        await using var b = new SctpAssociation();
        ValueTask<DataChannel> openA = a.OpenNegotiatedAsync(new DataChannelOptions { Id = 100, Label = "bulk" });
        ValueTask<DataChannel> openB = b.OpenNegotiatedAsync(new DataChannelOptions { Id = 100, Label = "bulk" });
        a.Start(left);
        b.Start(right);
        DataChannel sender = await openA;
        DataChannel receiver = await openB;
        const int Total = 32 * 1024 * 1024;
        byte[] chunk = new byte[16 * 1024];
        var clock = Stopwatch.StartNew();
        Task<long> reading = Task.Run(async () =>
        {
            long bytes = 0;
            await foreach (DataChannelMessage message in receiver.ReadAsync())
            {
                bytes += message.Data.Length;
                if (bytes >= Total)
                {
                    break;
                }
            }

            return bytes;
        });
        for (int sent = 0; sent < Total; sent += chunk.Length)
        {
            await sender.SendAsync(chunk);
        }

        Assert.Equal(Total, await reading.WaitAsync(TimeSpan.FromSeconds(60)));
        double rate = Total / clock.Elapsed.TotalSeconds;
        Assert.True(rate >= 5_000_000, $"{rate / 1e6:F1} MB/s");
    }

    /// <summary>An in-process secure transport: records go straight to the peer's queue.</summary>
    internal sealed class MemoryTransport : ISecureApplicationDataTransport
    {
        private readonly Channel<byte[]> inbound = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(4096) { FullMode = BoundedChannelFullMode.DropWrite });
        private MemoryTransport? peer;
        private (SecureApplicationDataCloseKind Kind, string Reason)? closed;

        public TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int MaximumPayloadSize => 1200;

        public static (MemoryTransport, MemoryTransport) Pair()
        {
            var left = new MemoryTransport();
            var right = new MemoryTransport();
            left.peer = right;
            right.peer = left;
            return (left, right);
        }

        public void CloseFromPeer(SecureApplicationDataCloseKind kind, string reason)
        {
            closed = (kind, reason);
            inbound.Writer.TryComplete();
        }

        public ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(Disposed.Task.IsCompleted, this);
            peer!.inbound.Writer.TryWrite(payload.ToArray());
            return ValueTask.CompletedTask;
        }

        public async ValueTask<SecureApplicationDataReceiveResult> ReceiveAsync(Memory<byte> destination, CancellationToken cancellationToken = default)
        {
            while (await inbound.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (inbound.Reader.TryRead(out byte[]? record))
                {
                    record.CopyTo(destination);
                    return SecureApplicationDataReceiveResult.Record(record.Length);
                }
            }

            return closed is { } end
                ? SecureApplicationDataReceiveResult.Closed(end.Kind, end.Reason)
                : SecureApplicationDataReceiveResult.Closed(SecureApplicationDataCloseKind.CloseNotify, "the peer closed");
        }

        public ValueTask DisposeAsync()
        {
            Disposed.TrySetResult();
            peer?.CloseFromPeer(SecureApplicationDataCloseKind.CloseNotify, "close_notify");
            return ValueTask.CompletedTask;
        }
    }
}

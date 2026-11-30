#nullable enable

using System.Threading.Channels;
using HPD.Media.Sctp;
using HPD.Media.Transport;

namespace HPD.Media.WebRTC.Tests.AotSmoke;

/// <summary>
/// The SCTP association the peer connection carries data channels on, alone and trimmed: two associations over an
/// in-process secure transport set up (both initiating), exchange reliable, lossy, empty and fragmented messages, reset a
/// stream on close, and shut down gracefully.
/// </summary>
public sealed class SctpAssociationSmokeTests
{
    [Fact]
    public async Task TwoAssociations_ExchangeMessages_ResetAStream_AndShutDown()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        (PairTransport left, PairTransport right) = PairTransport.Create();
        await using var a = new SctpAssociation(new SctpAssociationOptions { RemoteMaxMessageSize = 0 });
        await using var b = new SctpAssociation(new SctpAssociationOptions { RemoteMaxMessageSize = 0 });
        Task<DataChannel>[] opening =
        [
            a.OpenNegotiatedAsync(new DataChannelOptions { Id = 100, Label = "reliable" }, timeout.Token).AsTask(),
            b.OpenNegotiatedAsync(new DataChannelOptions { Id = 100, Label = "reliable" }, timeout.Token).AsTask(),
            a.OpenNegotiatedAsync(new DataChannelOptions { Id = 101, Label = "lossy", Ordered = false, MaxRetransmits = 0 }, timeout.Token).AsTask(),
            b.OpenNegotiatedAsync(new DataChannelOptions { Id = 101, Label = "lossy", Ordered = false, MaxRetransmits = 0 }, timeout.Token).AsTask()
        ];
        a.Start(left);
        b.Start(right);
        DataChannel[] channels = await Task.WhenAll(opening);
        Assert.Equal(SctpAssociationState.Established, a.State);

        byte[] large = new byte[200_000];
        Random.Shared.NextBytes(large);
        await channels[0].SendAsync("text", timeout.Token);
        await channels[0].SendAsync(large, DataChannelMessageKind.Binary, timeout.Token);
        await channels[0].SendAsync(ReadOnlyMemory<byte>.Empty, DataChannelMessageKind.Binary, timeout.Token);
        await channels[3].SendAsync(new byte[] { 7 }, DataChannelMessageKind.Binary, timeout.Token);

        var received = new List<DataChannelMessage>();
        await foreach (DataChannelMessage message in channels[1].ReadAsync(timeout.Token))
        {
            received.Add(message);
            if (received.Count == 3)
            {
                break;
            }
        }

        Assert.Equal("text", received[0].GetText());
        Assert.Equal(large, received[1].Data.ToArray());
        Assert.True(received[2] is { Kind: DataChannelMessageKind.Binary, Data.IsEmpty: true });
        await foreach (DataChannelMessage message in channels[2].ReadAsync(timeout.Token))
        {
            Assert.Equal(new byte[] { 7 }, message.Data.ToArray());
            break;
        }

        await channels[1].CloseAsync(timeout.Token);
        await channels[0].WaitForClosedAsync(timeout.Token);
        DataChannel reopened = await a.OpenNegotiatedAsync(new DataChannelOptions { Id = 100, Label = "again" }, timeout.Token);
        Assert.Equal(DataChannelState.Open, reopened.State);

        await a.ShutdownAsync(timeout.Token);
        await b.WaitForClosedAsync(timeout.Token);
        Assert.Equal(SctpAssociationState.Closed, b.State);
        Assert.Equal(DataChannelState.Closed, channels[3].State);
    }

    /// <summary>A secure transport pair in memory: each send is one record at the other side.</summary>
    private sealed class PairTransport : ISecureApplicationDataTransport
    {
        private readonly Channel<byte[]> inbound = Channel.CreateUnbounded<byte[]>();
        private PairTransport? peer;

        public int MaximumPayloadSize => 1200;

        public static (PairTransport, PairTransport) Create()
        {
            var left = new PairTransport();
            var right = new PairTransport();
            left.peer = right;
            right.peer = left;
            return (left, right);
        }

        public ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
        {
            peer!.inbound.Writer.TryWrite(payload.ToArray());
            return ValueTask.CompletedTask;
        }

        public async ValueTask<SecureApplicationDataReceiveResult> ReceiveAsync(Memory<byte> destination, CancellationToken cancellationToken = default)
        {
            while (await inbound.Reader.WaitToReadAsync(cancellationToken))
            {
                if (inbound.Reader.TryRead(out byte[]? record))
                {
                    record.CopyTo(destination);
                    return SecureApplicationDataReceiveResult.Record(record.Length);
                }
            }

            return SecureApplicationDataReceiveResult.Closed(SecureApplicationDataCloseKind.CloseNotify, "closed");
        }

        public ValueTask DisposeAsync()
        {
            peer?.inbound.Writer.TryComplete();
            inbound.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }
}

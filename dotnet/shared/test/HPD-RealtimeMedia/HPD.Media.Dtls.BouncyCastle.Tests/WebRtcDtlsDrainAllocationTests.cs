#nullable enable

using HPD.Media.Sdp;
using HPD.Media.Transport;
using HPD.Media.WebRTC;
using Xunit;

namespace HPD.Media.Dtls.BouncyCastle.Tests;

/// <summary>
/// The loop that reads the DTLS association of a connection without a data channel (V-S2 design section 7) allocates nothing per
/// record. Measured process-wide, so the class runs in the allocation collection; meaningful in Release builds only.
/// </summary>
[Collection(AllocationCollection.Name)]
public sealed partial class WebRtcPeerConnectionTests
{
    private const int DrainWarmup = 2_000;
    private const int DrainMeasured = 200_000;

    [ReleaseOnlyFact]
    public async Task DtlsDrainLoop_AllocatesNothingPerRecord()
    {
        var feed = new RecordFeed(DrainWarmup, DrainMeasured);
        Func<DtlsRole, ISecureHandshake> real = BouncyCastleDtlsSrtpHandshake.ForCalls();
        await using WebRtcPeerConnection offerer = WebRtcPeerConnection.Create(Options(PcmuOnly));
        await using WebRtcPeerConnection answerer = WebRtcPeerConnection.Create(Options(PcmuOnly) with { Dtls = role => new FeedingHandshake(real(role), feed) });
        _ = Add(offerer);
        await NegotiateAsync(offerer, answerer);
        await Task.WhenAll(offerer.WaitForConnectedAsync(), answerer.WaitForConnectedAsync()).WaitAsync(Timeout);

        // The loop reads as soon as the connection is up and is held after the warm-up; the measured records then flow at once.
        await feed.HeldAsync();
        long before = GC.GetTotalAllocatedBytes(precise: true);
        feed.Release();
        await feed.FinishedAsync();
        long allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
        int records = DrainMeasured;
        output.WriteLine($"{allocated} bytes over {records} records: {(double)allocated / records:F3} bytes per record.");
        
        // A record costs nothing; what remains is background work (timers, RTCP) of the two connections over the measured time.
        Assert.True(allocated / (double)records < 1.0, $"{allocated} bytes over {records} records");
    }

    private sealed class RecordFeed(int warmup, int measured)
    {
        private readonly TaskCompletionSource open = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource held = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int received;

        public bool TryNext(out Task? wait)
        {
            int n = Interlocked.Increment(ref received);
            wait = null;
            if (n == warmup + 1)
            {
                held.TrySetResult();
                wait = open.Task;
                return true;
            }

            if (n == warmup + measured + 2)
            {
                finished.TrySetResult();
            }

            return n <= warmup + measured + 1;
        }

        public Task HeldAsync() => held.Task.WaitAsync(TimeSpan.FromSeconds(60));

        public void Release() => open.TrySetResult();

        public Task FinishedAsync() => finished.Task.WaitAsync(TimeSpan.FromSeconds(60));
    }

    private sealed class FeedingHandshake(ISecureHandshake real, RecordFeed feed) : ISecureHandshake
    {
        public async ValueTask<SecureHandshakeResult> HandshakeAsync(
            IDatagramPath path, LocalCertificate localCertificate, SecureHandshakeOptions options, CancellationToken cancellationToken = default)
        {
            SecureHandshakeResult result = await real.HandshakeAsync(path, localCertificate, options, cancellationToken);
            return result.ApplicationData is { } data ? result with { ApplicationData = new Feeding(data, feed) } : result;
        }
    }

    /// <summary>Answers every receive with a record at once (a completed <see cref="ValueTask{TResult}"/>), then waits for cancellation.</summary>
    private sealed class Feeding(ISecureApplicationDataTransport inner, RecordFeed feed) : ISecureApplicationDataTransport
    {
        public int MaximumPayloadSize => inner.MaximumPayloadSize;

        public ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default) => inner.SendAsync(payload, cancellationToken);

        public ValueTask<SecureApplicationDataReceiveResult> ReceiveAsync(Memory<byte> destination, CancellationToken cancellationToken = default)
        {
            if (!feed.TryNext(out Task? wait))
            {
                return inner.ReceiveAsync(destination, cancellationToken);
            }

            return wait is null
                ? new ValueTask<SecureApplicationDataReceiveResult>(SecureApplicationDataReceiveResult.Record(1))
                : WaitThenRecordAsync(wait);
        }

        private static async ValueTask<SecureApplicationDataReceiveResult> WaitThenRecordAsync(Task wait)
        {
            await wait.ConfigureAwait(false);
            return SecureApplicationDataReceiveResult.Record(1);
        }

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}

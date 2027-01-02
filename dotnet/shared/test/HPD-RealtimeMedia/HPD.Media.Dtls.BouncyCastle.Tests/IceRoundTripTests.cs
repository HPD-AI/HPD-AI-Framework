#nullable enable

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using HPD.Media.Stun;
using HPD.Media.Transport;
using HPD.Media.WebRTC;

namespace HPD.Media.Dtls.BouncyCastle.Tests;

/// <summary>
/// The round trip of the selected ICE pair (design section 3.8, rank 2): measured from the RFC 7675 consent checks by transaction identifier, smoothed
/// 0.8 and 0.2, with no sample from a duplicate response, and started from the connectivity check that selected the pair when that check was sent
/// once (RFC 6298 section 3, Karn's rule: a retransmitted check gives no sample).
/// </summary>
public sealed class IceRoundTripTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task TheRoundTrip_FollowsTheSimulatedPathDelay_WithinTenPercent_AndTheTransportIsToldOfEachSample()
    {
        var inner = new RespondingPath(TimeSpan.FromMilliseconds(150));
        await using IceControlledDatagramPath path = Create(inner);
        var reported = new List<TimeSpan>();
        path.SetRoundTripListener(sample =>
        {
            lock (reported)
            {
                reported.Add(sample);
            }
        });
        Assert.Null(path.RoundTrip);
        using var reading = new CancellationTokenSource();
        Task reader = ReadAsync(path, reading.Token);

        await WaitUntilAsync(() => Reported(reported) >= 6);

        TimeSpan roundTrip = path.RoundTrip!.Value;
        AssertWithinTheDelaysTaken(roundTrip, inner, TimeSpan.FromMilliseconds(150));
        lock (reported)
        {
            Assert.Equal(path.RoundTrip, reported[^1]);
        }

        await reading.CancelAsync();
        await reader;
    }

    [Fact]
    public async Task TheRoundTrip_IsSmoothedWithEightTenthsOfTheOldAndTwoTenthsOfTheNewSample()
    {
        var inner = new RespondingPath(TimeSpan.FromMilliseconds(100));
        await using IceControlledDatagramPath path = Create(inner);
        var reported = new List<TimeSpan>();
        path.SetRoundTripListener(sample =>
        {
            lock (reported)
            {
                reported.Add(sample);
            }
        });
        using var reading = new CancellationTokenSource();
        Task reader = ReadAsync(path, reading.Token);
        await WaitUntilAsync(() => Reported(reported) >= 4);

        // The path slows to 300 ms: the next sample moves the estimate a fifth of the way.
        int seen = Reported(reported);
        inner.Delay = TimeSpan.FromMilliseconds(300);
        await WaitUntilAsync(() => Reported(reported) > seen + 1);
        TimeSpan before;
        TimeSpan after;
        lock (reported)
        {
            // Answers in flight at the change still carry the old delay, and a late timer moves the estimate by a few
            // milliseconds on its own. The first slow sample is the first whose own value, recovered from the two estimates
            // around it, is nearer 300 ms than 100 ms.
            int first = Enumerable.Range(seen, reported.Count - seen)
                .First(i => (reported[i].TotalMilliseconds - (0.8 * reported[i - 1].TotalMilliseconds)) / 0.2 > 200);
            before = reported[first - 1];
            after = reported[first];
        }

        // The new sample is the delay the first slow answer actually took (its timer can fire late), not the 300 ms asked for.
        double slow = inner.Delays.First(d => d.Asked == TimeSpan.FromMilliseconds(300)).Took.TotalMilliseconds;
        double expected = (0.8 * before.TotalMilliseconds) + (0.2 * slow);
        Assert.InRange(after.TotalMilliseconds, expected * 0.93, expected * 1.07);

        await reading.CancelAsync();
        await reader;
    }

    [Fact]
    public async Task ADuplicateOfAResponse_GivesNoSecondSample()
    {
        // Each response is delivered again 450 ms after the first. A duplicate that counted would measure 600 ms and pull the estimate up by 90 ms.
        var inner = new RespondingPath(TimeSpan.FromMilliseconds(150)) { DuplicateAfter = TimeSpan.FromMilliseconds(450) };
        await using IceControlledDatagramPath path = Create(inner);
        var reported = new List<TimeSpan>();
        path.SetRoundTripListener(sample =>
        {
            lock (reported)
            {
                reported.Add(sample);
            }
        });
        using var reading = new CancellationTokenSource();
        Task reader = ReadAsync(path, reading.Token);

        await WaitUntilAsync(() => Reported(reported) >= 8);
        await Task.Delay(600);

        // Every sample was the answer to the first delivery of a check: 8 checks, 8 samples, none of them near 600 ms.
        TimeSpan[] samples;
        lock (reported)
        {
            samples = [.. reported];
        }

        AssertWithinTheDelaysTaken(path.RoundTrip!.Value, inner, TimeSpan.FromMilliseconds(150));
        Assert.True(inner.Duplicates >= 4, $"{inner.Duplicates} duplicates were delivered");
        Assert.True(samples.Length <= inner.ChecksAnswered, $"{samples.Length} samples for {inner.ChecksAnswered} checks");
        await reading.CancelAsync();
        await reader;
    }

    [Fact]
    public async Task ThePathStartsFromTheRoundTripOfTheCheckThatSelectedIt_AndTellsTheListenerAtOnce()
    {
        await using IceControlledDatagramPath path = Create(new RespondingPath(TimeSpan.FromHours(1)) { Silent = true }, initial: TimeSpan.FromMilliseconds(42));
        TimeSpan? told = null;

        path.SetRoundTripListener(sample => told = sample);

        Assert.Equal(TimeSpan.FromMilliseconds(42), path.RoundTrip);
        Assert.Equal(TimeSpan.FromMilliseconds(42), told);
    }

    [Fact]
    public async Task ARetransmittedConnectivityCheck_GivesNoSample_AndACheckSentOnceGivesTheRoundTripOfTheSelectedPair()
    {
        // Between the two agents a relay that carries 40 ms each way, less than the agent's first retransmission timeout of 100 ms. Its first run forwards
        // every check; its second drops the first transmission of each request, so the agent only ever gets an answer to a retransmission.
        (TimeSpan? sentOnce, TimeSpan longestHeld) = await SelectedPairRoundTripOrNullAsync(dropFirstTransmissions: false);
        (TimeSpan? retransmitted, _) = await SelectedPairRoundTripOrNullAsync(dropFirstTransmissions: true);

        // The delay, as long as the relay's timers really took (a busy machine's run late), and 20 ms for the scheduler.
        Assert.NotNull(sentOnce);
        Assert.InRange(sentOnce.Value.TotalMilliseconds, 80 * 0.9, 2 * longestHeld.TotalMilliseconds + 20);
        Assert.Null(retransmitted);
    }

    private static async Task<(TimeSpan? RoundTrip, TimeSpan LongestHeld)> SelectedPairRoundTripOrNullAsync(bool dropFirstTransmissions)
    {
        var offerer = new PublicHostFullIceDatagramPathFactory(new IceDatagramPathOptions { Mode = IceMode.PublicHostFull, BindEndPoint = new IPEndPoint(IPAddress.Loopback, 0), Role = IceRole.Controlling });
        var answerer = new PublicHostFullIceDatagramPathFactory(new IceDatagramPathOptions { Mode = IceMode.PublicHostFull, BindEndPoint = new IPEndPoint(IPAddress.Loopback, 0), Role = IceRole.Controlled });
        await using (offerer)
        await using (answerer)
        {
            IceCandidate offererCandidate = await FirstCandidateAsync(offerer);
            IceCandidate answererCandidate = await FirstCandidateAsync(answerer);
            await using var relay = new TwoWayRelay(offererCandidate.EndPoint!, answererCandidate.EndPoint!, TimeSpan.FromMilliseconds(40), dropFirstTransmissions);
            await offerer.SetRemoteCredentialsAsync(answerer.LocalCredentials);
            await answerer.SetRemoteCredentialsAsync(offerer.LocalCredentials);
            await offerer.AddRemoteCandidateAsync(answererCandidate with { EndPoint = relay.EndPoint });
            await answerer.AddRemoteCandidateAsync(offererCandidate with { EndPoint = relay.EndPoint });

            using var bothConnected = new CancellationTokenSource();
            Task<IDatagramPath> first = ConnectAndServeAsync(offerer, bothConnected.Token);
            Task<IDatagramPath> second = ConnectAndServeAsync(answerer, bothConnected.Token);
            IDatagramPath[] paths = await Task.WhenAll(first, second).WaitAsync(Timeout);
            await bothConnected.CancelAsync();
            try
            {
                return (((IceControlledDatagramPath)paths[0]).RoundTrip, relay.LongestHeld);
            }
            finally
            {
                foreach (IDatagramPath path in paths)
                {
                    await path.DisposeAsync();
                }
            }
        }
    }

    private static async Task<IDatagramPath> ConnectAndServeAsync(IIceDatagramPathFactory ice, CancellationToken bothConnected)
    {
        IDatagramPath path = await ice.ConnectAsync();
        _ = Task.Run(async () =>
        {
            byte[] buffer = new byte[2048];
            try
            {
                while (!bothConnected.IsCancellationRequested)
                {
                    await path.ReceiveAsync(buffer, bothConnected);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or InvalidOperationException)
            {
            }
        });
        return path;
    }

    private static async Task<IceCandidate> FirstCandidateAsync(IIceDatagramPathFactory factory)
    {
        IceCandidateEvent? first = await factory.ReadCandidateEventAsync().AsTask().WaitAsync(Timeout);
        Assert.NotNull(first);
        while (await factory.ReadCandidateEventAsync().AsTask().WaitAsync(Timeout) is { } next && next.Kind != IceCandidateEventKind.LocalCandidateGatheringComplete)
        {
        }

        return first.Value.Candidate;
    }

    private static IceControlledDatagramPath Create(RespondingPath inner, TimeSpan? initial = null)
    {
        var state = new IceAgentState(IceCredentials.CreateRandom(), IceCredentials.CreateRandom(), IceRole.Controlling, tieBreaker: 7);
        inner.Key = state.RemoteKey;
        return new IceControlledDatagramPath(
            inner,
            state,
            [],
            new IceConsentOptions
            {
                SendChecks = !inner.Silent,
                KeepAliveInterval = TimeSpan.FromMilliseconds(200),
                DegradedTimeout = TimeSpan.FromHours(1),
                FailedTimeout = TimeSpan.FromHours(2)
            },
            initialRoundTrip: initial);
    }

    private static int Reported(List<TimeSpan> reported)
    {
        lock (reported)
        {
            return reported.Count;
        }
    }

    private static async Task ReadAsync(IDatagramPath path, CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[2048];
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                await path.ReceiveAsync(buffer, cancellationToken);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or InvalidOperationException)
        {
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(clock.Elapsed < Timeout, "The condition did not come true.");
            await Task.Delay(10);
        }
    }

    /// <summary>
    /// The smoothed estimate lies within the delays the answers actually took, give or take 10%: it follows the path, whatever the
    /// OS's timers added to the delay asked for.
    /// </summary>
    private static void AssertWithinTheDelaysTaken(TimeSpan roundTrip, RespondingPath inner, TimeSpan asked)
    {
        double[] took = [.. inner.Delays.Where(d => d.Asked == asked).Select(d => d.Took.TotalMilliseconds)];
        Assert.NotEmpty(took);
        Assert.InRange(roundTrip.TotalMilliseconds, took.Min() * 0.9, took.Max() * 1.1);
    }

    /// <summary>The far end of a consent check path: answers each Binding request after a delay, signed as the peer's agent would.</summary>
    private sealed class RespondingPath(TimeSpan delay) : IDatagramPath
    {
        private readonly Channel<byte[]> inbound = Channel.CreateUnbounded<byte[]>();
        private readonly List<(TimeSpan Asked, TimeSpan Took)> delays = [];
        private long answered;
        private long duplicates;

        /// <summary>
        /// Gets the delay each answer actually took next to the delay asked for: a timer fires late by however much the OS adds
        /// (milliseconds on Linux, tens of them on a macOS VM), and the round trip the agent measures is the real one.
        /// </summary>
        public (TimeSpan Asked, TimeSpan Took)[] Delays
        {
            get
            {
                lock (delays)
                {
                    return [.. delays];
                }
            }
        }

        public TimeSpan Delay { get; set; } = delay;

        public TimeSpan? DuplicateAfter { get; init; }

        public bool Silent { get; init; }

        public byte[] Key { get; set; } = [];

        public long ChecksAnswered => Interlocked.Read(ref answered);

        public long Duplicates => Interlocked.Read(ref duplicates);

        public IPEndPoint LocalEndPoint { get; } = new(IPAddress.Loopback, 1);

        public IPEndPoint RemoteEndPoint { get; } = new(IPAddress.Loopback, 2);

        public PathState State => PathState.Ready;

        public ValueTask<PathStateChange?> ReadStateChangeAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<PathStateChange?>(null);

        public async ValueTask<DatagramReceiveResult> ReceiveAsync(Memory<byte> destination, CancellationToken cancellationToken = default)
        {
            byte[] datagram = await inbound.Reader.ReadAsync(cancellationToken);
            datagram.CopyTo(destination);
            return new DatagramReceiveResult { HasDatagram = true, BytesWritten = datagram.Length, LocalEndPoint = LocalEndPoint, RemoteEndPoint = RemoteEndPoint, ReceivedAt = DateTimeOffset.UtcNow, Hint = DatagramProtocolHint.Stun };
        }

        public ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
        {
            if (Silent || !IceStunMessage.TryParse(payload.Span, out IceStunMessageView request) || request.Class != StunMessageClass.Request)
            {
                return ValueTask.CompletedTask;
            }

            StunTransactionId transaction = request.TransactionId;
            TimeSpan wait = Delay;
            long sent = Stopwatch.GetTimestamp();
            _ = Task.Run(async () =>
            {
                await Task.Delay(wait);
                lock (delays)
                {
                    delays.Add((wait, Stopwatch.GetElapsedTime(sent)));
                }

                byte[] response = new byte[IceStunMessage.MaxMessageLength];
                Assert.True(IceStunMessage.TryWriteBindingSuccessResponse(response, transaction, RemoteEndPoint, Key, out int length));
                // Counted before the answer can be seen, so there is never a sample whose answer is not counted yet.
                Interlocked.Increment(ref answered);
                await inbound.Writer.WriteAsync(response[..length]);
                if (DuplicateAfter is { } later)
                {
                    await Task.Delay(later);
                    await inbound.Writer.WriteAsync(response[..length]);
                    Interlocked.Increment(ref duplicates);
                }
            });
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>One UDP socket both agents send to as their peer: it forwards each datagram to the other agent after a delay, and can drop the first transmission of each Binding request.</summary>
    private sealed class TwoWayRelay : IAsyncDisposable
    {
        private readonly Socket socket = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        private readonly IPEndPoint first;
        private readonly IPEndPoint second;
        private readonly TimeSpan delay;
        private readonly bool dropFirstTransmissions;
        private readonly HashSet<string> seen = [];
        private readonly CancellationTokenSource stop = new();
        private readonly Task loop;
        private long longestHeldTicks;

        public TwoWayRelay(IPEndPoint first, IPEndPoint second, TimeSpan delay, bool dropFirstTransmissions)
        {
            this.first = first;
            this.second = second;
            this.delay = delay;
            this.dropFirstTransmissions = dropFirstTransmissions;
            socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            EndPoint = (IPEndPoint)socket.LocalEndPoint!;
            loop = RunAsync();
        }

        public IPEndPoint EndPoint { get; }

        /// <summary>Gets the longest time a datagram was really held, arrival to departure.</summary>
        public TimeSpan LongestHeld => TimeSpan.FromTicks(Interlocked.Read(ref longestHeldTicks));

        private async Task RunAsync()
        {
            byte[] buffer = new byte[2048];
            EndPoint any = new IPEndPoint(IPAddress.Any, 0);
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    SocketReceiveFromResult result = await socket.ReceiveFromAsync(buffer, SocketFlags.None, any, stop.Token);
                    long arrivedAt = Stopwatch.GetTimestamp();
                    var from = (IPEndPoint)result.RemoteEndPoint;
                    IPEndPoint to = from.Equals(first) ? second : first;
                    byte[] datagram = buffer[..result.ReceivedBytes];
                    if (dropFirstTransmissions && from.Equals(first) && IceStunMessage.TryParse(datagram, out IceStunMessageView message) &&
                        message.Class == StunMessageClass.Request)
                    {
                        lock (seen)
                        {
                            if (seen.Add(Convert.ToHexString(datagram[8..20])))
                            {
                                continue;
                            }
                        }
                    }

                    _ = Task.Run(async () =>
                    {
                        await Task.Delay(delay);
                        InterlockedMax(ref longestHeldTicks, Stopwatch.GetElapsedTime(arrivedAt).Ticks);
                        try
                        {
                            await socket.SendToAsync(datagram, SocketFlags.None, to);
                        }
                        catch (ObjectDisposedException)
                        {
                        }
                    });
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
            {
            }
        }

        private static void InterlockedMax(ref long target, long value)
        {
            for (long seen = Interlocked.Read(ref target); value > seen;)
            {
                long was = Interlocked.CompareExchange(ref target, value, seen);
                if (was == seen)
                {
                    return;
                }

                seen = was;
            }
        }

        public async ValueTask DisposeAsync()
        {
            await stop.CancelAsync();
            socket.Dispose();
            await loop;
            stop.Dispose();
        }
    }
}

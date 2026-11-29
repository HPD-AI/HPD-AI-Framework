#nullable enable

using System.Collections.Concurrent;
using System.Net;
using System.Runtime.CompilerServices;
using HPD.Media.Sip.Tests.Sessions.Invite;
using HPD.Media.Sip.Tests.Transport;

namespace HPD.Media.Sip.Tests.Ua;

/// <summary>
/// Two full stacks on a loop network driven by a <see cref="SessionClock"/>: the caller at 192.0.2.1:5060 and the callee at
/// 192.0.2.2:5060 (UDP). The test moves protocol time in small steps; after each step the harness waits until the thread
/// pool, the network, and the executors of the live sessions are quiet, so work started at one instant finishes before
/// time moves on. Every wait is bounded in real time, so a stuck run fails instead of hanging.
/// </summary>
internal sealed class StackPairHarness : IAsyncDisposable
{
    public static readonly IPEndPoint CallerEndPoint = new(IPAddress.Parse("192.0.2.1"), 5060);
    public static readonly IPEndPoint CalleeEndPoint = new(IPAddress.Parse("192.0.2.2"), 5060);

    private readonly ConcurrentDictionary<SipInviteSession, byte> live = new();
    private bool disposed;

    public StackPairHarness(int seed = 1, Func<SipStackOptions, SipStackOptions>? configure = null, Func<SipStackOptions, SipStackOptions>? configureCallee = null)
    {
        Clock = new SessionClock();
        Network = new SipLoopNetwork(Clock, seed) { Impairment = new SipLoopImpairment(Latency: TimeSpan.FromMilliseconds(5)) };
        var resolver = new LoopResolver();
        Caller = SipStack.Start(Options(CallerEndPoint, configure), Network.CreateTransport(CallerEndPoint), resolver);
        Callee = SipStack.Start(Options(CalleeEndPoint, configureCallee ?? configure), Network.CreateTransport(CalleeEndPoint), resolver);

        SipStackOptions Options(IPEndPoint endPoint, Func<SipStackOptions, SipStackOptions>? adjust)
        {
            var options = new SipStackOptions
            {
                Listeners = [new SipListenerOptions { Protocol = SipTransportProtocol.Udp, EndPoint = endPoint }],
                TimeProvider = Clock,
                UserAgent = "HPD-Test"
            };
            return adjust?.Invoke(options) ?? options;
        }
    }

    public SessionClock Clock { get; }

    public SipLoopNetwork Network { get; }

    public SipStack Caller { get; }

    public SipStack Callee { get; }

    /// <summary>Gets the most real time one wait may take.</summary>
    public TimeSpan WallClockLimit { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>Gets the sessions the harness watches for quiescence that have not terminated.</summary>
    public int LiveSessions => live.Count;

    /// <summary>Watches a session's executor while it lives (sessions created through the harness are watched already).</summary>
    public void Watch(SipInviteSession session) => live.TryAdd(session, 0);

    /// <summary>Creates a session on the caller towards <c>sip:{user}@192.0.2.2</c>.</summary>
    public SipInviteSession Call(ISipSessionDescriptionHandler descriptions, string user = "bob", Func<SipInviteOptions, SipInviteOptions>? adjust = null)
    {
        var options = new SipInviteOptions
        {
            Target = SipUri.Parse($"sip:{user}@192.0.2.2"),
            From = SipNameAddress.Parse("<sip:alice@example.com>")
        };
        SipInviteSession session = Caller.CreateInvite(adjust?.Invoke(options) ?? options, descriptions);
        Watch(session);
        return session;
    }

    /// <summary>Runs protocol time in <paramref name="step"/> increments until <paramref name="condition"/> holds.</summary>
    public async Task RunUntilAsync(Func<bool> condition, TimeSpan maxProtocolTime, TimeSpan? step = null, Action? eachStep = null, [CallerArgumentExpression(nameof(condition))] string? text = null)
    {
        TimeSpan increment = step ?? TimeSpan.FromMilliseconds(10);
        TimeSpan end = Clock.Elapsed + maxProtocolTime;
        long wallStart = Environment.TickCount64;
        await QuiesceAsync();
        while (!condition())
        {
            if (Clock.Elapsed >= end)
            {
                Assert.Fail($"Protocol time ran out at {Clock.Elapsed} waiting for {text}.");
            }

            if (Environment.TickCount64 - wallStart > WallClockLimit.TotalMilliseconds)
            {
                Assert.Fail($"Timed out after {WallClockLimit.TotalSeconds} s of real time (protocol time {Clock.Elapsed}) waiting for {text}.");
            }

            eachStep?.Invoke();
            Clock.Advance(increment);
            await QuiesceAsync();
        }
    }

    /// <summary>Runs protocol time forward by <paramref name="duration"/>.</summary>
    public async Task RunAsync(TimeSpan duration, TimeSpan? step = null)
    {
        TimeSpan end = Clock.Elapsed + duration;
        await RunUntilAsync(() => Clock.Elapsed >= end, duration + TimeSpan.FromSeconds(1), step);
    }

    /// <summary>Waits for a task while running protocol time.</summary>
    public async Task<T> RunAsync<T>(Task<T> task, TimeSpan? max = null, [CallerArgumentExpression(nameof(task))] string? text = null)
    {
        await RunUntilAsync(() => task.IsCompleted, max ?? TimeSpan.FromSeconds(40), text: text);
        return await task;
    }

    /// <summary>Waits for a task while running protocol time.</summary>
    public async Task RunAsync(Task task, TimeSpan? max = null, [CallerArgumentExpression(nameof(task))] string? text = null)
    {
        await RunUntilAsync(() => task.IsCompleted, max ?? TimeSpan.FromSeconds(40), text: text);
        await task;
    }

    /// <summary>
    /// Waits until three consecutive checks, about a millisecond apart, see no new packet, no executor progress in the live
    /// sessions, no queued thread-pool work, and no thread-pool work completed beyond the check's own continuations (that
    /// last condition is waived after 20 checks, for runs that share the pool with other tests).
    /// </summary>
    public async Task QuiesceAsync()
    {
        long lastSent = -1;
        long lastProcessed = -1;
        int stable = 0;
        for (int round = 0; round < 1_000 && stable < 3; round++)
        {
            long completedBefore = ThreadPool.CompletedWorkItemCount;
            await Task.Delay(1);
            long completed = ThreadPool.CompletedWorkItemCount - completedBefore;

            long processed = 0;
            foreach (SipInviteSession session in live.Keys)
            {
                if (session.State == SipInviteSessionState.Terminated)
                {
                    live.TryRemove(session, out _);
                    continue;
                }

                processed += ((ISipSessionExtensionContext)session).Executor.ProcessedCount;
            }

            long sent = Network.SentCount;
            bool quiet = sent == lastSent && processed == lastProcessed && ThreadPool.PendingWorkItemCount == 0 && (completed <= 4 || round >= 20);
            stable = quiet ? stable + 1 : 0;
            lastSent = sent;
            lastProcessed = processed;
        }
    }

    /// <summary>Disposes both stacks while running protocol time, so the BYEs and CANCELs of disposal complete.</summary>
    public async Task DisposeStackAsync(SipStack stack)
    {
        Task dispose = stack.DisposeAsync().AsTask();
        long wallStart = Environment.TickCount64;
        while (!dispose.IsCompleted)
        {
            if (Environment.TickCount64 - wallStart > 30_000)
            {
                throw new TimeoutException("Disposing a stack did not finish within 30 s of real time.");
            }

            Clock.Advance(TimeSpan.FromMilliseconds(50));
            await QuiesceAsync();
        }

        await dispose;
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        await DisposeStackAsync(Caller);
        await DisposeStackAsync(Callee);
    }
}

/// <summary>A description handler that offers and answers one fixed SDP body; thread-safe and allocation-light.</summary>
internal sealed class FixedDescriptions : ISipSessionDescriptionHandler
{
    public static readonly FixedDescriptions Instance = new();

    private static readonly SipBody Sdp = SipBody.Sdp("v=0\r\no=- 1 1 IN IP4 192.0.2.1\r\ns=-\r\nc=IN IP4 192.0.2.1\r\nt=0 0\r\nm=audio 4000 RTP/AVP 0\r\n");

    public IReadOnlyList<string> ContentTypes { get; } = ["application/sdp"];

    public ValueTask<SipBody> CreateOfferAsync(SipOfferContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Sdp);

    public ValueTask<SipAnswerResult> AnswerAsync(SipBody offer, SipOfferContext context, CancellationToken cancellationToken) =>
        ValueTask.FromResult(SipAnswerResult.Accept(Sdp));

    public ValueTask<SipApplyResult> ApplyAnswerAsync(SipBody answer, SipAnswerContext context, CancellationToken cancellationToken) =>
        ValueTask.FromResult(SipApplyResult.Accept());

    public void OfferFailed(SipOfferContext context, SipResponse? response)
    {
    }

    public void AnswerDiscarded(SipOfferContext context)
    {
    }
}

#nullable enable

using System.Collections.Concurrent;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using HPD.Media.Sip.Tests.Transport;
using Microsoft.Extensions.Logging.Abstractions;

namespace HPD.Media.Sip.Tests.Sessions.Invite;

/// <summary>
/// A thread-safe manual clock for session tests: the transaction layers fire their timers on the test thread inside
/// <see cref="Advance"/>, while dialog executors arm and change timers from pool threads. Timers fire in due order
/// (ties in arm order), outside the lock, so callbacks may arm timers.
/// </summary>
internal sealed class SessionClock : TimeProvider
{
    private const int MaxFiresPerAdvance = 1_000_000;

    private readonly object gate = new();
    private readonly PriorityQueue<(ClockTimer Timer, long Generation), (long Due, long Sequence)> queue = new();
    private long now;
    private long sequence;

    public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch + TimeSpan.FromTicks(Volatile.Read(ref now));

    public override long GetTimestamp() => Volatile.Read(ref now);

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    /// <summary>Gets the time since the clock started.</summary>
    public TimeSpan Elapsed => TimeSpan.FromTicks(Volatile.Read(ref now));

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ClockTimer(this, callback, state);
        timer.Change(dueTime, period);
        return timer;
    }

    /// <summary>Gets the number of armed timers: scheduled, not disposed, and not superseded by a later change.</summary>
    public int ArmedTimerCount
    {
        get
        {
            lock (gate)
            {
                var armed = new HashSet<ClockTimer>(ReferenceEqualityComparer.Instance);
                foreach (((ClockTimer Timer, long Generation) item, _) in queue.UnorderedItems)
                {
                    if (item.Generation == item.Timer.Generation && !item.Timer.Disposed)
                    {
                        armed.Add(item.Timer);
                    }
                }

                return armed.Count;
            }
        }
    }

    /// <summary>Gets the due time of the next live timer, or null.</summary>
    public TimeSpan? NextDue
    {
        get
        {
            lock (gate)
            {
                while (queue.TryPeek(out (ClockTimer Timer, long Generation) item, out (long Due, long Sequence) priority))
                {
                    if (item.Generation == item.Timer.Generation && !item.Timer.Disposed)
                    {
                        return TimeSpan.FromTicks(priority.Due);
                    }

                    queue.Dequeue();
                }

                return null;
            }
        }
    }

    /// <summary>Fires every timer due at or before <paramref name="target"/> in order, then sets the clock to it.</summary>
    public void AdvanceTo(TimeSpan target)
    {
        int fired = 0;
        while (true)
        {
            if (++fired > MaxFiresPerAdvance)
            {
                throw new InvalidOperationException($"More than {MaxFiresPerAdvance} timers fired in one advance to {target}: a timer re-arms itself without moving time.");
            }

            ClockTimer? timer = null;
            lock (gate)
            {
                while (queue.TryPeek(out (ClockTimer Timer, long Generation) item, out (long Due, long Sequence) priority) && priority.Due <= target.Ticks)
                {
                    queue.Dequeue();
                    if (item.Generation != item.Timer.Generation || item.Timer.Disposed)
                    {
                        continue;
                    }

                    now = Math.Max(now, priority.Due);
                    timer = item.Timer;
                    timer.PrepareFire(now);
                    break;
                }
            }

            if (timer is null)
            {
                break;
            }

            timer.Invoke();
        }

        lock (gate)
        {
            now = Math.Max(now, target.Ticks);
        }
    }

    public void Advance(TimeSpan by) => AdvanceTo(Elapsed + by);

    private void Schedule(ClockTimer timer, long due)
    {
        queue.Enqueue((timer, timer.Generation), (due, sequence++));
    }

    private sealed class ClockTimer(SessionClock clock, TimerCallback callback, object? state) : ITimer
    {
        private long period;

        public long Generation { get; private set; }

        public bool Disposed { get; private set; }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (clock.gate)
            {
                if (Disposed)
                {
                    return false;
                }

                Generation++;
                this.period = period == Timeout.InfiniteTimeSpan ? 0 : period.Ticks;
                if (dueTime != Timeout.InfiniteTimeSpan)
                {
                    clock.Schedule(this, clock.now + Math.Max(0, dueTime.Ticks));
                }

                return true;
            }
        }

        public void PrepareFire(long at)
        {
            Generation++;
            if (period > 0)
            {
                clock.Schedule(this, at + period);
            }
        }

        public void Invoke() => callback(state);

        public void Dispose()
        {
            lock (clock.gate)
            {
                Disposed = true;
                Generation++;
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>A resolver for loop tests: IP literals resolve to themselves; thread-safe.</summary>
internal sealed class LiteralResolver : ISipResolver
{
    public ValueTask<IReadOnlyList<SipTarget>> ResolveAsync(SipUri target, SipResolveRequest request, CancellationToken cancellationToken)
    {
        string host = target.MaddrParameter ?? target.Host;
        if (!IPAddress.TryParse(host.Trim('[', ']'), out IPAddress? address))
        {
            return ValueTask.FromException<IReadOnlyList<SipTarget>>(new SipResolutionException(SipResolutionFailure.NotFound, host, "Only IP literals resolve in loop tests."));
        }

        SipTransportProtocol protocol = target.Transport?.ToLowerInvariant() switch
        {
            "tcp" => SipTransportProtocol.Tcp,
            "tls" => SipTransportProtocol.Tls,
            _ => SipTransportProtocol.Udp
        };
        return ValueTask.FromResult<IReadOnlyList<SipTarget>>([new SipTarget(protocol, new IPEndPoint(address, target.Port ?? 5060), null, host)]);
    }

    public void ReportFailure(SipTarget target, TimeSpan? retryAfter)
    {
    }
}

/// <summary>Routes what a node's transaction layer delivers to its dialog layer and to the test's INVITE handler.</summary>
internal sealed class SessionUser(SessionNode node) : ISipTransactionUser
{
    public void OnRequest(ISipServerTransaction transaction)
    {
        if (node.Dialogs.TryHandleRequest(transaction))
        {
            return;
        }

        SipRequest request = transaction.Request;
        if (request.Method == SipMethod.Invite)
        {
            if (SipIncomingInvite.TryCreate(node.Host, transaction) is { } invite)
            {
                node.Deliver(invite);
            }

            return;
        }

        SipInviteSession.RespondDirect(NullLogger.Instance, transaction, request.Method.IsKnown ? 405 : 501, null, null);
    }

    public bool OnAck(SipRequest ack, ISipServerTransaction? inviteTransaction) => node.Dialogs.OnAck(ack, inviteTransaction);

    public bool OnUnmatchedResponse(SipResponse response) => node.Dialogs.OnUnmatchedResponse(response);

    public void OnServerTransactionFailed(ISipServerTransaction transaction, SipServerTransactionFailure failure) =>
        node.Dialogs.TryHandleServerTransactionFailed(transaction, failure);
}

/// <summary>One user agent on the loop network: a real transaction layer, dialog layer, and session host.</summary>
internal sealed class SessionNode
{
    private readonly ConcurrentQueue<SipIncomingInvite> invites = new();

    public SessionNode(SessionHarness harness, string name, IPEndPoint endPoint, IReadOnlyList<ISipSessionExtensionFactory>? extensions, Func<int, int, int> random)
    {
        Name = name;
        EndPoint = endPoint;
        Transport = harness.Network.CreateTransport(endPoint, SipTransportProtocol.Udp, SipTransportProtocol.Tcp);
        Transactions = new SipTransactionLayer(Transport, harness.Resolver, new SipTransactionLayerOptions { TimeProvider = harness.Clock, UserAgent = "HPD-test" });
        Dialogs = new SipDialogLayer(Transactions, new SipDialogLayerOptions { TimeProvider = harness.Clock, UnhandledException = harness.Faults.Enqueue });
        Host = new SipSessionHost(Dialogs, (_, source) => new SipNameAddress(SipUri.Parse($"sip:{name}@{endPoint.Address}:{endPoint.Port}" + (source is { Protocol: SipTransportProtocol.Tcp } ? ";transport=tcp" : string.Empty))))
        {
            Timers = () => Transactions.Timers,
            UserAgent = "HPD-test",
            Extensions = extensions ?? [],
            RandomBetween = random,
            UnhandledException = harness.Faults.Enqueue
        };
        Transactions.Start(new SessionUser(this));
    }

    public string Name { get; }

    public IPEndPoint EndPoint { get; }

    public SipLoopTransport Transport { get; }

    public SipTransactionLayer Transactions { get; }

    public SipDialogLayer Dialogs { get; }

    public SipSessionHost Host { get; }

    public SipUri Uri(string user = "x", string? transport = null) =>
        SipUri.Parse($"sip:{user}@{EndPoint.Address}:{EndPoint.Port}" + (transport is null ? string.Empty : ";transport=" + transport));

    /// <summary>Gets or sets what to do with each incoming INVITE (on the receive path); null queues it for <see cref="TakeInvite"/>.</summary>
    public Action<SipIncomingInvite>? OnInvite { get; set; }

    public int PendingInvites => invites.Count;

    public void Deliver(SipIncomingInvite invite)
    {
        if (OnInvite is { } handler)
        {
            handler(invite);
        }
        else
        {
            invites.Enqueue(invite);
        }
    }

    public SipIncomingInvite TakeInvite()
    {
        Assert.True(invites.TryDequeue(out SipIncomingInvite? invite), Name + " has no incoming INVITE.");
        return invite;
    }
}

/// <summary>Records the offer/answer calls a session makes, and answers them as configured.</summary>
internal sealed class TestDescriptions(string party) : ISipSessionDescriptionHandler
{
    private readonly object gate = new();
    private readonly List<string> log = [];
    private int version;

    public IReadOnlyList<string> ContentTypes { get; set; } = ["application/sdp"];

    /// <summary>Gets or sets the answer policy (null accepts with a fresh answer).</summary>
    public Func<SipBody, SipOfferContext, SipAnswerResult>? Answer { get; set; }

    /// <summary>Gets or sets the policy for remote answers (null accepts).</summary>
    public Func<SipBody, SipAnswerContext, SipApplyResult>? Apply { get; set; }

    /// <summary>Gets or sets a task each AnswerAsync waits on first (null: none).</summary>
    public Func<Task>? AnswerGate { get; set; }

    /// <summary>Gets or sets whether <see cref="AnswerGate"/> ignores the session's token (a handler that never looks at it).</summary>
    public bool GateIgnoresCancellation { get; set; }

    public List<(SipOfferContext Context, SipBody Offer)> CreatedOffers { get; } = [];

    public List<(SipOfferContext Context, SipBody Offer, SipBody Answer)> Answered { get; } = [];

    public List<(SipAnswerContext Context, SipBody Answer)> Applied { get; } = [];

    public List<(SipOfferContext Context, SipResponse? Response)> Failed { get; } = [];

    /// <summary>Gets the contexts of answers the session discarded (never delivered).</summary>
    public List<SipOfferContext> Discarded { get; } = [];

    public IReadOnlyList<string> Log
    {
        get
        {
            lock (gate)
            {
                return [.. log];
            }
        }
    }

    public string Party => party;

    public static string Sdp(string owner, int version, int payloadType = 0) =>
        "v=0\r\n" +
        $"o={owner} {version} {version} IN IP4 host.{owner}.example\r\n" +
        "s= \r\n" +
        $"c=IN IP4 host.{owner}.example\r\n" +
        "t=0 0\r\n" +
        $"m=audio {49170 + version} RTP/AVP {payloadType}\r\n";

    public ValueTask<SipBody> CreateOfferAsync(SipOfferContext context, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            SipBody offer = SipBody.Sdp(Sdp(party, ++version));
            CreatedOffers.Add((context, offer));
            log.Add("offer " + context.Kind);
            return ValueTask.FromResult(offer);
        }
    }

    public async ValueTask<SipAnswerResult> AnswerAsync(SipBody offer, SipOfferContext context, CancellationToken cancellationToken)
    {
        if (AnswerGate is { } wait)
        {
            // The session cancels the token when it stops or the peer cancels the request; a gate never outlives that.
            await (GateIgnoresCancellation ? wait() : wait().WaitAsync(cancellationToken));
        }

        lock (gate)
        {
            SipAnswerResult result = Answer?.Invoke(offer, context) ?? SipAnswerResult.Accept(SipBody.Sdp(Sdp(party, ++version)));
            if (result.Accepted)
            {
                Answered.Add((context, offer, result.Answer));
            }

            log.Add((result.Accepted ? "answer " : "reject-offer ") + context.Kind);
            return result;
        }
    }

    public ValueTask<SipApplyResult> ApplyAnswerAsync(SipBody answer, SipAnswerContext context, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            SipApplyResult result = Apply?.Invoke(answer, context) ?? SipApplyResult.Accept();
            Applied.Add((context, answer));
            log.Add((result.Accepted ? "apply " : "reject-answer ") + context.OfferKind + (context.Provisional ? " provisional" : string.Empty) + " " + context.RemoteTag);
            return ValueTask.FromResult(result);
        }
    }

    public void OfferFailed(SipOfferContext context, SipResponse? response)
    {
        lock (gate)
        {
            Failed.Add((context, response));
            log.Add("offer-failed " + context.Kind + " " + (response?.StatusCode ?? 0));
        }
    }

    public void AnswerDiscarded(SipOfferContext context)
    {
        lock (gate)
        {
            Discarded.Add(context);
            log.Add("answer-discarded " + context.Kind);
        }
    }
}

/// <summary>
/// A scripted SIP peer on the loop network without a transaction layer: records what arrives and sends hand-written
/// messages, so tests control every response a session sees (forks, crossing messages, misbehaving peers).
/// </summary>
internal sealed class ScriptedPeer : ISipTransportSink
{
    private readonly SessionClock clock;
    private readonly ConcurrentQueue<Received> received = new();

    public ScriptedPeer(SessionHarness harness, IPEndPoint endPoint)
    {
        clock = harness.Clock;
        EndPoint = endPoint;
        Transport = harness.Network.CreateTransport(endPoint, SipTransportProtocol.Udp, SipTransportProtocol.Tcp);
        Transport.Start(this);
    }

    public IPEndPoint EndPoint { get; }

    public SipLoopTransport Transport { get; }

    public IReadOnlyList<Received> All => [.. received];

    /// <summary>Gets or sets an automatic reply for each arrival (null: none).</summary>
    public Func<Received, string?>? AutoReply { get; set; }

    public SipUri Uri(string user = "peer") => SipUri.Parse($"sip:{user}@{EndPoint.Address}:{EndPoint.Port}");

    public IReadOnlyList<Received> Requests(string method) =>
        All.Where(r => r.Message is SipRequest request && request.Method.Name == method).ToList();

    public IReadOnlyList<Received> Responses(int status) =>
        All.Where(r => r.Message is SipResponse response && response.StatusCode == status).ToList();

    public void OnMessage(ReadOnlySpan<byte> message, in SipTransportSource source)
    {
        SipParseResult result = SipMessageParser.Parse(message.ToArray(), source.IsReliable ? SipParseMode.Stream : SipParseMode.Datagram, null, new SipTransportInfo(source.Protocol, source.LocalEndPoint, source.RemoteEndPoint));
        if (result.Message is not { } parsed)
        {
            return;
        }

        var arrival = new Received(parsed, source, clock.Elapsed);
        received.Enqueue(arrival);
        if (AutoReply?.Invoke(arrival) is { } reply)
        {
            Send(arrival, reply);
        }
    }

    public void OnFramingError(SipFramingError error, ReadOnlySpan<byte> head, in SipTransportSource source)
    {
    }

    public void OnConnectionClosed(SipStreamConnection connection, SipConnectionCloseReason reason, Exception? error)
    {
    }

    /// <summary>Sends text back to where a message came from.</summary>
    public void Send(Received to, string text) =>
        Transport.SendToSourceAsync(to.Source, Encoding.UTF8.GetBytes(text), default).AsTask().GetAwaiter().GetResult();

    /// <summary>Sends text to an endpoint over UDP.</summary>
    public void Send(IPEndPoint to, string text) =>
        Transport.SendAsync(new SipSendTarget(SipTransportProtocol.Udp, to), Encoding.UTF8.GetBytes(text), default).AsTask().GetAwaiter().GetResult();

    /// <summary>Builds a response to a received request: status, To tag, Contact, extra header lines, body.</summary>
    public string Respond(Received request, int status, string? toTag = "peer", string? body = null, params string[] extraHeaders)
    {
        SipRequest req = (SipRequest)request.Message;
        SipResponse response = SipResponse.Create(req, status);
        if (toTag is not null && req.To.Tag is null && status > 100)
        {
            response.Headers.Set(SipHeaderNames.To, req.To.WithTag(toTag).ToString());
        }

        if (status is > 100 and < 300 && (req.Method == SipMethod.Invite || req.Method == SipMethod.Update))
        {
            response.Headers.Set(SipHeaderNames.Contact, "<" + Uri() + ">");
        }

        foreach (string header in extraHeaders)
        {
            int colon = header.IndexOf(':');
            response.Headers.Add(header[..colon], header[(colon + 1)..].Trim());
        }

        if (body is not null)
        {
            response.SetBody(SipBody.Sdp(body));
        }

        return Encoding.UTF8.GetString(SipMessageWriter.ToArray(response));
    }

    /// <summary>A message the peer received.</summary>
    internal sealed record Received(SipMessage Message, SipTransportSource Source, TimeSpan At)
    {
        public SipRequest Request => (SipRequest)Message;

        public SipResponse Response => (SipResponse)Message;
    }
}

/// <summary>
/// A loop network, a clock, and user agents on it, with an event-driven runner: it jumps the clock to the next timer,
/// lets every executor and pool continuation settle, and repeats, so protocol time is exact and runs stay fast.
/// </summary>
internal sealed class SessionHarness : IAsyncDisposable
{
    public static readonly IPEndPoint AliceEndPoint = new(IPAddress.Parse("192.0.2.1"), 5060);
    public static readonly IPEndPoint BobEndPoint = new(IPAddress.Parse("192.0.2.2"), 5060);
    public static readonly IPEndPoint PeerEndPoint = new(IPAddress.Parse("192.0.2.9"), 5060);

    /// <summary>The most real time one wait may take before the test fails instead of hanging.</summary>
    public static readonly TimeSpan WallClockLimit = TimeSpan.FromSeconds(60);

    private readonly List<SessionNode> nodes = [];
    private readonly Dictionary<SipSerialExecutor, (Task Flush, long Processed)> parked = new(ReferenceEqualityComparer.Instance);
    private readonly ConcurrentBag<SipInviteSession> sessions = [];
    private readonly Random random;
    private readonly object randomGate = new();

    public SessionHarness(int seed = 7, TimeSpan? latency = null)
    {
        Clock = new SessionClock();
        Network = new SipLoopNetwork(Clock, seed);
        Network.Impairment = new SipLoopImpairment(Latency: latency ?? TimeSpan.FromMilliseconds(5));
        random = new Random(seed);
    }

    public SessionClock Clock { get; }

    public SipLoopNetwork Network { get; }

    public LiteralResolver Resolver { get; } = new();

    public ConcurrentQueue<Exception> Faults { get; } = new();

    /// <summary>Gets every random draw the hosts made: (minimum, maximum, value).</summary>
    public ConcurrentQueue<(int Min, int Max, int Value)> Draws { get; } = new();

    public SessionNode Node(string name, IPEndPoint endPoint, params ISipSessionExtensionFactory[] extensions)
    {
        var node = new SessionNode(this, name, endPoint, extensions, Draw);
        nodes.Add(node);
        return node;
    }

    public SessionNode Alice(params ISipSessionExtensionFactory[] extensions) => Node("alice", AliceEndPoint, extensions);

    public SessionNode Bob(params ISipSessionExtensionFactory[] extensions) => Node("bob", BobEndPoint, extensions);

    public ScriptedPeer Peer() => new(this, PeerEndPoint);

    /// <summary>Creates a user agent client session on <paramref name="from"/> towards <paramref name="target"/>.</summary>
    public SipInviteSession Call(SessionNode from, SipUri target, TestDescriptions descriptions, Func<SipInviteOptions, SipInviteOptions>? configure = null)
    {
        var options = new SipInviteOptions
        {
            Target = target,
            From = SipNameAddress.Parse($"\"{from.Name}\" <sip:{from.Name}@example.com>")
        };
        SipInviteSession session = SipInviteSession.CreateUac(from.Host, configure?.Invoke(options) ?? options, descriptions);
        Track(session);
        return session;
    }

    /// <summary>Accepts an incoming INVITE into a user agent server session.</summary>
    public SipInviteSession Answer(SipIncomingInvite invite, TestDescriptions descriptions, SipUasOptions? options = null)
    {
        SipInviteSession session = invite.Accept(descriptions, options);
        Track(session);
        return session;
    }

    public void Track(SipInviteSession session) => sessions.Add(session);

    /// <summary>Runs protocol time forward by <paramref name="duration"/>.</summary>
    public Task RunAsync(TimeSpan duration) => RunUntilAsync(() => false, duration, throwOnTimeout: false);

    /// <summary>Runs protocol time until <paramref name="condition"/> holds (checked after each settled step), at most <paramref name="max"/>.</summary>
    public async Task RunUntilAsync(Func<bool> condition, TimeSpan? max = null, bool throwOnTimeout = true, [CallerArgumentExpression(nameof(condition))] string? text = null)
    {
        TimeSpan end = Clock.Elapsed + (max ?? TimeSpan.FromSeconds(40));
        long wallStart = Environment.TickCount64;
        await SettleAsync();
        while (!condition())
        {
            if (Environment.TickCount64 - wallStart > WallClockLimit.TotalMilliseconds)
            {
                Assert.Fail($"Timed out after {WallClockLimit.TotalSeconds} s of real time (protocol time {Clock.Elapsed}) waiting for {text}.");
            }

            TimeSpan? next = Clock.NextDue;
            if (next is null || next.Value > end)
            {
                Clock.AdvanceTo(end);
                await SettleAsync();
                if (!condition() && throwOnTimeout)
                {
                    Assert.Fail($"Timed out at {Clock.Elapsed} waiting for {text}.");
                }

                return;
            }

            Clock.AdvanceTo(next.Value);
            await SettleAsync();
        }
    }

    /// <summary>Waits for a task while running protocol time.</summary>
    public async Task<T> RunAsync<T>(Task<T> task, TimeSpan? max = null, [CallerArgumentExpression(nameof(task))] string? text = null)
    {
        await RunUntilAsync(() => task.IsCompleted, max, text: text);
        return await task;
    }

    /// <summary>Waits for a task while running protocol time.</summary>
    public async Task RunAsync(Task task, TimeSpan? max = null, [CallerArgumentExpression(nameof(task))] string? text = null)
    {
        await RunUntilAsync(() => task.IsCompleted, max, text: text);
        await task;
    }

    /// <summary>Lets executors and pool continuations finish what the last clock step started.</summary>
    public async Task SettleAsync()
    {
        int stable = 0;
        int lastLog = -1;
        TimeSpan? lastDue = null;
        for (int round = 0; round < 40 && stable < 3; round++)
        {
            // Work other than our own flush item counts as activity.
            long foreign = 0;
            SipSerialExecutor[] executors = sessions.Select(s => ((ISipSessionExtensionContext)s).Executor).Distinct().ToArray();
            foreach (SipSerialExecutor executor in executors)
            {
                if (executor.IsDisposed)
                {
                    continue;
                }

                long before = executor.ProcessedCount;
                if (parked.TryGetValue(executor, out (Task Flush, long Processed) held))
                {
                    if (!held.Flush.IsCompleted && before == held.Processed)
                    {
                        // Still parked on the same work item (a gated handler the test holds): nothing moves there, so it
                        // does not keep the network from settling, and waiting on it again would only cost time.
                        continue;
                    }

                    parked.Remove(executor);
                    if (!held.Flush.IsCompleted)
                    {
                        // It moved on but our earlier flush is still queued behind other work: busy.
                        foreign++;
                        continue;
                    }
                }

                Task flush;
                try
                {
                    flush = executor.InvokeAsync(static _ => ValueTask.CompletedTask);
                    await flush.WaitAsync(TimeSpan.FromMilliseconds(250));
                }
                catch (ObjectDisposedException)
                {
                    continue;
                }
                catch (TimeoutException)
                {
                    // A work item waits on something the test holds: busy this round, parked from now on until it moves.
                    parked[executor] = (executor.InvokeAsync(static _ => ValueTask.CompletedTask), executor.ProcessedCount);
                    foreign++;
                    continue;
                }

                foreign += Math.Max(0, executor.ProcessedCount - before - 1);
            }

            await Task.Delay(1);
            int log = Network.Log.Count;
            TimeSpan? due = Clock.NextDue;
            stable = foreign == 0 && log == lastLog && due == lastDue ? stable + 1 : 0;
            lastLog = log;
            lastDue = due;
        }
    }

    /// <summary>Gets the packets one node sent whose start line begins with <paramref name="startsWith"/>, in send order.</summary>
    public IReadOnlyList<SipLoopPacket> Sent(IPEndPoint from, string startsWith) =>
        Network.Log.Where(p => p.From.Equals(from) && p.Text.StartsWith(startsWith, StringComparison.Ordinal)).ToList();

    /// <summary>Parses a logged packet.</summary>
    public static SipMessage Parse(SipLoopPacket packet) =>
        SipMessageParser.Parse(packet.Bytes, packet.Protocol == SipTransportProtocol.Udp ? SipParseMode.Datagram : SipParseMode.Stream).Message!;

    /// <summary>Asserts no executor or session reported an exception.</summary>
    public void AssertNoFaults() => Assert.True(Faults.IsEmpty, string.Join(Environment.NewLine, Faults));

    public async ValueTask DisposeAsync()
    {
        // Bounded: a work item that never finishes (a handler waiting on the test) fails the test instead of hanging it.
        foreach (SessionNode node in nodes)
        {
            await Bounded(node.Dialogs.DisposeAsync(), node.Name + " dialog layer");
            await Bounded(node.Transactions.DisposeAsync(), node.Name + " transaction layer");
        }

        static async Task Bounded(ValueTask dispose, string what)
        {
            try
            {
                await dispose.AsTask().WaitAsync(TimeSpan.FromSeconds(30));
            }
            catch (TimeoutException)
            {
                throw new TimeoutException($"Disposing the {what} did not finish within 30 s: a session work item never completed.");
            }
        }
    }

    private int Draw(int minimum, int maximum)
    {
        int value;
        lock (randomGate)
        {
            value = random.Next(minimum, maximum);
        }

        Draws.Enqueue((minimum, maximum, value));
        return value;
    }
}

/// <summary>Reads a session's events into a list as they arrive.</summary>
internal sealed class EventRecorder
{
    private readonly ConcurrentQueue<SipSessionEvent> events = new();

    public EventRecorder(SipInviteSession session)
    {
        Completion = Task.Run(async () =>
        {
            await foreach (SipSessionEvent e in session.ReadEventsAsync())
            {
                events.Enqueue(e);
            }
        });
    }

    public Task Completion { get; }

    public IReadOnlyList<SipSessionEvent> Events => [.. events];

    public IReadOnlyList<T> OfType<T>() where T : SipSessionEvent => events.OfType<T>().ToList();

    public SipSessionTermination? Terminated => events.OfType<SipSessionEvent.Terminated>().FirstOrDefault()?.Termination;
}

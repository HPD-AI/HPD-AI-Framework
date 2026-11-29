#nullable enable

using System.Collections.Concurrent;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;
using HPD.Media.Sip.Tests.Transactions;
using HPD.Media.Sip.Tests.Transport;

namespace HPD.Media.Sip.Tests.Sessions;

/// <summary>
/// A thread-safe manual clock for end-to-end session tests: executors, the loop network, and the transaction layer create
/// timers from their own threads while the test thread moves time. Timers fire in due order, one at a time, outside the lock.
/// </summary>
internal sealed class ExtensionClock : TimeProvider
{
    private readonly Lock gate = new();
    private readonly List<Entry> timers = [];
    private long now;
    private long sequence;

    public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch + TimeSpan.FromTicks(Interlocked.Read(ref now));

    public override long GetTimestamp() => Interlocked.Read(ref now);

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public TimeSpan Elapsed => TimeSpan.FromTicks(Interlocked.Read(ref now));

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var entry = new Entry(this, callback, state);
        entry.Change(dueTime, period);
        return entry;
    }

    /// <summary>Fires the timers due at the current instant; returns how many fired.</summary>
    public int FireDue() => AdvanceTo(Interlocked.Read(ref now));

    /// <summary>Moves to <paramref name="target"/> since start, firing due timers in order; returns how many fired.</summary>
    public int AdvanceTo(long target)
    {
        int fired = 0;
        while (true)
        {
            Entry? next = null;
            lock (gate)
            {
                foreach (Entry entry in timers)
                {
                    if (entry.Due is { } due && due <= target && (next is null || due < next.Due || (due == next.Due && entry.Sequence < next.Sequence)))
                    {
                        next = entry;
                    }
                }

                if (next is null)
                {
                    if (target > now)
                    {
                        Interlocked.Exchange(ref now, target);
                    }

                    return fired;
                }

                if (next.Due!.Value > now)
                {
                    Interlocked.Exchange(ref now, next.Due.Value);
                }

                next.Due = next.Period > 0 ? next.Due + next.Period : null;
            }

            fired++;
            next.Callback(next.State);
        }
    }

    private sealed class Entry(ExtensionClock clock, TimerCallback callback, object? state) : ITimer
    {
        public TimerCallback Callback { get; } = callback;

        public object? State { get; } = state;

        public long? Due { get; set; }

        public long Period { get; private set; }

        public long Sequence { get; private set; }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (clock.gate)
            {
                if (!clock.timers.Contains(this))
                {
                    clock.timers.Add(this);
                }

                Period = period == Timeout.InfiniteTimeSpan ? 0 : period.Ticks;
                Due = dueTime == Timeout.InfiniteTimeSpan ? null : clock.now + Math.Max(0, dueTime.Ticks);
                Sequence = clock.sequence++;
            }

            return true;
        }

        public void Dispose()
        {
            lock (clock.gate)
            {
                Due = null;
                clock.timers.Remove(this);
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>A description handler that produces recognizable bodies and records every call.</summary>
internal sealed class RecordingDescriptions(string name) : ISipSessionDescriptionHandler
{
    private int version;

    public IReadOnlyList<string> ContentTypes { get; } = ["application/sdp"];

    public ConcurrentQueue<string> Calls { get; } = new();

    public ConcurrentQueue<(SipBody Answer, SipAnswerContext Context)> AppliedAnswers { get; } = new();

    public ConcurrentQueue<(SipBody Offer, SipOfferContext Context)> AnsweredOffers { get; } = new();

    public bool RejectAnswers { get; set; }

    public ValueTask<SipBody> CreateOfferAsync(SipOfferContext context, CancellationToken cancellationToken)
    {
        Calls.Enqueue("offer " + context.Kind);
        int v = context.Kind == SipOfferKind.SessionRefresh ? version : Interlocked.Increment(ref version);
        return ValueTask.FromResult(SipBody.Sdp($"v=0\r\no={name} 1 {v} IN IP4 192.0.2.1\r\ns=offer\r\n"));
    }

    public ValueTask<SipAnswerResult> AnswerAsync(SipBody offer, SipOfferContext context, CancellationToken cancellationToken)
    {
        Calls.Enqueue("answer " + context.Kind);
        AnsweredOffers.Enqueue((offer, context));
        return ValueTask.FromResult(SipAnswerResult.Accept(SipBody.Sdp($"v=0\r\no={name} 1 1 IN IP4 192.0.2.2\r\ns=answer\r\n")));
    }

    public ValueTask<SipApplyResult> ApplyAnswerAsync(SipBody answer, SipAnswerContext context, CancellationToken cancellationToken)
    {
        Calls.Enqueue("apply " + context.OfferKind + (context.Provisional ? " provisional" : string.Empty) + (context.Reliable ? " reliable" : string.Empty));
        AppliedAnswers.Enqueue((answer, context));
        return ValueTask.FromResult(RejectAnswers ? SipApplyResult.Reject("rejected by test") : SipApplyResult.Accept());
    }

    public void OfferFailed(SipOfferContext context, SipResponse? response) => Calls.Enqueue("failed " + context.Kind + " " + response?.StatusCode);

    public void AnswerDiscarded(SipOfferContext context) => Calls.Enqueue("discarded " + context.Kind);
}

/// <summary>One user agent of an end-to-end test: loop transport, real transaction and dialog layers, a session host.</summary>
internal sealed class ExtensionNode : ISipTransactionUser, IAsyncDisposable
{
    private readonly Channel<SipIncomingInvite> invites = Channel.CreateUnbounded<SipIncomingInvite>();

    public ExtensionNode(SessionExtensionHarness harness, IPEndPoint endPoint, string user, IReadOnlyList<ISipSessionExtensionFactory> extensions, SipTimerOptions timers)
    {
        EndPoint = endPoint;
        User = user;
        Transport = harness.Network.CreateTransport(endPoint, SipTransportProtocol.Udp);
        Transactions = new SipTransactionLayer(Transport, harness.Resolver, new SipTransactionLayerOptions { TimeProvider = harness.Clock, Timers = timers });
        Dialogs = new SipDialogLayer(Transactions, new SipDialogLayerOptions { TimeProvider = harness.Clock, UnhandledException = exception => Errors.Enqueue(exception) });
        string optionTags = string.Empty;
        Host = new SipSessionHost(Dialogs, (_, _) => SipNameAddress.Parse($"<sip:{user}@{endPoint.Address}:{endPoint.Port}>"))
        {
            Extensions = extensions,
            Timers = () => timers,
            UnhandledException = exception => Errors.Enqueue(exception)
        };
        Transactions.Start(this);
    }

    public IPEndPoint EndPoint { get; }

    public string User { get; }

    public SipNameAddress Address => SipNameAddress.Parse($"<sip:{User}@{EndPoint.Address}:{EndPoint.Port}>");

    public SipLoopTransport Transport { get; }

    public SipTransactionLayer Transactions { get; }

    public SipDialogLayer Dialogs { get; }

    public SipSessionHost Host { get; }

    public ConcurrentQueue<Exception> Errors { get; } = new();

    public SipInviteSession Call(ExtensionNode callee, ISipSessionDescriptionHandler descriptions, Func<SipInviteOptions, SipInviteOptions>? adjust = null)
    {
        var options = new SipInviteOptions
        {
            Target = SipUri.Parse($"sip:{callee.User}@{callee.EndPoint.Address}:{callee.EndPoint.Port}"),
            From = Address
        };
        return SipInviteSession.CreateUac(Host, adjust?.Invoke(options) ?? options, descriptions);
    }

    public async Task<SipIncomingInvite> NextInviteAsync(SessionExtensionHarness harness)
    {
        SipIncomingInvite? invite = null;
        await harness.PumpUntilAsync(() => invites.Reader.TryRead(out invite));
        return invite!;
    }

    public void OnRequest(ISipServerTransaction transaction)
    {
        if (Dialogs.TryHandleRequest(transaction))
        {
            return;
        }

        SipRequest request = transaction.Request;
        if (request.Method == SipMethod.Invite && request.To.Tag is null)
        {
            if (SipIncomingInvite.TryCreate(Host, transaction) is { } invite)
            {
                invites.Writer.TryWrite(invite);
            }

            return;
        }

        _ = transaction.SendResponseAsync(transaction.CreateResponse(request.To.Tag is null ? 405 : 481), CancellationToken.None).AsTask();
    }

    public bool OnAck(SipRequest ack, ISipServerTransaction? inviteTransaction) => Dialogs.OnAck(ack, inviteTransaction);

    public bool OnUnmatchedResponse(SipResponse response) => Dialogs.OnUnmatchedResponse(response);

    public void OnServerTransactionFailed(ISipServerTransaction transaction, SipServerTransactionFailure failure) =>
        Dialogs.TryHandleServerTransactionFailed(transaction, failure);

    public async ValueTask DisposeAsync()
    {
        // Bounded so a work item that never completes fails the test instead of hanging it.
        await Dialogs.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));
        await Transactions.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));
    }
}

/// <summary>Two user agents (Alice 192.0.2.1, Bob 192.0.2.2) on a loop network with a manual clock.</summary>
internal sealed class SessionExtensionHarness : IAsyncDisposable
{
    public static readonly IPEndPoint AliceEndPoint = new(IPAddress.Parse("192.0.2.1"), 5060);
    public static readonly IPEndPoint BobEndPoint = new(IPAddress.Parse("192.0.2.2"), 5060);

    public SessionExtensionHarness(IReadOnlyList<ISipSessionExtensionFactory> aliceExtensions, IReadOnlyList<ISipSessionExtensionFactory> bobExtensions, SipTimerOptions? timers = null)
    {
        Network = new SipLoopNetwork(Clock);
        SipTimerOptions t = timers ?? new SipTimerOptions();
        Alice = new ExtensionNode(this, AliceEndPoint, "alice", aliceExtensions, t);
        Bob = new ExtensionNode(this, BobEndPoint, "bob", bobExtensions, t);
    }

    public ExtensionClock Clock { get; } = new();

    public SipLoopNetwork Network { get; }

    public FakeResolver Resolver { get; } = new();

    public ExtensionNode Alice { get; }

    public ExtensionNode Bob { get; }

    /// <summary>Gets the packets sent by <paramref name="from"/> whose start line starts with <paramref name="startsWith"/>, delivered or dropped.</summary>
    public IReadOnlyList<SipLoopPacket> Sent(ExtensionNode from, string startsWith) =>
        Network.Log.Where(p => p.From.Equals(from.EndPoint) && p.Text.StartsWith(startsWith, StringComparison.Ordinal)).ToList();

    /// <summary>Gets the packets of one direction as parsed messages.</summary>
    public IReadOnlyList<SipMessage> Messages(ExtensionNode from, string startsWith) =>
        Sent(from, startsWith).Select(static p => SipMessageParser.Parse(p.Bytes, SipParseMode.Datagram).Message!).ToList();

    /// <summary>Lets queued work and zero-delay deliveries run without moving the clock.</summary>
    public async Task SettleAsync()
    {
        int quiet = 0;
        for (int i = 0; i < 2000 && quiet < 6; i++)
        {
            int fired = Clock.FireDue();
            await Task.Delay(fired > 0 ? 1 : 2);
            quiet = fired > 0 ? 0 : quiet + 1;
        }
    }

    /// <summary>Settles, then moves time in steps (settling after each) for <paramref name="by"/>.</summary>
    public async Task AdvanceAsync(TimeSpan by, TimeSpan? step = null)
    {
        TimeSpan increment = step ?? TimeSpan.FromMilliseconds(100);
        long target = Clock.GetTimestamp() + by.Ticks;
        await SettleAsync();
        while (Clock.GetTimestamp() < target)
        {
            long next = Math.Min(target, Clock.GetTimestamp() + increment.Ticks);
            Clock.AdvanceTo(next);
            await SettleAsync();
        }
    }

    /// <summary>Settles until <paramref name="condition"/> holds (without moving the clock), failing after 10 s of real time.</summary>
    public async Task PumpUntilAsync(Func<bool> condition, [CallerArgumentExpression(nameof(condition))] string? text = null)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                Assert.Fail("Timed out waiting for " + text);
            }

            Clock.FireDue();
            await Task.Delay(2);
        }
    }

    /// <summary>Moves time in steps until <paramref name="condition"/> holds or <paramref name="limit"/> passes.</summary>
    public async Task<bool> AdvanceUntilAsync(Func<bool> condition, TimeSpan limit, TimeSpan? step = null)
    {
        TimeSpan increment = step ?? TimeSpan.FromMilliseconds(100);
        long end = Clock.GetTimestamp() + limit.Ticks;
        await SettleAsync();
        while (!condition())
        {
            if (Clock.GetTimestamp() >= end)
            {
                return false;
            }

            Clock.AdvanceTo(Math.Min(end, Clock.GetTimestamp() + increment.Ticks));
            await SettleAsync();
        }

        return true;
    }

    /// <summary>Waits for a task while settling the network.</summary>
    public async Task<T> WaitAsync<T>(Task<T> task, [CallerArgumentExpression(nameof(task))] string? text = null)
    {
        await PumpUntilAsync(() => task.IsCompleted, text);
        return await task;
    }

    /// <summary>Waits for a task while settling the network.</summary>
    public async Task WaitAsync(Task task, [CallerArgumentExpression(nameof(task))] string? text = null)
    {
        await PumpUntilAsync(() => task.IsCompleted, text);
        await task;
    }

    /// <summary>Places a call from Alice to Bob and connects it; Bob answers with <paramref name="answer"/>.</summary>
    public async Task<(SipInviteSession Uac, SipInviteSession Uas)> ConnectAsync(
        RecordingDescriptions aliceDescriptions,
        RecordingDescriptions bobDescriptions,
        Func<SipInviteOptions, SipInviteOptions>? adjust = null,
        Func<SipInviteSession, Task>? answer = null,
        SipUasOptions? uasOptions = null)
    {
        SipInviteSession uac = Alice.Call(Bob, aliceDescriptions, adjust);
        Task<SipInviteOutcome> outcome = uac.InviteAsync().AsTask();
        SipIncomingInvite invite = await Bob.NextInviteAsync(this);
        SipInviteSession uas = invite.Accept(bobDescriptions, uasOptions);
        Task answering = answer is null ? uas.AcceptAsync().AsTask() : answer(uas);
        SipInviteOutcome result = await WaitAsync(outcome);
        Assert.Equal(SipInviteOutcomeKind.Connected, result.Kind);
        await WaitAsync(answering);
        await PumpUntilAsync(() => uas.State == SipInviteSessionState.Confirmed);
        return (uac, uas);
    }

    public async ValueTask DisposeAsync()
    {
        await Alice.DisposeAsync();
        await Bob.DisposeAsync();
    }

    /// <summary>Reads a message body as text.</summary>
    public static string Body(SipMessage message) => Encoding.UTF8.GetString(message.Body.Span);
}

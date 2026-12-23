#nullable enable

using System.Buffers;
using System.Globalization;
using System.Threading.Channels;
using HPD.Media.Diagnostics;

namespace HPD.Media.Sip;

/// <summary>
/// A client transaction (RFC 3261 section 17.1 with the RFC 6026 Accepted state) as the layers above see it: one request,
/// sent to the resolved targets in order (RFC 3263 section 4.3) until one answers. Each attempt is a client transaction of
/// its own on the wire, with a new branch (<c>re/sip/request.c:154-160, 258-323</c>; <c>pj/sip_util.c:1185-1225</c>).
/// </summary>
/// <remarks>
/// <para>
/// INVITE: Calling (Timer A doubling without a cap over unreliable transports, <c>re/sip/ctrans.c:194-229</c>; Timer B,
/// <c>pj/sip_transaction.c:3062-3067</c>) → Proceeding on a provisional (A and B stop) → Accepted on a 2xx for Timer M,
/// passing every retransmitted or forked 2xx up (RFC 6026 section 8.4; <c>sg/sip/transaction_client_tx_fsm.go:84-113</c>;
/// pjsip ends at once and loses forked 2xx, <c>pj/sip_transaction.c:3605-3612</c>), or Completed on 300-699, where the
/// transaction builds and sends the ACK and re-sends it for each retransmitted final until Timer D (RFC 3261 section
/// 17.1.1.3; <c>pj/sip_util.c:598-690</c>; <c>re/sip/ctrans.c:67-105, 250-272</c>).
/// </para>
/// <para>
/// Non-INVITE: Trying (Timer E doubling to T2, Timer F) → Proceeding (E at T2; <c>pj/sip_transaction.c:3176-3187</c>) →
/// Completed (Timer K) → Terminated.
/// </para>
/// <para>
/// Failover to the next target happens on a transport error or a timeout before any response, and on a 503 (the target is
/// reported to the resolver for transport errors, timeouts, and a 503 with Retry-After). With no target left the
/// transaction completes with the peer's last 503, or a synthesized 408 (timeout) or 503 (transport or resolution failure).
/// </para>
/// </remarks>
internal sealed class SipClientTransaction : ISipClientTransaction
{
    internal const int KindA = 0;
    internal const int KindE = 1;
    internal const int KindB = 2;
    internal const int KindF = 3;
    internal const int KindFailover = 4;
    internal const int KindD = 5;
    internal const int KindK = 6;
    internal const int KindM = 7;
    internal const int KindCancelWait = 8;

    private readonly SipTransactionLayer layer;
    private readonly SipSendOptions? options;
    private readonly SipTimerOptions timers;
    private readonly Channel<SipResponse> responses = Channel.CreateUnbounded<SipResponse>();
    private readonly TaskCompletionSource<SipResponse> final = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly HashSet<(SipTransportProtocol, IPEndPointKey)> tried = [];
    private readonly SipSendRoute? fixedRoute;
    private readonly string? fixedBranch;
    private readonly uint cseq;
    private IReadOnlyList<(SipSendTarget Send, SipTarget Target)>? targets;
    private int nextTarget;
    private SipClientAttempt? current;
    private SipClientTransactionFailure failure;
    private SipClientTransactionFailure lastFailure = SipClientTransactionFailure.TransportError;
    private SipTransportInfo? transportInfo;
    private SipReason? cancelReason;
    private bool cancelRequested;
    private bool cancelSent;
    private bool finished;
    private bool terminated;

    /// <summary>Creates a transaction that resolves and fails over (requests from the layers above).</summary>
    public SipClientTransaction(SipTransactionLayer layer, SipRequest request, SipSendOptions? options, SipTimerOptions timers)
        : this(layer, request, options, timers, null, null)
    {
    }

    /// <summary>Creates a transaction pinned to <paramref name="route"/> with a prebuilt Via (a CANCEL: same hop and branch as its INVITE).</summary>
    private SipClientTransaction(SipTransactionLayer layer, SipRequest request, SipSendOptions? options, SipTimerOptions timers, SipSendRoute? route, string? branch)
    {
        this.layer = layer;
        this.options = options;
        this.timers = timers;
        Request = request;
        IsInvite = request.Method == SipMethod.Invite;
        cseq = request.CSeq.Number;
        fixedRoute = route;
        fixedBranch = branch;
    }

    /// <inheritdoc />
    public SipRequest Request { get; }

    /// <summary>Gets the transaction's lock (shared by its attempts).</summary>
    internal object Gate { get; } = new();

    /// <summary>Gets whether the request is an INVITE.</summary>
    internal bool IsInvite { get; }

    internal SipTransactionLayer Layer => layer;

    internal SipTimerOptions Timers => timers;

    /// <inheritdoc />
    public SipClientTransactionState State
    {
        get
        {
            lock (Gate)
            {
                if (terminated)
                {
                    return SipClientTransactionState.Terminated;
                }

                if (current is null || current.State == SipClientTransactionState.Terminated)
                {
                    return finished ? SipClientTransactionState.Terminated : IsInvite ? SipClientTransactionState.Calling : SipClientTransactionState.Trying;
                }

                return current.State;
            }
        }
    }

    /// <inheritdoc />
    public SipClientTransactionFailure Failure
    {
        get
        {
            lock (Gate)
            {
                return failure;
            }
        }
    }

    /// <inheritdoc />
    public SipTransportInfo? Transport
    {
        get
        {
            lock (Gate)
            {
                return transportInfo;
            }
        }
    }

    /// <inheritdoc />
    public Task<SipResponse> FinalResponse => final.Task;

    /// <inheritdoc />
    public IAsyncEnumerable<SipResponse> ReadResponsesAsync(CancellationToken cancellationToken) => responses.Reader.ReadAllAsync(cancellationToken);

    /// <summary>Reads the next buffered response without waiting (the same queue as <see cref="ReadResponsesAsync"/>).</summary>
    internal bool TryReadResponse([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out SipResponse? response) => responses.Reader.TryRead(out response);

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">The request is not an INVITE.</exception>
    public ValueTask CancelAsync(SipReason? reason)
    {
        if (!IsInvite)
        {
            throw new InvalidOperationException("Only an INVITE can be cancelled (RFC 3261 section 9.1).");
        }

        Action? after = null;
        lock (Gate)
        {
            if (finished || cancelRequested)
            {
                return ValueTask.CompletedTask;
            }

            cancelRequested = true;
            cancelReason = reason;

            // Held until a provisional arrives (decision 37; pjua/sip_inv.c:3483-3495; re/sip/request.c:968-981).
            if (current is { State: SipClientTransactionState.Proceeding } attempt)
            {
                after = PrepareCancelLocked(attempt);
            }
        }

        after?.Invoke();
        return ValueTask.CompletedTask;
    }

    /// <summary>Starts sending: resolution and the first attempt (or the fixed route of a CANCEL).</summary>
    internal void Start() => _ = fixedRoute is { } route ? RunFixedAsync(route) : RunAsync();

    /// <summary>Completes the transaction at once with a synthesized 503 (a limit was reached before it started).</summary>
    internal void FailBeforeStart(SipClientTransactionFailure reason)
    {
        Action? after = null;
        lock (Gate)
        {
            FinishFailureLocked(reason, ref after);
        }

        after?.Invoke();
    }

    /// <summary>Completes the transaction with <see cref="SipClientTransactionFailure.Disposed"/> (the layer is being disposed).</summary>
    internal void OnDisposed() => FailBeforeStart(SipClientTransactionFailure.Disposed);

    /// <summary>Ends an attempt now (disposal).</summary>
    internal void TerminateAttempt(SipClientAttempt attempt)
    {
        Action? after = null;
        lock (Gate)
        {
            TerminateAttemptLocked(attempt, ref after);
        }

        after?.Invoke();
    }

    /// <summary>
    /// Handles a send failure or a lost connection of an attempt: failover when no response arrived and a target is left,
    /// else a synthesized 503. Ignored in Accepted (RFC 6026 section 7.2) and Completed.
    /// </summary>
    internal void OnTransportError(SipClientAttempt attempt)
    {
        Action? after = null;
        lock (Gate)
        {
            if (attempt.State is SipClientTransactionState.Terminated or SipClientTransactionState.Accepted or SipClientTransactionState.Completed)
            {
                return;
            }

            Interlocked.Increment(ref layer.Statistics.TransportErrors);
            if (!attempt.IsCurrent)
            {
                TerminateAttemptLocked(attempt, ref after);
            }
            else
            {
                FailAttemptLocked(attempt, SipClientTransactionFailure.TransportError, ref after);
            }
        }

        after?.Invoke();
    }

    /// <summary>
    /// Handles a response matched from raw bytes when the state only absorbs it: a retransmitted final in Completed
    /// (non-INVITE: dropped; INVITE: the ACK is sent again). False sends the response through the parsed path.
    /// </summary>
    internal bool TryAbsorbResponse(SipClientAttempt attempt, int status, uint responseCSeq)
    {
        if (responseCSeq != cseq)
        {
            return false;
        }

        byte[]? ack;
        lock (Gate)
        {
            if (attempt.State != SipClientTransactionState.Completed || status < 200)
            {
                return false;
            }

            if (!IsInvite)
            {
                Interlocked.Increment(ref layer.Statistics.RetransmissionsAbsorbed);
                return true;
            }

            if (status < 300 || attempt.AckBytes is null)
            {
                return false;
            }

            ack = attempt.AckBytes;
            Interlocked.Increment(ref layer.Statistics.RetransmissionsAbsorbed);
        }

        layer.SendFixed(SipTransactionLayer.TargetOf(attempt.Route), ack, null);
        return true;
    }

    /// <summary>Handles a parsed response matched to <paramref name="attempt"/>. False hands it to the transaction user as unmatched.</summary>
    internal bool OnResponse(SipClientAttempt attempt, SipResponse response)
    {
        if (response.CSeq.Number != cseq)
        {
            return false;
        }

        Action? after = null;
        bool handled = true;
        lock (Gate)
        {
            if (attempt.State == SipClientTransactionState.Terminated)
            {
                return false;
            }

            if (IsInvite)
            {
                handled = OnInviteResponseLocked(attempt, response, ref after);
            }
            else
            {
                OnNonInviteResponseLocked(attempt, response, ref after);
            }
        }

        after?.Invoke();
        return handled;
    }

    // ---- sending ----

    private async Task RunAsync()
    {
        try
        {
            targets = await layer.ResolveAsync(Request, options, layer.DisposalToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            FailBeforeStart(SipClientTransactionFailure.Disposed);
            return;
        }
        catch (Exception)
        {
            FailBeforeStart(SipClientTransactionFailure.ResolutionFailed);
            return;
        }

        await RunNextAttemptAsync().ConfigureAwait(false);
    }

    private async Task RunNextAttemptAsync()
    {
        while (true)
        {
            SipClientAttempt? attempt = null;
            Action? after = null;
            lock (Gate)
            {
                if (finished)
                {
                    return;
                }

                if (TryTakeTargetLocked(out (SipSendTarget Send, SipTarget Target) next))
                {
                    attempt = new SipClientAttempt(this, SipTransactionLayer.NewBranch(), next.Send, next.Target);
                    current = attempt;
                }
                else
                {
                    FinishFailureLocked(lastFailure, ref after);
                }
            }

            if (attempt is null)
            {
                after?.Invoke();
                return;
            }

            layer.Register(attempt);
            try
            {
                await layer.Transport.SendRequestAsync(attempt.Target, attempt, Encode, layer.DisposalToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (SipTransactionLayer.IsTransportError(exception))
            {
                Interlocked.Increment(ref layer.Statistics.TransportErrors);
                layer.EmitTransportFailure(attempt.Target.Protocol, exception);
                bool owned;
                lock (Gate)
                {
                    // A lost connection may already have failed this attempt and moved on (OnTransportError).
                    owned = attempt.State != SipClientTransactionState.Terminated;
                    TerminateAttemptLocked(attempt, ref after);
                    lastFailure = SipClientTransactionFailure.TransportError;
                }

                after?.Invoke();
                if (!owned)
                {
                    return;
                }

                if (attempt.Resolved is { } failed)
                {
                    layer.Resolver.ReportFailure(failed, null);
                }

                if (HasTargetLeft())
                {
                    Interlocked.Increment(ref layer.Statistics.Failovers);
                }

                continue;
            }
            catch (OperationCanceledException)
            {
                lock (Gate)
                {
                    TerminateAttemptLocked(attempt, ref after);
                    FinishFailureLocked(SipClientTransactionFailure.Disposed, ref after);
                }

                after?.Invoke();
                return;
            }
            catch (Exception)
            {
                // Not a network failure (an unencodable message): every target would fail alike.
                lock (Gate)
                {
                    TerminateAttemptLocked(attempt, ref after);
                    FinishFailureLocked(SipClientTransactionFailure.TransportError, ref after);
                }

                after?.Invoke();
                return;
            }

            OnSent(attempt);
            return;
        }
    }

    private async Task RunFixedAsync(SipSendRoute route)
    {
        var attempt = new SipClientAttempt(this, fixedBranch!, SipTransactionLayer.TargetOf(route), null);
        byte[] bytes;
        lock (Gate)
        {
            current = attempt;
            bytes = SipTransactionLayer.Encode(Request);
            SetRouteLocked(attempt, route, bytes, Request.Headers.Get(SipHeaderNames.Via) ?? string.Empty);
        }

        layer.Register(attempt);
        try
        {
            await layer.Transport.SendAsync(attempt.Target, bytes, layer.DisposalToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (SipTransactionLayer.IsTransportError(exception) || exception is OperationCanceledException)
        {
            Action? after = null;
            lock (Gate)
            {
                TerminateAttemptLocked(attempt, ref after);
                FinishFailureLocked(exception is OperationCanceledException ? SipClientTransactionFailure.Disposed : SipClientTransactionFailure.TransportError, ref after);
            }

            after?.Invoke();
            return;
        }

        OnSent(attempt);
    }

    private void OnSent(SipClientAttempt attempt)
    {
        lock (Gate)
        {
            if (attempt.State == SipClientTransactionState.Terminated)
            {
                return;
            }

            StartTimersLocked(attempt);
        }

        attempt.Pin();
    }

    // Before the bytes leave: the final response can complete the transaction before the send returns.
    private void SetRouteLocked(SipClientAttempt attempt, in SipSendRoute route, byte[] bytes, string via)
    {
        attempt.SetRoute(route, bytes, via);
        transportInfo = new SipTransportInfo(
            route.Protocol,
            route.Connection?.LocalEndPoint ?? route.Listener.BoundEndPoint,
            route.RemoteEndPoint,
            route.Connection?.Id);
    }

    /// <summary>Encodes the request for the route the transport picked: our top Via names that route.</summary>
    private static void Encode(in SipSendRoute route, SipClientAttempt attempt, IBufferWriter<byte> destination)
    {
        SipClientTransaction owner = attempt.Owner;
        byte[] bytes;
        lock (owner.Gate)
        {
            string via = SipTransactionLayer.BuildVia(in route, attempt.Branch);
            SipTransactionLayer.SetTopVia(owner.Request, via);
            bytes = SipTransactionLayer.Encode(owner.Request);
            owner.SetRouteLocked(attempt, route, bytes, via);
        }

        destination.Write(bytes);
    }

    private void StartTimersLocked(SipClientAttempt attempt)
    {
        bool reliable = attempt.Route.IsReliable;
        if (IsInvite)
        {
            if (attempt.State != SipClientTransactionState.Calling)
            {
                return;
            }

            if (!reliable)
            {
                attempt.RetransmitSlot.Arm(KindA, timers.TimerA);
            }

            if (timers.InviteFailoverTimeout is { } failover && failover < timers.TimerB)
            {
                attempt.TimeoutSlot.Arm(KindFailover, failover);
            }
            else
            {
                attempt.TimeoutSlot.Arm(KindB, timers.TimerB);
            }

            return;
        }

        if (attempt.State is not (SipClientTransactionState.Trying or SipClientTransactionState.Proceeding))
        {
            return;
        }

        if (!reliable)
        {
            attempt.RetransmitSlot.Arm(KindE, attempt.State == SipClientTransactionState.Proceeding ? timers.T2 : timers.TimerE);
        }

        attempt.TimeoutSlot.Arm(KindF, timers.TimerF);
    }

    // ---- responses ----

    private bool OnInviteResponseLocked(SipClientAttempt attempt, SipResponse response, ref Action? after)
    {
        int status = response.StatusCode;
        if (!attempt.IsCurrent)
        {
            // An attempt left behind by failover only acknowledges retransmitted finals.
            if (attempt.State == SipClientTransactionState.Completed && status >= 300 && attempt.AckBytes is { } ack)
            {
                SipSendTarget target = SipTransactionLayer.TargetOf(attempt.Route);
                after += () => layer.SendFixed(target, ack, null);
                return true;
            }

            return status < 200 || status >= 300;
        }

        attempt.AnyResponse = true;
        switch (attempt.State)
        {
            case SipClientTransactionState.Calling:
            case SipClientTransactionState.Proceeding:
                if (status < 200)
                {
                    attempt.State = SipClientTransactionState.Proceeding;
                    attempt.RetransmitSlot.Stop();
                    if (attempt.TimeoutSlot.Kind is KindB or KindFailover)
                    {
                        attempt.TimeoutSlot.Stop();
                    }

                    DeliverLocked(response, first: false);
                    if (cancelRequested && !cancelSent)
                    {
                        after += PrepareCancelLocked(attempt);
                    }

                    return true;
                }

                attempt.RetransmitSlot.Stop();
                attempt.TimeoutSlot.Stop();
                int count = attempt.Retransmissions;
                after += () => layer.EmitRetransmissions(SipMethod.Invite, count);
                if (status < 300)
                {
                    attempt.State = SipClientTransactionState.Accepted;
                    attempt.TimeoutSlot.Arm(KindM, timers.TimerM);
                    DeliverLocked(response, first: true);
                    return true;
                }

                attempt.State = SipClientTransactionState.Completed;
                attempt.AckBytes = BuildAck(response, attempt.Via);
                byte[] ackBytes = attempt.AckBytes;
                SipSendTarget ackTarget = SipTransactionLayer.TargetOf(attempt.Route);
                after += () => layer.SendFixed(ackTarget, ackBytes, null);
                bool failover = status == 503 && CanFailOverLocked();
                TimeSpan? retryAfter = RetryAfter(response);
                if (failover)
                {
                    attempt.IsCurrent = false;
                    after += FailoverAction(attempt.Resolved, retryAfter, report: retryAfter is not null);
                }
                else
                {
                    if (status == 503 && retryAfter is not null && attempt.Resolved is { } target)
                    {
                        after += () => layer.Resolver.ReportFailure(target, retryAfter);
                    }

                    DeliverLocked(response, first: true);
                }

                TimeSpan timerD = timers.TimerD(attempt.Route.IsReliable);
                if (timerD > TimeSpan.Zero)
                {
                    attempt.TimeoutSlot.Arm(KindD, timerD);
                }
                else
                {
                    TerminateAttemptLocked(attempt, ref after);
                }

                return true;

            case SipClientTransactionState.Accepted:
                if (status is >= 200 and < 300)
                {
                    // Retransmitted or forked 2xx (RFC 6026 section 8.4).
                    DeliverLocked(response, first: false);
                }

                return true;

            case SipClientTransactionState.Completed:
                if (status >= 300 && attempt.AckBytes is { } resend)
                {
                    Interlocked.Increment(ref layer.Statistics.RetransmissionsAbsorbed);
                    SipSendTarget target = SipTransactionLayer.TargetOf(attempt.Route);
                    after += () => layer.SendFixed(target, resend, null);
                }

                return status < 200 || status >= 300;
        }

        return true;
    }

    private void OnNonInviteResponseLocked(SipClientAttempt attempt, SipResponse response, ref Action? after)
    {
        int status = response.StatusCode;
        if (!attempt.IsCurrent)
        {
            return;
        }

        attempt.AnyResponse = true;
        switch (attempt.State)
        {
            case SipClientTransactionState.Trying:
            case SipClientTransactionState.Proceeding:
                if (status < 200)
                {
                    attempt.State = SipClientTransactionState.Proceeding;
                    DeliverLocked(response, first: false);
                    return;
                }

                attempt.State = SipClientTransactionState.Completed;
                attempt.RetransmitSlot.Stop();
                attempt.TimeoutSlot.Stop();
                int count = attempt.Retransmissions;
                SipMethod method = Request.Method;
                after += () => layer.EmitRetransmissions(method, count);
                TimeSpan? retryAfter = RetryAfter(response);
                if (status == 503 && CanFailOverLocked())
                {
                    attempt.IsCurrent = false;
                    after += FailoverAction(attempt.Resolved, retryAfter, report: retryAfter is not null);
                }
                else
                {
                    if (status == 503 && retryAfter is not null && attempt.Resolved is { } target)
                    {
                        after += () => layer.Resolver.ReportFailure(target, retryAfter);
                    }

                    DeliverLocked(response, first: true);
                }

                TimeSpan timerK = timers.TimerK(attempt.Route.IsReliable);
                if (timerK > TimeSpan.Zero)
                {
                    attempt.TimeoutSlot.Arm(KindK, timerK);
                }
                else
                {
                    TerminateAttemptLocked(attempt, ref after);
                }

                return;

            case SipClientTransactionState.Completed:
                Interlocked.Increment(ref layer.Statistics.RetransmissionsAbsorbed);
                return;
        }
    }

    // ---- timers ----

    /// <summary>Handles a fired timer of <paramref name="attempt"/> under <see cref="Gate"/>.</summary>
    internal Action? OnAttemptTimerLocked(SipClientAttempt attempt, SipTimerSlot slot, int kind)
    {
        Action? after = null;
        switch (kind)
        {
            case KindA:
                if (attempt.State == SipClientTransactionState.Calling && attempt.Bytes is { } invite)
                {
                    attempt.Retransmissions++;
                    attempt.RetransmitSlot.ArmNext(KindA, timers.NextTimerA(slot.Duration));
                    after = Retransmit(attempt, invite);
                }

                break;

            case KindE:
                if (attempt.State is SipClientTransactionState.Trying or SipClientTransactionState.Proceeding && attempt.Bytes is { } request)
                {
                    attempt.Retransmissions++;
                    attempt.RetransmitSlot.ArmNext(KindE, attempt.State == SipClientTransactionState.Proceeding ? timers.T2 : timers.NextCapped(slot.Duration));
                    after = Retransmit(attempt, request);
                }

                break;

            case KindB:
            case KindFailover:
                if (attempt.State == SipClientTransactionState.Calling)
                {
                    SipTransactionTimer timer = kind == KindB ? SipTransactionTimer.B : SipTransactionTimer.InviteFailover;
                    int count = attempt.Retransmissions;
                    after += () => layer.EmitTimeout(SipMethod.Invite, timer, count, Request.CallId);
                    FailAttemptLocked(attempt, SipClientTransactionFailure.Timeout, ref after);
                }

                break;

            case KindF:
                if (attempt.State is SipClientTransactionState.Trying or SipClientTransactionState.Proceeding)
                {
                    int count = attempt.Retransmissions;
                    SipMethod method = Request.Method;
                    after += () => layer.EmitTimeout(method, SipTransactionTimer.F, count, Request.CallId);
                    FailAttemptLocked(attempt, SipClientTransactionFailure.Timeout, ref after);
                }

                break;

            case KindCancelWait:
                if (attempt.State is SipClientTransactionState.Calling or SipClientTransactionState.Proceeding)
                {
                    // No final response 64·T1 after the CANCEL: the INVITE transaction is over (RFC 3261 section 9.1).
                    int count = attempt.Retransmissions;
                    after += () => layer.EmitTimeout(SipMethod.Invite, SipTransactionTimer.B, count, Request.CallId);
                    TerminateAttemptLocked(attempt, ref after);
                    FinishFailureLocked(SipClientTransactionFailure.Timeout, ref after);
                }

                break;

            case KindD:
            case KindK:
            case KindM:
                TerminateAttemptLocked(attempt, ref after);
                break;
        }

        return after;
    }

    private Action Retransmit(SipClientAttempt attempt, byte[] bytes)
    {
        Interlocked.Increment(ref layer.Statistics.RetransmissionsSent);
        SipSendTarget target = SipTransactionLayer.TargetOf(attempt.Route);
        return () => layer.SendFixed(target, bytes, _ => OnTransportError(attempt));
    }

    // ---- failover and completion ----

    /// <summary>An attempt failed before a final response: fail over when nothing answered and a target is left, else complete.</summary>
    private void FailAttemptLocked(SipClientAttempt attempt, SipClientTransactionFailure reason, ref Action? after)
    {
        bool answered = attempt.AnyResponse;
        bool failover = !answered && CanFailOverLocked();
        SipTarget? resolved = attempt.Resolved;
        TerminateAttemptLocked(attempt, ref after);
        lastFailure = reason;
        if (failover)
        {
            attempt.IsCurrent = false;
            after += FailoverAction(resolved, null, report: true);
            return;
        }

        if (!answered && resolved is { } target)
        {
            after += () => layer.Resolver.ReportFailure(target, null);
        }

        FinishFailureLocked(reason, ref after);
    }

    private Action FailoverAction(SipTarget? failed, TimeSpan? retryAfter, bool report) => () =>
    {
        if (report && failed is { } target)
        {
            layer.Resolver.ReportFailure(target, retryAfter);
        }

        Interlocked.Increment(ref layer.Statistics.Failovers);
        _ = RunNextAttemptAsync();
    };

    private bool CanFailOverLocked() => !cancelRequested && fixedRoute is null && HasTargetLeftLocked();

    private bool HasTargetLeft()
    {
        lock (Gate)
        {
            return HasTargetLeftLocked();
        }
    }

    private bool HasTargetLeftLocked()
    {
        if (targets is null)
        {
            return false;
        }

        for (int i = nextTarget; i < targets.Count; i++)
        {
            if (!tried.Contains((targets[i].Send.Protocol, new IPEndPointKey(targets[i].Send.EndPoint))))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Takes the next target not tried yet: an address listed twice gets the request once (pjt/srv_failover_test.c:979-1010).</summary>
    private bool TryTakeTargetLocked(out (SipSendTarget Send, SipTarget Target) next)
    {
        while (targets is not null && nextTarget < targets.Count)
        {
            next = targets[nextTarget++];
            if (tried.Add((next.Send.Protocol, new IPEndPointKey(next.Send.EndPoint))))
            {
                return true;
            }
        }

        next = default;
        return false;
    }

    private void DeliverLocked(SipResponse response, bool first)
    {
        if (first)
        {
            if (finished)
            {
                return;
            }

            finished = true;
            failure = SipClientTransactionFailure.None;
            final.TrySetResult(response);
            responses.Writer.TryWrite(response);
            return;
        }

        if (responses.Reader.Count >= layer.Options.ResponseQueueCapacity)
        {
            Interlocked.Increment(ref layer.Statistics.ResponsesDropped);
            return;
        }

        responses.Writer.TryWrite(response);
    }

    /// <summary>Completes with a synthesized final response: 408 for a timeout, 503 otherwise (<c>pj/sip_transaction.c:2370-2400</c>).</summary>
    private void FinishFailureLocked(SipClientTransactionFailure reason, ref Action? after)
    {
        if (!finished)
        {
            finished = true;
            failure = reason;
            SipResponse synthesized;
            try
            {
                synthesized = SipResponse.Create(Request, reason == SipClientTransactionFailure.Timeout ? 408 : 503);
            }
            catch (Exception exception) when (exception is FormatException or InvalidOperationException)
            {
                synthesized = new SipResponse(reason == SipClientTransactionFailure.Timeout ? 408 : 503);
            }

            final.TrySetResult(synthesized);
            responses.Writer.TryWrite(synthesized);
        }

        if (current is { } attempt && attempt.State != SipClientTransactionState.Terminated && attempt.IsCurrent)
        {
            TerminateAttemptLocked(attempt, ref after);
        }
        else
        {
            TerminateTransactionLocked(ref after);
        }
    }

    private void TerminateAttemptLocked(SipClientAttempt attempt, ref Action? after)
    {
        if (attempt.State == SipClientTransactionState.Terminated)
        {
            return;
        }

        attempt.State = SipClientTransactionState.Terminated;
        attempt.RetransmitSlot.Dispose();
        attempt.TimeoutSlot.Dispose();
        after += attempt.Release;
        if (attempt.IsCurrent && finished)
        {
            TerminateTransactionLocked(ref after);
        }
    }

    private void TerminateTransactionLocked(ref Action? after)
    {
        if (terminated)
        {
            return;
        }

        terminated = true;
        responses.Writer.TryComplete();
        after += () => layer.Unregister(this);
    }

    // ---- ACK and CANCEL ----

    /// <summary>
    /// Builds the ACK for a 300-699 (RFC 3261 section 17.1.1.3): the INVITE's Request-URI, Call-ID, From, CSeq number, and
    /// Route headers, the To of the response, and the INVITE's single top Via.
    /// </summary>
    private byte[] BuildAck(SipResponse response, string via)
    {
        var ack = new SipRequest(SipMethod.Ack, Request.RequestUri);
        ack.Headers.Add(SipHeaderNames.Via, via);
        CopyRoutes(Request, ack);
        ack.Headers.Add(SipHeaderNames.MaxForwards, "70");
        ack.Headers.Add(SipHeaderNames.From, Request.Headers.Get(SipHeaderNames.From) ?? string.Empty);
        ack.Headers.Add(SipHeaderNames.To, response.Headers.Get(SipHeaderNames.To) ?? string.Empty);
        ack.Headers.Add(SipHeaderNames.CallId, Request.CallId);
        ack.Headers.Add(SipHeaderNames.CSeq, cseq.ToString(CultureInfo.InvariantCulture) + " ACK");
        return SipTransactionLayer.Encode(ack);
    }

    /// <summary>
    /// Builds and schedules the CANCEL (RFC 3261 section 9.1): the INVITE's Request-URI, Call-ID, From, To, CSeq number,
    /// Route headers, and top Via (same branch), plus Reason (RFC 3326). Never authenticated. It goes over the INVITE's route
    /// as a non-INVITE transaction of its own; the INVITE then waits 64·T1 for its final response.
    /// </summary>
    private Action? PrepareCancelLocked(SipClientAttempt attempt)
    {
        if (cancelSent || !attempt.HasRoute)
        {
            return null;
        }

        cancelSent = true;
        var cancel = new SipRequest(SipMethod.Cancel, Request.RequestUri);
        cancel.Headers.Add(SipHeaderNames.Via, attempt.Via);
        CopyRoutes(Request, cancel);
        cancel.Headers.Add(SipHeaderNames.MaxForwards, "70");
        cancel.Headers.Add(SipHeaderNames.From, Request.Headers.Get(SipHeaderNames.From) ?? string.Empty);
        cancel.Headers.Add(SipHeaderNames.To, Request.Headers.Get(SipHeaderNames.To) ?? string.Empty);
        cancel.Headers.Add(SipHeaderNames.CallId, Request.CallId);
        cancel.Headers.Add(SipHeaderNames.CSeq, cseq.ToString(CultureInfo.InvariantCulture) + " CANCEL");
        if (cancelReason is { } reason)
        {
            cancel.Headers.Add(SipHeaderNames.Reason, reason.ToString());
        }

        attempt.TimeoutSlot.Arm(KindCancelWait, timers.TimerB);
        SipSendRoute route = attempt.Route;
        string branch = attempt.Branch;
        return () =>
        {
            var transaction = new SipClientTransaction(layer, cancel, null, timers, route, branch);
            layer.Track(transaction);
            transaction.Start();
        };
    }

    private static void CopyRoutes(SipRequest from, SipRequest to)
    {
        SipHeaders headers = from.Headers;
        for (int i = 0; i < headers.Count; i++)
        {
            if (headers.GetId(i) == SipHeaderId.Route)
            {
                to.Headers.Add(SipHeaderNames.Route, headers.GetValue(i));
            }
        }
    }

    private static TimeSpan? RetryAfter(SipResponse response) =>
        response.Headers.TryGet(SipHeaderFields.RetryAfter, out SipRetryAfter? retryAfter) ? TimeSpan.FromSeconds(retryAfter.Seconds) : null;
}

/// <summary>
/// One attempt of a <see cref="SipClientTransaction"/>: a client transaction on the wire toward one target, with its own
/// branch, key, timers, and state. State is guarded by the owner's lock.
/// </summary>
internal sealed class SipClientAttempt : ISipTimerOwner
{
    private SipStreamConnection? connection;
    private int pinned;

    public SipClientAttempt(SipClientTransaction owner, string branch, SipSendTarget target, SipTarget? resolved)
    {
        Owner = owner;
        Branch = branch;
        Target = target;
        Resolved = resolved;
        State = owner.IsInvite ? SipClientTransactionState.Calling : SipClientTransactionState.Trying;
        Key = SipTransactionKey.ToKeyString(buffer => SipTransactionKey.Client(buffer, branch, owner.Request.Method.Name));
        RetransmitSlot = new SipTimerSlot(owner.Layer.Time, this);
        TimeoutSlot = new SipTimerSlot(owner.Layer.Time, this);
    }

    public SipClientTransaction Owner { get; }

    public string Branch { get; }

    public string Key { get; }

    public SipSendTarget Target { get; }

    public SipTarget? Resolved { get; }

    public SipClientTransactionState State { get; set; }

    public bool IsCurrent { get; set; } = true;

    public bool AnyResponse { get; set; }

    public int Retransmissions { get; set; }

    public byte[]? AckBytes { get; set; }

    public byte[]? Bytes { get; private set; }

    public string Via { get; private set; } = string.Empty;

    public SipSendRoute Route { get; private set; }

    public bool HasRoute { get; private set; }

    public SipTimerSlot RetransmitSlot { get; }

    public SipTimerSlot TimeoutSlot { get; }

    /// <summary>Gets the connection the attempt went out on, or null (read by the layer without the owner's lock).</summary>
    public SipStreamConnection? Connection => Volatile.Read(ref connection);

    /// <inheritdoc />
    public object Gate => Owner.Gate;

    /// <summary>Records the route and bytes of the latest encoding (under the owner's lock).</summary>
    public void SetRoute(in SipSendRoute route, byte[] bytes, string via)
    {
        Route = route;
        HasRoute = true;
        Bytes = bytes;
        Via = via;
        Volatile.Write(ref connection, route.Connection);
    }

    /// <summary>Pins the connection while the attempt lives.</summary>
    public void Pin()
    {
        if (Connection is { } open && Interlocked.CompareExchange(ref pinned, 1, 0) == 0)
        {
            try
            {
                open.AddPin();
            }
            catch (ObjectDisposedException)
            {
                pinned = 0;
            }
        }
    }

    /// <summary>Removes the attempt from the layer and unpins its connection (after it terminated).</summary>
    public void Release()
    {
        Owner.Layer.Unregister(this);
        if (Connection is { } open && Interlocked.Exchange(ref pinned, 0) == 1)
        {
            try
            {
                open.ReleasePin();
            }
            catch (InvalidOperationException)
            {
            }
        }
    }

    /// <inheritdoc />
    public Action? OnTimerLocked(SipTimerSlot slot, int kind) => Owner.OnAttemptTimerLocked(this, slot, kind);
}

/// <summary>An endpoint as a value key (address bytes and port), for the tried-target set.</summary>
internal readonly record struct IPEndPointKey
{
    public IPEndPointKey(System.Net.IPEndPoint endPoint)
    {
        Address = SipLocalAddresses.Normalize(endPoint.Address).ToString();
        Port = endPoint.Port;
    }

    public string Address { get; }

    public int Port { get; }
}

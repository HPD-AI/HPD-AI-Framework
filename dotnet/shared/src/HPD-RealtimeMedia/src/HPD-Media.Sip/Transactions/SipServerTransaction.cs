#nullable enable

using HPD.Media.Diagnostics;

namespace HPD.Media.Sip;

/// <summary>
/// A server transaction (RFC 3261 section 17.2 with the RFC 6026 Accepted state): INVITE (Proceeding, Accepted, Completed,
/// Confirmed, Terminated) or non-INVITE (Trying, Proceeding, Completed, Terminated).
/// </summary>
/// <remarks>
/// <para>
/// INVITE: 100 Trying goes out before the transaction user sees the request (pjsip leaves it to the
/// application, <c>pj/sip_transaction.c:3224</c>; sipgo waits 200 ms, <c>sg/sip/transaction.go:41</c>). A retransmitted INVITE
/// gets the last provisional again; a non-100 provisional is refreshed every
/// <see cref="SipTimerOptions.ProvisionalRefreshInterval"/> (RFC 3261 section 13.3.1.1; <c>pj/sip_transaction.c:3340-3359</c>).
/// A 2xx moves to Accepted for Timer L: retransmitted INVITEs are absorbed, ACKs go to the transaction user, and the 2xx is
/// sent once here and retransmitted by the session layer through <see cref="ResendFinalResponseAsync"/> (RFC 6026 section
/// 8.7; <c>sg/sip/transaction_server_tx_fsm.go:69-87</c>). A 300-699 moves to Completed: Timer G retransmits it
/// over unreliable transports (<c>re/sip/strans.c:163-173</c>), Timer H bounds the wait for the ACK
/// (<c>pj/sip_transaction.c:3398-3426</c>), and the ACK moves to Confirmed for Timer I (<c>pj/sip_transaction.c:3849-3872</c>).
/// </para>
/// <para>
/// Non-INVITE: the stack never sends 100 itself (RFC 4320). Retransmitted requests get the last response again. If the
/// transaction user has not sent a final response by <see cref="SipTimerOptions.EffectiveNonInviteHandlerDeadline"/>, the
/// stack answers 500 with <c>Retry-After: 5</c>. Completed lasts Timer J (<c>pj/sip_transaction.c:3451-3466</c>).
/// </para>
/// <para>
/// A response that cannot be sent is retried once over a new connection on reliable transports (RFC 3261 section 18.2.2);
/// when that fails the transaction user is told and the transaction keeps its state (RFC 6026 section 8.8), so an INVITE
/// waiting for its answer survives a lost connection (<c>pj/sip_transaction.c:1377-1402</c>).
/// </para>
/// </remarks>
internal sealed class SipServerTransaction : ISipServerTransaction, ISipTimerOwner
{
    private const int KindTrying = 0;
    private const int KindRefresh = 1;
    private const int KindG = 2;
    private const int KindH = 3;
    private const int KindI = 4;
    private const int KindJ = 5;
    private const int KindL = 6;
    private const int KindDeadline = 7;

    private readonly SipTransactionLayer layer;
    private readonly SipTimerOptions timers;
    private readonly SipResponseRoute route;
    private readonly SipTransportSource source;
    private readonly SipTimerSlot retransmitSlot;
    private readonly SipTimerSlot timeoutSlot;
    private readonly CancellationTokenSource? cancellation;
    private SipRequest? cancelRequest;
    private readonly string? requestToTag;
    private readonly string requestTo;
    private SipServerTransactionState state;
    private SipResponse? lastResponse;
    private byte[]? lastBytes;
    private string? localTag;
    private int retransmissions;
    private int pinned;

    /// <summary>Creates the transaction; <see cref="Start"/> sends 100 Trying (INVITE) and arms the first timers.</summary>
    public SipServerTransaction(SipTransactionLayer layer, SipRequest request, in SipTransportSource source, string key, string? mergeKey, SipTimerOptions timers)
    {
        this.layer = layer;
        this.timers = timers;
        this.source = source;
        Request = request;
        Key = key;
        MergeKey = mergeKey;
        Method = request.Method;
        CSeqNumber = request.CSeq.Number;
        IsInvite = request.Method == SipMethod.Invite;
        Source = request.Transport ?? new SipTransportInfo(source.Protocol, source.LocalEndPoint, source.RemoteEndPoint, source.ConnectionId);
        route = SipResponseRoute.Create(request.TopVia!, in source);
        requestToTag = request.To.Tag;
        requestTo = request.Headers.Get(SipHeaderNames.To) ?? string.Empty;
        state = IsInvite ? SipServerTransactionState.Proceeding : SipServerTransactionState.Trying;
        retransmitSlot = new SipTimerSlot(layer.Time, this);
        timeoutSlot = new SipTimerSlot(layer.Time, this);
        if (IsInvite)
        {
            cancellation = new CancellationTokenSource();
        }
    }

    /// <summary>The outcome of an ACK offered to an INVITE server transaction.</summary>
    internal enum AckOutcome
    {
        /// <summary>The ACK does not belong to the transaction's current state.</summary>
        NotMatched = 0,

        /// <summary>An ACK for a non-2xx final: absorbed (Completed to Confirmed, or a retransmission in Confirmed).</summary>
        Absorbed = 1,

        /// <summary>An ACK in Accepted: passed to the transaction user (RFC 6026 section 8.7).</summary>
        ToUser = 2
    }

    /// <inheritdoc />
    public SipRequest Request { get; }

    /// <inheritdoc />
    public SipTransportInfo Source { get; }

    /// <inheritdoc />
    public SipServerTransactionState State
    {
        get
        {
            lock (Gate)
            {
                return state;
            }
        }
    }

    /// <inheritdoc />
    public CancellationToken Cancelled => cancellation?.Token ?? CancellationToken.None;

    /// <inheritdoc />
    public SipRequest? CancelRequest => Volatile.Read(ref cancelRequest);

    /// <inheritdoc />
    public SipResponse? LastResponse
    {
        get
        {
            lock (Gate)
            {
                return lastResponse;
            }
        }
    }

    /// <inheritdoc />
    public object Gate { get; } = new();

    /// <summary>Gets the transaction key.</summary>
    internal string Key { get; }

    /// <summary>Gets the merged-request key, or null when the request had a To tag.</summary>
    internal string? MergeKey { get; }

    /// <summary>Gets the INVITE dialog index key once a final response was sent, or null.</summary>
    internal string? DialogKey { get; private set; }

    /// <summary>Gets the request method.</summary>
    internal SipMethod Method { get; }

    /// <summary>Gets the CSeq number of the request.</summary>
    internal uint CSeqNumber { get; }

    /// <summary>Gets whether this is an INVITE transaction.</summary>
    internal bool IsInvite { get; }

    /// <summary>Gets whether the transaction has ended.</summary>
    internal bool IsTerminated
    {
        get
        {
            lock (Gate)
            {
                return state == SipServerTransactionState.Terminated;
            }
        }
    }

    /// <summary>Gets the To tag of the responses (the request's, or one chosen for the transaction).</summary>
    internal string LocalTag
    {
        get
        {
            lock (Gate)
            {
                return localTag ??= requestToTag ?? SipTransactionLayer.NewTag();
            }
        }
    }

    /// <summary>Sends 100 Trying (INVITE, no delay) or arms the Trying delay, the handler deadline (non-INVITE), and pins the connection.</summary>
    internal void Start()
    {
        if (source.Connection is { } connection)
        {
            try
            {
                connection.AddPin();
                pinned = 1;
            }
            catch (ObjectDisposedException)
            {
            }
        }

        if (!IsInvite)
        {
            lock (Gate)
            {
                timeoutSlot.Arm(KindDeadline, timers.EffectiveNonInviteHandlerDeadline);
            }

            return;
        }

        if (layer.Options.TryingDelay > TimeSpan.Zero)
        {
            lock (Gate)
            {
                retransmitSlot.Arm(KindTrying, layer.Options.TryingDelay);
            }

            return;
        }

        SendFromLayer(CreateTrying());
    }

    /// <inheritdoc />
    public SipResponse CreateResponse(int statusCode, string? reasonPhrase = null)
    {
        SipResponse response = SipResponse.Create(Request, statusCode, reasonPhrase);
        SipTransactionLayer.ReplaceTopVia(response.Headers, route.TopVia);
        if (statusCode > 100 && requestToTag is null)
        {
            response.Headers.Set(SipHeaderNames.To, requestTo + ";tag=" + LocalTag);
        }

        if (statusCode == 100 && Request.Headers.Get(SipHeaderNames.Timestamp) is { } timestamp)
        {
            // RFC 3261 section 8.2.6.1: a 100 copies the request's Timestamp.
            response.Headers.Add(SipHeaderNames.Timestamp, timestamp);
        }

        return response;
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentException">The response does not answer this request (CSeq differs).</exception>
    /// <exception cref="InvalidOperationException">
    /// A final response was already sent (only further 2xx responses are allowed in Accepted), or the transaction ended.
    /// </exception>
    public async ValueTask SendResponseAsync(SipResponse response, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(response);
        SipCSeq cseq = response.CSeq;
        if (cseq.Number != CSeqNumber || cseq.Method != Method)
        {
            throw new ArgumentException("The response does not answer this transaction's request.", nameof(response));
        }

        byte[] bytes;
        bool final;
        lock (Gate)
        {
            string? error = PrepareLocked(response, out bytes, out final);
            if (error is not null)
            {
                throw new InvalidOperationException(error);
            }
        }

        AfterPrepare(final);
        bool sent = await layer.SendResponseBytesAsync(route, bytes, retry: true).ConfigureAwait(false);
        if (!sent)
        {
            OnSendFailed(final);
        }
    }

    /// <inheritdoc />
    public async ValueTask ResendFinalResponseAsync(CancellationToken cancellationToken)
    {
        byte[]? bytes;
        lock (Gate)
        {
            bytes = state == SipServerTransactionState.Accepted ? lastBytes : null;
        }

        if (bytes is null)
        {
            return;
        }

        Interlocked.Increment(ref layer.Statistics.RetransmissionsSent);
        bool sent = await layer.SendResponseBytesAsync(route, bytes, retry: true).ConfigureAwait(false);
        if (!sent)
        {
            OnSendFailed(final: true);
        }
    }

    /// <summary>Sends a response the layer generates (100, 200 to CANCEL, 487, 500); a response the state no longer allows is dropped.</summary>
    internal void SendFromLayer(SipResponse response) => TrySendFromLayer(response, onlyWhileProceeding: false);

    /// <summary>
    /// Sends a response the layer generates; with <paramref name="onlyWhileProceeding"/>, only when the transaction is
    /// still in Proceeding, checked under the same lock that admits the response, so no transaction user's final response
    /// can slip in between the check and the send.
    /// </summary>
    /// <returns>Whether the response was admitted.</returns>
    /// <param name="cancel">The CANCEL this response answers the INVITE for: recorded under the lock that admits it.</param>
    /// <param name="admitted">Runs once the response is admitted, before it is sent.</param>
    private bool TrySendFromLayer(SipResponse response, bool onlyWhileProceeding, SipRequest? cancel = null, Action? admitted = null)
    {
        if (layer.Options.UserAgent is { } agent && !response.Headers.Contains(SipHeaderNames.Server))
        {
            response.Headers.Add(SipHeaderNames.Server, agent);
        }

        byte[] bytes;
        bool final;
        lock (Gate)
        {
            if ((onlyWhileProceeding && state != SipServerTransactionState.Proceeding) || PrepareLocked(response, out bytes, out final) is not null)
            {
                return false;
            }

            if (cancel is not null)
            {
                Volatile.Write(ref cancelRequest, cancel);
            }
        }

        AfterPrepare(final);
        admitted?.Invoke();
        _ = SendAndReportAsync(bytes, final);
        return true;
    }

    /// <summary>
    /// Handles a retransmitted request matched from raw bytes (or ACK): true when handled without parsing, false to take the
    /// parsed path (a different CSeq, an ACK the state does not absorb, or an ended transaction).
    /// </summary>
    internal bool TryAbsorb(bool isAck, uint cseq, in SipTransportSource from)
    {
        if (cseq != CSeqNumber)
        {
            return false;
        }

        if (isAck)
        {
            if (!IsInvite)
            {
                return false;
            }

            Action? after;
            lock (Gate)
            {
                if (state is not (SipServerTransactionState.Completed or SipServerTransactionState.Confirmed))
                {
                    return false;
                }

                after = ConfirmLocked(byDialogIndex: false);
            }

            after?.Invoke();
            return true;
        }

        lock (Gate)
        {
            if (state == SipServerTransactionState.Terminated)
            {
                return false;
            }
        }

        OnRetransmission();
        return true;
    }

    /// <summary>Handles a retransmitted request: re-sends the last response where the state calls for it (RFC 3261 section 17.2).</summary>
    internal void OnRetransmission()
    {
        byte[]? resend = null;
        lock (Gate)
        {
            Interlocked.Increment(ref layer.Statistics.RetransmissionsAbsorbed);
            switch (state)
            {
                case SipServerTransactionState.Trying:
                case SipServerTransactionState.Accepted:
                case SipServerTransactionState.Confirmed:
                case SipServerTransactionState.Terminated:
                    break;
                case SipServerTransactionState.Proceeding:
                case SipServerTransactionState.Completed:
                    resend = lastBytes;
                    break;
            }
        }

        if (resend is not null)
        {
            Interlocked.Increment(ref layer.Statistics.RetransmissionsSent);
            _ = layer.SendResponseBytesAsync(route, resend, retry: true);
        }
    }

    /// <summary>Offers an ACK matched by key or through the dialog index.</summary>
    internal AckOutcome OnAck(SipRequest ack, bool byDialogIndex)
    {
        Action? after;
        lock (Gate)
        {
            switch (state)
            {
                case SipServerTransactionState.Accepted:
                    return AckOutcome.ToUser;
                case SipServerTransactionState.Completed:
                case SipServerTransactionState.Confirmed:
                    after = ConfirmLocked(byDialogIndex);
                    break;
                default:
                    return AckOutcome.NotMatched;
            }
        }

        after?.Invoke();
        return AckOutcome.Absorbed;
    }

    /// <summary>
    /// Handles a matched CANCEL (RFC 3261 section 9.2): its 200, then 487 to the INVITE when it has no final response yet,
    /// then the <see cref="Cancelled"/> token fires.
    /// </summary>
    /// <param name="request">
    /// The CANCEL. When it takes effect it is exposed as <see cref="CancelRequest"/> before either response is sent, so
    /// once the peer has one, this side already says the peer cancelled.
    /// </param>
    /// <param name="answerCancel">Sends the 200 to the CANCEL.</param>
    internal void OnCancel(SipRequest request, Action answerCancel)
    {
        // The 487 is admitted atomically with the Proceeding check: a 2xx the transaction user sends at the same moment
        // either goes first (the CANCEL then has no effect, RFC 3261 section 9.2, and the token never fires) or is refused
        // because the 487 went first. The INVITE never gets both.
        if (!TrySendFromLayer(CreateResponse(487), onlyWhileProceeding: true, request, answerCancel))
        {
            answerCancel();
            return;
        }

        try
        {
            cancellation?.Cancel();
        }
        catch (AggregateException exception)
        {
            SipTransactionLog.CancelCallbackFailed(layer.Logger, exception, Request.CallId);
        }
    }

    /// <summary>Ends the transaction now: timers released, removed from the layer's tables, connection unpinned.</summary>
    internal void Terminate()
    {
        bool first;
        lock (Gate)
        {
            first = TerminateLocked();
        }

        if (first)
        {
            AfterTerminate();
        }
    }

    /// <inheritdoc />
    public Action? OnTimerLocked(SipTimerSlot slot, int kind)
    {
        switch (kind)
        {
            case KindTrying:
                if (state == SipServerTransactionState.Proceeding && lastResponse is null)
                {
                    SipResponse trying = CreateTrying();
                    if (layer.Options.UserAgent is { } agent)
                    {
                        trying.Headers.Add(SipHeaderNames.Server, agent);
                    }

                    if (PrepareLocked(trying, out byte[] bytes, out _) is null)
                    {
                        return () => _ = SendAndReportAsync(bytes, final: false);
                    }
                }

                return null;

            case KindRefresh:
                if (state == SipServerTransactionState.Proceeding && lastBytes is { } provisional)
                {
                    retransmitSlot.Arm(KindRefresh, timers.ProvisionalRefreshInterval);
                    Interlocked.Increment(ref layer.Statistics.RetransmissionsSent);
                    return () => _ = layer.SendResponseBytesAsync(route, provisional, retry: true);
                }

                return null;

            case KindG:
                if (state == SipServerTransactionState.Completed && lastBytes is { } finalBytes)
                {
                    retransmissions++;
                    retransmitSlot.ArmNext(KindG, timers.NextCapped(slot.Duration));
                    Interlocked.Increment(ref layer.Statistics.RetransmissionsSent);
                    return () => _ = layer.SendResponseBytesAsync(route, finalBytes, retry: true);
                }

                return null;

            case KindH:
                if (state == SipServerTransactionState.Completed)
                {
                    int count = retransmissions;
                    TerminateLocked();
                    return () =>
                    {
                        layer.EmitTimeout(Method, SipTransactionTimer.H, count, Request.CallId);
                        AfterTerminate();
                        NotifyFailed(SipServerTransactionFailure.AckTimeout);
                    };
                }

                return null;

            case KindI:
            case KindJ:
            case KindL:
                TerminateLocked();
                return AfterTerminate;

            case KindDeadline:
                if (state is SipServerTransactionState.Trying or SipServerTransactionState.Proceeding)
                {
                    SipResponse busy = CreateResponse(500);
                    busy.Headers.Set(SipHeaderNames.RetryAfter, "5");
                    if (layer.Options.UserAgent is { } agent)
                    {
                        busy.Headers.Add(SipHeaderNames.Server, agent);
                    }

                    if (PrepareLocked(busy, out byte[] bytes, out bool final) is null)
                    {
                        return () =>
                        {
                            layer.EmitTimeout(Method, SipTransactionTimer.HandlerDeadline, 0, Request.CallId);
                            AfterPrepare(final);
                            _ = SendAndReportAsync(bytes, final);
                        };
                    }
                }

                return null;
        }

        return null;
    }

    private SipResponse CreateTrying() => CreateResponse(100);

    /// <summary>
    /// Moves the state machine for a response about to be sent and encodes it. Returns an error text when the state does
    /// not allow the response.
    /// </summary>
    private string? PrepareLocked(SipResponse response, out byte[] bytes, out bool final)
    {
        bytes = [];
        final = response.IsFinal;
        int status = response.StatusCode;
        switch (state)
        {
            case SipServerTransactionState.Terminated:
                return "The transaction has ended.";
            case SipServerTransactionState.Completed:
            case SipServerTransactionState.Confirmed:
                return "A final response was already sent.";
            case SipServerTransactionState.Accepted:
                if (!response.IsSuccess)
                {
                    return "A 2xx was already sent; only further 2xx responses are allowed.";
                }

                break;
        }

        Normalize(response);
        bytes = SipTransactionLayer.Encode(response);
        if (state == SipServerTransactionState.Accepted)
        {
            // The session layer's own 2xx retransmission (RFC 6026 section 8.7).
            lastResponse = response;
            lastBytes = bytes;
            return null;
        }

        lastResponse = response;
        lastBytes = bytes;
        if (!final)
        {
            state = SipServerTransactionState.Proceeding;
            if (retransmitSlot.Kind == KindTrying)
            {
                retransmitSlot.Stop();
            }

            if (IsInvite && status > 100)
            {
                retransmitSlot.Arm(KindRefresh, timers.ProvisionalRefreshInterval);
            }

            return null;
        }

        retransmitSlot.Stop();
        timeoutSlot.Stop();
        bool reliable = source.IsReliable;
        if (IsInvite)
        {
            string tag = response.To.Tag ?? LocalTag;
            DialogKey = SipTransactionKey.ToKeyString(buffer => SipTransactionKey.Dialog(buffer, Request.CallId, Request.From.Tag ?? string.Empty, tag, CSeqNumber));
            if (response.IsSuccess)
            {
                state = SipServerTransactionState.Accepted;
                timeoutSlot.Arm(KindL, timers.TimerL);
            }
            else
            {
                state = SipServerTransactionState.Completed;
                if (!reliable)
                {
                    retransmitSlot.Arm(KindG, timers.TimerG);
                }

                timeoutSlot.Arm(KindH, timers.TimerH);
            }

            return null;
        }

        state = SipServerTransactionState.Completed;
        TimeSpan timerJ = timers.TimerJ(reliable);
        if (timerJ > TimeSpan.Zero)
        {
            timeoutSlot.Arm(KindJ, timerJ);
        }

        return null;
    }

    /// <summary>Runs after a successful prepare, outside the lock: indexes the dialog key, and ends a non-INVITE on a reliable transport.</summary>
    private void AfterPrepare(bool final)
    {
        if (!final)
        {
            return;
        }

        string? dialogKey;
        bool terminate;
        lock (Gate)
        {
            dialogKey = DialogKey;
            terminate = state == SipServerTransactionState.Completed && !IsInvite && timers.TimerJ(source.IsReliable) == TimeSpan.Zero;
            if (terminate)
            {
                TerminateLocked();
            }
        }

        if (dialogKey is not null && !terminate)
        {
            layer.IndexDialog(this, dialogKey);
            lock (Gate)
            {
                if (state == SipServerTransactionState.Terminated)
                {
                    terminate = true;
                }
            }
        }

        if (terminate)
        {
            AfterTerminate();
        }
    }

    /// <summary>Adds what every response of the transaction carries: the top Via with received/rport and the To tag above 100.</summary>
    private void Normalize(SipResponse response)
    {
        if (response.IsReceived)
        {
            return;
        }

        SipTransactionLayer.ReplaceTopVia(response.Headers, route.TopVia);
        if (response.StatusCode > 100)
        {
            bool hasTag;
            try
            {
                hasTag = response.To.Tag is not null;
            }
            catch (InvalidOperationException)
            {
                hasTag = false;
            }

            if (!hasTag)
            {
                localTag ??= requestToTag ?? SipTransactionLayer.NewTag();
                response.Headers.Set(SipHeaderNames.To, requestTo + ";tag=" + localTag);
            }
        }
    }

    private Action? ConfirmLocked(bool byDialogIndex)
    {
        if (state == SipServerTransactionState.Confirmed)
        {
            Interlocked.Increment(ref layer.Statistics.RetransmissionsAbsorbed);
            return null;
        }

        if (byDialogIndex)
        {
            Interlocked.Increment(ref layer.Statistics.AcksAbsorbedByDialogIndex);
        }
        else
        {
            Interlocked.Increment(ref layer.Statistics.AcksAbsorbed);
        }

        return EnterConfirmedLocked();
    }

    private Action? EnterConfirmedLocked()
    {
        // Separate from ConfirmLocked so absorbing an ACK in Confirmed allocates no closure (design 13.1 gate).
        state = SipServerTransactionState.Confirmed;
        retransmitSlot.Stop();
        timeoutSlot.Stop();
        int count = retransmissions;
        TimeSpan timerI = timers.TimerI(source.IsReliable);
        if (timerI > TimeSpan.Zero)
        {
            timeoutSlot.Arm(KindI, timerI);
            return () => layer.EmitRetransmissions(Method, count);
        }

        TerminateLocked();
        return () =>
        {
            layer.EmitRetransmissions(Method, count);
            AfterTerminate();
        };
    }

    private bool TerminateLocked()
    {
        if (state == SipServerTransactionState.Terminated)
        {
            return false;
        }

        state = SipServerTransactionState.Terminated;
        retransmitSlot.Dispose();
        timeoutSlot.Dispose();
        return true;
    }

    private void AfterTerminate()
    {
        layer.Unregister(this);
        if (source.Connection is { } connection && Interlocked.Exchange(ref pinned, 0) == 1)
        {
            try
            {
                connection.ReleasePin();
            }
            catch (InvalidOperationException)
            {
            }
        }
    }

    private async Task SendAndReportAsync(byte[] bytes, bool final)
    {
        bool sent = await layer.SendResponseBytesAsync(route, bytes, retry: true).ConfigureAwait(false);
        if (!sent)
        {
            OnSendFailed(final);
        }
    }

    private void OnSendFailed(bool final)
    {
        Interlocked.Increment(ref layer.Statistics.ResponseSendFailures);
        if (final)
        {
            NotifyFailed(SipServerTransactionFailure.TransportError);
        }
    }

    private void NotifyFailed(SipServerTransactionFailure failure)
    {
        if (layer.IsDisposed)
        {
            return;
        }

        try
        {
            layer.User.OnServerTransactionFailed(this, failure);
        }
        catch (Exception exception)
        {
            SipTransactionLog.ServerFailureUserFailed(layer.Logger, exception, Request.Method, failure, Request.CallId);
        }
    }
}

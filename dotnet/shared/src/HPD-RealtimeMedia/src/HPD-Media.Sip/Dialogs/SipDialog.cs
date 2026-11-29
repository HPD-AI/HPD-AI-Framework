#nullable enable

using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;

namespace HPD.Media.Sip;

/// <summary>
/// A dialog (RFC 3261 section 12): the peer-to-peer relationship an INVITE (or a subscription) creates, with its ID, local
/// and remote sequence numbers, local and remote URIs, remote target, secure flag, and route set. It builds the requests
/// sent in it (RFC 3261 section 12.2.1.1) and checks the requests received in it (section 12.2.2).
/// </summary>
/// <remarks>
/// <para>
/// Dialog state changes only on the serial executor of its dialog set; the properties
/// can be read from any thread. <see cref="CreateRequest"/> can be called from any thread: the local CSeq increments
/// atomically.
/// </para>
/// <para>
/// Termination (RFC 5057): a dialog carries usages (the INVITE usage, subscription usages) and ends
/// when the last one ends, when its owner ends it (BYE), when the dialog-creating request fails, or when a request sent in
/// it gets a dialog-ending response: 481, 404, 410, 416, 482, 483, 484, 485, 502, or 604. A 408, or a transport failure
/// (a synthesized 503), ends only the usage of that request; the owner is told and decides (an INVITE usage sends BYE).
/// </para>
/// </remarks>
public sealed class SipDialog
{
    private readonly SipDialogSet set;
    private readonly Lock gate = new();
    private readonly HashSet<string> usages = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<PendingTargetRefresh> pendingRefreshes = [];
    private SipUri remoteTarget;
    private SipRouteSet routeSet;
    private SipNameAddress localContact;
    private long localCSeq;
    private long remoteCSeq;
    private int state;
    private bool routeSetFrozen;
    private SipDigestClient? digest;
    private SipDialogTerminationReason? terminationReason;

    internal SipDialog(
        SipDialogSet set,
        SipDialogId id,
        SipMethod creatingMethod,
        SipNameAddress localParty,
        SipNameAddress remoteParty,
        SipUri remoteTarget,
        SipRouteSet routeSet,
        bool secure,
        long localCSeq,
        long remoteCSeq,
        SipNameAddress localContact,
        SipDialogState initialState,
        ISipServerTransaction? creatingTransaction)
    {
        this.set = set;
        Id = id;
        Role = set.Role;
        CreatingMethod = creatingMethod;
        LocalParty = localParty;
        RemoteParty = remoteParty;
        this.remoteTarget = remoteTarget;
        this.routeSet = routeSet;
        Secure = secure;
        this.localCSeq = localCSeq;
        this.remoteCSeq = remoteCSeq;
        this.localContact = localContact;
        state = (int)initialState;
        CreatingTransaction = creatingTransaction;

        // The UAS route set is final at creation (RFC 3261 section 12.1.1); the UAC one follows each provisional response
        // of the dialog-creating request and freezes at the 2xx (RFC 3261 section 13.2.2.4; pj/sip_dialog.c:2229-2340).
        routeSetFrozen = Role == SipRole.Uas || initialState == SipDialogState.Confirmed;
        usages.Add(creatingMethod.Name);
    }

    /// <summary>Gets the dialog ID.</summary>
    public SipDialogId Id { get; }

    /// <summary>Gets whether the local side created the dialog by sending the request (<see cref="SipRole.Uac"/>) or by answering it.</summary>
    public SipRole Role { get; }

    /// <summary>Gets the state.</summary>
    public SipDialogState State => (SipDialogState)Volatile.Read(ref state);

    /// <summary>Gets the local URI with the local tag: the From of requests sent in the dialog.</summary>
    public SipNameAddress LocalParty { get; }

    /// <summary>Gets the remote URI with the remote tag (if the peer sent one): the To of requests sent in the dialog.</summary>
    public SipNameAddress RemoteParty { get; }

    /// <summary>Gets the remote target: the peer's Contact, replaced by target refreshes (RFC 3261 section 12.2).</summary>
    public SipUri RemoteTarget => Volatile.Read(ref remoteTarget);

    /// <summary>Gets the route set: the Route values requests in the dialog carry (RFC 3261 sections 12.1 and 12.2.1.1).</summary>
    public IReadOnlyList<SipNameAddress> RouteSet => Volatile.Read(ref routeSet);

    /// <summary>
    /// Gets the local sequence number: the CSeq of the last request created in the dialog, or 0 while it is empty (a user
    /// agent server's dialog before its first request, RFC 3261 section 12.1.1).
    /// </summary>
    public uint LocalCSeq => (uint)Math.Max(0, Interlocked.Read(ref localCSeq));

    /// <summary>Gets the remote sequence number: the highest CSeq received in the dialog, or null while it is empty (RFC 3261 section 12.1.2).</summary>
    public uint? RemoteCSeq => Interlocked.Read(ref remoteCSeq) is >= 0 and var value ? (uint)value : null;

    /// <summary>
    /// Gets the secure flag (RFC 3261 sections 12.1.1 and 12.1.2): the dialog-creating request travelled over TLS with a
    /// sips Request-URI. A secure dialog never takes a sip remote target.
    /// </summary>
    public bool Secure { get; }

    /// <summary>Gets the dialog set the dialog belongs to (one per dialog-creating request; forks share it).</summary>
    internal SipDialogSet Set => set;

    /// <summary>Gets the executor the dialog's state changes on.</summary>
    internal SipSerialExecutor Executor => set.Executor;

    /// <summary>Gets the method of the dialog-creating request.</summary>
    internal SipMethod CreatingMethod { get; }

    /// <summary>Gets the server transaction of the dialog-creating request (user agent server), or null.</summary>
    internal ISipServerTransaction? CreatingTransaction { get; }

    /// <summary>Gets why the dialog ended, or null while it lasts.</summary>
    internal SipDialogTerminationReason? TerminationReason
    {
        get
        {
            lock (gate)
            {
                return terminationReason;
            }
        }
    }

    /// <summary>Gets or sets the local Contact: sent in target refresh requests and in responses that need one.</summary>
    internal SipNameAddress LocalContact
    {
        get => Volatile.Read(ref localContact);
        set => Volatile.Write(ref localContact, value ?? throw new ArgumentNullException(nameof(value)));
    }

    /// <summary>
    /// Gets the URI whose resolution (RFC 3263) gives the next hop of requests in the dialog (RFC 3261 section 8.1.2): the
    /// first route when it is a loose router, the first route as Request-URI when it is a strict router, else the remote
    /// target.
    /// </summary>
    internal SipUri NextHop => Volatile.Read(ref routeSet).GetNextHop(RemoteTarget);

    /// <summary>Gets whether the route set can still change (user agent client, before a 2xx).</summary>
    internal bool RouteSetFrozen => Volatile.Read(ref routeSetFrozen);

    /// <summary>
    /// Creates a request in the dialog (RFC 3261 section 12.2.1.1): Request-URI and Route from the remote target and the
    /// route set (loose or strict routing), To with the remote tag, From with the local tag, Call-ID, CSeq = local CSeq + 1
    /// (the first request of an empty local sequence picks a random start in [1, 2^31 - 1], RFC 3261 section 8.1.1.5),
    /// Max-Forwards 70, and Contact for target refresh requests (INVITE, UPDATE) and subscription requests (SUBSCRIBE,
    /// NOTIFY, REFER). Via is added by the transaction layer.
    /// </summary>
    /// <param name="method">The method; not ACK (see the INVITE session) or CANCEL (built by the transaction layer).</param>
    /// <exception cref="ArgumentException">The method is ACK, CANCEL, or the default value.</exception>
    /// <exception cref="InvalidOperationException">The dialog has terminated, or its local CSeq space is exhausted.</exception>
    public SipRequest CreateRequest(SipMethod method)
    {
        if (method.IsDefault)
        {
            throw new ArgumentException("A method is required.", nameof(method));
        }

        if (method == SipMethod.Ack || method == SipMethod.Cancel)
        {
            throw new ArgumentException("ACK and CANCEL reuse the CSeq of the request they acknowledge or cancel; they are not created with a new CSeq.", nameof(method));
        }

        if (State == SipDialogState.Terminated)
        {
            throw new InvalidOperationException("The dialog has terminated.");
        }

        return Build(method, new SipCSeq(NextLocalCSeq(), method), IncludesContact(method));
    }

    /// <summary>
    /// Sends a non-INVITE request created with <see cref="CreateRequest"/> and returns its final response. A 401 or 407 is
    /// answered with the dialog's credentials and retried as a new transaction with CSeq = local CSeq + 1 (RFC 3261 section
    /// 22.2; FreeSWITCH and some SBCs challenge BYE, <c>re/sipsess/close.c:21-56</c>). The response then updates the
    /// dialog: a 2xx to UPDATE refreshes the remote target, dialog-ending responses terminate it, and a 408 or transport
    /// failure is reported to the dialog's owner.
    /// </summary>
    /// <param name="request">The request.</param>
    /// <param name="cancellationToken">Abandons the wait; the transaction still completes, and its response still updates the dialog.</param>
    /// <returns>The final response: the peer's, a synthesized 408 or 503, or the challenge when no credentials answer it.</returns>
    /// <exception cref="ArgumentException">The request is INVITE, ACK, or CANCEL, or belongs to another dialog.</exception>
    /// <exception cref="SipAuthenticationFailedException">The credentials were rejected, or the stale-nonce or round limit was reached.</exception>
    public async ValueTask<SipResponse> SendRequestAsync(SipRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Method == SipMethod.Invite || request.Method == SipMethod.Ack || request.Method == SipMethod.Cancel)
        {
            throw new ArgumentException("INVITE, its ACK, and CANCEL in a dialog are sent by the INVITE session.", nameof(request));
        }

        if (!string.Equals(request.CallId, Id.CallId, StringComparison.Ordinal))
        {
            throw new ArgumentException("The request belongs to another dialog.", nameof(request));
        }

        SipDigestClient? client = GetDigestClient();
        client?.BeginRequest();
        SipRequest current = request;
        if (client is not null && set.Options.PreemptiveCredentials && client.HasChallenges)
        {
            current = current.IsReceived ? current.Clone() : current;
            client.Authorize(current);
        }

        while (true)
        {
            ISipClientTransaction transaction = SendRequest(current);
            SipResponse response;
            try
            {
                response = await transaction.FinalResponse.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // The wait is abandoned, not the protocol: the final response still updates the dialog.
                ObserveLateResponse(transaction, current);
                throw;
            }

            if (response.StatusCode is 401 or 407 && client is not null)
            {
                SipDigestChallengeResult result = client.HandleChallenges(response);
                if (result.Outcome == SipDigestChallengeOutcome.Retry)
                {
                    current = CreateRetry(current);
                    client.Authorize(current);
                    continue;
                }

                if (result.ToException() is { } failure)
                {
                    throw failure;
                }
            }

            await ApplyResponseAsync(current, response, transaction.Failure).ConfigureAwait(false);
            return response;
        }
    }

    /// <summary>
    /// Starts a client transaction for a request of this dialog, with the dialog's send options. No credentials are added
    /// and the response does not update the dialog; callers that manage the transaction themselves (the INVITE session for
    /// re-INVITE and PRACK) call <see cref="ApplyResponse"/> with its final response.
    /// </summary>
    internal ISipClientTransaction SendRequest(SipRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return set.Layer.Transactions.SendRequest(request, set.SendOptions with { NextHop = NextHop });
    }

    /// <summary>
    /// Creates the ACK for a 2xx to an INVITE of this dialog (RFC 3261 section 13.2.2.4): Request-URI and Route from the
    /// remote target and route set, From, To, Call-ID, CSeq = the INVITE's number with method ACK, Max-Forwards 70, and the
    /// INVITE's Authorization and Proxy-Authorization values (RFC 3261 section 22.1) when <paramref name="invite"/> is given.
    /// Allowed in every state: a 2xx retransmitted after the dialog ended is still acknowledged.
    /// </summary>
    /// <param name="inviteCSeq">The CSeq number of the INVITE.</param>
    /// <param name="invite">The INVITE as sent, whose credentials the ACK copies, or null.</param>
    internal SipRequest CreateAck(uint inviteCSeq, SipRequest? invite = null)
    {
        SipRequest ack = Build(SipMethod.Ack, new SipCSeq(inviteCSeq, SipMethod.Ack), contact: false);
        if (invite is not null)
        {
            foreach (string value in invite.Headers.GetAll(SipHeaderNames.Authorization))
            {
                ack.Headers.Add(SipHeaderNames.Authorization, value);
            }

            foreach (string value in invite.Headers.GetAll(SipHeaderNames.ProxyAuthorization))
            {
                ack.Headers.Add(SipHeaderNames.ProxyAuthorization, value);
            }
        }

        return ack;
    }

    /// <summary>Sends an ACK for a 2xx statelessly through the dialog's next hop.</summary>
    internal ValueTask SendAckAsync(SipRequest ack, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ack);
        return set.Layer.Transactions.SendAckAsync(ack, set.SendOptions with { NextHop = NextHop }, cancellationToken);
    }

    /// <summary>
    /// Sends a response to a request of this dialog (or to the dialog-creating request) and applies what sending it means
    /// for the dialog. Before sending: the To tag is set to the local tag (all but 100), Contact is added to 101-399 and
    /// 485 responses to INVITE, UPDATE, SUBSCRIBE, NOTIFY, and REFER when missing, and the Record-Route values of the
    /// dialog-creating request are copied into its 101-299 responses when missing (RFC 3261 section 12.1.1;
    /// <c>pj/sip_dialog.c:1546-1616</c>, <c>pj/sip_util.c:546-556</c>). Then: a 2xx to the dialog-creating request confirms
    /// the dialog and a 300-699 terminates it; a 2xx or reliable provisional to a received target refresh applies its new
    /// remote target and a 300-699 drops it (RFC 6141 section 4.6; <c>pj/sip_dialog.c:1893-1975</c>). Runs on the executor
    /// (marshalled when called elsewhere).
    /// </summary>
    /// <exception cref="ArgumentException">The response is received, or its To tag is not the dialog's local tag.</exception>
    internal async ValueTask SendResponseAsync(ISipServerTransaction transaction, SipResponse response, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentNullException.ThrowIfNull(response);
        if (!Executor.IsCurrent)
        {
            await Executor.InvokeAsync(
                static async ((SipDialog Dialog, ISipServerTransaction Transaction, SipResponse Response) s, CancellationToken token) =>
                {
                    await s.Dialog.SendResponseAsync(s.Transaction, s.Response, token).ConfigureAwait(false);
                    return true;
                },
                (this, transaction, response),
                cancellationToken).ConfigureAwait(false);
            return;
        }

        PrepareResponse(transaction, response);
        ApplySentResponse(transaction, response);
        await transaction.SendResponseAsync(response, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Applies the final response to a request this dialog sent: a 2xx to a target refresh request
    /// (re-INVITE, UPDATE) replaces the remote target with its Contact (RFC 3261 section 12.2.1.2;
    /// <c>pj/sip_dialog.c:2445-2475</c>); 481, 404, 410, 416, 482, 483, 484, 485, 502, and 604 terminate the dialog; a 408 or
    /// a transport or resolution failure is reported to the owner as a failed usage. Runs on the executor.
    /// </summary>
    /// <param name="request">The request as sent.</param>
    /// <param name="response">Its final response.</param>
    /// <param name="failure">Why the transaction ended without a peer response, or <see cref="SipClientTransactionFailure.None"/>.</param>
    internal SipDialogResponseEffect ApplyResponse(SipRequest request, SipResponse response, SipClientTransactionFailure failure)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(response);
        AssertOnExecutor();
        if (State == SipDialogState.Terminated || response.IsProvisional)
        {
            return SipDialogResponseEffect.None;
        }

        if (response.IsSuccess && IsTargetRefresh(request.Method))
        {
            RefreshTargetFromResponse(response);
        }

        int code = response.StatusCode;
        if (EndsDialog(code))
        {
            Terminate(SipDialogTerminationReason.ErrorResponse);
            return SipDialogResponseEffect.EndedDialog;
        }

        if (code == 408 || failure is SipClientTransactionFailure.Timeout or SipClientTransactionFailure.TransportError or SipClientTransactionFailure.ResolutionFailed)
        {
            set.NotifyUsageFailed(this, request, response);
            return SipDialogResponseEffect.EndedUsage;
        }

        return SipDialogResponseEffect.None;
    }

    /// <summary>Terminates the dialog. Returns false when it had already ended. The owner is told through its handler.</summary>
    internal bool Terminate(SipDialogTerminationReason reason)
    {
        if (Interlocked.Exchange(ref state, (int)SipDialogState.Terminated) == (int)SipDialogState.Terminated)
        {
            return false;
        }

        lock (gate)
        {
            terminationReason = reason;
            pendingRefreshes.Clear();
            usages.Clear();
        }

        set.OnDialogTerminated(this, reason);
        return true;
    }

    /// <summary>Adds a usage (RFC 5057): a REFER subscription, for example. The dialog lasts until its last usage ends.</summary>
    internal void AddUsage(string usage)
    {
        ArgumentException.ThrowIfNullOrEmpty(usage);
        lock (gate)
        {
            usages.Add(usage);
        }
    }

    /// <summary>Removes a usage; when it was the last one, the dialog terminates with <see cref="SipDialogTerminationReason.UsagesEnded"/>.</summary>
    /// <returns>Whether the usage was present.</returns>
    internal bool RemoveUsage(string usage)
    {
        ArgumentException.ThrowIfNullOrEmpty(usage);
        bool last;
        lock (gate)
        {
            if (!usages.Remove(usage))
            {
                return false;
            }

            last = usages.Count == 0;
        }

        if (last)
        {
            Terminate(SipDialogTerminationReason.UsagesEnded);
        }

        return true;
    }

    /// <summary>Gets whether the dialog carries <paramref name="usage"/>.</summary>
    internal bool HasUsage(string usage)
    {
        lock (gate)
        {
            return usages.Contains(usage);
        }
    }

    /// <summary>
    /// Checks a request received in the dialog and, when it passes, records it (RFC 3261 section 12.2.2). Runs on the executor. Checks, in pjsip's order (<c>pj/sip_dialog.c:1992-2050</c>): a CSeq lower than or
    /// equal to the remote CSeq, other than ACK and CANCEL, fails with 500 (<c>pj/sip_dialog.c:1992-2009</c>; libre accepts
    /// equal, <c>re/sip/dialog.c:543-554</c>); a target refresh whose Contact is malformed or not a sip/sips URI fails with
    /// 400; one whose Contact would downgrade a secure dialog to sip fails with 400 (<c>pj/sip_dialog.c:2015-2050</c>). A
    /// rejected request changes nothing. A passing request sets the remote CSeq and, for a target refresh with a Contact,
    /// notes the new target until its response is sent (RFC 6141 section 4.6).
    /// </summary>
    /// <param name="transaction">The request's server transaction.</param>
    /// <param name="status">The rejection status, or 0.</param>
    /// <param name="reason">The rejection reason phrase, or null.</param>
    internal bool TryAcceptRequest(ISipServerTransaction transaction, out int status, out string? reason)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        AssertOnExecutor();
        SipRequest request = transaction.Request;
        status = 0;
        reason = null;
        if (request.Method == SipMethod.Ack || request.Method == SipMethod.Cancel)
        {
            return true;
        }

        uint cseq = request.CSeq.Number;
        long remote = Interlocked.Read(ref remoteCSeq);
        if (remote >= 0 && cseq <= remote)
        {
            status = 500;
            reason = "Invalid CSeq";
            return false;
        }

        SipUri? newTarget = null;
        if (IsTargetRefresh(request.Method))
        {
            switch (ReadContact(request, out newTarget))
            {
                case ContactRead.Invalid:
                    status = 400;
                    reason = "Invalid Contact";
                    return false;
                case ContactRead.Valid when Secure && !newTarget!.IsSecure:
                    status = 400;
                    reason = "Non-SIPS Contact in secure dialog";
                    return false;
            }
        }

        Interlocked.Exchange(ref remoteCSeq, cseq);
        if (newTarget is not null)
        {
            lock (gate)
            {
                pendingRefreshes.Add(new PendingTargetRefresh(transaction, cseq, newTarget));
            }
        }

        return true;
    }

    /// <summary>Drops the pending target refresh of a server transaction that ended without a response (RFC 6141 section 4.6).</summary>
    internal void DropPendingRefresh(ISipServerTransaction transaction)
    {
        lock (gate)
        {
            pendingRefreshes.RemoveAll(entry => ReferenceEquals(entry.Transaction, transaction));
        }
    }

    /// <summary>
    /// Updates a user agent client's dialog from a 101-299 response to the dialog-creating request (RFC 3261 sections
    /// 12.1.2 and 13.2.2.4; <c>pj/sip_dialog.c:2229-2340, 2389-2475</c>): the route set is recomputed from the response's
    /// Record-Route until a 2xx freezes it, the remote target follows the response's Contact (a sip Contact never replaces
    /// the target of a secure dialog, <c>pj/sip_dialog.c:1851-1860</c>), and a 2xx confirms an early dialog. Runs on the
    /// executor.
    /// </summary>
    /// <returns>Whether a 2xx moved the dialog from early to confirmed.</returns>
    internal bool UpdateFromCreatingResponse(SipResponse response)
    {
        AssertOnExecutor();
        if (State == SipDialogState.Terminated)
        {
            return false;
        }

        if (!RouteSetFrozen)
        {
            if (SipRouteSet.TryFromResponse(response, out SipRouteSet? routes))
            {
                Volatile.Write(ref routeSet, routes);
            }
            else
            {
                Trace.TraceWarning($"SIP dialog {Id}: ignoring a malformed Record-Route in a {response.StatusCode} response.");
            }

            if (response.IsSuccess)
            {
                Volatile.Write(ref routeSetFrozen, true);
            }
        }

        if (ReadContact(response, out SipUri? target) == ContactRead.Valid)
        {
            UpdateRemoteTarget(target!);
        }

        return response.IsSuccess &&
               Interlocked.CompareExchange(ref state, (int)SipDialogState.Confirmed, (int)SipDialogState.Early) == (int)SipDialogState.Early;
    }

    /// <summary>Gets the first sip or sips Contact URI of a message (RFC 3261 section 12.1; pjsip skips other schemes, <c>pj/sip_dialog.c:515-538</c>).</summary>
    internal static ContactRead ReadContact(SipMessage message, out SipUri? uri)
    {
        uri = null;
        if (!message.Headers.Contains(SipHeaderNames.Contact))
        {
            return ContactRead.Absent;
        }

        if (!message.Headers.TryGet(SipHeaderFields.Contact, out IReadOnlyList<SipContact>? contacts))
        {
            return ContactRead.Invalid;
        }

        foreach (SipContact contact in contacts)
        {
            if (contact.Address is { } address && address.Uri.IsSip)
            {
                uri = address.Uri;
                return ContactRead.Valid;
            }
        }

        return ContactRead.Invalid;
    }

    /// <summary>
    /// Gets whether <paramref name="method"/> is a target refresh request in this dialog (RFC 3261 section 12.2): re-INVITE
    /// and UPDATE (RFC 3311 section 5.1) in dialogs created by INVITE; SUBSCRIBE and NOTIFY in dialogs created by a
    /// subscription (RFC 6665 sections 4.1.2.3 and 4.2.2.1). A NOTIFY of REFER's implicit subscription inside an INVITE
    /// dialog is not one.
    /// </summary>
    internal bool IsTargetRefresh(SipMethod method) =>
        CreatingMethod == SipMethod.Invite
            ? method == SipMethod.Invite || method == SipMethod.Update
            : method == SipMethod.Subscribe || method == SipMethod.Notify;

    /// <summary>Gets whether a response to a request in a dialog ends the dialog (RFC 5057 section 5.1).</summary>
    internal static bool EndsDialog(int statusCode) =>
        statusCode is 481 or 404 or 410 or 416 or 482 or 483 or 484 or 485 or 502 or 604;

    /// <summary>Gets whether a method creates dialogs (RFC 3261 section 12.1, RFC 6665, RFC 3515).</summary>
    internal static bool CreatesDialog(SipMethod method) =>
        method == SipMethod.Invite || method == SipMethod.Subscribe || method == SipMethod.Refer;

    private static bool IncludesContact(SipMethod method) =>
        method == SipMethod.Invite || method == SipMethod.Update || method == SipMethod.Subscribe ||
        method == SipMethod.Notify || method == SipMethod.Refer;

    private SipRequest Build(SipMethod method, SipCSeq cseq, bool contact)
    {
        SipUri target = RemoteTarget;
        SipRouteSet routes = Volatile.Read(ref routeSet);
        SipRequest request = SipRequest.Create(method, target, LocalParty, RemoteParty, Id.CallId, cseq);
        routes.Apply(request, target);
        if (contact)
        {
            request.Headers.Add(SipHeaderNames.Contact, LocalContact.ToString());
        }

        return request;
    }

    private uint NextLocalCSeq()
    {
        while (true)
        {
            long current = Interlocked.Read(ref localCSeq);
            long next = current < 0 ? SipDialogId.CreateInitialCSeq() : current + 1;
            if (next > uint.MaxValue)
            {
                throw new InvalidOperationException("The local CSeq space of the dialog is exhausted.");
            }

            if (Interlocked.CompareExchange(ref localCSeq, next, current) == current)
            {
                return (uint)next;
            }
        }
    }

    private SipRequest CreateRetry(SipRequest previous)
    {
        // Same Call-ID, tags, Request-URI, and Route; CSeq + 1 and a new branch (the transaction layer adds the Via) (RFC
        // 3261 section 22.2; sg/client.go:288-299).
        SipRequest retry = previous.Clone();
        retry.Headers.Remove(SipHeaderNames.Via);
        retry.Headers.Set(SipHeaderNames.CSeq, new SipCSeq(NextLocalCSeq(), previous.Method).ToString());
        return retry;
    }

    private SipDigestClient? GetDigestClient()
    {
        if (set.Options.Credentials is not { Count: > 0 } credentials)
        {
            return null;
        }

        lock (gate)
        {
            return digest ??= new SipDigestClient(credentials);
        }
    }

    private async ValueTask ApplyResponseAsync(SipRequest request, SipResponse response, SipClientTransactionFailure failure)
    {
        if (Executor.IsCurrent)
        {
            ApplyResponse(request, response, failure);
            return;
        }

        try
        {
            await Executor.InvokeAsync(
                static ((SipDialog Dialog, SipRequest Request, SipResponse Response, SipClientTransactionFailure Failure) s, CancellationToken _) =>
                    ValueTask.FromResult(s.Dialog.ApplyResponse(s.Request, s.Response, s.Failure)),
                (this, request, response, failure),
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // The dialog set is gone; nothing is left to update.
        }
    }

    private void ObserveLateResponse(ISipClientTransaction transaction, SipRequest request)
    {
        _ = Observe();

        async Task Observe()
        {
            try
            {
                SipResponse response = await transaction.FinalResponse.ConfigureAwait(false);
                await ApplyResponseAsync(request, response, transaction.Failure).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                Trace.TraceWarning($"SIP dialog {Id}: applying an abandoned request's response failed: {exception}");
            }
        }
    }

    private void PrepareResponse(ISipServerTransaction transaction, SipResponse response)
    {
        if (response.IsReceived)
        {
            throw new ArgumentException("A received response cannot be sent.", nameof(response));
        }

        int code = response.StatusCode;
        SipMethod method = transaction.Request.Method;
        if (code != 100)
        {
            string? tag = response.To.Tag;
            if (tag is null)
            {
                response.Headers.Set(SipHeaderNames.To, response.To.WithTag(Id.LocalTag).ToString());
            }
            else if (!string.Equals(tag, Id.LocalTag, StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException("The response's To tag is not the dialog's local tag.", nameof(response));
            }
        }

        if ((code is > 100 and < 400 || code == 485) && IncludesContact(method) &&
            !response.Headers.Contains(SipHeaderNames.Contact))
        {
            response.Headers.Add(SipHeaderNames.Contact, LocalContact.ToString());
        }

        if (ReferenceEquals(transaction, CreatingTransaction) && code is > 100 and < 300 &&
            !response.Headers.Contains(SipHeaderNames.RecordRoute))
        {
            foreach (string value in transaction.Request.Headers.GetAll(SipHeaderNames.RecordRoute))
            {
                response.Headers.Add(SipHeaderNames.RecordRoute, value);
            }
        }
    }

    private void ApplySentResponse(ISipServerTransaction transaction, SipResponse response)
    {
        int code = response.StatusCode;
        if (ReferenceEquals(transaction, CreatingTransaction))
        {
            if (response.IsSuccess)
            {
                Interlocked.CompareExchange(ref state, (int)SipDialogState.Confirmed, (int)SipDialogState.Early);
            }
            else if (code >= 300)
            {
                Terminate(SipDialogTerminationReason.Rejected);
                return;
            }
        }

        // RFC 6141 section 4.6: a 2xx or a reliable provisional accepts the target refresh; 300-699 drops it.
        bool reliableProvisional = response.IsProvisional && response.Headers.Contains(SipHeaderNames.RSeq);
        if (code < 200 && !reliableProvisional)
        {
            return;
        }

        PendingTargetRefresh? accepted = null;
        lock (gate)
        {
            int index = pendingRefreshes.FindIndex(entry => ReferenceEquals(entry.Transaction, transaction));
            if (index < 0)
            {
                return;
            }

            PendingTargetRefresh entry = pendingRefreshes[index];
            pendingRefreshes.RemoveAt(index);
            if (code < 300)
            {
                // This request supersedes older ones still pending, whatever order they are answered in
                // (pj/sip_dialog.c:1923-1934).
                pendingRefreshes.RemoveAll(old => old.CSeq < entry.CSeq);
                accepted = entry;
            }
        }

        if (accepted is { } refresh)
        {
            UpdateRemoteTarget(refresh.Target);
        }
    }

    private void RefreshTargetFromResponse(SipResponse response)
    {
        if (ReadContact(response, out SipUri? target) == ContactRead.Valid)
        {
            UpdateRemoteTarget(target!);
        }
    }

    private void UpdateRemoteTarget(SipUri target)
    {
        if (Secure && !target.IsSecure)
        {
            // A response cannot be rejected; the downgrade is ignored (pj/sip_dialog.c:1851-1860).
            Trace.TraceWarning($"SIP dialog {Id}: ignoring a non-SIPS Contact in a target refresh of a secure dialog.");
            return;
        }

        Volatile.Write(ref remoteTarget, target);
    }

    [Conditional("DEBUG")]
    private void AssertOnExecutor() =>
        Debug.Assert(Executor.IsCurrent || Executor.IsDisposed, "Dialog state changes only on its dialog set's executor.");

    private readonly record struct PendingTargetRefresh(ISipServerTransaction Transaction, uint CSeq, SipUri Target);
}

/// <summary>What reading the Contact of a message gave.</summary>
internal enum ContactRead
{
    /// <summary>No Contact header.</summary>
    Absent = 0,

    /// <summary>A sip or sips Contact URI.</summary>
    Valid = 1,

    /// <summary>A Contact header that is malformed, a wildcard, or holds no sip or sips URI.</summary>
    Invalid = 2
}

/// <summary>Why a dialog ended.</summary>
internal enum SipDialogTerminationReason
{
    /// <summary>The owner ended it: BYE sent or received, or the session ended.</summary>
    Ended = 0,

    /// <summary>The dialog-creating request got a 300-699 (sent or received; RFC 3261 section 12.3).</summary>
    Rejected = 1,

    /// <summary>A request sent in the dialog got a dialog-ending response (RFC 5057).</summary>
    ErrorResponse = 2,

    /// <summary>An early dialog that no 2xx confirmed: the INVITE ended on another fork or without success (RFC 3261 section 13.2.2.4).</summary>
    ForkAbandoned = 3,

    /// <summary>The last usage ended (RFC 5057).</summary>
    UsagesEnded = 4,

    /// <summary>The dialog set or the dialog layer was disposed.</summary>
    Disposed = 5
}

/// <summary>What the final response to a request sent in a dialog did to the dialog.</summary>
internal enum SipDialogResponseEffect
{
    /// <summary>Nothing beyond a possible target refresh.</summary>
    None = 0,

    /// <summary>A 408 or transport failure: the usage of the request ended; the owner was told.</summary>
    EndedUsage = 1,

    /// <summary>A dialog-ending response: the dialog terminated.</summary>
    EndedDialog = 2
}

/// <summary>How the requests of a dialog set are sent and authenticated.</summary>
internal sealed record SipDialogOptions
{
    /// <summary>Gets the default options: no credentials, no pinned connection or transport.</summary>
    public static SipDialogOptions Default { get; } = new();

    /// <summary>Gets the credentials that answer 401 and 407 challenges to requests in the dialog, or null.</summary>
    public IReadOnlyList<SipCredentials>? Credentials { get; init; }

    /// <summary>
    /// Gets whether answered challenges are sent pre-emptively, with the next nonce count, on later requests of the dialog
    /// (<c>PreemptiveInDialog</c>, default false like pjsip, <c>pjinc/sip_config.h:1315</c>).
    /// </summary>
    public bool PreemptiveCredentials { get; init; }

    /// <summary>Gets the connection requests in the dialog use (an RFC 5626 flow), or null to let the transport layer choose.</summary>
    public string? ConnectionId { get; init; }

    /// <summary>Gets the transport requests in the dialog use, or null for RFC 3263 selection.</summary>
    public SipTransportProtocol? Transport { get; init; }
}

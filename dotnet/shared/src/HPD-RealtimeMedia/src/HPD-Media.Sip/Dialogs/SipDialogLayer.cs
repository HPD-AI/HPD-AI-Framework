#nullable enable

using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HPD.Media.Sip;

/// <summary>
/// The dialog layer (RFC 3261 section 12): the table of dialog sets, the matching of incoming
/// in-dialog requests, ACKs, and stray responses to dialogs, the 481 for unknown dialogs, the dialog-side checks of
/// incoming requests, and the creation of dialogs on both sides, including early dialogs and forking.
/// </summary>
/// <remarks>
/// <para>
/// <b>Composition.</b> The user agent implements <see cref="ISipTransactionUser"/> and hands the dialog parts to this layer:
/// <see cref="TryHandleRequest"/> for requests (in-dialog ones are taken, the rest are left to the
/// user agent's out-of-dialog path), <see cref="OnAck"/>, <see cref="OnUnmatchedResponse"/>, and
/// <see cref="TryHandleServerTransactionFailed"/>. Every method runs on the receive path, never blocks, and posts the
/// work to the dialog set's <see cref="SipSerialExecutor"/>.
/// </para>
/// <para>
/// <b>Dialog sets.</b> All dialogs created by one dialog-creating request share a dialog set (the forks of one INVITE, RFC
/// 3261 section 12.2.1.2), keyed by Call-ID and local tag, with one executor and one handler (the INVITE session). Forks
/// share the executor so that resolving them (the first 2xx wins, later ones are acknowledged and ended) is
/// serialized. A set lives until its owner closes it, then lingers (64·T1 by default) so late retransmissions, forked
/// 2xx responses, and BYE races are still answered, and is then removed.
/// </para>
/// <para>
/// <b>Back-pressure.</b> An in-dialog request that finds its set's queue full is answered 500 with <c>Retry-After: 1</c>;
/// ACKs, responses, and transaction failures are never refused for queue pressure.
/// </para>
/// </remarks>
internal sealed class SipDialogLayer : IAsyncDisposable
{
    private readonly Dictionary<SetKey, SipDialogSet> sets = [];
    private readonly Lock gate = new();
    private int dialogCount;
    private int disposed;

    /// <summary>Creates the layer.</summary>
    /// <param name="transactions">The transaction layer requests in dialogs are sent through.</param>
    /// <param name="options">Limits and timing; null for the defaults.</param>
    /// <exception cref="ArgumentException">The options are invalid.</exception>
    public SipDialogLayer(ISipTransactionLayer transactions, SipDialogLayerOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(transactions);
        Options = options ?? SipDialogLayerOptions.Default;
        Options.Validate();
        Transactions = transactions;
        Logger = Options.LoggerFactory.CreateLogger(SipLogCategories.DialogLayer);
        DialogLogger = Options.LoggerFactory.CreateLogger(SipLogCategories.Dialog);
        ExecutorLogger = Options.LoggerFactory.CreateLogger(SipLogCategories.SerialExecutor);
    }

    /// <summary>Gets the transaction layer.</summary>
    public ISipTransactionLayer Transactions { get; }

    /// <summary>Gets the options.</summary>
    public SipDialogLayerOptions Options { get; }

    /// <summary>Gets the logger of the layer and its dialog sets.</summary>
    public ILogger Logger { get; }

    /// <summary>Gets the logger of the layer's dialogs.</summary>
    public ILogger DialogLogger { get; }

    /// <summary>Gets the logger of the dialog sets' executors.</summary>
    public ILogger ExecutorLogger { get; }

    /// <summary>Gets the number of dialogs in the table, lingering ones included.</summary>
    public int DialogCount => Volatile.Read(ref dialogCount);

    /// <summary>Gets the number of dialog sets in the table, lingering ones included.</summary>
    public int DialogSetCount
    {
        get
        {
            lock (gate)
            {
                return sets.Count;
            }
        }
    }

    /// <summary>
    /// Registers the dialog set of a dialog-creating request the local side sends (RFC 3261 section 12.1.2). Its dialogs are
    /// created from the responses passed to <see cref="SipDialogSet.ProcessResponse"/> (or arriving after the transaction
    /// ended, through <see cref="OnUnmatchedResponse"/>).
    /// </summary>
    /// <param name="request">The INVITE (or SUBSCRIBE, REFER) as sent: From with a tag, Call-ID, CSeq, and a sip/sips Contact.</param>
    /// <param name="handler">Receives the dialog set's events, on its executor.</param>
    /// <param name="options">How requests in its dialogs are sent and authenticated; null for the defaults.</param>
    /// <exception cref="ArgumentException">The request is not dialog-creating, has no From tag, or has no sip/sips Contact.</exception>
    /// <exception cref="InvalidOperationException">A dialog set with the same Call-ID and local tag exists, or the dialog limit is reached.</exception>
    /// <exception cref="ObjectDisposedException">The layer is disposed.</exception>
    public SipDialogSet CreateUacDialogSet(SipRequest request, ISipDialogHandler handler, SipDialogOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(handler);
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        if (!SipDialog.CreatesDialog(request.Method))
        {
            throw new ArgumentException($"{request.Method} does not create dialogs.", nameof(request));
        }

        if (request.From.Tag is not { Length: > 0 } localTag)
        {
            throw new ArgumentException("The request's From has no tag.", nameof(request));
        }

        if (SipDialog.ReadContact(request, out _) != ContactRead.Valid)
        {
            throw new ArgumentException("A dialog-creating request carries a sip or sips Contact (RFC 3261 section 12.1.2).", nameof(request));
        }

        var key = new SetKey(request.CallId, localTag);
        var set = new SipDialogSet(this, SipRole.Uac, request.CallId, localTag, handler, options ?? SipDialogOptions.Default, request);
        lock (gate)
        {
            if (Volatile.Read(ref dialogCount) >= Options.MaxDialogs)
            {
                set.DisposeExecutorDetached();
                throw new InvalidOperationException("The dialog limit is reached.");
            }

            if (!sets.TryAdd(key, set))
            {
                set.DisposeExecutorDetached();
                throw new InvalidOperationException("A dialog set with this Call-ID and local tag exists.");
            }
        }

        return set;
    }

    /// <summary>
    /// Creates a user agent server's dialog (RFC 3261 section 12.1.1) when the local side is about to send a 101-299 with a
    /// To tag to a dialog-creating request. The route set is the request's Record-Route in order, the remote target its
    /// Contact, the remote CSeq its CSeq, the local CSeq empty, and the dialog is secure when the request came over TLS with
    /// a sips Request-URI (<c>pj/sip_dialog.c:515-599</c>). The response is not sent; send it with
    /// <see cref="SipDialog.SendResponseAsync"/>. Calling again for the same transaction returns the same dialog.
    /// </summary>
    /// <param name="transaction">The server transaction of the dialog-creating request.</param>
    /// <param name="response">The 101-299 response about to be sent, with the To tag (the local tag) and the local Contact.</param>
    /// <param name="handler">Receives the dialog's events, on its executor.</param>
    /// <param name="options">How requests in the dialog are sent and authenticated; null for the defaults.</param>
    /// <param name="dialog">The dialog.</param>
    /// <param name="rejectStatus">
    /// When creation fails, the status to answer the request with instead: 400 when its Contact is missing, malformed, or
    /// not sip/sips, or a Record-Route value is malformed or not sip/sips (<c>pj/sip_dialog.c:515-538, 575-581</c>;
    /// <c>sg/dialog_ua.go:24-95</c>); 503 when the dialog limit is reached.
    /// </param>
    /// <exception cref="ArgumentException">
    /// The request is not dialog-creating, the response is not 101-299, has no To tag, or has no sip/sips Contact.
    /// </exception>
    /// <exception cref="ObjectDisposedException">The layer is disposed.</exception>
    public bool TryCreateUasDialog(
        ISipServerTransaction transaction,
        SipResponse response,
        ISipDialogHandler handler,
        SipDialogOptions? options,
        [NotNullWhen(true)] out SipDialog? dialog,
        out int rejectStatus)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentNullException.ThrowIfNull(response);
        ArgumentNullException.ThrowIfNull(handler);
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        SipRequest request = transaction.Request;
        dialog = null;
        rejectStatus = 0;
        if (!SipDialog.CreatesDialog(request.Method))
        {
            throw new ArgumentException($"{request.Method} does not create dialogs.", nameof(transaction));
        }

        if (response.StatusCode is <= 100 or >= 300)
        {
            throw new ArgumentException("Only a 101-299 response creates a dialog (RFC 3261 section 12.1).", nameof(response));
        }

        if (response.To.Tag is not { Length: > 0 } localTag)
        {
            throw new ArgumentException("The response's To has no tag.", nameof(response));
        }

        if (SipDialog.ReadContact(response, out _) != ContactRead.Valid ||
            !response.Headers.TryGet(SipHeaderFields.Contact, out IReadOnlyList<SipContact>? localContacts))
        {
            throw new ArgumentException("The response carries the local sip or sips Contact (RFC 3261 section 12.1.1).", nameof(response));
        }

        var key = new SetKey(request.CallId, localTag);
        lock (gate)
        {
            if (sets.TryGetValue(key, out SipDialogSet? existing))
            {
                if (existing.Role == SipRole.Uas && existing.TryGetDialog(request.From.Tag, out SipDialog? found) &&
                    ReferenceEquals(found.CreatingTransaction, transaction))
                {
                    dialog = found;
                    return true;
                }

                throw new ArgumentException("Another dialog uses this Call-ID and local tag.", nameof(response));
            }
        }

        if (SipDialog.ReadContact(request, out SipUri? remoteTarget) != ContactRead.Valid)
        {
            rejectStatus = 400;
            return false;
        }

        if (!SipRouteSet.TryFromRequest(request, out SipRouteSet? routeSet))
        {
            rejectStatus = 400;
            return false;
        }

        string? remoteTag = string.IsNullOrEmpty(request.From.Tag) ? null : request.From.Tag;
        var id = new SipDialogId(request.CallId, localTag, remoteTag);
        bool secure = transaction.Source.IsSecure && request.RequestUri.IsSecure;
        SipNameAddress localContact = localContacts.First(contact => contact.Address is { } address && address.Uri.IsSip).Address!;
        var set = new SipDialogSet(this, SipRole.Uas, request.CallId, localTag, handler, options ?? SipDialogOptions.Default, request);
        var created = new SipDialog(
            set,
            id,
            request.Method,
            response.To,
            request.From,
            remoteTarget!,
            routeSet,
            secure,
            localCSeq: -1,
            remoteCSeq: request.CSeq.Number,
            localContact,
            response.IsSuccess ? SipDialogState.Confirmed : SipDialogState.Early,
            transaction);
        lock (gate)
        {
            if (IsDisposed)
            {
                set.DisposeExecutorDetached();
                throw new ObjectDisposedException(nameof(SipDialogLayer));
            }

            if (dialogCount >= Options.MaxDialogs)
            {
                set.DisposeExecutorDetached();
                rejectStatus = 503;
                return false;
            }

            if (!sets.TryAdd(key, set))
            {
                set.DisposeExecutorDetached();
                throw new ArgumentException("Another dialog uses this Call-ID and local tag.", nameof(response));
            }

            set.AddDialog(created);
            dialogCount++;
        }

        dialog = created;
        return true;
    }

    /// <summary>Finds a dialog by its ID, lingering ones included.</summary>
    public SipDialog? FindDialog(SipDialogId id)
    {
        SipDialogSet? set = FindSet(id.CallId, id.LocalTag);
        return set is not null && set.TryGetDialog(id.RemoteTag, out SipDialog? dialog) ? dialog : null;
    }

    /// <summary>
    /// Finds the dialog a Replaces header names (RFC 3891 section 3) with pjsip's rules (<c>pjua/sip_replaces.c:249-318</c>):
    /// the dialog whose Call-ID is the header's, whose local tag is its <c>to-tag</c>, and whose remote tag is its
    /// <c>from-tag</c>. Checking for more than one Replaces header (400) is the caller's.
    /// </summary>
    /// <param name="replaces">The Replaces value.</param>
    /// <param name="dialog">The dialog to replace.</param>
    /// <param name="status">
    /// When no dialog may be replaced, the status to answer the INVITE with: 481 when none matches or it is an early
    /// dialog the local side did not originate, 603 when it has terminated, 486 when <c>early-only</c> names a confirmed
    /// dialog.
    /// </param>
    public bool TryFindForReplaces(SipReplaces replaces, [NotNullWhen(true)] out SipDialog? dialog, out int status)
    {
        ArgumentNullException.ThrowIfNull(replaces);
        dialog = FindDialog(new SipDialogId(replaces.CallId, replaces.ToTag, string.IsNullOrEmpty(replaces.FromTag) ? null : replaces.FromTag));
        status = 0;
        if (dialog is null)
        {
            status = 481;
            return false;
        }

        switch (dialog.State)
        {
            case SipDialogState.Terminated:
                status = 603;
                break;
            case SipDialogState.Confirmed when replaces.EarlyOnly:
                status = 486;
                break;
            case SipDialogState.Early when dialog.Role != SipRole.Uac:
                status = 481;
                break;
        }

        if (status != 0)
        {
            dialog = null;
            return false;
        }

        return true;
    }

    /// <summary>
    /// Takes an in-dialog request (one with a To tag) from the transaction layer (RFC 3261 section 12.2.2). A request that
    /// matches a dialog is checked and delivered to the dialog set's handler on its executor; one that matches none is
    /// answered 481 (<c>pj/sip_ua_layer.c:664-680, 714-719</c>; <c>lk/inbound.go:767</c>); one whose dialog set's queue is
    /// full is answered 500 with <c>Retry-After: 1</c>. Returns false for requests the layer leaves to the user agent:
    /// those without a To tag, ACK (see <see cref="OnAck"/>), CANCEL (the transaction layer's), and REGISTER (which may
    /// carry tags, <c>pj/sip_ua_layer.c:652-654</c>).
    /// </summary>
    public bool TryHandleRequest(ISipServerTransaction transaction)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        SipRequest request = transaction.Request;
        if (request.Method == SipMethod.Ack || request.Method == SipMethod.Cancel || request.Method == SipMethod.Register ||
            !SipDialogId.TryForUasMessage(request, out SipDialogId id))
        {
            return false;
        }

        SipDialogSet? set = FindSet(id.CallId, id.LocalTag);
        if (set is null || !set.TryGetDialog(id.RemoteTag, out SipDialog? dialog))
        {
            Respond(Logger, transaction, 481, null, null);
            return true;
        }

        if (!set.Executor.TryPost(new RequestItem(dialog, transaction)))
        {
            if (set.Executor.IsDisposed)
            {
                Respond(Logger, transaction, 481, null, null);
            }
            else
            {
                Respond(Logger, transaction, 500, null, static response => response.Headers.Set(SipHeaderNames.RetryAfter, "1"));
            }
        }

        return true;
    }

    /// <summary>
    /// Takes an ACK for a 2xx (RFC 6026 section 8.5) and delivers it to its dialog's handler. Returns false when no dialog
    /// matches; the transaction layer then drops and counts it.
    /// </summary>
    public bool OnAck(SipRequest ack, ISipServerTransaction? inviteTransaction)
    {
        ArgumentNullException.ThrowIfNull(ack);
        if (!SipDialogId.TryForUasMessage(ack, out SipDialogId id))
        {
            return false;
        }

        SipDialogSet? set = FindSet(id.CallId, id.LocalTag);
        return set is not null && set.TryGetDialog(id.RemoteTag, out SipDialog? dialog) &&
               set.Executor.PostRequired(new AckItem(dialog, ack, inviteTransaction));
    }

    /// <summary>
    /// Takes a response that matches no client transaction (a 2xx retransmitted or forked after Timer M; RFC 3261 section
    /// 13.2.2.4). When its Call-ID and From tag name a dialog set, it goes to the set on its executor: a response to the
    /// dialog-creating request is processed as by <see cref="SipDialogSet.ProcessResponse"/> (a new To tag creates the
    /// fork's dialog), and the result goes to the handler. Returns false when no dialog set matches.
    /// </summary>
    public bool OnUnmatchedResponse(SipResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);
        if (!SipDialogId.TryForUacMessage(response, out SipDialogId id))
        {
            return false;
        }

        SipDialogSet? set = FindSet(id.CallId, id.LocalTag);
        if (set is null)
        {
            return false;
        }

        if (!set.IsCreatingResponse(response) && !set.TryGetDialog(id.RemoteTag, out _))
        {
            return false;
        }

        return set.Executor.PostRequired(new ResponseItem(set, response));
    }

    /// <summary>
    /// Takes a failed server transaction (RFC 3261 sections 17.2.1 and 17.2.4) of a request in a dialog, or of a
    /// dialog-creating request whose response created one, and reports it to the dialog's handler. Returns false when it
    /// belongs to no dialog.
    /// </summary>
    public bool TryHandleServerTransactionFailed(ISipServerTransaction transaction, SipServerTransactionFailure failure)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        SipRequest request = transaction.Request;
        SipDialogId id;
        if (!SipDialogId.TryForUasMessage(request, out id))
        {
            // The dialog-creating request has no To tag; its responses carry the local tag.
            if (transaction.LastResponse is not { } last || !SipDialogId.TryForUasMessage(last, out id))
            {
                return false;
            }
        }

        SipDialogSet? set = FindSet(id.CallId, id.LocalTag);
        return set is not null && set.TryGetDialog(id.RemoteTag, out SipDialog? dialog) &&
               set.Executor.PostRequired(new FailureItem(dialog, transaction, failure));
    }

    /// <summary>Terminates every dialog, disposes every dialog set's executor, and empties the table.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        SipDialogSet[] snapshot;
        lock (gate)
        {
            snapshot = sets.Values.ToArray();
        }

        foreach (SipDialogSet set in snapshot)
        {
            await set.DisposeAsync().ConfigureAwait(false);
        }
    }

    internal bool IsDisposed => Volatile.Read(ref disposed) != 0;

    internal SipDialogSet? FindSet(string callId, string localTag)
    {
        lock (gate)
        {
            return sets.TryGetValue(new SetKey(callId, localTag), out SipDialogSet? set) ? set : null;
        }
    }

    /// <summary>Counts a dialog a dialog set created from a response; false when the limit is reached.</summary>
    internal bool TryReserveDialog(bool force)
    {
        lock (gate)
        {
            if (!force && dialogCount >= Options.MaxDialogs)
            {
                return false;
            }

            dialogCount++;
            return true;
        }
    }

    internal void Remove(SipDialogSet set)
    {
        lock (gate)
        {
            if (sets.TryGetValue(new SetKey(set.CallId, set.LocalTag), out SipDialogSet? current) && ReferenceEquals(current, set))
            {
                sets.Remove(new SetKey(set.CallId, set.LocalTag));
                dialogCount -= set.DialogCount;
            }
        }
    }

    internal static void Respond(ILogger logger, ISipServerTransaction transaction, int statusCode, string? reasonPhrase, Action<SipResponse>? decorate)
    {
        _ = SendAsync();

        async Task SendAsync()
        {
            try
            {
                SipResponse response = transaction.CreateResponse(statusCode, reasonPhrase);
                decorate?.Invoke(response);
                await transaction.SendResponseAsync(response, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                SipDialogLog.ResponseSendFailed(logger, exception, statusCode, transaction.Request.Method, transaction.Request.CallId);
            }
        }
    }

    internal static async ValueTask RespondAsync(ISipServerTransaction transaction, int statusCode, string? reasonPhrase, CancellationToken cancellationToken)
    {
        SipResponse response = transaction.CreateResponse(statusCode, reasonPhrase);
        await transaction.SendResponseAsync(response, cancellationToken).ConfigureAwait(false);
    }

    private readonly record struct SetKey(string CallId, string LocalTag)
    {
        public bool Equals(SetKey other) =>
            string.Equals(CallId, other.CallId, StringComparison.Ordinal) &&
            string.Equals(LocalTag, other.LocalTag, StringComparison.OrdinalIgnoreCase);

        public override int GetHashCode() =>
            HashCode.Combine(StringComparer.Ordinal.GetHashCode(CallId), StringComparer.OrdinalIgnoreCase.GetHashCode(LocalTag));
    }

    /// <summary>Checks and delivers an in-dialog request on the dialog set's executor.</summary>
    private sealed class RequestItem(SipDialog dialog, ISipServerTransaction transaction) : SipWorkItem
    {
        public override async ValueTask RunAsync(CancellationToken cancellationToken)
        {
            SipRequest request = transaction.Request;
            if (dialog.State == SipDialogState.Terminated)
            {
                // Late requests after the dialog ended: a crossing BYE gets 200, anything else 481 (design section 8.5;
                // pjua/sip_inv.c:6940-6980).
                await RespondAsync(transaction, request.Method == SipMethod.Bye ? 200 : 481, null, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (!dialog.TryAcceptRequest(transaction, out int status, out string? reason))
            {
                await RespondAsync(transaction, status, reason, cancellationToken).ConfigureAwait(false);
                return;
            }

            try
            {
                await dialog.Set.Handler.OnRequestAsync(dialog, transaction, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception) when (transaction.LastResponse is null or { IsProvisional: true })
            {
                // The handler failed before answering: answer for it so the peer is not left to Timer F, then report.
                Respond(dialog.Set.Layer.Logger, transaction, 500, null, null);
                throw;
            }
        }
    }

    private sealed class AckItem(SipDialog dialog, SipRequest ack, ISipServerTransaction? inviteTransaction) : SipWorkItem
    {
        public override ValueTask RunAsync(CancellationToken cancellationToken) =>
            dialog.Set.Handler.OnAckAsync(dialog, ack, inviteTransaction, cancellationToken);
    }

    private sealed class ResponseItem(SipDialogSet set, SipResponse response) : SipWorkItem
    {
        public override ValueTask RunAsync(CancellationToken cancellationToken)
        {
            SipDialogResponseResult result = set.IsCreatingResponse(response)
                ? set.ProcessResponse(response)
                : set.TryGetDialog(SipDialogId.ForUacMessage(response).RemoteTag, out SipDialog? dialog)
                    ? new SipDialogResponseResult(SipDialogResponseKind.InDialog, dialog)
                    : new SipDialogResponseResult(SipDialogResponseKind.Ignored, null);
            return result.Kind == SipDialogResponseKind.Ignored
                ? ValueTask.CompletedTask
                : set.Handler.OnUnmatchedResponseAsync(set, result, response, cancellationToken);
        }
    }

    private sealed class FailureItem(SipDialog dialog, ISipServerTransaction transaction, SipServerTransactionFailure failure) : SipWorkItem
    {
        public override ValueTask RunAsync(CancellationToken cancellationToken)
        {
            dialog.DropPendingRefresh(transaction);
            return dialog.Set.Handler.OnServerTransactionFailedAsync(dialog, transaction, failure, cancellationToken);
        }
    }
}

/// <summary>Limits and timing of the dialog layer.</summary>
internal sealed record SipDialogLayerOptions
{
    /// <summary>Gets the default options.</summary>
    public static SipDialogLayerOptions Default { get; } = new();

    /// <summary>Gets the most dialogs in the table, lingering ones included (<c>MaxDialogs</c>, 10,000).</summary>
    public int MaxDialogs { get; init; } = 10_000;

    /// <summary>Gets how many bounded items each dialog set's executor queues (<c>DialogQueueCapacity</c>, 256).</summary>
    public int QueueCapacity { get; init; } = 256;

    /// <summary>Gets how long a closed dialog set stays in the table to answer late messages: 64·T1 (32 s with the default T1).</summary>
    public TimeSpan Linger { get; init; } = TimeSpan.FromSeconds(32);

    /// <summary>Gets the clock for linger timers and the executors' timers.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>Gets the receiver of exceptions thrown by dialog handlers, or null to log them as errors.</summary>
    public Action<Exception>? UnhandledException { get; init; }

    /// <summary>
    /// Gets the factory of the loggers of the layer (<c>HPD.Media.Sip.SipDialogLayer</c>), its dialogs
    /// (<c>HPD.Media.Sip.SipDialog</c>), and its executors (<c>HPD.Media.Sip.SipSerialExecutor</c>).
    /// </summary>
    public ILoggerFactory LoggerFactory { get; init; } = NullLoggerFactory.Instance;

    /// <summary>Validates the options.</summary>
    /// <exception cref="ArgumentException">A value is out of range.</exception>
    public void Validate()
    {
        if (MaxDialogs < 1)
        {
            throw new ArgumentException("MaxDialogs must be at least 1.", nameof(MaxDialogs));
        }

        if (QueueCapacity < 1)
        {
            throw new ArgumentException("QueueCapacity must be at least 1.", nameof(QueueCapacity));
        }

        if (Linger < TimeSpan.Zero)
        {
            throw new ArgumentException("Linger must not be negative.", nameof(Linger));
        }

        if (TimeProvider is null)
        {
            throw new ArgumentException("TimeProvider is required.", nameof(TimeProvider));
        }

        if (LoggerFactory is null)
        {
            throw new ArgumentException("LoggerFactory is required.", nameof(LoggerFactory));
        }
    }
}

/// <summary>
/// What a dialog set's owner (the INVITE session) receives from the dialog layer. Every method runs on the set's
/// <see cref="SipSerialExecutor"/>, one at a time, in arrival order.
/// </summary>
internal interface ISipDialogHandler
{
    /// <summary>
    /// A request received in <paramref name="dialog"/>, after the dialog's checks (CSeq order, Contact of target
    /// refreshes) passed and the remote CSeq was updated. Answer it with <see cref="SipDialog.SendResponseAsync"/> so that a
    /// target refresh is applied (RFC 6141). A handler that throws before answering gets a 500 sent for it.
    /// </summary>
    ValueTask OnRequestAsync(SipDialog dialog, ISipServerTransaction transaction, CancellationToken cancellationToken);

    /// <summary>An ACK for a 2xx sent in <paramref name="dialog"/>; <paramref name="inviteTransaction"/> is the INVITE server transaction it matched, or null.</summary>
    ValueTask OnAckAsync(SipDialog dialog, SipRequest ack, ISipServerTransaction? inviteTransaction, CancellationToken cancellationToken);

    /// <summary>
    /// A response that matched no client transaction: a retransmitted 2xx (re-send the cached ACK), or a 2xx from a new
    /// fork after Timer M (<see cref="SipDialogResponseKind.ForkConfirmed"/>: acknowledge it, then BYE it).
    /// </summary>
    ValueTask OnUnmatchedResponseAsync(SipDialogSet dialogSet, SipDialogResponseResult result, SipResponse response, CancellationToken cancellationToken);

    /// <summary>A server transaction of the dialog failed (no ACK for a 300-699 before Timer H, or a response could not be sent).</summary>
    ValueTask OnServerTransactionFailedAsync(SipDialog dialog, ISipServerTransaction transaction, SipServerTransactionFailure failure, CancellationToken cancellationToken);

    /// <summary>
    /// A request sent in the dialog got a 408 or failed on the transport: the usage of the request
    /// ended. For the INVITE usage, the owner sends BYE once, best effort, and ends the session.
    /// </summary>
    ValueTask OnUsageFailedAsync(SipDialog dialog, SipRequest request, SipResponse response, CancellationToken cancellationToken);

    /// <summary>The dialog terminated, for any reason, including ones the owner caused. Runs after the work item that terminated it.</summary>
    ValueTask OnTerminatedAsync(SipDialog dialog, SipDialogTerminationReason reason, CancellationToken cancellationToken);
}

/// <summary>What a response to the dialog-creating request did to its dialog set.</summary>
internal enum SipDialogResponseKind
{
    /// <summary>Nothing: a 100, a provisional without a To tag, a response to an older attempt, or a fork over the dialog limit.</summary>
    Ignored = 0,

    /// <summary>A provisional with a new To tag created an early dialog.</summary>
    EarlyCreated = 1,

    /// <summary>A provisional updated an existing early dialog (route set, remote target).</summary>
    EarlyUpdated = 2,

    /// <summary>The first 2xx: its dialog is confirmed and wins.</summary>
    Confirmed = 3,

    /// <summary>A 2xx from another fork after one dialog was confirmed: acknowledge it, then BYE it (RFC 3261 section 13.2.2.4).</summary>
    ForkConfirmed = 4,

    /// <summary>A 2xx again for an already confirmed dialog: re-send the cached ACK.</summary>
    Retransmission = 5,

    /// <summary>A 300-699: every early dialog of the set terminated (RFC 3261 section 12.3).</summary>
    Failed = 6,

    /// <summary>A response to a request sent inside an existing dialog (a retransmitted 2xx to a re-INVITE).</summary>
    InDialog = 7
}

/// <summary>The outcome of processing a response for a dialog set.</summary>
/// <param name="Kind">What happened.</param>
/// <param name="Dialog">The dialog the response belongs to, or null.</param>
internal readonly record struct SipDialogResponseResult(SipDialogResponseKind Kind, SipDialog? Dialog);

/// <summary>
/// The dialogs created by one dialog-creating request (RFC 3261 section 12.2.1.2: each fork's To tag is its own dialog),
/// with the executor and handler they share. A user agent server's set holds one dialog.
/// </summary>
internal sealed class SipDialogSet : IAsyncDisposable
{
    private readonly Dictionary<string, SipDialog> dialogs = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<SipDialog> order = [];
    private readonly Lock gate = new();
    private SipRequest request;
    private SipDialog? confirmed;
    private ITimer? lingerTimer;
    private int closed;
    private int disposed;

    internal SipDialogSet(SipDialogLayer layer, SipRole role, string callId, string localTag, ISipDialogHandler handler, SipDialogOptions options, SipRequest request)
    {
        Layer = layer;
        Role = role;
        CallId = callId;
        LocalTag = localTag;
        Handler = handler;
        Options = options;
        this.request = request;
        SendOptions = new SipSendOptions { ConnectionId = options.ConnectionId, Transport = options.Transport };
        Executor = new SipSerialExecutor(layer.Options.QueueCapacity, layer.Options.TimeProvider, layer.Options.UnhandledException, layer.ExecutorLogger);
    }

    /// <summary>Gets the dialog layer.</summary>
    public SipDialogLayer Layer { get; }

    /// <summary>Gets whether the local side sent the dialog-creating request.</summary>
    public SipRole Role { get; }

    /// <summary>Gets the Call-ID.</summary>
    public string CallId { get; }

    /// <summary>Gets the local tag.</summary>
    public string LocalTag { get; }

    /// <summary>Gets the handler.</summary>
    public ISipDialogHandler Handler { get; }

    /// <summary>Gets how requests in the set's dialogs are sent and authenticated.</summary>
    public SipDialogOptions Options { get; }

    /// <summary>Gets the transaction-layer options derived from <see cref="Options"/>.</summary>
    public SipSendOptions SendOptions { get; }

    /// <summary>Gets the executor every dialog of the set changes state on.</summary>
    public SipSerialExecutor Executor { get; }

    /// <summary>Gets the dialog-creating request as last sent (user agent client) or received (user agent server).</summary>
    public SipRequest Request => Volatile.Read(ref request);

    /// <summary>Gets the dialog the first 2xx confirmed (the winning fork), or null.</summary>
    public SipDialog? ConfirmedDialog
    {
        get
        {
            lock (gate)
            {
                return confirmed;
            }
        }
    }

    /// <summary>Gets a snapshot of the set's dialogs, in creation order.</summary>
    public IReadOnlyList<SipDialog> Dialogs
    {
        get
        {
            lock (gate)
            {
                return order.ToArray();
            }
        }
    }

    /// <summary>Gets the set's early dialogs (forks without a 2xx).</summary>
    public IReadOnlyList<SipDialog> EarlyDialogs
    {
        get
        {
            lock (gate)
            {
                return order.Where(static dialog => dialog.State == SipDialogState.Early).ToArray();
            }
        }
    }

    /// <summary>Gets whether the owner closed the set (it lingers, then leaves the table).</summary>
    public bool IsClosed => Volatile.Read(ref closed) != 0;

    internal int DialogCount
    {
        get
        {
            lock (gate)
            {
                return dialogs.Count;
            }
        }
    }

    /// <summary>Finds the dialog with remote tag <paramref name="remoteTag"/> (null for a peer that sent none).</summary>
    public bool TryGetDialog(string? remoteTag, [NotNullWhen(true)] out SipDialog? dialog)
    {
        lock (gate)
        {
            return dialogs.TryGetValue(remoteTag ?? string.Empty, out dialog);
        }
    }

    /// <summary>
    /// Replaces the dialog-creating request after the user agent client sent it again in the same set (a digest retry, a
    /// 422 retry, or a session retry: same Call-ID and From tag, CSeq + 1; RFC 3261 section 22.2).
    /// Responses to the older attempt are ignored afterwards.
    /// </summary>
    /// <exception cref="ArgumentException">The request has another Call-ID, From tag, or method, or a lower CSeq.</exception>
    public void UpdateRequest(SipRequest retry)
    {
        ArgumentNullException.ThrowIfNull(retry);
        SipRequest current = Request;
        if (Role != SipRole.Uac ||
            retry.Method != current.Method ||
            !string.Equals(retry.CallId, CallId, StringComparison.Ordinal) ||
            !string.Equals(retry.From.Tag, LocalTag, StringComparison.OrdinalIgnoreCase) ||
            retry.CSeq.Number <= current.CSeq.Number)
        {
            throw new ArgumentException("A retry keeps the method, Call-ID, and From tag and raises the CSeq.", nameof(retry));
        }

        Volatile.Write(ref request, retry);
    }

    /// <summary>Gets whether a response answers the current dialog-creating request (CSeq method and number).</summary>
    public bool IsCreatingResponse(SipResponse response)
    {
        SipRequest current = Request;
        SipCSeq cseq = response.CSeq;
        return Role == SipRole.Uac && cseq.Method == current.Method && cseq.Number == current.CSeq.Number;
    }

    /// <summary>
    /// Processes a response to the dialog-creating request (user agent client; RFC 3261 sections 12.1.2, 12.3, and
    /// 13.2.2.4). Runs on the executor. A 101-199 with a To tag creates the fork's early dialog or updates it
    /// (route set recomputed, remote target from Contact); a 2xx confirms the fork's dialog (creating it when its tag is new)
    /// and freezes its route set: the first 2xx gives <see cref="SipDialogResponseKind.Confirmed"/>, a later one on another
    /// fork <see cref="SipDialogResponseKind.ForkConfirmed"/>, a repeat on a confirmed dialog
    /// <see cref="SipDialogResponseKind.Retransmission"/>; a 300-699 terminates every early dialog.
    /// </summary>
    public SipDialogResponseResult ProcessResponse(SipResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);
        Debug.Assert(Executor.IsCurrent || Executor.IsDisposed, "Dialog state changes only on its dialog set's executor.");
        if (!IsCreatingResponse(response) || response.StatusCode == 100)
        {
            return new SipDialogResponseResult(SipDialogResponseKind.Ignored, null);
        }

        if (response.StatusCode >= 300)
        {
            TerminateEarlyDialogs(SipDialogTerminationReason.Rejected);
            return new SipDialogResponseResult(SipDialogResponseKind.Failed, null);
        }

        string? remoteTag = string.IsNullOrEmpty(response.To.Tag) ? null : response.To.Tag;
        if (response.IsProvisional && remoteTag is null)
        {
            // A provisional without a To tag stops retransmissions only; it creates no dialog (RFC 3261 section 12.1).
            return new SipDialogResponseResult(SipDialogResponseKind.Ignored, null);
        }

        if (TryGetDialog(remoteTag, out SipDialog? dialog))
        {
            bool wasConfirmed = dialog.State == SipDialogState.Confirmed;
            if (dialog.State == SipDialogState.Terminated)
            {
                // A late 2xx on a fork already ended (or a retransmission after BYE): the owner still acknowledges it.
                return new SipDialogResponseResult(response.IsSuccess ? SipDialogResponseKind.Retransmission : SipDialogResponseKind.Ignored, dialog);
            }

            bool confirmedNow = dialog.UpdateFromCreatingResponse(response);
            if (response.IsProvisional)
            {
                return new SipDialogResponseResult(SipDialogResponseKind.EarlyUpdated, dialog);
            }

            if (wasConfirmed && !confirmedNow)
            {
                return new SipDialogResponseResult(SipDialogResponseKind.Retransmission, dialog);
            }

            return new SipDialogResponseResult(ClaimConfirmation(dialog), dialog);
        }

        if (!Layer.TryReserveDialog(force: response.IsSuccess))
        {
            // Over the limit, a provisional creates nothing; a 2xx still gets its dialog so it can be acknowledged and ended.
            SipDialogLog.ForkOverDialogLimit(Layer.Logger, CallId, response.StatusCode);
            return new SipDialogResponseResult(SipDialogResponseKind.Ignored, null);
        }

        dialog = CreateUacDialog(response, remoteTag);
        return response.IsSuccess
            ? new SipDialogResponseResult(ClaimConfirmation(dialog), dialog)
            : new SipDialogResponseResult(SipDialogResponseKind.EarlyCreated, dialog);
    }

    /// <summary>
    /// Terminates every early dialog of the set: the INVITE client transaction ended (a 300-699, or Timer M after a 2xx on
    /// another fork; RFC 3261 sections 12.3 and 13.2.2.4).
    /// </summary>
    public void TerminateEarlyDialogs(SipDialogTerminationReason reason)
    {
        foreach (SipDialog dialog in EarlyDialogs)
        {
            dialog.Terminate(reason);
        }
    }

    /// <summary>
    /// Closes the set: it stays in the table for <see cref="SipDialogLayerOptions.Linger"/> so late retransmissions, forked
    /// 2xx responses, and crossing requests are still answered, then leaves it and disposes its executor. Dialogs still
    /// alive are terminated when it leaves.
    /// </summary>
    public void Close()
    {
        if (Interlocked.Exchange(ref closed, 1) != 0 || Volatile.Read(ref disposed) != 0)
        {
            return;
        }

        try
        {
            ITimer timer = Executor.CreateTimer(_ => DisposeAsync());
            lock (gate)
            {
                lingerTimer = timer;
            }

            timer.Change(Layer.Options.Linger, Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException)
        {
            // Already disposed.
        }
    }

    /// <summary>Removes the set from the table at once, terminates its dialogs, and disposes its executor.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        Layer.Remove(this);
        foreach (SipDialog dialog in Dialogs)
        {
            dialog.Terminate(SipDialogTerminationReason.Disposed);
        }

        lock (gate)
        {
            lingerTimer?.Dispose();
            lingerTimer = null;
        }

        await Executor.DisposeAsync().ConfigureAwait(false);
    }

    internal void AddDialog(SipDialog dialog)
    {
        lock (gate)
        {
            dialogs.Add(dialog.Id.RemoteTag ?? string.Empty, dialog);
            order.Add(dialog);
            if (dialog.State == SipDialogState.Confirmed)
            {
                confirmed ??= dialog;
            }
        }
    }

    internal void OnDialogTerminated(SipDialog dialog, SipDialogTerminationReason reason)
    {
        if (Volatile.Read(ref disposed) != 0 && reason != SipDialogTerminationReason.Disposed)
        {
            return;
        }

        Executor.PostRequired(
            static (state, token) => state.Set.Handler.OnTerminatedAsync(state.Dialog, state.Reason, token),
            (Set: this, Dialog: dialog, Reason: reason));
    }

    internal void NotifyUsageFailed(SipDialog dialog, SipRequest failedRequest, SipResponse response) =>
        Executor.PostRequired(
            static (state, token) => state.Set.Handler.OnUsageFailedAsync(state.Dialog, state.Request, state.Response, token),
            (Set: this, Dialog: dialog, Request: failedRequest, Response: response));

    /// <summary>Disposes the executor of a set that never entered the table.</summary>
    internal void DisposeExecutorDetached()
    {
        Interlocked.Exchange(ref disposed, 1);
        _ = Executor.DisposeAsync().AsTask();
    }

    private SipDialogResponseKind ClaimConfirmation(SipDialog dialog)
    {
        lock (gate)
        {
            if (confirmed is null)
            {
                confirmed = dialog;
                return SipDialogResponseKind.Confirmed;
            }

            return ReferenceEquals(confirmed, dialog) ? SipDialogResponseKind.Retransmission : SipDialogResponseKind.ForkConfirmed;
        }
    }

    private SipDialog CreateUacDialog(SipResponse response, string? remoteTag)
    {
        SipRequest current = Request;
        if (!SipRouteSet.TryFromResponse(response, out SipRouteSet? routeSet))
        {
            SipDialogLog.DialogSetMalformedRecordRoute(Layer.Logger, CallId, response.StatusCode);
            routeSet = SipRouteSet.Empty;
        }

        // The remote target is the response's Contact; a response without one (tolerated) leaves the Request-URI.
        SipUri remoteTarget = SipDialog.ReadContact(response, out SipUri? contact) == ContactRead.Valid ? contact! : current.RequestUri;
        bool secure = current.RequestUri.IsSecure && response.Transport is { IsSecure: true };
        current.Headers.TryGet(SipHeaderFields.Contact, out IReadOnlyList<SipContact>? localContacts);
        SipNameAddress localContact = localContacts!.First(entry => entry.Address is { } address && address.Uri.IsSip).Address!;
        var dialog = new SipDialog(
            this,
            new SipDialogId(CallId, LocalTag, remoteTag),
            current.Method,
            current.From,
            response.To,
            remoteTarget,
            routeSet,
            secure,
            localCSeq: response.CSeq.Number,
            remoteCSeq: -1,
            localContact,
            response.IsSuccess ? SipDialogState.Confirmed : SipDialogState.Early,
            creatingTransaction: null);
        lock (gate)
        {
            dialogs.Add(remoteTag ?? string.Empty, dialog);
            order.Add(dialog);
        }

        // A dialog born after the owner closed the set (a late fork) keeps the set alive: the linger restarts.
        if (IsClosed)
        {
            lock (gate)
            {
                lingerTimer?.Change(Layer.Options.Linger, Timeout.InfiniteTimeSpan);
            }
        }

        return dialog;
    }
}

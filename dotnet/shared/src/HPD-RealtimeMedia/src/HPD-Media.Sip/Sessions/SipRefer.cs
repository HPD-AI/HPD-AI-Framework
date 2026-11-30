#nullable enable

using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HPD.Media.Sip;

/// <summary>How a REFER is sent in a dialog (RFC 3515).</summary>
public sealed record SipReferOptions
{
    /// <summary>Gets the Referred-By value (RFC 3892), or null for none.</summary>
    public SipNameAddress? ReferredBy { get; init; }

    /// <summary>
    /// Gets whether to ask for no implicit subscription (RFC 4488): the REFER carries <c>Refer-Sub: false</c> and
    /// <c>Supported: norefersub</c>. The peer may still create one; its 2xx says which.
    /// </summary>
    public bool NoSubscription { get; init; }

    /// <summary>
    /// Gets the dialog the referred party is to replace (attended transfer, RFC 3891 section 6.2): embedded in the
    /// Refer-To URI as the <c>Replaces</c> URI header. Null for a blind transfer.
    /// </summary>
    public SipReplaces? Replaces { get; init; }

    /// <summary>
    /// Gets how long the subscription may go without a final NOTIFY before it ends with
    /// <see cref="SipReferOutcome.Unknown"/>: counted from the REFER's 2xx and moved by each NOTIFY's
    /// <c>expires</c> (RFC 6665 section 4.1.2.4 Timer N: 60 s).
    /// </summary>
    public TimeSpan NotifyTimeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>Gets a callback that adjusts the REFER before it is sent (extra headers), or null.</summary>
    public Action<SipRequest>? Decorate { get; init; }

    /// <summary>Validates the options.</summary>
    /// <exception cref="ArgumentException">The timeout is not positive.</exception>
    public void Validate()
    {
        if (NotifyTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentException("NotifyTimeout must be positive.", nameof(NotifyTimeout));
        }
    }
}

/// <summary>How a REFER the local side sent ended.</summary>
public enum SipReferOutcome
{
    /// <summary>The final NOTIFY reported a 2xx for the referred request.</summary>
    Succeeded = 0,

    /// <summary>The final NOTIFY reported a 300-699 for the referred request.</summary>
    Failed = 1,

    /// <summary>
    /// The subscription ended without a final status: terminated with only 1xx (or unparsable) reports, no final NOTIFY
    /// within <see cref="SipReferOptions.NotifyTimeout"/>, unsubscribed, or the dialog ended.
    /// </summary>
    Unknown = 2,

    /// <summary>The REFER got a 300-699 (or a synthesized 408/503): the peer did not accept it.</summary>
    Rejected = 3,

    /// <summary>The REFER was accepted without a subscription (<c>Refer-Sub: false</c> in its 2xx, RFC 4488): no progress follows.</summary>
    NoSubscription = 4
}

/// <summary>One progress report of a referred request: a NOTIFY of the <c>refer</c> event (RFC 3515 section 2.4.5).</summary>
/// <param name="StatusCode">The status code of the <c>message/sipfrag</c> status line, or 0 when the body has none.</param>
/// <param name="ReasonPhrase">Its reason phrase, or null.</param>
/// <param name="State">The Subscription-State.</param>
/// <param name="Request">The NOTIFY.</param>
public sealed record SipReferNotification(int StatusCode, string? ReasonPhrase, SipSubscriptionState State, SipRequest Request)
{
    /// <summary>Gets whether the status is final (200-699).</summary>
    public bool IsFinal => StatusCode >= 200;
}

/// <summary>The outcome of a REFER the local side sent.</summary>
/// <param name="Outcome">How it ended.</param>
/// <param name="FinalStatus">The final status the notifier reported, or the REFER's rejection status, or null.</param>
/// <param name="FinalReason">Its reason phrase, or null.</param>
/// <param name="ReferResponse">The final response to the REFER, or null when it never came.</param>
/// <param name="SubscriptionReason">The <c>reason</c> of the terminating Subscription-State, or a local cause (<c>timeout</c>, <c>unsubscribed</c>, <c>dialog-terminated</c>).</param>
public sealed record SipReferResult(SipReferOutcome Outcome, int? FinalStatus, string? FinalReason, SipResponse? ReferResponse, string? SubscriptionReason);

/// <summary>
/// The progress of a REFER the local side sent (RFC 3515 section 2.4.4): the NOTIFY reports of its implicit subscription
/// and its outcome. Obtained once the REFER has its final response.
/// </summary>
public sealed class SipReferProgress
{
    private readonly SipReferSubscriber subscriber;

    internal SipReferProgress(SipReferSubscriber subscriber, SipRequest request, SipResponse response)
    {
        this.subscriber = subscriber;
        Request = request;
        Response = response;
    }

    /// <summary>Gets the REFER as sent.</summary>
    public SipRequest Request { get; }

    /// <summary>Gets the REFER's final response.</summary>
    public SipResponse Response { get; }

    /// <summary>Gets whether an implicit subscription exists (the REFER got a 2xx without <c>Refer-Sub: false</c>).</summary>
    public bool HasSubscription => Response.IsSuccess && !subscriber.NoSubscriptionAccepted;

    /// <summary>Gets a task that completes with the outcome.</summary>
    public Task<SipReferResult> Completion => subscriber.Completion;

    /// <summary>Gets the last report received, or null.</summary>
    public SipReferNotification? LastNotification => subscriber.LastNotification;

    /// <summary>
    /// Reads the reports in arrival order (each NOTIFY once), ending when the subscription ends. Single reader; a NOTIFY
    /// that arrived before the REFER's 2xx is included (RFC 3515 section 2.4.4).
    /// </summary>
    public IAsyncEnumerable<SipReferNotification> ReadNotificationsAsync(CancellationToken cancellationToken = default) =>
        subscriber.ReadNotificationsAsync(cancellationToken);

    /// <summary>
    /// Ends the subscription early (RFC 6665 section 4.1.2.3): a SUBSCRIBE with <c>Event: refer;id=</c> and
    /// <c>Expires: 0</c>. The referred request is not withdrawn (RFC 3515 section 2.4.4). The outcome becomes final when the
    /// notifier's terminating NOTIFY arrives, or <see cref="SipReferOutcome.Unknown"/> if none arrives in 64·T1.
    /// </summary>
    /// <exception cref="InvalidOperationException">Called on the dialog's executor (it waits for the SUBSCRIBE's response).</exception>
    public ValueTask UnsubscribeAsync(CancellationToken cancellationToken = default) => subscriber.UnsubscribeAsync(cancellationToken);
}

/// <summary>
/// A REFER received in a dialog (RFC 3515 section 2.4.2), delivered to the session's REFER handler. The handler (or code
/// it hands this to) accepts or rejects it, then reports the referred request's progress with <see cref="NotifyAsync"/>;
/// what a transfer does is the application's.
/// </summary>
/// <remarks>
/// Methods can be called from any thread, inside or outside the handler. A request that is neither accepted nor rejected
/// gets the transaction layer's 500 when the non-INVITE handler deadline passes.
/// </remarks>
public sealed class SipReferRequest
{
    private readonly SipReferNotifier notifier;

    internal SipReferRequest(SipReferNotifier notifier, SipDialog dialog, SipRequest request, SipReferTo referTo, SipNameAddress? referredBy, bool noSubscription)
    {
        this.notifier = notifier;
        Dialog = dialog;
        Request = request;
        ReferTo = referTo;
        ReferredBy = referredBy;
        NoSubscription = noSubscription;
    }

    /// <summary>Gets the dialog the REFER arrived in.</summary>
    public SipDialog Dialog { get; }

    /// <summary>Gets the REFER.</summary>
    public SipRequest Request { get; }

    /// <summary>Gets the Refer-To value.</summary>
    public SipReferTo ReferTo { get; }

    /// <summary>Gets the URI to contact (the Refer-To address; its URI headers, such as Replaces, are part of it).</summary>
    public SipUri Target => ReferTo.Address.Uri;

    /// <summary>Gets the dialog to replace (attended transfer, RFC 3891 section 6.2), parsed from the Refer-To URI's Replaces header; null for a blind transfer.</summary>
    public SipReplaces? Replaces => ReferTo.Replaces;

    /// <summary>Gets the Referred-By value (RFC 3892), or null.</summary>
    public SipNameAddress? ReferredBy { get; }

    /// <summary>Gets whether the referrer asked for no subscription (<c>Refer-Sub: false</c>, RFC 4488).</summary>
    public bool NoSubscription { get; }

    /// <summary>Gets whether the REFER was accepted.</summary>
    public bool IsAccepted => notifier.IsAccepted;

    /// <summary>Gets whether the implicit subscription has ended (or never existed after acceptance without one).</summary>
    public bool IsSubscriptionTerminated => notifier.IsTerminated;

    /// <summary>
    /// Accepts the REFER with 202 (RFC 3515 section 2.4.2). With a subscription, the notifier sends the immediate
    /// NOTIFY (<c>SIP/2.0 100 Trying</c>, <c>Subscription-State: active;expires=</c>; RFC 3515 section 2.4.4, RFC 6665
    /// section 4.2.1.1); when the referrer sent <c>Refer-Sub: false</c>, the 202 carries <c>Refer-Sub: false</c> and no
    /// subscription is created (RFC 4488 section 4).
    /// </summary>
    /// <exception cref="InvalidOperationException">The REFER was already answered.</exception>
    public ValueTask AcceptAsync(CancellationToken cancellationToken = default) => notifier.AcceptAsync(cancellationToken);

    /// <summary>Rejects the REFER with a 300-699 (603 Decline by default).</summary>
    /// <exception cref="ArgumentOutOfRangeException">The status is not 300-699.</exception>
    /// <exception cref="InvalidOperationException">The REFER was already answered.</exception>
    public ValueTask RejectAsync(int statusCode = 603, string? reasonPhrase = null, CancellationToken cancellationToken = default) =>
        notifier.RejectAsync(statusCode, reasonPhrase, cancellationToken);

    /// <summary>
    /// Reports the referred request's progress with a NOTIFY carrying <c>message/sipfrag</c> <c>SIP/2.0 &lt;status&gt;
    /// &lt;reason&gt;</c> (RFC 3515 section 2.4.5): a 1xx keeps the subscription active (<c>active;expires=</c> the remaining
    /// time); a final status (200-699) terminates it (<c>terminated;reason=noresource</c>, RFC 3515 section 2.4.7).
    /// NOTIFYs go one at a time, in call order, each after the previous one's response. Completes when the NOTIFY is
    /// queued; does nothing when there is no subscription.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The status is not 100-699.</exception>
    /// <exception cref="InvalidOperationException">The REFER was not accepted, or the subscription already ended.</exception>
    public ValueTask NotifyAsync(int statusCode, string? reasonPhrase = null, CancellationToken cancellationToken = default) =>
        notifier.NotifyAsync(statusCode, reasonPhrase, cancellationToken);
}

/// <summary><c>message/sipfrag</c> bodies of the <c>refer</c> event (RFC 3420, RFC 3515 section 2.4.5).</summary>
internal static class SipSipfrag
{
    /// <summary>The content type of a sipfrag body as the local side sends it.</summary>
    public const string ContentType = "message/sipfrag;version=2.0";

    /// <summary>Creates a sipfrag body with a status line (<c>pjua/sip_xfer.c:404-425</c>).</summary>
    public static SipBody Create(int statusCode, string? reasonPhrase)
    {
        string reason = string.IsNullOrWhiteSpace(reasonPhrase) ? SipStatusCodes.GetReasonPhrase(statusCode) : reasonPhrase;
        foreach (char c in reason)
        {
            if (c is '\r' or '\n')
            {
                throw new ArgumentException("A reason phrase is one line.", nameof(reasonPhrase));
            }
        }

        string text = string.Create(CultureInfo.InvariantCulture, $"SIP/2.0 {statusCode} {reason}\r\n");
        return new SipBody(ContentType, Encoding.UTF8.GetBytes(text));
    }

    /// <summary>
    /// Reads the status line at the start of a sipfrag body: <c>SIP/2.0 SP 3DIGIT SP reason</c>. Tolerates a missing
    /// reason, surrounding whitespace, and either line end (livekit parses the same leniently, <c>lk/protocol.go:470-580</c>).
    /// </summary>
    public static bool TryParseStatusLine(ReadOnlySpan<byte> body, out int statusCode, out string? reasonPhrase)
    {
        statusCode = 0;
        reasonPhrase = null;
        int end = body.IndexOfAny((byte)'\r', (byte)'\n');
        ReadOnlySpan<byte> line = end < 0 ? body : body[..end];
        string text;
        try
        {
            text = Encoding.UTF8.GetString(line).Trim();
        }
        catch (ArgumentException)
        {
            return false;
        }

        if (!text.StartsWith("SIP/2.0", StringComparison.OrdinalIgnoreCase) || text.Length < 11 || text[7] is not (' ' or '\t'))
        {
            return false;
        }

        ReadOnlySpan<char> rest = text.AsSpan(8).TrimStart();
        if (rest.Length < 3 || !int.TryParse(rest[..3], NumberStyles.None, CultureInfo.InvariantCulture, out int code) ||
            code is < 100 or > 699 || (rest.Length > 3 && rest[3] is not (' ' or '\t')))
        {
            return false;
        }

        statusCode = code;
        string reason = rest[3..].Trim().ToString();
        reasonPhrase = reason.Length == 0 ? null : reason;
        return true;
    }

    /// <summary>Gets whether a body's Content-Type is <c>message/sipfrag</c>.</summary>
    public static bool IsSipfrag(SipMessage message) =>
        message.ContentType is { } type && type.Is("message", "sipfrag");
}

/// <summary>Names and helpers of the <c>refer</c> event package (RFC 3515 section 3).</summary>
internal static class SipReferEvent
{
    /// <summary>The event package name.</summary>
    public const string Package = "refer";

    /// <summary>The option tag of RFC 4488.</summary>
    public const string NoReferSubOptionTag = "norefersub";

    /// <summary>The termination reason of the final NOTIFY (RFC 3515 section 2.4.7).</summary>
    public const string NoResource = "noresource";

    /// <summary>NOTIFY or SUBSCRIBE error statuses that remove a subscription (RFC 6665 sections 4.1.2.2 and 4.2.2), plus timeouts.</summary>
    public static bool RemovesSubscription(int statusCode) =>
        statusCode is 404 or 405 or 408 or 410 or 416 or (>= 480 and <= 485) or 489 or 501 or 503 or 604;

    /// <summary>Gets the Event value of a message when its package is <c>refer</c>.</summary>
    public static bool TryGetReferEvent(SipMessage message, out SipEvent? value)
    {
        value = null;
        return message.Headers.TryGet(SipHeaderFields.Event, out value) &&
               string.Equals(value.Package, Package, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Formats an Event value: <c>refer</c>, with <c>;id=</c> when given.</summary>
    public static string Format(uint? id) =>
        id is { } value ? Package + ";id=" + value.ToString(CultureInfo.InvariantCulture) : Package;
}

/// <summary>
/// The REFER machinery of one INVITE session (all the dialogs of its dialog set): sending REFER with the subscriber side of
/// its implicit subscription, and receiving REFER with the notifier side (RFC 3515, RFC 6665, RFC 4488). Each subscription is a dialog usage (RFC 5057; <see cref="SipDialog.AddUsage"/>): the dialog outlives a BYE of
/// the INVITE usage until the last subscription ends.
/// </summary>
/// <remarks>
/// <para>
/// <b>Threading.</b> Request handling, timers, and subscription state run on the dialog set's executor. Waiting for
/// responses (REFER, NOTIFY, SUBSCRIBE) never happens inside a work item: the dialog applies each response on the executor,
/// so a work item that waited would wait for itself.
/// </para>
/// <para>
/// <b>Event ids.</b> NOTIFYs of the first REFER the local side accepts in a dialog carry <c>Event: refer</c>; those of later
/// ones carry <c>;id=&lt;REFER CSeq&gt;</c> (RFC 3515 section 2.4.6: MUST for the later ones, MAY for the first, so the
/// first stays compatible with older peers). As subscriber, a NOTIFY with an id matches the REFER with that CSeq, and one
/// without matches the earliest live subscription of the dialog.
/// </para>
/// </remarks>
internal sealed class SipReferAgent : IDisposable
{
    private readonly List<SipReferSubscriber> subscribers = [];
    private readonly List<SipReferNotifier> notifiers = [];
    private readonly HashSet<SipDialog> dialogsWithReceivedRefer = [];
    private readonly Lock gate = new();
    private readonly Func<SipDialog, ISipServerTransaction, SipResponse, CancellationToken, ValueTask>? responder;
    private bool disposed;

    /// <summary>Creates the machinery for one session.</summary>
    /// <param name="timers">T1 (for the unsubscribe wait).</param>
    /// <param name="time">The clock.</param>
    /// <param name="notifierExpires">The duration of an implicit subscription the local side accepts (60 s).</param>
    /// <param name="responder">Sends a response in a dialog (the session's, so it adds its capabilities), or null to send through the dialog directly.</param>
    public SipReferAgent(
        SipTimerOptions timers,
        TimeProvider time,
        TimeSpan? notifierExpires = null,
        Func<SipDialog, ISipServerTransaction, SipResponse, CancellationToken, ValueTask>? responder = null)
    {
        this.responder = responder;
        ArgumentNullException.ThrowIfNull(timers);
        ArgumentNullException.ThrowIfNull(time);
        TimeSpan expires = notifierExpires ?? TimeSpan.FromSeconds(60);
        if (expires < TimeSpan.FromSeconds(1) || expires.Ticks % TimeSpan.TicksPerSecond != 0)
        {
            throw new ArgumentException("The subscription duration is whole seconds, at least 1.", nameof(notifierExpires));
        }

        Timers = timers;
        Time = time;
        NotifierExpires = expires;
    }

    internal SipTimerOptions Timers { get; }

    internal TimeProvider Time { get; }

    /// <summary>Gets the logger of NOTIFY problems.</summary>
    internal ILogger Logger { get; init; } = NullLogger.Instance;

    internal TimeSpan NotifierExpires { get; }

    /// <summary>Gets the subscriptions in either direction that have not ended.</summary>
    public int ActiveSubscriptionCount
    {
        get
        {
            lock (gate)
            {
                return subscribers.Count(static s => !s.IsCompleted) + notifiers.Count(static n => n.HoldsUsage);
            }
        }
    }

    /// <summary>
    /// Sends a REFER in <paramref name="dialog"/> and waits for its final response (RFC 3515 section 2.4.1): Refer-To with
    /// the Replaces URI header for attended transfer, Referred-By, and <c>Refer-Sub: false</c> with <c>Supported:
    /// norefersub</c> when asked. The subscription usage is added before sending, since a NOTIFY may arrive before the 2xx
    /// (RFC 3515 section 2.4.4). A 300-699 completes the progress as <see cref="SipReferOutcome.Rejected"/> and removes the
    /// usage; a 401/407 is answered with the dialog's credentials.
    /// </summary>
    /// <exception cref="InvalidOperationException">Called on the dialog's executor, or the dialog has terminated.</exception>
    /// <exception cref="SipAuthenticationFailedException">The REFER's challenge could not be answered.</exception>
    public async ValueTask<SipReferProgress> SendAsync(SipDialog dialog, SipUri target, SipReferOptions? options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(dialog);
        ArgumentNullException.ThrowIfNull(target);
        options ??= new SipReferOptions();
        options.Validate();
        if (dialog.Executor.IsCurrent)
        {
            throw new InvalidOperationException("REFER waits for its response; it cannot be sent from inside the dialog's executor.");
        }

        ObjectDisposedException.ThrowIf(disposed, this);
        SipRequest refer = CreateRefer(dialog, target, options);
        var subscriber = new SipReferSubscriber(this, dialog, refer, options);
        await dialog.Executor.InvokeAsync(
            _ =>
            {
                if (dialog.State == SipDialogState.Terminated)
                {
                    throw new InvalidOperationException("The dialog has terminated.");
                }

                lock (gate)
                {
                    subscribers.Add(subscriber);
                }

                dialog.AddUsage(subscriber.Usage);
                return ValueTask.CompletedTask;
            },
            cancellationToken).ConfigureAwait(false);

        SipResponse response;
        try
        {
            response = await dialog.SendRequestAsync(refer, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            await RunOnExecutorAsync(dialog, () => subscriber.Abort(exception is OperationCanceledException ? "cancelled" : "failed")).ConfigureAwait(false);
            throw;
        }

        await RunOnExecutorAsync(dialog, () => subscriber.OnReferResponse(response)).ConfigureAwait(false);
        return new SipReferProgress(subscriber, refer, response);
    }

    /// <summary>
    /// Handles an in-dialog request of the <c>refer</c> machinery, on the executor: REFER (when a handler is installed),
    /// NOTIFY with <c>Event: refer</c>, and SUBSCRIBE with <c>Event: refer</c>. Returns false for requests it leaves to the
    /// session: REFER without a handler (405 with the session's Allow), NOTIFY or SUBSCRIBE of other packages
    /// (489, RFC 6665 section 8.3.2), and other methods.
    /// </summary>
    /// <param name="dialog">The dialog the request arrived in.</param>
    /// <param name="transaction">Its server transaction.</param>
    /// <param name="handler">The session's REFER handler, or null.</param>
    /// <param name="cancellationToken">The executor's token.</param>
    public async ValueTask<bool> TryHandleRequestAsync(
        SipDialog dialog,
        ISipServerTransaction transaction,
        Func<SipReferRequest, CancellationToken, ValueTask>? handler,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(dialog);
        ArgumentNullException.ThrowIfNull(transaction);
        SipRequest request = transaction.Request;
        if (request.Method == SipMethod.Refer)
        {
            if (handler is null)
            {
                return false;
            }

            await HandleReferAsync(dialog, transaction, handler, cancellationToken).ConfigureAwait(false);
            return true;
        }

        if (request.Method == SipMethod.Notify)
        {
            if (!request.Headers.Contains(SipHeaderNames.Event))
            {
                await RespondAsync(dialog, transaction, 400, "Missing Event", cancellationToken).ConfigureAwait(false);
                return true;
            }

            if (!SipReferEvent.TryGetReferEvent(request, out SipEvent? notifyEvent))
            {
                return false;
            }

            await HandleNotifyAsync(dialog, transaction, notifyEvent!, cancellationToken).ConfigureAwait(false);
            return true;
        }

        if (request.Method == SipMethod.Subscribe && SipReferEvent.TryGetReferEvent(request, out SipEvent? subscribeEvent))
        {
            await HandleSubscribeAsync(dialog, transaction, subscribeEvent!, cancellationToken).ConfigureAwait(false);
            return true;
        }

        return false;
    }

    /// <summary>
    /// Ends every subscription of a dialog that terminated (on the executor): subscribers complete (with the final status
    /// already reported, else <see cref="SipReferOutcome.Unknown"/>), notifiers stop.
    /// </summary>
    public void OnDialogTerminated(SipDialog dialog)
    {
        ArgumentNullException.ThrowIfNull(dialog);
        SipReferSubscriber[] ending;
        SipReferNotifier[] stopping;
        lock (gate)
        {
            ending = subscribers.Where(s => ReferenceEquals(s.Dialog, dialog)).ToArray();
            stopping = notifiers.Where(n => ReferenceEquals(n.Dialog, dialog)).ToArray();
        }

        foreach (SipReferSubscriber subscriber in ending)
        {
            subscriber.Finish("dialog-terminated", removeUsage: false);
        }

        foreach (SipReferNotifier notifier in stopping)
        {
            notifier.Stop();
        }
    }

    /// <summary>
    /// Ends every subscription (the session ended): subscribers complete with the final status already reported, else
    /// <see cref="SipReferOutcome.Unknown"/>, and release their usages; notifiers stop and release theirs.
    /// </summary>
    public void EndAll(string reason)
    {
        SipReferSubscriber[] ending;
        SipReferNotifier[] stopping;
        lock (gate)
        {
            ending = subscribers.ToArray();
            stopping = notifiers.ToArray();
        }

        foreach (SipReferSubscriber subscriber in ending)
        {
            subscriber.Finish(reason, removeUsage: true);
        }

        foreach (SipReferNotifier notifier in stopping)
        {
            notifier.Stop(removeUsage: true);
        }
    }

    /// <summary>Ends everything without sending (the session is disposed).</summary>
    public void Dispose()
    {
        SipReferSubscriber[] ending;
        SipReferNotifier[] stopping;
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            ending = subscribers.ToArray();
            stopping = notifiers.ToArray();
            subscribers.Clear();
            notifiers.Clear();
        }

        foreach (SipReferSubscriber subscriber in ending)
        {
            subscriber.Finish("disposed", removeUsage: false);
        }

        foreach (SipReferNotifier notifier in stopping)
        {
            notifier.Stop();
        }
    }

    internal void Forget(SipReferSubscriber subscriber)
    {
        lock (gate)
        {
            subscribers.Remove(subscriber);
        }
    }

    internal void Forget(SipReferNotifier notifier)
    {
        lock (gate)
        {
            notifiers.Remove(notifier);
        }
    }

    internal async ValueTask RespondAsync(SipDialog dialog, ISipServerTransaction transaction, int status, string? reason, CancellationToken cancellationToken, Action<SipResponse>? decorate = null)
    {
        SipResponse response = transaction.CreateResponse(status, reason);
        decorate?.Invoke(response);
        if (responder is not null)
        {
            await responder(dialog, transaction, response, cancellationToken).ConfigureAwait(false);
            return;
        }

        await dialog.SendResponseAsync(transaction, response, cancellationToken).ConfigureAwait(false);
    }

    internal static Task RunOnExecutorAsync(SipDialog dialog, Action action)
    {
        try
        {
            return dialog.Executor.InvokeAsync(_ =>
            {
                action();
                return ValueTask.CompletedTask;
            });
        }
        catch (ObjectDisposedException)
        {
            action();
            return Task.CompletedTask;
        }
    }

    private static SipRequest CreateRefer(SipDialog dialog, SipUri target, SipReferOptions options)
    {
        SipUri referTo = target;
        if (options.Replaces is { } replaces)
        {
            if (!target.IsSip)
            {
                throw new ArgumentException("Replaces can only be embedded in a sip or sips Refer-To URI.", nameof(target));
            }

            referTo = target.WithHeaders(target.Headers.With("Replaces", replaces.ToString()));
        }

        SipRequest refer = dialog.CreateRequest(SipMethod.Refer);
        refer.Headers.Set(SipHeaderFields.ReferTo, new SipReferTo(new SipNameAddress(referTo)));
        if (options.ReferredBy is { } referredBy)
        {
            refer.Headers.Set(SipHeaderFields.ReferredBy, referredBy);
        }

        if (options.NoSubscription)
        {
            refer.Headers.Set(SipHeaderFields.ReferSub, false);
            SipExtensionHeaders.AddOptionTag(refer.Headers, SipHeaderNames.Supported, SipReferEvent.NoReferSubOptionTag);
        }

        options.Decorate?.Invoke(refer);
        return refer;
    }

    private async ValueTask HandleReferAsync(SipDialog dialog, ISipServerTransaction transaction, Func<SipReferRequest, CancellationToken, ValueTask> handler, CancellationToken cancellationToken)
    {
        SipRequest request = transaction.Request;

        // Exactly one Refer-To (RFC 3515 section 2.4.2: zero or more than one is 400).
        if (request.Headers.CountOf(SipHeaderNames.ReferTo) != 1 || !request.Headers.TryGet(SipHeaderFields.ReferTo, out SipReferTo? referTo))
        {
            await RespondAsync(dialog, transaction, 400, "Exactly one Refer-To is required", cancellationToken).ConfigureAwait(false);
            return;
        }

        bool noSubscription = false;
        if (request.Headers.Contains(SipHeaderNames.ReferSub))
        {
            if (!request.Headers.TryGet(SipHeaderFields.ReferSub, out bool referSub))
            {
                await RespondAsync(dialog, transaction, 400, "Invalid Refer-Sub", cancellationToken).ConfigureAwait(false);
                return;
            }

            noSubscription = !referSub;
        }

        // Referred-By is informational; a malformed one is ignored (tolerant, decision 5).
        request.Headers.TryGet(SipHeaderFields.ReferredBy, out SipNameAddress? referredBy);
        bool first;
        lock (gate)
        {
            first = dialogsWithReceivedRefer.Add(dialog);
        }

        var notifier = new SipReferNotifier(this, dialog, transaction, eventId: first ? null : request.CSeq.Number);
        var refer = new SipReferRequest(notifier, dialog, request, referTo, referredBy, noSubscription);
        notifier.Attach(refer);
        lock (gate)
        {
            notifiers.Add(notifier);
        }

        await dialog.Executor.RunCallbackAsync(static (state, token) => state.handler(state.refer, token), (handler, refer), cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask HandleNotifyAsync(SipDialog dialog, ISipServerTransaction transaction, SipEvent notifyEvent, CancellationToken cancellationToken)
    {
        SipRequest notify = transaction.Request;
        if (!notify.Headers.TryGet(SipHeaderFields.SubscriptionState, out SipSubscriptionState? state))
        {
            await RespondAsync(dialog, transaction, 400, "Missing or invalid Subscription-State", cancellationToken).ConfigureAwait(false);
            return;
        }

        SipReferSubscriber? subscriber = FindSubscriber(dialog, notifyEvent.Id);
        if (subscriber is null)
        {
            // RFC 6665 section 4.1.3: a NOTIFY matching no subscription gets 481.
            await RespondAsync(dialog, transaction, 481, "Subscription does not exist", cancellationToken).ConfigureAwait(false);
            return;
        }

        await RespondAsync(dialog, transaction, 200, null, cancellationToken).ConfigureAwait(false);
        subscriber.OnNotify(notify, state);
    }

    private async ValueTask HandleSubscribeAsync(SipDialog dialog, ISipServerTransaction transaction, SipEvent subscribeEvent, CancellationToken cancellationToken)
    {
        SipReferNotifier? notifier = FindNotifier(dialog, subscribeEvent.Id);
        if (notifier is null || !notifier.HoldsUsage)
        {
            // RFC 3515 section 2.4.4: only REFER creates refer subscriptions; a SUBSCRIBE for one that does not exist gets 403.
            await RespondAsync(dialog, transaction, 403, "No such refer subscription", cancellationToken).ConfigureAwait(false);
            return;
        }

        uint? expires = transaction.Request.Headers.TryGet(SipHeaderFields.Expires, out uint value) ? value : null;
        await notifier.OnSubscribeAsync(transaction, expires, cancellationToken).ConfigureAwait(false);
    }

    private SipReferSubscriber? FindSubscriber(SipDialog dialog, string? id)
    {
        lock (gate)
        {
            if (id is not null)
            {
                if (!uint.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out uint cseq))
                {
                    return null;
                }

                return subscribers.Find(s => ReferenceEquals(s.Dialog, dialog) && s.Id == cseq && !s.IsCompleted);
            }

            return subscribers.Find(s => ReferenceEquals(s.Dialog, dialog) && !s.IsCompleted);
        }
    }

    private SipReferNotifier? FindNotifier(SipDialog dialog, string? id)
    {
        lock (gate)
        {
            if (id is null)
            {
                return notifiers.Find(n => ReferenceEquals(n.Dialog, dialog) && n.EventId is null) ??
                       notifiers.Find(n => ReferenceEquals(n.Dialog, dialog) && n.HoldsUsage);
            }

            return uint.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out uint cseq)
                ? notifiers.Find(n => ReferenceEquals(n.Dialog, dialog) && n.ReferCSeq == cseq)
                : null;
        }
    }
}

/// <summary>The subscriber side of the implicit subscription of one REFER the local side sent (RFC 3515 section 2.4.4, RFC 6665 section 4.1).</summary>
internal sealed class SipReferSubscriber
{
    private readonly SipReferAgent agent;
    private readonly SipReferOptions options;
    private readonly Channel<SipReferNotification> notifications = Channel.CreateUnbounded<SipReferNotification>(new UnboundedChannelOptions { SingleReader = true });
    private readonly TaskCompletionSource<SipReferResult> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private ITimer? timer;
    private SipResponse? referResponse;
    private SipReferNotification? last;
    private int? finalStatus;
    private string? finalReason;
    private uint lastNotifyCSeq;
    private bool usageHeld = true;

    internal SipReferSubscriber(SipReferAgent agent, SipDialog dialog, SipRequest refer, SipReferOptions options)
    {
        this.agent = agent;
        this.options = options;
        Dialog = dialog;
        Refer = refer;
        Id = refer.CSeq.Number;
        Usage = "refer-subscriber;id=" + Id.ToString(CultureInfo.InvariantCulture);
    }

    public SipDialog Dialog { get; }

    public SipRequest Refer { get; }

    /// <summary>Gets the event id of the subscription: the REFER's CSeq number (RFC 3515 section 2.4.6).</summary>
    public uint Id { get; }

    public string Usage { get; }

    public bool IsCompleted => completion.Task.IsCompleted;

    public bool NoSubscriptionAccepted { get; private set; }

    public Task<SipReferResult> Completion => completion.Task;

    public SipReferNotification? LastNotification => Volatile.Read(ref last);

    public async IAsyncEnumerable<SipReferNotification> ReadNotificationsAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        while (await notifications.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
        {
            while (notifications.Reader.TryRead(out SipReferNotification? item))
            {
                yield return item;
            }
        }
    }

    /// <summary>The REFER's final response arrived (on the executor).</summary>
    public void OnReferResponse(SipResponse response)
    {
        referResponse = response;
        if (IsCompleted)
        {
            return;
        }

        if (!response.IsSuccess)
        {
            Complete(new SipReferResult(SipReferOutcome.Rejected, response.StatusCode, response.ReasonPhrase, response, null), removeUsage: true);
            return;
        }

        // RFC 4488 section 4: a 2xx with Refer-Sub: false means no subscription was created.
        if (response.Headers.TryGet(SipHeaderFields.ReferSub, out bool referSub) && !referSub)
        {
            NoSubscriptionAccepted = true;
            Complete(new SipReferResult(SipReferOutcome.NoSubscription, null, null, response, null), removeUsage: true);
            return;
        }

        if (last is null)
        {
            ArmTimer(options.NotifyTimeout);
        }
    }

    /// <summary>A NOTIFY of this subscription arrived and was answered 200 (on the executor).</summary>
    public void OnNotify(SipRequest notify, SipSubscriptionState state)
    {
        uint cseq = notify.CSeq.Number;
        if (IsCompleted || (lastNotifyCSeq != 0 && cseq <= lastNotifyCSeq))
        {
            // Duplicate (SIPSorcery deduplicates the same way, ss/app/SIPUserAgents/SIPNotifierClient.cs:143-153).
            return;
        }

        lastNotifyCSeq = cseq;
        int status = 0;
        string? reason = null;
        if (!notify.Body.IsEmpty && !SipSipfrag.TryParseStatusLine(notify.Body.Span, out status, out reason))
        {
            SipReferLog.NotifyNotSipfrag(agent.Logger, Dialog.Id, Id);
        }

        var notification = new SipReferNotification(status, reason, state, notify);
        Volatile.Write(ref last, notification);
        notifications.Writer.TryWrite(notification);
        if (status >= 200)
        {
            finalStatus = status;
            finalReason = reason;
        }

        if (state.IsTerminated)
        {
            Finish(state.Reason ?? "terminated", removeUsage: true);
            return;
        }

        // The subscription lives until its expires (RFC 6665 section 4.1.2.1); without one the current deadline stands.
        if (state.Expires is > 0 and var seconds)
        {
            ArmTimer(TimeSpan.FromSeconds(seconds));
        }
        else if (timer is null)
        {
            ArmTimer(options.NotifyTimeout);
        }
    }

    /// <summary>Ends the subscription with the final status already reported, else <see cref="SipReferOutcome.Unknown"/>.</summary>
    public void Finish(string reason, bool removeUsage)
    {
        SipReferOutcome outcome = finalStatus switch
        {
            >= 200 and < 300 => SipReferOutcome.Succeeded,
            >= 300 => SipReferOutcome.Failed,
            _ => SipReferOutcome.Unknown
        };
        Complete(new SipReferResult(outcome, finalStatus, finalReason, referResponse, reason), removeUsage);
    }

    /// <summary>The REFER could not be sent or its wait was cancelled (on the executor).</summary>
    public void Abort(string reason)
    {
        Complete(new SipReferResult(SipReferOutcome.Unknown, null, null, referResponse, reason), removeUsage: true);
    }

    public async ValueTask UnsubscribeAsync(CancellationToken cancellationToken)
    {
        if (Dialog.Executor.IsCurrent)
        {
            throw new InvalidOperationException("Unsubscribing waits for the SUBSCRIBE's response; it cannot run inside the dialog's executor.");
        }

        if (IsCompleted || Dialog.State == SipDialogState.Terminated)
        {
            return;
        }

        SipRequest subscribe = Dialog.CreateRequest(SipMethod.Subscribe);
        subscribe.Headers.Set(SipHeaderNames.Event, SipReferEvent.Format(Id));
        subscribe.Headers.Set(SipHeaderFields.Expires, 0u);
        SipResponse response = await Dialog.SendRequestAsync(subscribe, cancellationToken).ConfigureAwait(false);
        await SipReferAgent.RunOnExecutorAsync(Dialog, () =>
        {
            if (IsCompleted)
            {
                return;
            }

            if (!response.IsSuccess)
            {
                // RFC 6665 section 4.1.2.2: these responses mean the subscription is gone.
                Finish("unsubscribed", removeUsage: true);
                return;
            }

            // The notifier's terminating NOTIFY completes it; wait for it no longer than 64·T1 (Timer N).
            ArmTimer(agent.Timers.T1 * 64, "unsubscribed");
        }).ConfigureAwait(false);
    }

    private void ArmTimer(TimeSpan due, string reason = "timeout")
    {
        if (IsCompleted)
        {
            return;
        }

        try
        {
            timer?.Dispose();
            timer = Dialog.Executor.CreateTimer(_ =>
            {
                Finish(reason, removeUsage: true);
                return ValueTask.CompletedTask;
            });
            timer.Change(due, Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException)
        {
            Finish("dialog-terminated", removeUsage: false);
        }
    }

    private void Complete(SipReferResult result, bool removeUsage)
    {
        if (!completion.TrySetResult(result))
        {
            return;
        }

        timer?.Dispose();
        timer = null;
        notifications.Writer.TryComplete();
        agent.Forget(this);
        if (usageHeld)
        {
            usageHeld = false;
            if (removeUsage)
            {
                Dialog.RemoveUsage(Usage);
            }
        }
    }
}

/// <summary>The notifier side of the implicit subscription of one REFER the local side received (RFC 3515 sections 2.4.2-2.4.7, RFC 6665 section 4.2).</summary>
internal sealed class SipReferNotifier
{
    private readonly SipReferAgent agent;
    private readonly ISipServerTransaction transaction;
    private readonly Channel<PendingNotify> outbox = Channel.CreateUnbounded<PendingNotify>(new UnboundedChannelOptions { SingleReader = true });
    private SipReferRequest? refer;
    private ITimer? expiryTimer;
    private long expiresAt;
    private int lastStatus = 100;
    private string? lastReason;
    private int answered;
    private bool accepted;
    private bool terminated;
    private bool usageHeld;
    private Task? pump;

    internal SipReferNotifier(SipReferAgent agent, SipDialog dialog, ISipServerTransaction transaction, uint? eventId)
    {
        this.agent = agent;
        this.transaction = transaction;
        Dialog = dialog;
        ReferCSeq = transaction.Request.CSeq.Number;
        EventId = eventId;
        Usage = "refer-notifier;id=" + ReferCSeq.ToString(CultureInfo.InvariantCulture);
    }

    public SipDialog Dialog { get; }

    public uint ReferCSeq { get; }

    /// <summary>Gets the id the NOTIFYs carry, or null for the first REFER of the dialog.</summary>
    public uint? EventId { get; }

    public string Usage { get; }

    public bool IsAccepted => Volatile.Read(ref accepted);

    public bool IsTerminated => Volatile.Read(ref terminated);

    public bool HoldsUsage => Volatile.Read(ref usageHeld);

    internal void Attach(SipReferRequest request) => refer = request;

    public ValueTask AcceptAsync(CancellationToken cancellationToken) =>
        new(Dialog.Executor.InvokeAsync(token => AcceptOnExecutorAsync(token), cancellationToken));

    public ValueTask RejectAsync(int statusCode, string? reasonPhrase, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(statusCode, 300);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(statusCode, 699);
        return new(Dialog.Executor.InvokeAsync(
            async token =>
            {
                ClaimAnswer();
                terminated = true;
                agent.Forget(this);
                await agent.RespondAsync(Dialog, transaction, statusCode, reasonPhrase, token).ConfigureAwait(false);
            },
            cancellationToken));
    }

    public ValueTask NotifyAsync(int statusCode, string? reasonPhrase, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(statusCode, 100);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(statusCode, 699);
        SipSipfrag.Create(statusCode, reasonPhrase);
        return new(Dialog.Executor.InvokeAsync(
            _ =>
            {
                if (!accepted)
                {
                    throw new InvalidOperationException("The REFER was not accepted.");
                }

                if (!usageHeld && !terminated && refer?.NoSubscription == true)
                {
                    // Accepted without a subscription (RFC 4488): there is nobody to notify.
                    return ValueTask.CompletedTask;
                }

                if (!usageHeld || terminated)
                {
                    throw new InvalidOperationException("The refer subscription has ended.");
                }

                lastStatus = statusCode;
                lastReason = reasonPhrase;
                Enqueue(statusCode, reasonPhrase, final: statusCode >= 200, terminationReason: SipReferEvent.NoResource);
                return ValueTask.CompletedTask;
            },
            cancellationToken));
    }

    /// <summary>A SUBSCRIBE refreshing or ending the subscription (RFC 3515 section 2.4.4; RFC 6665 section 4.2.1.2), on the executor.</summary>
    public async ValueTask OnSubscribeAsync(ISipServerTransaction subscribe, uint? expires, CancellationToken cancellationToken)
    {
        TimeSpan duration = expires is { } seconds ? TimeSpan.FromSeconds(Math.Min(seconds, agent.NotifierExpires.TotalSeconds)) : agent.NotifierExpires;
        await agent.RespondAsync(
            Dialog,
            subscribe,
            200,
            null,
            cancellationToken,
            response => response.Headers.Set(SipHeaderFields.Expires, (uint)duration.TotalSeconds)).ConfigureAwait(false);
        if (duration == TimeSpan.Zero)
        {
            // Unsubscribe: a final NOTIFY with the current state ends it (RFC 6665 section 4.2.1.4).
            Enqueue(lastStatus, lastReason, final: true, terminationReason: "timeout");
            return;
        }

        // A refresh: the current state at once (RFC 6665 section 4.2.1.2), and the new expiry.
        SetExpiry(duration);
        Enqueue(lastStatus, lastReason, final: false, terminationReason: null);
    }

    /// <summary>Stops without sending anything more (the dialog or session ended, or the session was disposed).</summary>
    public void Stop(bool removeUsage = false)
    {
        terminated = true;
        if (usageHeld && removeUsage)
        {
            Dialog.RemoveUsage(Usage);
        }

        usageHeld = false;
        expiryTimer?.Dispose();
        expiryTimer = null;
        outbox.Writer.TryComplete();
        agent.Forget(this);
    }

    private async ValueTask AcceptOnExecutorAsync(CancellationToken cancellationToken)
    {
        ClaimAnswer();
        accepted = true;
        if (refer!.NoSubscription)
        {
            // RFC 4488 section 4: accepting without a subscription says so with Refer-Sub: false in the 2xx.
            await agent.RespondAsync(
                Dialog,
                transaction,
                202,
                null,
                cancellationToken,
                static response => response.Headers.Set(SipHeaderFields.ReferSub, false)).ConfigureAwait(false);
            agent.Forget(this);
            return;
        }

        if (Dialog.State == SipDialogState.Terminated)
        {
            throw new InvalidOperationException("The dialog has terminated.");
        }

        Dialog.AddUsage(Usage);
        usageHeld = true;
        await agent.RespondAsync(Dialog, transaction, 202, null, cancellationToken).ConfigureAwait(false);
        SetExpiry(agent.NotifierExpires);
        Enqueue(100, null, final: false, terminationReason: null);
    }

    private void ClaimAnswer()
    {
        if (Interlocked.Exchange(ref answered, 1) != 0)
        {
            throw new InvalidOperationException("The REFER was already answered.");
        }
    }

    private void SetExpiry(TimeSpan duration)
    {
        expiresAt = agent.Time.GetTimestamp() + (long)(duration.TotalSeconds * agent.Time.TimestampFrequency);
        try
        {
            expiryTimer ??= Dialog.Executor.CreateTimer(_ =>
            {
                // No final report within the subscription's duration: end it with the last state (pjua/sip_xfer.c:606-627).
                if (usageHeld && !terminated)
                {
                    Enqueue(lastStatus, lastReason, final: true, terminationReason: "timeout");
                }

                return ValueTask.CompletedTask;
            });
            expiryTimer.Change(duration, Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException)
        {
            Stop();
        }
    }

    private uint RemainingSeconds()
    {
        double remaining = (expiresAt - agent.Time.GetTimestamp()) / (double)agent.Time.TimestampFrequency;
        return remaining <= 1 ? 1 : (uint)Math.Ceiling(remaining);
    }

    private void Enqueue(int status, string? reason, bool final, string? terminationReason)
    {
        if (terminated || Dialog.State == SipDialogState.Terminated)
        {
            return;
        }

        if (final)
        {
            terminated = true;
            expiryTimer?.Dispose();
            expiryTimer = null;
        }

        outbox.Writer.TryWrite(new PendingNotify(status, reason, final, terminationReason));
        if (final)
        {
            outbox.Writer.TryComplete();
        }

        pump ??= SipExtensionHeaders.RunDetached(PumpAsync);
    }

    private async Task PumpAsync()
    {
        // One NOTIFY at a time, each after the previous one's final response. Each takes its CSeq and starts its transaction
        // in one executor step, so it cannot be overtaken by, or overtake, another request of the dialog (a BYE) with a
        // different CSeq and get refused as out of order (RFC 3261 section 12.2.2).
        await foreach (PendingNotify pending in outbox.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            SipRequest notify;
            SipResponse response;
            try
            {
                (notify, Task<SipResponse> sending) = await Dialog.Executor.InvokeAsync(_ => ValueTask.FromResult(StartNotify(pending))).ConfigureAwait(false);
                response = await sending.ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException or SipAuthenticationFailedException)
            {
                SipReferLog.NotifyFailed(agent.Logger, exception, Dialog.Id, ReferCSeq);
                await EndAsync().ConfigureAwait(false);
                return;
            }

            bool isFinalNotify = notify.Headers.Get(SipHeaderNames.SubscriptionState)?.StartsWith("terminated", StringComparison.OrdinalIgnoreCase) == true;
            if (isFinalNotify || SipReferEvent.RemovesSubscription(response.StatusCode))
            {
                if (!isFinalNotify)
                {
                    SipReferLog.NotifyRejected(agent.Logger, Dialog.Id, ReferCSeq, response.StatusCode);
                }

                await EndAsync().ConfigureAwait(false);
                return;
            }
        }

        await EndAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Builds a queued NOTIFY with the dialog's next CSeq and starts its transaction, both on the executor, so requests of the
    /// dialog reach the transport in CSeq order; the response is awaited without the executor's context.
    /// </summary>
    private (SipRequest Notify, Task<SipResponse> Sending) StartNotify(PendingNotify pending)
    {
        SipRequest notify = BuildNotify(pending);
        using (ExecutionContext.SuppressFlow())
        {
            return (notify, Dialog.SendRequestAsync(notify).AsTask());
        }
    }

    /// <summary>Builds a queued NOTIFY with the dialog's next CSeq (on the executor).</summary>
    private SipRequest BuildNotify(PendingNotify pending)
    {
        SipRequest notify = Dialog.CreateRequest(SipMethod.Notify);
        notify.Headers.Set(SipHeaderNames.Event, SipReferEvent.Format(EventId));
        notify.Headers.Set(
            SipHeaderNames.SubscriptionState,
            pending.Final
                ? "terminated;reason=" + (pending.TerminationReason ?? SipReferEvent.NoResource)
                : "active;expires=" + RemainingSeconds().ToString(CultureInfo.InvariantCulture));
        notify.SetBody(SipSipfrag.Create(pending.Status, pending.Reason));
        return notify;
    }

    private Task EndAsync() =>
        SipReferAgent.RunOnExecutorAsync(Dialog, () =>
        {
            terminated = true;
            expiryTimer?.Dispose();
            expiryTimer = null;
            outbox.Writer.TryComplete();
            agent.Forget(this);
            if (usageHeld)
            {
                usageHeld = false;
                Dialog.RemoveUsage(Usage);
            }
        });
}

/// <summary>A NOTIFY waiting for its turn: what it reports, built into a request when it is sent.</summary>
internal readonly record struct PendingNotify(int Status, string? Reason, bool Final, string? TerminationReason);

/// <summary>The REFER session extension's factory (RFC 3515, RFC 4488).</summary>
internal sealed class SipReferExtensionFactory : ISipSessionExtensionFactory
{
    private static readonly IReadOnlyList<string> Tags = [SipReferEvent.NoReferSubOptionTag];
    private static readonly IReadOnlyList<SipMethod> ReferMethods = [SipMethod.Refer, SipMethod.Notify];

    /// <summary>Creates the factory.</summary>
    /// <param name="notifierExpires">The duration of implicit subscriptions the local side accepts, or null for 60 s.</param>
    public SipReferExtensionFactory(TimeSpan? notifierExpires = null)
    {
        if (notifierExpires is { } value && (value < TimeSpan.FromSeconds(1) || value.Ticks % TimeSpan.TicksPerSecond != 0))
        {
            throw new ArgumentException("The subscription duration is whole seconds, at least 1.", nameof(notifierExpires));
        }

        NotifierExpires = notifierExpires;
    }

    /// <summary>Gets the duration of accepted implicit subscriptions, or null for the default.</summary>
    public TimeSpan? NotifierExpires { get; }

    /// <inheritdoc />
    public IReadOnlyList<string> OptionTags => Tags;

    /// <inheritdoc />
    public IReadOnlyList<SipMethod> Methods => ReferMethods;

    /// <inheritdoc />
    public SipExtensionRejection? ValidateIncomingInvite(SipRequest invite) => null;

    /// <inheritdoc />
    public ISipSessionExtension? Create(ISipSessionExtensionContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return new SipReferExtension(context, NotifierExpires);
    }
}

/// <summary>
/// The per-session part of REFER: <see cref="SipInviteSession.ReferAsync"/> sends through it, and REFER, NOTIFY, and
/// SUBSCRIBE of the <c>refer</c> event received in the session's dialogs are handled by its <see cref="SipReferAgent"/>.
/// Subscriptions outlive a BYE of the INVITE usage (RFC 5057 section 5) and end with the dialog itself.
/// </summary>
internal sealed class SipReferExtension : ISipSessionExtension
{
    private readonly ISipSessionExtensionContext context;

    public SipReferExtension(ISipSessionExtensionContext context, TimeSpan? notifierExpires)
    {
        this.context = context;
        Agent = new SipReferAgent(
            context.Host.Timers(),
            context.Host.Time,
            notifierExpires,
            async (dialog, transaction, response, token) => await context.SendResponseAsync(dialog, transaction, response, token).ConfigureAwait(false))
        {
            Logger = context.Host.ReferLogger
        };
        context.Session.ReferExtension = this;
    }

    /// <summary>Gets the REFER machinery.</summary>
    internal SipReferAgent Agent { get; }

    /// <summary>Sends a REFER in the session's dialog (see <see cref="SipInviteSession.ReferAsync"/>).</summary>
    public ValueTask<SipReferProgress> ReferAsync(SipUri target, SipReferOptions? options, CancellationToken cancellationToken)
    {
        if (context.Session.Dialog is not { State: not SipDialogState.Terminated } dialog || context.State == SipInviteSessionState.Terminated)
        {
            throw new InvalidOperationException("REFER needs the session's dialog; the session has none or has ended.");
        }

        return Agent.SendAsync(dialog, target, options, cancellationToken);
    }

    /// <inheritdoc />
    public void OnSendingRequest(SipRequest request, SipSessionRequestKind kind, SipDialog? dialog)
    {
    }

    /// <inheritdoc />
    public ValueTask<SipResponseVerdict> OnResponseAsync(SipSessionResponse response, CancellationToken cancellationToken) =>
        ValueTask.FromResult(SipResponseVerdict.Continue);

    /// <inheritdoc />
    public ValueTask OnReliableProvisionalAsync(SipDialog dialog, SipResponse response, SipBody? answer, CancellationToken cancellationToken) =>
        ValueTask.CompletedTask;

    /// <inheritdoc />
    public ValueTask<bool> OnRequestAsync(SipDialog dialog, ISipServerTransaction transaction, CancellationToken cancellationToken) =>
        Agent.TryHandleRequestAsync(dialog, transaction, context.Session.ReferHandler, cancellationToken);

    /// <inheritdoc />
    public bool SendsReliably(int statusCode, bool requested) => false;

    /// <inheritdoc />
    public ValueTask<bool> OnSendingResponseAsync(SipSessionOutgoingResponse response, CancellationToken cancellationToken) =>
        ValueTask.FromResult(false);

    /// <inheritdoc />
    public ValueTask BeforeFinalResponseAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

    /// <inheritdoc />
    public void OnStateChanged(SipInviteSessionState state)
    {
    }

    /// <inheritdoc />
    /// <remarks>REFER is listed in Allow only while <see cref="SipInviteSession.ReferHandler"/> is set; NOTIFY always, for our own REFERs.</remarks>
    public bool HandlesMethod(SipMethod method) => method != SipMethod.Refer || context.Session.ReferHandler is not null;

    /// <inheritdoc />
    /// <remarks>
    /// After a BYE the dialog lives on for the subscriptions (RFC 5057 section 5), so transfer progress NOTIFYs still flow;
    /// they end on their own (final NOTIFY, expiry) or when the dialog itself ends.
    /// </remarks>
    public void OnTerminated(SipSessionTermination termination)
    {
        if (termination.Cause is SipSessionEndCause.DialogTerminated or SipSessionEndCause.Disposed)
        {
            Agent.EndAll("session-terminated");
        }
    }
}

/// <summary>REFER in an INVITE session (RFC 3515).</summary>
public sealed partial class SipInviteSession
{
    private Func<SipReferRequest, CancellationToken, ValueTask>? referHandler;
    private SipReferExtension? referExtension;

    /// <summary>
    /// Gets or sets the handler of REFER requests received in the session's dialog (RFC 3515 section 2.4.2). It runs on the
    /// session's executor; it, or code it hands the request to, calls <see cref="SipReferRequest.AcceptAsync"/> or
    /// <see cref="SipReferRequest.RejectAsync"/>, then reports progress with <see cref="SipReferRequest.NotifyAsync"/>.
    /// Without a handler, REFER is answered 405. A task the handler starts and leaves running, such as the transfer's new
    /// call, is ordinary application work once the handler returns: its session operations queue onto the executor and wait.
    /// </summary>
    public Func<SipReferRequest, CancellationToken, ValueTask>? ReferHandler
    {
        get => Volatile.Read(ref referHandler);
        set => Volatile.Write(ref referHandler, value);
    }

    internal SipReferExtension? ReferExtension
    {
        get => Volatile.Read(ref referExtension);
        set => Volatile.Write(ref referExtension, value);
    }

    /// <summary>
    /// Sends a REFER in the session's dialog (RFC 3515) and returns once it has a final response: a
    /// <see cref="SipReferProgress"/> that reports the NOTIFY progress of the referred request (blind transfer), with
    /// <see cref="SipReferOptions.Replaces"/> for attended transfer and <see cref="SipReferOptions.NoSubscription"/> for RFC
    /// 4488. A rejected REFER completes the progress with <see cref="SipReferOutcome.Rejected"/>.
    /// </summary>
    /// <param name="target">The Refer-To URI.</param>
    /// <param name="options">The options, or null for the defaults.</param>
    /// <param name="cancellationToken">Abandons the wait for the REFER's response.</param>
    /// <exception cref="InvalidOperationException">REFER is not enabled on the stack, the session has no dialog or has ended, or the call is made on the session's executor.</exception>
    /// <exception cref="SipAuthenticationFailedException">The REFER's challenge could not be answered.</exception>
    public ValueTask<SipReferProgress> ReferAsync(SipUri target, SipReferOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        SipReferExtension extension = ReferExtension ?? throw new InvalidOperationException("REFER is not enabled on this stack (no REFER session extension).");
        return extension.ReferAsync(target, options, cancellationToken);
    }
}

#nullable enable

using System.Diagnostics;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HPD.Media.Sip;

/// <summary>
/// When a user agent server sends its provisional responses (101-199) to an INVITE reliably (RFC 3262).
/// </summary>
public enum SipReliableProvisionals
{
    /// <summary>
    /// Never: provisional responses are sent unreliably, and an INVITE with <c>Require: 100rel</c> is rejected with 420
    /// and <c>Unsupported: 100rel</c> (<c>re/sipsess/reply.c:219-223</c>).
    /// </summary>
    Never = 0,

    /// <summary>
    /// The default: provisional responses are sent reliably only when the INVITE carries <c>Require: 100rel</c>. Carrier
    /// trunks that insist on PRACK say so with Require.
    /// </summary>
    WhenRequired = 1,

    /// <summary>Provisional responses are sent reliably whenever the INVITE carries <c>Supported: 100rel</c> or <c>Require: 100rel</c>.</summary>
    WhenSupported = 2
}

/// <summary>What a user agent server does with the provisional responses of an incoming INVITE (RFC 3262 section 3).</summary>
internal enum SipReliableProvisionalMode
{
    /// <summary>Provisional responses go unreliably (the peer does not support 100rel, or the policy does not use it).</summary>
    Unreliable = 0,

    /// <summary>Every 101-199 response goes reliably (the peer requires 100rel, or supports it under <see cref="SipReliableProvisionals.WhenSupported"/>).</summary>
    Reliable = 1,

    /// <summary>The peer requires 100rel and the policy is <see cref="SipReliableProvisionals.Never"/>: reject the INVITE with 420.</summary>
    Reject = 2
}

/// <summary>How a user agent client classifies a provisional response to its INVITE (RFC 3262 section 4).</summary>
internal enum SipReliableProvisionalCheck
{
    /// <summary>Not a reliable provisional response: a 100, a 2xx-6xx, or a 1xx without <c>Require: 100rel</c>. Processed normally.</summary>
    NotReliable = 0,

    /// <summary>A new in-order reliable provisional response: process it and acknowledge it with PRACK.</summary>
    Acknowledge = 1,

    /// <summary>A retransmission of a reliable provisional response already received (same dialog, CSeq, and RSeq): discard it, no PRACK.</summary>
    Retransmission = 2,

    /// <summary>A reliable provisional response whose RSeq is not exactly one more than the last: not acknowledged, not processed.</summary>
    OutOfOrder = 3,

    /// <summary>A reliable provisional response without a valid RSeq or without a To tag: ignored (<c>pjua/sip_100rel.c:267-280</c>).</summary>
    Invalid = 4
}

/// <summary>The result of a reliable provisional response a user agent server sent.</summary>
internal enum SipReliableProvisionalResult
{
    /// <summary>A matching PRACK arrived.</summary>
    Acknowledged = 0,

    /// <summary>No PRACK arrived within 64·T1 of the first transmission (RFC 3262 section 3).</summary>
    TimedOut = 1,

    /// <summary>
    /// The response was never sent or stopped retransmitting unacknowledged: the INVITE got its final response first, the
    /// send failed, or the sender was disposed.
    /// </summary>
    Abandoned = 2
}

/// <summary>
/// The rules of RFC 3262 that are pure message checks: option tags, which side sends reliably, RSeq and RAck headers.
/// </summary>
internal static class SipReliableProvisionalRules
{
    /// <summary>The option tag of the extension (RFC 3262 section 8).</summary>
    public const string OptionTag = "100rel";

    /// <summary>Gets whether a request names 100rel in Require.</summary>
    public static bool PeerRequires(SipRequest request) => SipExtensionHeaders.HasOptionTag(request, SipHeaderFields.Require, OptionTag);

    /// <summary>Gets whether a request names 100rel in Supported or Require (a peer that requires it supports it).</summary>
    public static bool PeerSupports(SipRequest request) =>
        SipExtensionHeaders.HasOptionTag(request, SipHeaderFields.Supported, OptionTag) || PeerRequires(request);

    /// <summary>
    /// Decides how a user agent server sends its provisional responses to <paramref name="invite"/> (RFC 3262 section 3): reliably when the INVITE requires 100rel, or supports it and the policy is
    /// <see cref="SipReliableProvisionals.WhenSupported"/>; rejected (420) when it requires 100rel and the policy is
    /// <see cref="SipReliableProvisionals.Never"/>; unreliably otherwise.
    /// </summary>
    public static SipReliableProvisionalMode DecideUas(SipRequest invite, SipReliableProvisionals policy)
    {
        ArgumentNullException.ThrowIfNull(invite);
        if (PeerRequires(invite))
        {
            return policy == SipReliableProvisionals.Never ? SipReliableProvisionalMode.Reject : SipReliableProvisionalMode.Reliable;
        }

        return policy == SipReliableProvisionals.WhenSupported && PeerSupports(invite)
            ? SipReliableProvisionalMode.Reliable
            : SipReliableProvisionalMode.Unreliable;
    }

    /// <summary>
    /// Adds <c>Supported: 100rel</c> to an INVITE a user agent client sends (RFC 3262 section 4: "The UAC SHOULD include
    /// this in all INVITE requests"). Does nothing when the tag is already listed.
    /// </summary>
    public static void Advertise(SipRequest invite)
    {
        ArgumentNullException.ThrowIfNull(invite);
        SipExtensionHeaders.AddOptionTag(invite.Headers, SipHeaderNames.Supported, OptionTag);
    }

    /// <summary>Gets whether a received response is a reliable provisional: 101-199 with <c>Require: 100rel</c> (RFC 3262 section 4; a 100 never is).</summary>
    public static bool IsReliable(SipResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);
        return response.StatusCode is > 100 and < 200 &&
               SipExtensionHeaders.HasOptionTag(response, SipHeaderFields.Require, OptionTag);
    }

    /// <summary>
    /// Marks a provisional response the local side sends reliably (RFC 3262 section 3): <c>Require: 100rel</c> and
    /// <c>RSeq</c>.
    /// </summary>
    public static void MarkReliable(SipResponse response, uint rseq)
    {
        ArgumentNullException.ThrowIfNull(response);
        if (response.StatusCode is <= 100 or >= 200)
        {
            throw new ArgumentException("Only 101-199 responses are sent reliably.", nameof(response));
        }

        SipExtensionHeaders.AddOptionTag(response.Headers, SipHeaderNames.Require, OptionTag);
        response.Headers.Set(SipHeaderFields.RSeq, new SipRSeq(rseq));
    }

    /// <summary>
    /// Creates the PRACK for a reliable provisional response (RFC 3262 section 7.2): a request in the response's dialog with
    /// <c>RAck: &lt;RSeq&gt; &lt;CSeq number&gt; &lt;CSeq method&gt;</c>. Each fork has its own dialog, so the Request-URI is
    /// that fork's Contact (the bug pjsip fixed in <c>pjua/sip_100rel.c:337-355</c>, pjproject issue 1364).
    /// </summary>
    /// <param name="dialog">The dialog the provisional response belongs to (created or updated by it).</param>
    /// <param name="response">The reliable provisional response.</param>
    /// <param name="rseq">Its RSeq.</param>
    public static SipRequest CreatePrack(SipDialog dialog, SipResponse response, uint rseq)
    {
        ArgumentNullException.ThrowIfNull(dialog);
        ArgumentNullException.ThrowIfNull(response);
        SipRequest prack = dialog.CreateRequest(SipMethod.Prack);
        SipCSeq cseq = response.CSeq;
        prack.Headers.Set(SipHeaderFields.RAck, new SipRAck(rseq, cseq.Number, cseq.Method));
        return prack;
    }

    /// <summary>Picks the first RSeq of a transaction: uniformly random in [1, 2^31 - 1] (RFC 3262 section 3; <c>pjua/sip_100rel.c:877-905</c>).</summary>
    public static uint CreateInitialRSeq() => (uint)RandomNumberGenerator.GetInt32(1, int.MaxValue);
}

/// <summary>
/// The user agent client half of RFC 3262 for one INVITE dialog set: classifies each provisional response so that every
/// new in-order reliable provisional response is acknowledged exactly once, per fork.
/// </summary>
/// <remarks>
/// <para>
/// State is kept per remote tag (each fork is its own dialog and has its own RSeq space, <c>pjua/sip_100rel.c:282-300</c>)
/// and per INVITE CSeq: a provisional response to a newer INVITE of the same dialog set (a digest or session retry, or a
/// re-INVITE) starts a new sequence (<c>pjua/sip_100rel.c:302-306</c>).
/// </para>
/// <para>
/// The first reliable provisional response sets the sequence number; each later one must carry exactly the next number.
/// A retransmission (RSeq at or below the last acknowledged) is discarded without a new PRACK: RFC 3262 section 4 says
/// "a UAC SHOULD NOT retransmit the PRACK request when it receives a retransmission of the provisional response", and the
/// PRACK's own non-INVITE transaction already retransmits over UDP. A gap is neither acknowledged nor processed (RFC 3262
/// section 4; <c>pjua/sip_100rel.c:308-321</c>; libre requires exactly + 1, <c>re/sipsess/connect.c:113-148</c>); the UAS
/// keeps retransmitting the missing one, which arrives and is acknowledged, after which the next is accepted on its own
/// retransmission. Not thread-safe: used on the dialog set's executor.
/// </para>
/// </remarks>
internal sealed class SipReliableProvisionalReceiver
{
    private readonly Dictionary<string, Leg> legs = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Gets the logger of ignored responses.</summary>
    public ILogger Logger { get; init; } = NullLogger.Instance;

    /// <summary>
    /// Classifies a received response to an INVITE and, for <see cref="SipReliableProvisionalCheck.Acknowledge"/>, records
    /// its RSeq as the last in-order one for its fork.
    /// </summary>
    /// <param name="response">The response.</param>
    /// <param name="rseq">The RSeq of a reliable provisional response, or 0.</param>
    public SipReliableProvisionalCheck Check(SipResponse response, out uint rseq)
    {
        ArgumentNullException.ThrowIfNull(response);
        rseq = 0;
        if (!SipReliableProvisionalRules.IsReliable(response))
        {
            return SipReliableProvisionalCheck.NotReliable;
        }

        if (!response.Headers.TryGet(SipHeaderFields.RSeq, out SipRSeq value) || value.Value == 0)
        {
            SipReliableProvisionalsLog.InvalidRSeq(Logger, response.CallId, response.StatusCode);
            return SipReliableProvisionalCheck.Invalid;
        }

        // A reliable provisional response must establish a dialog (RFC 3262 section 4), which needs a To tag.
        if (response.To.Tag is not { Length: > 0 } tag)
        {
            SipReliableProvisionalsLog.MissingToTag(Logger, response.CallId, response.StatusCode);
            return SipReliableProvisionalCheck.Invalid;
        }

        rseq = value.Value;
        uint cseq = response.CSeq.Number;
        if (!legs.TryGetValue(tag, out Leg leg) || leg.CSeq != cseq)
        {
            legs[tag] = new Leg(cseq, rseq);
            return SipReliableProvisionalCheck.Acknowledge;
        }

        if (rseq <= leg.RSeq)
        {
            return SipReliableProvisionalCheck.Retransmission;
        }

        if (rseq != leg.RSeq + 1)
        {
            SipReliableProvisionalsLog.OutOfOrder(Logger, response.CallId, response.StatusCode, leg.RSeq + 1, rseq);
            return SipReliableProvisionalCheck.OutOfOrder;
        }

        legs[tag] = leg with { RSeq = rseq };
        return SipReliableProvisionalCheck.Acknowledge;
    }

    /// <summary>Gets the last in-order RSeq received from the fork with <paramref name="remoteTag"/> for INVITE CSeq <paramref name="cseq"/>, or null.</summary>
    public uint? LastRSeq(string remoteTag, uint cseq) =>
        legs.TryGetValue(remoteTag, out Leg leg) && leg.CSeq == cseq ? leg.RSeq : null;

    /// <summary>Forgets every fork: the INVITE got its final response (RFC 3262 section 4: the number is kept until then).</summary>
    public void Reset() => legs.Clear();

    private readonly record struct Leg(uint CSeq, uint RSeq);
}

/// <summary>
/// A provisional response a user agent server sends reliably, with the tasks that report its fate.
/// </summary>
internal sealed class SipReliableProvisional
{
    private readonly TaskCompletionSource sent = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<SipReliableProvisionalResult> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal SipReliableProvisional(SipResponse response, uint rseq)
    {
        Response = response;
        RSeq = rseq;
        HasBody = !response.Body.IsEmpty;
    }

    /// <summary>Gets the response, with <c>Require: 100rel</c> and its RSeq.</summary>
    public SipResponse Response { get; }

    /// <summary>Gets its RSeq.</summary>
    public uint RSeq { get; }

    /// <summary>Gets whether it carries a body (an offer or an answer, RFC 3262 section 5): a 2xx waits for its PRACK.</summary>
    public bool HasBody { get; }

    /// <summary>Gets a task that completes when the response was first handed to the transaction (or faults when it could not be).</summary>
    public Task Sent => sent.Task;

    /// <summary>Gets a task that completes with the response's fate.</summary>
    public Task<SipReliableProvisionalResult> Completion => completion.Task;

    /// <summary>Gets whether its fate is decided.</summary>
    public bool IsCompleted => completion.Task.IsCompleted;

    internal bool IsSent => sent.Task.IsCompleted;

    internal long FirstSentTimestamp { get; set; }

    internal void MarkSent() => sent.TrySetResult();

    internal void FailSend(Exception exception)
    {
        sent.TrySetException(exception);
        completion.TrySetResult(SipReliableProvisionalResult.Abandoned);
    }

    internal bool Complete(SipReliableProvisionalResult result)
    {
        sent.TrySetResult();
        return completion.TrySetResult(result);
    }
}

/// <summary>
/// The user agent server half of RFC 3262 for one INVITE server transaction: numbering, the one-at-a-time rule,
/// retransmission at T1 doubling until the PRACK, the 64·T1 limit, PRACK matching, and holding a 2xx while a reliable
/// provisional response with a body is unacknowledged.
/// </summary>
/// <remarks>
/// <para>
/// <b>Ordering.</b> Only one reliable provisional response is unacknowledged at a time (RFC 3262 section 3: "MUST NOT send a
/// second reliable provisional response until the first is acknowledged" and RECOMMENDED for later ones); later ones queue
/// and go out, with RSeq + 1 each, when the previous is acknowledged. RSeq never wraps (the first is below 2^31).
/// </para>
/// <para>
/// <b>Retransmission.</b> Every <see cref="SipTimerOptions.T1"/>, doubling with no cap (RFC 3262 section 3 explains why it
/// differs from the 2xx cap at T2; libre is uncapped, <c>re/sipsess/reply.c:78-92</c>; pjsip caps at 1.5 s without RFC
/// basis, <c>pjua/sip_100rel.c:653-661</c>), over every transport like the 2xx. With no PRACK 64·T1 after the
/// first transmission, the response times out and the owner rejects the INVITE with a 5xx (504;
/// <c>re/sipsess/reply.c:49-75</c>).
/// </para>
/// <para>
/// <b>Final response.</b> A 2xx waits until every reliable provisional response with a body is acknowledged (RFC 3262
/// sections 3 and 5; <c>pjua/sip_100rel.c:787-802</c>); <see cref="WaitForBodyAcknowledgementsAsync"/> reports when.
/// Once a final response is sent (<see cref="OnFinalResponseSent"/>), retransmissions stop, queued responses are
/// abandoned (no new reliable provisional after a final), and PRACKs for the outstanding ones are still answered 200.
/// </para>
/// <para>
/// <b>Threading.</b> Every method runs on the dialog set's executor; the retransmission timer is an executor timer.
/// </para>
/// </remarks>
internal sealed class SipReliableProvisionalSender : IDisposable
{
    private readonly SipSerialExecutor executor;
    private readonly TimeProvider time;
    private readonly SipTimerOptions timers;
    private readonly uint inviteCSeq;
    private readonly string callId;
    private readonly SipMethod inviteMethod;
    private readonly Func<SipResponse, CancellationToken, ValueTask> send;
    private readonly Func<SipResponse, CancellationToken, ValueTask> resend;
    private readonly Func<SipReliableProvisional, CancellationToken, ValueTask> timedOut;
    private readonly Queue<SipReliableProvisional> queue = new();
    private readonly List<SipReliableProvisional> unacknowledged = [];
    private SipReliableProvisional? outstanding;
    private ITimer? timer;
    private TimeSpan interval;
    private uint nextRSeq;
    private bool finalSent;
    private bool disposed;

    /// <summary>Creates the sender for one INVITE server transaction.</summary>
    /// <param name="executor">The dialog set's executor; timers and state run on it.</param>
    /// <param name="time">The clock (the executor's).</param>
    /// <param name="timers">T1 for the retransmission interval and the 64·T1 limit.</param>
    /// <param name="invite">The INVITE the responses answer (its CSeq is what a PRACK's RAck names).</param>
    /// <param name="send">Sends a response the first time (through the dialog, so a reliable provisional applies a pending target refresh, RFC 6141).</param>
    /// <param name="resend">Sends a retransmission (straight to the server transaction).</param>
    /// <param name="timedOut">Called on the executor when a response gets no PRACK within 64·T1: the owner rejects the INVITE with a 5xx.</param>
    /// <param name="initialRSeq">The first RSeq, or null for a random one in [1, 2^31 - 1].</param>
    public SipReliableProvisionalSender(
        SipSerialExecutor executor,
        TimeProvider time,
        SipTimerOptions timers,
        SipRequest invite,
        Func<SipResponse, CancellationToken, ValueTask> send,
        Func<SipResponse, CancellationToken, ValueTask> resend,
        Func<SipReliableProvisional, CancellationToken, ValueTask> timedOut,
        uint? initialRSeq = null)
    {
        ArgumentNullException.ThrowIfNull(executor);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(timers);
        ArgumentNullException.ThrowIfNull(invite);
        ArgumentNullException.ThrowIfNull(send);
        ArgumentNullException.ThrowIfNull(resend);
        ArgumentNullException.ThrowIfNull(timedOut);
        if (initialRSeq is 0 or > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(initialRSeq), "The first RSeq is in [1, 2^31 - 1].");
        }

        this.executor = executor;
        this.time = time;
        this.timers = timers;
        inviteCSeq = invite.CSeq.Number;
        callId = invite.CallId;
        inviteMethod = invite.CSeq.Method;
        this.send = send;
        this.resend = resend;
        this.timedOut = timedOut;
        nextRSeq = initialRSeq ?? SipReliableProvisionalRules.CreateInitialRSeq();
    }

    /// <summary>Gets the logger of send and retransmission failures.</summary>
    public ILogger Logger { get; init; } = NullLogger.Instance;

    /// <summary>Gets whether a sent reliable provisional response is waiting for its PRACK, or one is queued behind it.</summary>
    public bool HasPending => outstanding is not null || queue.Count > 0;

    /// <summary>Gets whether a reliable provisional response with a body is sent and unacknowledged, or queued.</summary>
    public bool HasPendingBody => PendingWithBody().Any();

    /// <summary>Gets whether a final response was sent (no new reliable provisional responses may follow).</summary>
    public bool FinalSent => finalSent;

    /// <summary>Gets the RSeq the next queued response gets.</summary>
    public uint NextRSeq => nextRSeq;

    /// <summary>
    /// Queues a provisional response to go out reliably: it gets <c>Require: 100rel</c> and the next RSeq, and is sent now
    /// when nothing is unacknowledged, else when the previous one is acknowledged.
    /// </summary>
    /// <exception cref="InvalidOperationException">A final response was sent, or the sender is disposed.</exception>
    /// <exception cref="ArgumentException">The response is not 101-199 or does not answer the INVITE.</exception>
    public async ValueTask<SipReliableProvisional> SendAsync(SipResponse response, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(response);
        AssertOnExecutor();
        if (disposed || finalSent)
        {
            throw new InvalidOperationException("A final response was sent; no new reliable provisional responses may follow (RFC 3262 section 3).");
        }

        if (response.CSeq.Number != inviteCSeq || response.CSeq.Method != inviteMethod)
        {
            throw new ArgumentException("The response does not answer the INVITE.", nameof(response));
        }

        SipReliableProvisionalRules.MarkReliable(response, nextRSeq);
        var entry = new SipReliableProvisional(response, nextRSeq);
        nextRSeq++;
        if (outstanding is null)
        {
            await TransmitAsync(entry, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            queue.Enqueue(entry);
        }

        return entry;
    }

    /// <summary>
    /// Matches a received PRACK (RFC 3262 section 3): without a valid RAck, 400 (<c>pjua/sip_100rel.c:497-506</c>); matching
    /// an unacknowledged reliable provisional response (RAck = its RSeq, the INVITE's CSeq number and method), 200: it stops
    /// retransmitting, completes as acknowledged, and the next queued response goes out; anything else, 481
    /// (<c>pjua/sip_100rel.c:508-519</c>). A PRACK body is the caller's (offer/answer, RFC 3262 section 5).
    /// </summary>
    /// <param name="prack">The PRACK.</param>
    /// <param name="acknowledged">The response it acknowledged, or null.</param>
    /// <returns>The status to answer the PRACK with: 200, 400, or 481.</returns>
    public int OnPrack(SipRequest prack, out SipReliableProvisional? acknowledged)
    {
        ArgumentNullException.ThrowIfNull(prack);
        AssertOnExecutor();
        acknowledged = null;
        if (prack.Headers.CountOf(SipHeaderNames.RAck) != 1 || !prack.Headers.TryGet(SipHeaderFields.RAck, out SipRAck rack))
        {
            return 400;
        }

        if (rack.CSeqNumber != inviteCSeq || rack.Method != inviteMethod)
        {
            return 481;
        }

        SipReliableProvisional? match = null;
        if (outstanding is { } current && current.RSeq == rack.RSeq)
        {
            match = current;
        }
        else
        {
            match = unacknowledged.Find(entry => entry.RSeq == rack.RSeq);
        }

        if (match is null)
        {
            return 481;
        }

        unacknowledged.Remove(match);
        match.Complete(SipReliableProvisionalResult.Acknowledged);
        acknowledged = match;
        if (ReferenceEquals(match, outstanding))
        {
            StopTimer();
            outstanding = null;
            StartNextQueued();
        }

        return 200;
    }

    /// <summary>
    /// Returns a task that completes when no reliable provisional response with a body is pending (each was acknowledged,
    /// timed out, or abandoned): true when all of them were acknowledged, so a 2xx may go (RFC 3262 section 5: "the UAS MUST
    /// delay sending the 2xx until the provisional response is acknowledged"). The task completes from the executor;
    /// await it outside a work item of that executor, since the PRACK that completes it is processed there.
    /// </summary>
    public Task<bool> WaitForBodyAcknowledgementsAsync()
    {
        AssertOnExecutor();
        SipReliableProvisional[] pending = PendingWithBody().ToArray();
        if (pending.Length == 0)
        {
            return Task.FromResult(true);
        }

        return WaitAll(pending);

        static async Task<bool> WaitAll(SipReliableProvisional[] entries)
        {
            bool all = true;
            foreach (SipReliableProvisional entry in entries)
            {
                all &= await entry.Completion.ConfigureAwait(false) == SipReliableProvisionalResult.Acknowledged;
            }

            return all;
        }
    }

    /// <summary>
    /// Records that a final response to the INVITE went out (RFC 3262 section 3): retransmissions stop, queued responses
    /// are abandoned, and the unacknowledged ones stay matchable so their PRACKs are answered 200.
    /// </summary>
    public void OnFinalResponseSent()
    {
        AssertOnExecutor();
        if (finalSent)
        {
            return;
        }

        finalSent = true;
        StopTimer();
        if (outstanding is { } current)
        {
            unacknowledged.Add(current);
            outstanding = null;
        }

        while (queue.TryDequeue(out SipReliableProvisional? entry))
        {
            entry.Complete(SipReliableProvisionalResult.Abandoned);
        }
    }

    /// <summary>Stops the timer and abandons every pending response.</summary>
    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        StopTimer();
        timer?.Dispose();
        timer = null;
        outstanding?.Complete(SipReliableProvisionalResult.Abandoned);
        outstanding = null;
        while (queue.TryDequeue(out SipReliableProvisional? entry))
        {
            entry.Complete(SipReliableProvisionalResult.Abandoned);
        }

        foreach (SipReliableProvisional entry in unacknowledged)
        {
            entry.Complete(SipReliableProvisionalResult.Abandoned);
        }

        unacknowledged.Clear();
    }

    private IEnumerable<SipReliableProvisional> PendingWithBody()
    {
        if (outstanding is { HasBody: true, IsCompleted: false } current)
        {
            yield return current;
        }

        foreach (SipReliableProvisional entry in queue)
        {
            if (entry.HasBody && !entry.IsCompleted)
            {
                yield return entry;
            }
        }

        foreach (SipReliableProvisional entry in unacknowledged)
        {
            if (entry.HasBody && !entry.IsCompleted)
            {
                yield return entry;
            }
        }
    }

    private async ValueTask TransmitAsync(SipReliableProvisional entry, CancellationToken cancellationToken)
    {
        outstanding = entry;
        try
        {
            await send(entry.Response, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException or OperationCanceledException)
        {
            // The transaction already has its final response (a peer CANCEL's 487, for example) or is gone.
            if (ReferenceEquals(outstanding, entry))
            {
                outstanding = null;
            }

            entry.FailSend(exception);
            throw;
        }

        entry.FirstSentTimestamp = time.GetTimestamp();
        entry.MarkSent();
        if (!ReferenceEquals(outstanding, entry) || entry.IsCompleted || finalSent || disposed)
        {
            // A PRACK or the final response was processed while the send was in flight.
            return;
        }

        interval = timers.T1;
        ArmTimer(interval);
    }

    private void StartNextQueued()
    {
        if (finalSent || disposed || !queue.TryDequeue(out SipReliableProvisional? next))
        {
            return;
        }

        // Sending is asynchronous; it runs as its own executor item so OnPrack stays synchronous.
        executor.PostRequired(
            static async (state, token) =>
            {
                try
                {
                    await state.Sender.TransmitAsync(state.Entry, token).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException or OperationCanceledException)
                {
                    SipReliableProvisionalsLog.QueuedSendFailed(state.Sender.Logger, exception, state.Sender.callId);
                    state.Sender.StartNextQueued();
                }
            },
            (Sender: this, Entry: next));
    }

    private void ArmTimer(TimeSpan due)
    {
        if (disposed)
        {
            return;
        }

        try
        {
            timer ??= executor.CreateTimer(OnTimerAsync);
            timer.Change(due, Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException)
        {
            // The executor is gone; nothing will run.
        }
    }

    private void StopTimer() => timer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

    private async ValueTask OnTimerAsync(CancellationToken cancellationToken)
    {
        if (outstanding is not { } current || current.IsCompleted || finalSent || disposed)
        {
            return;
        }

        TimeSpan limit = timers.T1 * 64;
        TimeSpan elapsed = time.GetElapsedTime(current.FirstSentTimestamp);
        if (elapsed >= limit)
        {
            outstanding = null;
            current.Complete(SipReliableProvisionalResult.TimedOut);
            while (queue.TryDequeue(out SipReliableProvisional? entry))
            {
                entry.Complete(SipReliableProvisionalResult.Abandoned);
            }

            await timedOut(current, cancellationToken).ConfigureAwait(false);
            return;
        }

        try
        {
            await resend(current.Response, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException)
        {
            // The transaction moved on (a final response, a CANCEL); OnFinalResponseSent or disposal follows.
            SipReliableProvisionalsLog.RetransmitFailed(Logger, exception, callId);
            return;
        }

        interval *= 2;
        TimeSpan remaining = limit - elapsed;
        ArmTimer(interval < remaining ? interval : remaining);
    }

    [Conditional("DEBUG")]
    private void AssertOnExecutor() =>
        Debug.Assert(executor.IsCurrent || executor.IsDisposed, "Reliable provisional state changes only on the dialog set's executor.");
}

/// <summary>Option-tag and header helpers the session extensions share.</summary>
internal static class SipExtensionHeaders
{
    /// <summary>Gets whether a message lists <paramref name="tag"/> in an option-tag header (Supported, Require, Unsupported), case-insensitively.</summary>
    public static bool HasOptionTag(SipMessage message, SipHeaderField<IReadOnlyList<string>> field, string tag)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (!message.Headers.Contains(field.Name))
        {
            return false;
        }

        if (message.Headers.TryGet(field, out IReadOnlyList<string>? tags))
        {
            foreach (string value in tags)
            {
                if (string.Equals(value, tag, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        // A malformed list is still searched token by token (tolerant elsewhere, decision 5).
        foreach (string value in message.Headers.GetAll(field.Name))
        {
            foreach (string token in value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                if (string.Equals(token, tag, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>Adds an option tag to an option-tag header of a message being built, unless it is listed already.</summary>
    public static void AddOptionTag(SipHeaders headers, string name, string tag)
    {
        ArgumentNullException.ThrowIfNull(headers);
        foreach (string value in headers.GetAll(name))
        {
            foreach (string token in value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                if (string.Equals(token, tag, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
            }
        }

        headers.Add(name, tag);
    }

    /// <summary>Removes an option tag from an option-tag header of a message being built (dropping lines left empty).</summary>
    public static void RemoveOptionTag(SipHeaders headers, string name, string tag)
    {
        ArgumentNullException.ThrowIfNull(headers);
        IReadOnlyList<string> values = headers.GetAll(name);
        if (values.Count == 0)
        {
            return;
        }

        var kept = new List<string>();
        bool removed = false;
        foreach (string value in values)
        {
            foreach (string token in value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                if (string.Equals(token, tag, StringComparison.OrdinalIgnoreCase))
                {
                    removed = true;
                }
                else
                {
                    kept.Add(token);
                }
            }
        }

        if (!removed)
        {
            return;
        }

        headers.Remove(name);
        if (kept.Count > 0)
        {
            headers.Add(name, string.Join(", ", kept));
        }
    }

    /// <summary>Gets whether a message's Allow lists <paramref name="method"/>.</summary>
    public static bool Allows(SipMessage message, SipMethod method)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (!message.Headers.TryGet(SipHeaderFields.Allow, out IReadOnlyList<SipMethod>? methods))
        {
            return false;
        }

        foreach (SipMethod allowed in methods)
        {
            if (allowed == method)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Runs <paramref name="work"/> on the thread pool without the caller's execution context, so a task started from a
    /// work item does not appear to run on the executor (<see cref="SipSerialExecutor.IsCurrent"/> flows with the
    /// context) and may marshal back onto it.
    /// </summary>
    public static Task RunDetached(Func<Task> work)
    {
        ArgumentNullException.ThrowIfNull(work);
        using (ExecutionContext.SuppressFlow())
        {
            return Task.Run(work);
        }
    }
}

/// <summary>
/// The RFC 3262 session extension's factory: user agent client advertising and PRACK, user agent server
/// reliable provisional responses per <see cref="SipReliableProvisionals"/>.
/// </summary>
internal sealed class SipReliableProvisionalsExtensionFactory : ISipSessionExtensionFactory
{
    private static readonly IReadOnlyList<string> Tags = [SipReliableProvisionalRules.OptionTag];
    private static readonly IReadOnlyList<SipMethod> PrackOnly = [SipMethod.Prack];

    /// <summary>Creates the factory.</summary>
    /// <param name="policy">When the local side, as user agent server, sends provisional responses reliably.</param>
    /// <param name="offerToPeers">Whether INVITEs the local side sends carry <c>Supported: 100rel</c> (<c>OfferReliableProvisionals</c>).</param>
    public SipReliableProvisionalsExtensionFactory(SipReliableProvisionals policy, bool offerToPeers)
    {
        if (policy is < SipReliableProvisionals.Never or > SipReliableProvisionals.WhenSupported)
        {
            throw new ArgumentOutOfRangeException(nameof(policy));
        }

        Policy = policy;
        OfferToPeers = offerToPeers;
    }

    /// <summary>Gets the user agent server policy.</summary>
    public SipReliableProvisionals Policy { get; }

    /// <summary>Gets whether the user agent client advertises 100rel.</summary>
    public bool OfferToPeers { get; }

    /// <inheritdoc />
    public IReadOnlyList<string> OptionTags => Policy == SipReliableProvisionals.Never ? [] : Tags;

    /// <inheritdoc />
    public IReadOnlyList<SipMethod> Methods => Policy == SipReliableProvisionals.Never ? [] : PrackOnly;

    /// <inheritdoc />
    public SipExtensionRejection? ValidateIncomingInvite(SipRequest invite) =>
        SipReliableProvisionalRules.DecideUas(invite, Policy) == SipReliableProvisionalMode.Reject
            ? new SipExtensionRejection(420, null, static response => response.Headers.Set(SipHeaderNames.Unsupported, SipReliableProvisionalRules.OptionTag))
            : null;

    /// <inheritdoc />
    public ISipSessionExtension? Create(ISipSessionExtensionContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return new SipReliableProvisionalsExtension(context, Policy, OfferToPeers);
    }
}

/// <summary>
/// The per-session part of RFC 3262. As user agent client: advertises 100rel, classifies each
/// provisional response (<see cref="SipReliableProvisionalReceiver"/>), and sends one PRACK per new in-order reliable
/// provisional response, carrying the answer when it carried an offer. As user agent server: claims provisional responses
/// as reliable when the INVITE requires 100rel (or supports it under the policy or on request), sends them through
/// <see cref="SipReliableProvisionalSender"/>, answers PRACK (with offer/answer in it, RFC 3262 section 5), holds the 2xx
/// for an unacknowledged provisional response with a body, and rejects the INVITE with 504 when a PRACK never comes.
/// </summary>
internal sealed class SipReliableProvisionalsExtension : ISipSessionExtension
{
    private readonly ISipSessionExtensionContext context;
    private readonly SipReliableProvisionals policy;
    private readonly bool offerToPeers;
    private readonly SipReliableProvisionalReceiver receiver;
    private SipReliableProvisionalSender? sender;

    public SipReliableProvisionalsExtension(ISipSessionExtensionContext context, SipReliableProvisionals policy, bool offerToPeers)
    {
        this.context = context;
        receiver = new SipReliableProvisionalReceiver { Logger = context.Host.ReliableProvisionalsLogger };
        this.policy = policy;
        this.offerToPeers = offerToPeers;
    }

    /// <summary>Gets the user agent server's sender, or null before the first reliable provisional response.</summary>
    internal SipReliableProvisionalSender? Sender => sender;

    /// <inheritdoc />
    public void OnSendingRequest(SipRequest request, SipSessionRequestKind kind, SipDialog? dialog)
    {
        if (kind != SipSessionRequestKind.InitialInvite)
        {
            return;
        }

        if (offerToPeers)
        {
            SipReliableProvisionalRules.Advertise(request);
        }
        else
        {
            SipExtensionHeaders.RemoveOptionTag(request.Headers, SipHeaderNames.Supported, SipReliableProvisionalRules.OptionTag);
        }
    }

    /// <inheritdoc />
    public ValueTask<SipResponseVerdict> OnResponseAsync(SipSessionResponse response, CancellationToken cancellationToken)
    {
        SipResponse message = response.Response;
        if (response.Kind is not (SipSessionRequestKind.InitialInvite or SipSessionRequestKind.Reinvite))
        {
            return ValueTask.FromResult(SipResponseVerdict.Continue);
        }

        if (message.IsFinal)
        {
            if (response.Kind == SipSessionRequestKind.InitialInvite)
            {
                // The sequence is kept until the final response (RFC 3262 section 4); later reliable ones are discarded.
                receiver.Reset();
            }

            return ValueTask.FromResult(SipResponseVerdict.Continue);
        }

        switch (receiver.Check(message, out uint rseq))
        {
            case SipReliableProvisionalCheck.Retransmission:
            case SipReliableProvisionalCheck.OutOfOrder:
                return ValueTask.FromResult(SipResponseVerdict.Consume);
            case SipReliableProvisionalCheck.Acknowledge when response.Kind == SipSessionRequestKind.InitialInvite:
                return ValueTask.FromResult(SipResponseVerdict.Reliable);
            case SipReliableProvisionalCheck.Acknowledge when response.Dialog is { } dialog:
                // A reliable provisional to a re-INVITE: acknowledged without offer/answer (the session treats it as a plain provisional).
                SendPrack(dialog, message, rseq, null);
                return ValueTask.FromResult(SipResponseVerdict.Continue);
            default:
                return ValueTask.FromResult(SipResponseVerdict.Continue);
        }
    }

    /// <inheritdoc />
    public ValueTask OnReliableProvisionalAsync(SipDialog dialog, SipResponse response, SipBody? answer, CancellationToken cancellationToken)
    {
        if (response.Headers.TryGet(SipHeaderFields.RSeq, out SipRSeq rseq))
        {
            SendPrack(dialog, response, rseq.Value, answer);
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public async ValueTask<bool> OnRequestAsync(SipDialog dialog, ISipServerTransaction transaction, CancellationToken cancellationToken)
    {
        SipRequest prack = transaction.Request;
        if (prack.Method != SipMethod.Prack)
        {
            return false;
        }

        if (sender is null)
        {
            // Nothing was sent reliably in this session (RFC 3262 section 3: 481).
            await RespondAsync(dialog, transaction, 481, null, null, cancellationToken).ConfigureAwait(false);
            return true;
        }

        int status = sender.OnPrack(prack, out SipReliableProvisional? acknowledged);
        if (status != 200)
        {
            await RespondAsync(dialog, transaction, status, status == 400 ? "Missing or invalid RAck" : null, null, cancellationToken).ConfigureAwait(false);
            return true;
        }

        SipOfferAnswerPhase phase = context.GetOfferAnswerPhase(dialog);
        if (!context.TryGetSessionDescription(prack, out SipBody? description, out int rejectStatus, out Action<SipResponse>? decorate))
        {
            await RespondAsync(dialog, transaction, rejectStatus, null, decorate, cancellationToken).ConfigureAwait(false);
            return true;
        }

        if (description is null)
        {
            await RespondAsync(dialog, transaction, 200, null, null, cancellationToken).ConfigureAwait(false);
            if (phase == SipOfferAnswerPhase.LocalOffer && acknowledged is { HasBody: true })
            {
                // The reliable provisional carried our offer and the PRACK carries no answer (RFC 3262 section 5: MUST).
                End(SipSessionEndCause.OfferAnswerFailed, 488, new SipReason("SIP", 488, "no answer in PRACK"));
            }

            return true;
        }

        if (phase == SipOfferAnswerPhase.LocalOffer)
        {
            // The answer to the offer in our reliable provisional (RFC 3262 section 5).
            SipApplyResult applied = await context.ApplyRemoteAnswerAsync(dialog, description, prack, null, reliable: true, cancellationToken).ConfigureAwait(false);
            await RespondAsync(dialog, transaction, 200, null, null, cancellationToken).ConfigureAwait(false);
            if (!applied.Accepted)
            {
                End(SipSessionEndCause.OfferAnswerFailed, 488, new SipReason("SIP", 488, "answer not acceptable"));
            }

            return true;
        }

        // A new offer in the PRACK: its answer goes in the PRACK's 2xx (RFC 3262 section 5).
        SipAnswerResult answer = await context.AnswerRemoteOfferAsync(dialog, description, SipOfferKind.Prack, prack, cancellationToken).ConfigureAwait(false);
        if (answer.Answer is { } body)
        {
            await RespondAsync(dialog, transaction, 200, null, response => response.SetBody(body), cancellationToken).ConfigureAwait(false);
        }
        else
        {
            int reject = answer.RejectStatus is >= 300 and <= 699 ? answer.RejectStatus : 488;
            await RespondAsync(
                dialog,
                transaction,
                reject,
                null,
                answer.Warning is { } warning ? response => response.Headers.Add(SipHeaderNames.Warning, warning) : null,
                cancellationToken).ConfigureAwait(false);
        }

        return true;
    }

    /// <inheritdoc />
    public bool SendsReliably(int statusCode, bool requested)
    {
        if (context.Role != SipRole.Uas || statusCode is <= 100 or >= 200 || policy == SipReliableProvisionals.Never)
        {
            return false;
        }

        SipRequest invite = context.InitialRequest;
        return SipReliableProvisionalRules.DecideUas(invite, policy) == SipReliableProvisionalMode.Reliable ||
               (requested && SipReliableProvisionalRules.PeerSupports(invite));
    }

    /// <inheritdoc />
    public async ValueTask<bool> OnSendingResponseAsync(SipSessionOutgoingResponse response, CancellationToken cancellationToken)
    {
        if (response.Kind != SipSessionRequestKind.InitialInvite || !ReferenceEquals(response.Transaction, context.InviteTransaction))
        {
            return false;
        }

        SipResponse message = response.Response;
        if (message.IsFinal)
        {
            sender?.OnFinalResponseSent();
            return false;
        }

        if (!response.Reliable || message.StatusCode == 100)
        {
            return false;
        }

        sender ??= CreateSender(response.Dialog, response.Transaction);
        await sender.SendAsync(message, cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <inheritdoc />
    public async ValueTask BeforeFinalResponseAsync(CancellationToken cancellationToken)
    {
        Task<bool> wait = await context.Executor.InvokeAsync(
            _ => ValueTask.FromResult(sender?.WaitForBodyAcknowledgementsAsync() ?? Task.FromResult(true)),
            cancellationToken).ConfigureAwait(false);
        if (!await wait.WaitAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new SipSessionException(
                new SipSessionTermination(SipSessionEndCause.PrackTimeout, SipSessionEndedBy.Local) { StatusCode = 504 },
                "A reliable provisional response with a session description was never acknowledged (RFC 3262 section 3).");
        }
    }

    /// <inheritdoc />
    public void OnStateChanged(SipInviteSessionState state)
    {
    }

    /// <inheritdoc />
    public void OnTerminated(SipSessionTermination termination)
    {
        sender?.Dispose();
        receiver.Reset();
    }

    private SipReliableProvisionalSender CreateSender(SipDialog dialog, ISipServerTransaction transaction) =>
        new(
            context.Executor,
            context.Host.Time,
            context.Host.Timers(),
            context.InitialRequest,
            async (response, token) =>
            {
                if (!await context.SendResponseAsync(dialog, transaction, response, token).ConfigureAwait(false))
                {
                    throw new InvalidOperationException("The INVITE transaction no longer takes provisional responses.");
                }
            },
            (response, token) => transaction.SendResponseAsync(response, token),
            (_, _) =>
            {
                // RFC 3262 section 3: reject the INVITE with a 5xx (504, design section 8.8).
                End(SipSessionEndCause.PrackTimeout, 504, null);
                return ValueTask.CompletedTask;
            })
        {
            Logger = context.Host.ReliableProvisionalsLogger
        };

    private void SendPrack(SipDialog dialog, SipResponse response, uint rseq, SipBody? answer)
    {
        SipRequest prack;
        try
        {
            prack = SipReliableProvisionalRules.CreatePrack(dialog, response, rseq);
        }
        catch (InvalidOperationException exception)
        {
            SipReliableProvisionalsLog.NotAcknowledged(context.Host.ReliableProvisionalsLogger, exception, dialog.Id, response.StatusCode);
            return;
        }

        if (answer is not null)
        {
            prack.SetBody(answer);
        }

        context.AddCapabilities(prack);
        context.RunDetached(async token =>
        {
            // A 401/407 is answered with the dialog's credentials; 481 and the like end the dialog (design section 7.4).
            SipResponse result = await dialog.SendRequestAsync(prack, token).ConfigureAwait(false);
            if (!result.IsSuccess)
            {
                SipReliableProvisionalsLog.PrackRejected(context.Host.ReliableProvisionalsLogger, dialog.Id, rseq, result.StatusCode);
            }
        });
    }

    private void End(SipSessionEndCause cause, int rejectStatus, SipReason? reason)
    {
        Task ending = context.EndAsync(cause, rejectStatus, reason);
        _ = ending.ContinueWith(
            static (task, state) => SipReliableProvisionalsLog.EndFailed((ILogger)state!, task.Exception!.GetBaseException()),
            context.Host.ReliableProvisionalsLogger,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private async ValueTask RespondAsync(SipDialog dialog, ISipServerTransaction transaction, int status, string? reason, Action<SipResponse>? decorate, CancellationToken cancellationToken)
    {
        SipResponse response = transaction.CreateResponse(status, reason);
        decorate?.Invoke(response);
        if (status is >= 200 and < 300)
        {
            context.AddCapabilities(response);
        }

        await context.SendResponseAsync(dialog, transaction, response, cancellationToken).ConfigureAwait(false);
    }
}

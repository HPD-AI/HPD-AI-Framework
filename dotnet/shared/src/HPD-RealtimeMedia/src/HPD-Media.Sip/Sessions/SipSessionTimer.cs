#nullable enable

using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HPD.Media.Sip;

/// <summary>How a user agent takes part in session timers (RFC 4028).</summary>
public enum SipSessionTimerMode
{
    /// <summary>
    /// Not supported: <c>timer</c> is not advertised, Session-Expires is ignored, and a request with <c>Require: timer</c>
    /// is rejected with 420.
    /// </summary>
    Off = 0,

    /// <summary>
    /// The default: <c>Supported: timer</c> is advertised and a peer's (or proxy's) Session-Expires is honored in both
    /// roles, refreshing or expiring as negotiated, but no session timer is requested.
    /// </summary>
    Supported = 1,

    /// <summary>Also requests a session timer: INVITEs carry Session-Expires and Min-SE, and as user agent server a 2xx carries Session-Expires even when the peer asked for none.</summary>
    Request = 2,

    /// <summary>
    /// Like <see cref="Request"/>, with <c>Require: timer</c> on session refresh requests; a request from a peer that does not
    /// support timers is rejected with 421, and a 2xx without Session-Expires to our request leaves the local side refreshing
    /// with its own interval (RFC 4028 section 7.2).
    /// </summary>
    Required = 3
}

/// <summary>
/// Session timer settings (RFC 4028). Defaults follow pjsip: 1800 s session interval, 90 s
/// minimum (<c>pjinc/sip_config.h:1602</c>, <c>pjua/sip_timer.c:32</c>).
/// </summary>
public sealed record SipSessionTimerOptions
{
    /// <summary>The smallest session interval RFC 4028 allows (section 4: "MUST NOT be less than 90 seconds").</summary>
    public static readonly TimeSpan AbsoluteMinimum = TimeSpan.FromSeconds(90);

    /// <summary>Gets how the user agent takes part.</summary>
    public SipSessionTimerMode Mode { get; init; } = SipSessionTimerMode.Supported;

    /// <summary>Gets the session interval requested in <see cref="SipSessionTimerMode.Request"/> and <see cref="SipSessionTimerMode.Required"/> (whole seconds).</summary>
    public TimeSpan SessionExpires { get; init; } = TimeSpan.FromSeconds(1800);

    /// <summary>
    /// Gets the smallest session interval the local side accepts (whole seconds, at least 90): a request with a smaller
    /// Session-Expires from a peer that supports timers gets 422 with this as Min-SE (RFC 4028 section 9).
    /// </summary>
    public TimeSpan MinSE { get; init; } = AbsoluteMinimum;

    /// <summary>
    /// Gets who refreshes when the local side, as user agent server, picks (the peer supports timers and named no refresher,
    /// RFC 4028 section 9, table 2, fourth row): <see cref="SipSessionRefresher.Uac"/> (the caller refreshes, pjsip's
    /// choice, <c>pjua/sip_timer.c:1150-1169</c>) or <see cref="SipSessionRefresher.Uas"/> (the local side does).
    /// </summary>
    public SipSessionRefresher PreferredRefresher { get; init; } = SipSessionRefresher.Uac;

    /// <summary>Gets how long a refresh blocked by another offer/answer exchange or INVITE transaction waits before it tries again (1 s, <c>pjua/sip_timer.c:376-392</c>).</summary>
    public TimeSpan BlockedRefreshRetryDelay { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Gets how long the refresher waits before retrying a refresh answered 503, once (10 s, <c>PJSIP_SESS_TIMER_RETRY_DELAY</c>, <c>pjua/sip_timer.c:1010-1020</c>).</summary>
    public TimeSpan ServiceUnavailableRetryDelay { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Validates the options.</summary>
    /// <exception cref="ArgumentException">An interval is not whole seconds, MinSE is below 90 s, SessionExpires is below MinSE, or a delay is not positive.</exception>
    public void Validate()
    {
        if (MinSE < AbsoluteMinimum || MinSE.Ticks % TimeSpan.TicksPerSecond != 0 || MinSE.TotalSeconds > uint.MaxValue)
        {
            throw new ArgumentException("MinSE must be whole seconds, at least 90 (RFC 4028 section 5).", nameof(MinSE));
        }

        if (SessionExpires < MinSE || SessionExpires.Ticks % TimeSpan.TicksPerSecond != 0 || SessionExpires.TotalSeconds > uint.MaxValue)
        {
            throw new ArgumentException("SessionExpires must be whole seconds, at least MinSE (RFC 4028 section 7.1).", nameof(SessionExpires));
        }

        if (PreferredRefresher is not (SipSessionRefresher.Uac or SipSessionRefresher.Uas))
        {
            throw new ArgumentException("PreferredRefresher must be Uac or Uas.", nameof(PreferredRefresher));
        }

        if (Mode is < SipSessionTimerMode.Off or > SipSessionTimerMode.Required)
        {
            throw new ArgumentException("Mode is not a SipSessionTimerMode value.", nameof(Mode));
        }

        if (BlockedRefreshRetryDelay <= TimeSpan.Zero || ServiceUnavailableRetryDelay <= TimeSpan.Zero)
        {
            throw new ArgumentException("The refresh retry delays must be positive.");
        }
    }

    internal uint MinSESeconds => (uint)MinSE.TotalSeconds;

    internal uint SessionExpiresSeconds => (uint)SessionExpires.TotalSeconds;
}

/// <summary>What the user agent server answers a session refresh request with, as far as session timers decide (RFC 4028 section 9).</summary>
/// <param name="Status">0 to accept; 422 (Session-Expires below the local minimum), 421 (timers required, the peer lacks them), or 400 (a malformed Session-Expires or Min-SE).</param>
/// <param name="Interval">The negotiated session interval in seconds when accepted with a timer, or 0 for no timer.</param>
/// <param name="Refresher">The refresher the 2xx names (in the roles of this transaction).</param>
/// <param name="RequireTimer">Whether the 2xx carries <c>Require: timer</c> (RFC 4028 section 9).</param>
/// <param name="MinSE">For a 422, the Min-SE value to send.</param>
internal readonly record struct SipSessionTimerUasDecision(int Status, uint Interval, SipSessionRefresher Refresher, bool RequireTimer, uint MinSE)
{
    /// <summary>Gets whether the request is accepted with a session timer.</summary>
    public bool HasTimer => Status == 0 && Interval > 0;

    /// <summary>Gets an acceptance without a session timer (the 2xx carries no Session-Expires, which turns the timer off).</summary>
    public static SipSessionTimerUasDecision NoTimer => default;
}

/// <summary>What a final response to a session refresh request the local side sent means for its session timer (RFC 4028 sections 7.2-7.4).</summary>
internal enum SipSessionTimerUacAction
{
    /// <summary>Nothing changes (a response the extension does not act on, or timers are off).</summary>
    None = 0,

    /// <summary>A 2xx started or restarted the timer.</summary>
    Started = 1,

    /// <summary>A 2xx without Session-Expires turned the timer off (RFC 4028 section 7.2).</summary>
    Stopped = 2,

    /// <summary>A 422: send the request again (new transaction, CSeq + 1) with the raised Session-Expires and Min-SE (RFC 4028 section 7.3).</summary>
    Retry = 3,

    /// <summary>A 422 that cannot be retried (no Min-SE, or a second 422 in a row; <c>pjua/sip_timer.c:772-800</c>).</summary>
    Failed = 4
}

/// <summary>
/// The RFC 4028 negotiation and timer state of one dialog: pure message logic without timers. The
/// session extension drives it and arms the refresh and expiry timers it computes. Not thread-safe: used on the dialog
/// set's executor.
/// </summary>
/// <remarks>
/// <para>
/// The refresher is stored as RFC 4028 states it, in the roles of the last session refresh transaction (the
/// <c>refresher</c> parameter of its 2xx): <see cref="SipSessionRefresher.Uac"/> means the sender of that request.
/// <see cref="IsLocalRefresher"/> resolves it against <see cref="TransactionRole"/> (pjsip keeps the same pair, refresher
/// and role, <c>pjua/sip_timer.c:344-346</c>).
/// </para>
/// <para>
/// Min-SE (RFC 4028 section 7.4): the local side remembers the largest Min-SE of every 422 it got and of every session
/// refresh request it received, and sends it in its own session refresh requests together with a Session-Expires of at
/// least that much.
/// </para>
/// </remarks>
internal sealed class SipSessionTimerNegotiator
{
    /// <summary>The option tag of the extension (RFC 4028 section 3).</summary>
    public const string OptionTag = "timer";

    private const uint AbsoluteMinimumSeconds = 90;

    private uint? last422CSeq;
    private bool minSEKnown;

    /// <summary>Creates the state for one dialog.</summary>
    /// <exception cref="ArgumentException">The options are invalid.</exception>
    public SipSessionTimerNegotiator(SipSessionTimerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        Options = options;
        MinSE = options.MinSESeconds;
    }

    /// <summary>Gets the options.</summary>
    public SipSessionTimerOptions Options { get; }

    /// <summary>Gets the logger of responses the negotiation ignores.</summary>
    public ILogger Logger { get; init; } = NullLogger.Instance;

    /// <summary>Gets whether a session timer runs on the dialog.</summary>
    public bool Active { get; private set; }

    /// <summary>Gets the session interval in seconds (meaningful while <see cref="Active"/>).</summary>
    public uint Interval { get; private set; }

    /// <summary>Gets the refresher, in the roles of the last session refresh transaction.</summary>
    public SipSessionRefresher Refresher { get; private set; }

    /// <summary>Gets the local side's role in the last session refresh transaction.</summary>
    public SipRole TransactionRole { get; private set; }

    /// <summary>Gets whether the local side refreshes.</summary>
    public bool IsLocalRefresher => Active && IsLocal(Refresher, TransactionRole);

    /// <summary>Gets the largest Min-SE known for the dialog in seconds (the local minimum, raised by 422 responses and received requests).</summary>
    public uint MinSE { get; private set; }

    /// <summary>Gets whether the peer said it supports timers (<c>timer</c> in Supported or Require of a message it sent).</summary>
    public bool PeerSupportsTimer { get; private set; }

    /// <summary>Gets whether the peer's Allow listed UPDATE (RFC 4028 section 7.4 recommends UPDATE refreshes then).</summary>
    public bool PeerAllowsUpdate { get; private set; }

    /// <summary>Gets or sets whether refreshes use re-INVITE even when the peer allows UPDATE (set after an UPDATE refresh was rejected).</summary>
    public bool PreferReinvite { get; set; }

    /// <summary>Gets whether refreshes go as UPDATE (without a body) rather than re-INVITE.</summary>
    public bool RefreshWithUpdate => PeerAllowsUpdate && !PreferReinvite;

    /// <summary>Gets the delay from a refresh (or the 2xx that started the timer) to the next refresh the local side sends: half the interval (RFC 4028 section 7.2).</summary>
    public TimeSpan RefreshDelay => TimeSpan.FromSeconds(Interval / 2.0);

    /// <summary>Gets the delay to the session expiration: the interval (the refresher ends the session if no refresh succeeded by then; <c>pjua/sip_timer.c:463-474</c>).</summary>
    public TimeSpan ExpirationDelay => TimeSpan.FromSeconds(Interval);

    /// <summary>
    /// Gets the delay after which the side that does not refresh sends BYE when no refresh arrived: the interval minus the
    /// smaller of 32 s and a third of it (RFC 4028 section 10; <c>pjua/sip_timer.c:476-484</c>).
    /// </summary>
    public TimeSpan RefresheeDelay => TimeSpan.FromSeconds(Interval - Math.Min(32.0, Interval / 3.0));

    /// <summary>Gets the option tags to list in Supported: <c>timer</c> unless timers are off (RFC 4028 section 7.1).</summary>
    public bool AdvertisesTimer => Options.Mode != SipSessionTimerMode.Off;

    /// <summary>Gets whether a method is a session refresh request (RFC 4028 section 1: INVITE and UPDATE).</summary>
    public static bool IsSessionRefreshMethod(SipMethod method) => method == SipMethod.Invite || method == SipMethod.Update;

    /// <summary>Records what a message from the peer says about it: timer support (Supported/Require) and UPDATE in Allow.</summary>
    public void ObservePeer(SipMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (SipExtensionHeaders.HasOptionTag(message, SipHeaderFields.Supported, OptionTag) ||
            SipExtensionHeaders.HasOptionTag(message, SipHeaderFields.Require, OptionTag))
        {
            PeerSupportsTimer = true;
        }

        if (message.Headers.Contains(SipHeaderNames.Allow))
        {
            PeerAllowsUpdate = SipExtensionHeaders.Allows(message, SipMethod.Update);
        }
    }

    /// <summary>
    /// Adds the session timer headers to a request the local side sends (RFC 4028 sections 7.1 and 7.4): <c>Supported:
    /// timer</c> on every request but ACK; on INVITE and UPDATE, <c>Require: timer</c> in
    /// <see cref="SipSessionTimerMode.Required"/>, and Session-Expires with Min-SE when a timer runs (the current interval,
    /// with <c>refresher</c> keeping the current roles) or when the mode requests one (the configured interval, no
    /// refresher, as RFC 4028 section 7.1 recommends). Min-SE alone goes on an INVITE after a 422 when no timer is requested
    /// (a proxy asked for it).
    /// </summary>
    public void DecorateRequest(SipRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (Options.Mode == SipSessionTimerMode.Off || request.Method == SipMethod.Ack || request.Method == SipMethod.Cancel)
        {
            return;
        }

        SipExtensionHeaders.AddOptionTag(request.Headers, SipHeaderNames.Supported, OptionTag);
        if (!IsSessionRefreshMethod(request.Method))
        {
            return;
        }

        if (Options.Mode == SipSessionTimerMode.Required)
        {
            SipExtensionHeaders.AddOptionTag(request.Headers, SipHeaderNames.Require, OptionTag);
        }

        request.Headers.Remove(SipHeaderNames.SessionExpires);
        request.Headers.Remove(SipHeaderNames.MinSE);
        if (Active)
        {
            uint interval = Math.Max(Interval, MinSE);
            SipSessionRefresher refresher = IsLocalRefresher ? SipSessionRefresher.Uac : SipSessionRefresher.Uas;
            request.Headers.Set(SipHeaderFields.SessionExpires, new SipSessionExpires(interval, refresher));
            request.Headers.Set(SipHeaderFields.MinSE, new SipMinSE(MinSE));
        }
        else if (Options.Mode >= SipSessionTimerMode.Request)
        {
            request.Headers.Set(SipHeaderFields.SessionExpires, new SipSessionExpires(Math.Max(Options.SessionExpiresSeconds, MinSE)));
            request.Headers.Set(SipHeaderFields.MinSE, new SipMinSE(MinSE));
        }
        else if (minSEKnown)
        {
            request.Headers.Set(SipHeaderFields.MinSE, new SipMinSE(MinSE));
        }
    }

    /// <summary>
    /// Processes the final response to a session refresh request the local side sent (RFC 4028 sections 7.2 and 7.3). A
    /// 2xx with Session-Expires starts or restarts the timer with its interval (at least 90 s) and refresher (absent:
    /// <c>uac</c>, <c>pjua/sip_timer.c:948-960</c>). A 2xx without Session-Expires turns the timer off, unless the request
    /// carried Session-Expires in <see cref="SipSessionTimerMode.Required"/>: then the local side refreshes with its own
    /// interval (RFC 4028 section 7.2). A 422 raises Min-SE (and the interval) to its Min-SE and asks for
    /// a retry, unless it has no Min-SE or answers the retry of a previous 422 (<c>pjua/sip_timer.c:772-831</c>).
    /// </summary>
    /// <param name="request">The request as sent.</param>
    /// <param name="response">Its final response.</param>
    public SipSessionTimerUacAction OnResponse(SipRequest request, SipResponse response)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(response);
        if (Options.Mode == SipSessionTimerMode.Off || !IsSessionRefreshMethod(request.Method) || response.IsProvisional)
        {
            return SipSessionTimerUacAction.None;
        }

        ObservePeer(response);
        if (response.StatusCode == 422)
        {
            if (!response.Headers.TryGet(SipHeaderFields.MinSE, out SipMinSE? minSE))
            {
                SipSessionTimerLog.MissingMinSE(Logger, response.CallId);
                return SipSessionTimerUacAction.Failed;
            }

            uint cseq = response.CSeq.Number;
            if (last422CSeq is { } previous && cseq == previous + 1)
            {
                // The retry of a 422 got another 422: stop the loop (pjua/sip_timer.c:786-800).
                return SipSessionTimerUacAction.Failed;
            }

            last422CSeq = cseq;
            RaiseMinSE(Math.Max(minSE.Seconds, AbsoluteMinimumSeconds));
            if (Active && Interval < MinSE)
            {
                Interval = MinSE;
            }

            return SipSessionTimerUacAction.Retry;
        }

        if (!response.IsSuccess)
        {
            return SipSessionTimerUacAction.None;
        }

        SipSessionExpires? se = null;
        if (response.Headers.Contains(SipHeaderNames.SessionExpires) &&
            !response.Headers.TryGet(SipHeaderFields.SessionExpires, out se))
        {
            SipSessionTimerLog.MalformedSessionExpires(Logger, response.CallId, response.StatusCode);
        }

        if (se is null)
        {
            if (Options.Mode == SipSessionTimerMode.Required &&
                request.Headers.TryGet(SipHeaderFields.SessionExpires, out SipSessionExpires? sent))
            {
                Start(Math.Max(sent.DeltaSeconds, AbsoluteMinimumSeconds), SipSessionRefresher.Uac, SipRole.Uac);
                return SipSessionTimerUacAction.Started;
            }

            bool wasActive = Active;
            Stop();
            return wasActive ? SipSessionTimerUacAction.Stopped : SipSessionTimerUacAction.None;
        }

        Start(Math.Max(se.DeltaSeconds, AbsoluteMinimumSeconds), se.Refresher ?? SipSessionRefresher.Uac, SipRole.Uac);
        return SipSessionTimerUacAction.Started;
    }

    /// <summary>
    /// Decides the session timer part of the answer to a session refresh request the local side received (RFC 4028 section
    /// 9; <c>pjua/sip_timer.c:1040-1175</c>). The request's Min-SE is remembered for later refresh requests (section 7.4).
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item><see cref="SipSessionTimerMode.Off"/>: no timer (Require: timer is the core's 420).</item>
    /// <item><see cref="SipSessionTimerMode.Required"/> and the peer does not support timers: 421 with <c>Require: timer</c>.</item>
    /// <item>A malformed Session-Expires or Min-SE: 400.</item>
    /// <item>Session-Expires below the threshold (the larger of the local Min-SE and the request's): 422 with that Min-SE when
    /// the peer supports timers (RFC 4028 section 9 allows 422 only then); otherwise the request is accepted with the
    /// threshold as interval and the local side refreshing, since a peer that does not understand 422 would fail the call
    /// (the same reasoning RFC 4028 section 8.1 gives proxies).</item>
    /// <item>Session-Expires present: accepted with its interval (reduced to the configured one in Request/Required, never
    /// below the threshold) and refresher: the request's when the peer supports timers, <c>uas</c> when it does not (table
    /// 2), else the current roles when a timer runs (<c>pjua/sip_timer.c:1131-1146</c>), else
    /// <see cref="SipSessionTimerOptions.PreferredRefresher"/>.</item>
    /// <item>No Session-Expires: in Request/Required, a timer with the configured interval (refresher as above, <c>uas</c>
    /// for a peer without timers); in Supported, none.</item>
    /// </list>
    /// The 2xx carries <c>Require: timer</c> when the refresher is <c>uac</c> (MUST) or the peer supports timers (SHOULD).
    /// </remarks>
    public SipSessionTimerUasDecision EvaluateRequest(SipRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (Options.Mode == SipSessionTimerMode.Off || !IsSessionRefreshMethod(request.Method))
        {
            return SipSessionTimerUasDecision.NoTimer;
        }

        bool peerSupports = SipExtensionHeaders.HasOptionTag(request, SipHeaderFields.Supported, OptionTag) ||
                            SipExtensionHeaders.HasOptionTag(request, SipHeaderFields.Require, OptionTag);
        ObservePeer(request);
        if (Options.Mode == SipSessionTimerMode.Required && !peerSupports)
        {
            return new SipSessionTimerUasDecision(421, 0, default, false, 0);
        }

        SipSessionExpires? se = null;
        if (request.Headers.Contains(SipHeaderNames.SessionExpires) &&
            (request.Headers.CountOf(SipHeaderNames.SessionExpires) != 1 || !request.Headers.TryGet(SipHeaderFields.SessionExpires, out se)))
        {
            return new SipSessionTimerUasDecision(400, 0, default, false, 0);
        }

        uint requestMinSE = AbsoluteMinimumSeconds;
        if (request.Headers.Contains(SipHeaderNames.MinSE))
        {
            if (!request.Headers.TryGet(SipHeaderFields.MinSE, out SipMinSE? minSE))
            {
                return new SipSessionTimerUasDecision(400, 0, default, false, 0);
            }

            requestMinSE = Math.Max(minSE.Seconds, AbsoluteMinimumSeconds);
            RaiseMinSE(requestMinSE);
        }

        uint threshold = Math.Max(Options.MinSESeconds, requestMinSE);
        uint interval;
        SipSessionRefresher refresher;
        if (se is not null)
        {
            if (se.DeltaSeconds < threshold)
            {
                if (peerSupports)
                {
                    return new SipSessionTimerUasDecision(422, 0, default, false, threshold);
                }

                interval = threshold;
            }
            else
            {
                interval = se.DeltaSeconds;
                if (Options.Mode >= SipSessionTimerMode.Request && interval > Options.SessionExpiresSeconds)
                {
                    interval = Math.Max(Options.SessionExpiresSeconds, threshold);
                }
            }

            refresher = !peerSupports
                ? SipSessionRefresher.Uas
                : se.Refresher ?? ChooseRefresher();
        }
        else if (Options.Mode >= SipSessionTimerMode.Request)
        {
            interval = Math.Max(Options.SessionExpiresSeconds, threshold);
            refresher = peerSupports ? ChooseRefresher() : SipSessionRefresher.Uas;
        }
        else
        {
            return SipSessionTimerUasDecision.NoTimer;
        }

        bool requireTimer = refresher == SipSessionRefresher.Uac || peerSupports;
        return new SipSessionTimerUasDecision(0, interval, refresher, requireTimer, 0);
    }

    /// <summary>
    /// Adds the session timer headers to a response the local side sends to a session refresh request: for a 2xx with a
    /// timer, Session-Expires with the refresher and (per the decision) <c>Require: timer</c>; for a 422, Min-SE (RFC 4028
    /// section 6: MUST); for a 421, <c>Require: timer</c>. Every 2xx and 422 lists <c>timer</c> in Supported.
    /// </summary>
    public void DecorateResponse(SipResponse response, SipSessionTimerUasDecision decision)
    {
        ArgumentNullException.ThrowIfNull(response);
        if (Options.Mode == SipSessionTimerMode.Off)
        {
            return;
        }

        switch (response.StatusCode)
        {
            case >= 200 and < 300:
                SipExtensionHeaders.AddOptionTag(response.Headers, SipHeaderNames.Supported, OptionTag);
                response.Headers.Remove(SipHeaderNames.SessionExpires);
                if (decision.HasTimer)
                {
                    response.Headers.Set(SipHeaderFields.SessionExpires, new SipSessionExpires(decision.Interval, decision.Refresher));
                    if (decision.RequireTimer)
                    {
                        SipExtensionHeaders.AddOptionTag(response.Headers, SipHeaderNames.Require, OptionTag);
                    }
                }

                break;
            case 422:
                SipExtensionHeaders.AddOptionTag(response.Headers, SipHeaderNames.Supported, OptionTag);
                response.Headers.Set(SipHeaderFields.MinSE, new SipMinSE(decision.MinSE != 0 ? decision.MinSE : Math.Max(Options.MinSESeconds, MinSE)));
                break;
            case 421:
                SipExtensionHeaders.AddOptionTag(response.Headers, SipHeaderNames.Require, OptionTag);
                break;
        }
    }

    /// <summary>
    /// Applies an accepted decision once its 2xx was sent (RFC 4028 section 9: the session expiration counts from the 2xx's
    /// transmission): the timer starts or restarts, or stops when the 2xx carried no Session-Expires.
    /// </summary>
    /// <returns>Whether a timer runs afterwards.</returns>
    public bool ApplySentResponse(SipSessionTimerUasDecision decision)
    {
        if (Options.Mode == SipSessionTimerMode.Off || decision.Status != 0)
        {
            return Active;
        }

        if (decision.HasTimer)
        {
            Start(decision.Interval, decision.Refresher, SipRole.Uas);
        }
        else
        {
            Stop();
        }

        return Active;
    }

    /// <summary>Stops the timer (the session ended, or a 2xx turned it off).</summary>
    public void Stop() => Active = false;

    /// <summary>Formats the state for traces.</summary>
    public override string ToString() =>
        Active
            ? string.Create(CultureInfo.InvariantCulture, $"active {Interval}s refresher={Refresher} role={TransactionRole} local={IsLocalRefresher} min-se={MinSE}")
            : string.Create(CultureInfo.InvariantCulture, $"inactive min-se={MinSE}");

    private static bool IsLocal(SipSessionRefresher refresher, SipRole role) =>
        (refresher == SipSessionRefresher.Uac && role == SipRole.Uac) ||
        (refresher == SipSessionRefresher.Uas && role == SipRole.Uas);

    private SipSessionRefresher ChooseRefresher()
    {
        if (Active)
        {
            // Keep who refreshes; this side is now the UAS of the transaction (pjua/sip_timer.c:1131-1146).
            return IsLocalRefresher ? SipSessionRefresher.Uas : SipSessionRefresher.Uac;
        }

        return Options.PreferredRefresher;
    }

    private void Start(uint interval, SipSessionRefresher refresher, SipRole role)
    {
        Interval = interval;
        Refresher = refresher;
        TransactionRole = role;
        Active = true;
    }

    private void RaiseMinSE(uint value)
    {
        minSEKnown = true;
        if (value > MinSE)
        {
            MinSE = value;
        }
    }
}

/// <summary>The RFC 4028 session extension's factory.</summary>
internal sealed class SipSessionTimerExtensionFactory : ISipSessionExtensionFactory
{
    private static readonly IReadOnlyList<string> Tags = [SipSessionTimerNegotiator.OptionTag];

    /// <summary>Creates the factory.</summary>
    /// <exception cref="ArgumentException">The options are invalid.</exception>
    public SipSessionTimerExtensionFactory(SipSessionTimerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        Options = options;
    }

    /// <summary>Gets the options.</summary>
    public SipSessionTimerOptions Options { get; }

    /// <inheritdoc />
    public IReadOnlyList<string> OptionTags => Options.Mode == SipSessionTimerMode.Off ? [] : Tags;

    /// <inheritdoc />
    public IReadOnlyList<SipMethod> Methods => [];

    /// <inheritdoc />
    public SipExtensionRejection? ValidateIncomingInvite(SipRequest invite)
    {
        ArgumentNullException.ThrowIfNull(invite);
        if (Options.Mode == SipSessionTimerMode.Off)
        {
            return null;
        }

        var negotiator = new SipSessionTimerNegotiator(Options);
        SipSessionTimerUasDecision decision = negotiator.EvaluateRequest(invite);
        return decision.Status == 0
            ? null
            : new SipExtensionRejection(decision.Status, decision.Status == 400 ? "Invalid Session-Expires or Min-SE" : null, response => negotiator.DecorateResponse(response, decision));
    }

    /// <inheritdoc />
    public ISipSessionExtension? Create(ISipSessionExtensionContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return Options.Mode == SipSessionTimerMode.Off ? null : new SipSessionTimerExtension(context, Options);
    }
}

/// <summary>
/// The per-session part of RFC 4028: negotiation through <see cref="SipSessionTimerNegotiator"/> on
/// every session refresh request and its 2xx in both roles, 422 handling (retry with the raised interval through the
/// session), the refresher's refresh at half the interval (UPDATE without body when the peer allows UPDATE, else re-INVITE
/// with the unchanged description, <see cref="SipOfferKind.SessionRefresh"/>), the refresher's expiry guard, and the
/// refreshee's BYE before expiry.
/// </summary>
/// <remarks>
/// <para>
/// Refresh failures (<c>pjua/sip_timer.c:975-1038</c>): a refresh blocked by an outstanding offer or a session that is not
/// confirmed waits <see cref="SipSessionTimerOptions.BlockedRefreshRetryDelay"/>; 491 (after the session's own glare
/// retries) and 500 retry after that delay too; 503 retries once after
/// <see cref="SipSessionTimerOptions.ServiceUnavailableRetryDelay"/>; an UPDATE refresh rejected otherwise falls back to
/// re-INVITE at once (pjsip retries with a body instead, <c>pjua/sip_timer.c:1003-1018</c>); 481 and 408 end the session
/// in the session layer. Whatever happens, the expiry guard ends the session at the interval: only a
/// 2xx extends it (RFC 4028 section 10), and RFC 4028 section 10 asks not to retry the same error forever.
/// </para>
/// <para>All state runs on the session's executor; refreshes run detached and report back to it.</para>
/// </remarks>
internal sealed class SipSessionTimerExtension : ISipSessionExtension
{
    private readonly ISipSessionExtensionContext context;
    private readonly SipSessionTimerNegotiator negotiator;
    private readonly Dictionary<ISipServerTransaction, SipSessionTimerUasDecision> pending = new(ReferenceEqualityComparer.Instance);
    private SipDialog? initialDialog;
    private ITimer? refreshTimer;
    private ITimer? expiryTimer;
    private bool serviceUnavailableRetried;
    private bool refreshing;
    private bool terminated;

    public SipSessionTimerExtension(ISipSessionExtensionContext context, SipSessionTimerOptions options)
    {
        this.context = context;
        negotiator = new SipSessionTimerNegotiator(options) { Logger = context.Host.SessionTimerLogger };
        if (context.Role == SipRole.Uas && context.InviteTransaction is { } invite)
        {
            // The INVITE passed ValidateIncomingInvite; its decision applies when the 2xx goes out.
            SipSessionTimerUasDecision decision = negotiator.EvaluateRequest(context.InitialRequest);
            if (decision.Status == 0)
            {
                pending[invite] = decision;
            }
        }
    }

    /// <summary>Gets the negotiation state.</summary>
    internal SipSessionTimerNegotiator Negotiator => negotiator;

    /// <inheritdoc />
    public void OnSendingRequest(SipRequest request, SipSessionRequestKind kind, SipDialog? dialog)
    {
        if (kind != SipSessionRequestKind.Ack)
        {
            negotiator.DecorateRequest(request);
        }
    }

    /// <inheritdoc />
    public ValueTask<SipResponseVerdict> OnResponseAsync(SipSessionResponse response, CancellationToken cancellationToken)
    {
        if (terminated || response.Kind is not (SipSessionRequestKind.InitialInvite or SipSessionRequestKind.Reinvite or SipSessionRequestKind.Update) ||
            response.Response.IsProvisional)
        {
            return ValueTask.FromResult(SipResponseVerdict.Continue);
        }

        if (response.Kind == SipSessionRequestKind.InitialInvite && response.Response.IsSuccess)
        {
            // The timer belongs to the dialog the first 2xx confirmed; other forks' 2xx are acknowledged and ended (decision 24).
            if (initialDialog is not null)
            {
                return ValueTask.FromResult(SipResponseVerdict.Continue);
            }

            initialDialog = response.Dialog;
        }

        switch (negotiator.OnResponse(response.Request, response.Response))
        {
            case SipSessionTimerUacAction.Retry:
                return ValueTask.FromResult(SipResponseVerdict.Retry(negotiator.DecorateRequest));
            case SipSessionTimerUacAction.Started:
                Arm();
                if (response.Kind != SipSessionRequestKind.InitialInvite)
                {
                    context.PostEvent(new SipSessionEvent.SessionRefreshed(TimeSpan.FromSeconds(negotiator.Interval)));
                }

                break;
            case SipSessionTimerUacAction.Stopped:
                Disarm();
                break;
        }

        return ValueTask.FromResult(SipResponseVerdict.Continue);
    }

    /// <inheritdoc />
    public ValueTask OnReliableProvisionalAsync(SipDialog dialog, SipResponse response, SipBody? answer, CancellationToken cancellationToken) =>
        ValueTask.CompletedTask;

    /// <inheritdoc />
    public async ValueTask<bool> OnRequestAsync(SipDialog dialog, ISipServerTransaction transaction, CancellationToken cancellationToken)
    {
        SipRequest request = transaction.Request;
        if (terminated || !SipSessionTimerNegotiator.IsSessionRefreshMethod(request.Method))
        {
            return false;
        }

        SipSessionTimerUasDecision decision = negotiator.EvaluateRequest(request);
        if (decision.Status != 0)
        {
            SipResponse response = transaction.CreateResponse(decision.Status, decision.Status == 400 ? "Invalid Session-Expires or Min-SE" : null);
            negotiator.DecorateResponse(response, decision);
            await context.SendResponseAsync(dialog, transaction, response, cancellationToken).ConfigureAwait(false);
            return true;
        }

        pending[transaction] = decision;
        return false;
    }

    /// <inheritdoc />
    public bool SendsReliably(int statusCode, bool requested) => false;

    /// <inheritdoc />
    public ValueTask<bool> OnSendingResponseAsync(SipSessionOutgoingResponse response, CancellationToken cancellationToken)
    {
        SipResponse message = response.Response;
        if (message.IsProvisional || !pending.Remove(response.Transaction, out SipSessionTimerUasDecision decision))
        {
            return ValueTask.FromResult(false);
        }

        if (!message.IsSuccess || terminated)
        {
            return ValueTask.FromResult(false);
        }

        negotiator.DecorateResponse(message, decision);
        if (negotiator.ApplySentResponse(decision))
        {
            Arm();
            if (response.Kind != SipSessionRequestKind.InitialInvite)
            {
                context.PostEvent(new SipSessionEvent.SessionRefreshed(TimeSpan.FromSeconds(negotiator.Interval)));
            }
        }
        else
        {
            Disarm();
        }

        return ValueTask.FromResult(false);
    }

    /// <inheritdoc />
    public ValueTask BeforeFinalResponseAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

    /// <inheritdoc />
    public void OnStateChanged(SipInviteSessionState state)
    {
    }

    /// <inheritdoc />
    public void OnTerminated(SipSessionTermination termination)
    {
        terminated = true;
        negotiator.Stop();
        pending.Clear();
        refreshTimer?.Dispose();
        expiryTimer?.Dispose();
        refreshTimer = null;
        expiryTimer = null;
    }

    private void Arm()
    {
        if (terminated)
        {
            return;
        }

        serviceUnavailableRetried = false;
        if (negotiator.IsLocalRefresher)
        {
            Schedule(ref refreshTimer, negotiator.RefreshDelay, OnRefreshDueAsync);
            Schedule(ref expiryTimer, negotiator.ExpirationDelay, OnExpiredAsync);
        }
        else
        {
            refreshTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            Schedule(ref expiryTimer, negotiator.RefresheeDelay, OnExpiredAsync);
        }
    }

    private void Disarm()
    {
        refreshTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        expiryTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    private void Schedule(ref ITimer? timer, TimeSpan due, Func<CancellationToken, ValueTask> callback)
    {
        try
        {
            timer ??= context.Executor.CreateTimer(callback);
            timer.Change(due, Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException)
        {
            // The session's executor is gone.
        }
    }

    private ValueTask OnExpiredAsync(CancellationToken cancellationToken)
    {
        if (terminated || !negotiator.Active)
        {
            return ValueTask.CompletedTask;
        }

        // RFC 4028 section 10: BYE with the reason design section 8.9 gives.
        Disarm();
        SipSessionTimerLog.SessionExpired(context.Host.SessionTimerLogger, context.Dialog?.Id, negotiator.ToString());
        Task ending = context.EndAsync(SipSessionEndCause.SessionExpired, 408, new SipReason("SIP", 408, "session expired"));
        _ = ending.ContinueWith(
            static (task, state) => SipSessionTimerLog.EndFailed((ILogger)state!, task.Exception!.GetBaseException()),
            context.Host.SessionTimerLogger,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return ValueTask.CompletedTask;
    }

    private ValueTask OnRefreshDueAsync(CancellationToken cancellationToken)
    {
        if (terminated || !negotiator.IsLocalRefresher || refreshing)
        {
            return ValueTask.CompletedTask;
        }

        SipDialog? dialog = context.Dialog;
        if (dialog is null || context.State != SipInviteSessionState.Confirmed || context.GetOfferAnswerPhase(dialog) != SipOfferAnswerPhase.Stable)
        {
            // Another exchange is in progress (pjua/sip_timer.c:366-392): try again shortly.
            Schedule(ref refreshTimer, negotiator.Options.BlockedRefreshRetryDelay, OnRefreshDueAsync);
            return ValueTask.CompletedTask;
        }

        bool update = negotiator.RefreshWithUpdate;
        var options = new SipModifyOptions
        {
            Method = update ? SipModifyMethod.Update : SipModifyMethod.Reinvite,
            WithOffer = !update
        };
        refreshing = true;
        context.RunDetached(async token =>
        {
            SipModifyOutcome outcome;
            try
            {
                outcome = await context.ModifyAsync(options, SipOfferKind.SessionRefresh, token).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is OperationCanceledException or SipSessionException or ObjectDisposedException)
            {
                outcome = new SipModifyOutcome(SipModifyOutcomeKind.Terminated, null);
            }

            await context.Executor.InvokeAsync(
                _ =>
                {
                    OnRefreshOutcome(outcome, update);
                    return ValueTask.CompletedTask;
                },
                CancellationToken.None).ConfigureAwait(false);
        });
        return ValueTask.CompletedTask;
    }

    private void OnRefreshOutcome(SipModifyOutcome outcome, bool update)
    {
        refreshing = false;
        if (terminated || outcome.Kind != SipModifyOutcomeKind.Rejected || !negotiator.Active)
        {
            // Accepted: the 2xx already restarted the timer (OnResponseAsync). Terminated: nothing is left to refresh.
            return;
        }

        int status = outcome.StatusCode;
        switch (status)
        {
            case 503 when !serviceUnavailableRetried:
                serviceUnavailableRetried = true;
                Schedule(ref refreshTimer, negotiator.Options.ServiceUnavailableRetryDelay, OnRefreshDueAsync);
                break;
            case 491 or 500 or 487 or 0:
                Schedule(ref refreshTimer, negotiator.Options.BlockedRefreshRetryDelay, OnRefreshDueAsync);
                break;
            case >= 400 when update && status != 422:
                // The peer would not take a body-less UPDATE: refresh with re-INVITE from now on.
                negotiator.PreferReinvite = true;
                Schedule(ref refreshTimer, TimeSpan.Zero, OnRefreshDueAsync);
                break;
            default:
                SipSessionTimerLog.RefreshRejected(context.Host.SessionTimerLogger, context.Dialog?.Id, status);
                break;
        }
    }
}

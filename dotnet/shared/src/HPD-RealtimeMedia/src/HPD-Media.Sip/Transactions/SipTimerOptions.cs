#nullable enable

namespace HPD.Media.Sip;

/// <summary>
/// The transaction timer base values (RFC 3261 section 17 and table 4, RFC 6026) and the stack deadlines derived from
/// them. Every timer of a transaction is computed from the options the transaction layer holds when the transaction is
/// created, so changing them affects the transactions created afterwards.
/// </summary>
/// <remarks>
/// <para>
/// Derived values (RFC 3261 table 4, RFC 6026 section 8.11):
/// </para>
/// <list type="table">
/// <listheader><term>Timer</term><description>Value</description></listheader>
/// <item><term>A</term><description><see cref="T1"/>, doubling without a cap; INVITE client, unreliable transports only.</description></item>
/// <item><term>B</term><description>64·<see cref="T1"/>; INVITE client until any response.</description></item>
/// <item><term>D</term><description>At least 32 s and at least 64·<see cref="T1"/> on unreliable transports, 0 on reliable ones.</description></item>
/// <item><term>E</term><description><see cref="T1"/>, doubling up to <see cref="T2"/>, <see cref="T2"/> after a provisional; non-INVITE client, unreliable only.</description></item>
/// <item><term>F</term><description>64·<see cref="T1"/>; non-INVITE client.</description></item>
/// <item><term>G</term><description><see cref="T1"/>, doubling up to <see cref="T2"/>; INVITE server non-2xx final, unreliable only.</description></item>
/// <item><term>H</term><description>64·<see cref="T1"/>; INVITE server waiting for the ACK of a non-2xx final.</description></item>
/// <item><term>I</term><description><see cref="T4"/> on unreliable transports, 0 on reliable ones; INVITE server Confirmed.</description></item>
/// <item><term>J</term><description>64·<see cref="T1"/> on unreliable transports, 0 on reliable ones; non-INVITE server Completed.</description></item>
/// <item><term>K</term><description><see cref="T4"/> on unreliable transports, 0 on reliable ones; non-INVITE client Completed.</description></item>
/// <item><term>L</term><description>64·<see cref="T1"/>; INVITE server Accepted (RFC 6026).</description></item>
/// <item><term>M</term><description>64·<see cref="T1"/>; INVITE client Accepted (RFC 6026).</description></item>
/// </list>
/// </remarks>
public sealed record SipTimerOptions
{
    /// <summary>The minimum Timer D on unreliable transports (RFC 3261 section 17.1.1.2: "at least 32 seconds").</summary>
    public static readonly TimeSpan MinimumTimerD = TimeSpan.FromSeconds(32);

    /// <summary>Gets the round-trip time estimate T1 (RFC 3261 section 17.1.1.1). Default 500 ms.</summary>
    public TimeSpan T1 { get; init; } = TimeSpan.FromMilliseconds(500);

    /// <summary>Gets T2, the longest retransmission interval of non-INVITE requests and INVITE responses. Default 4 s.</summary>
    public TimeSpan T2 { get; init; } = TimeSpan.FromSeconds(4);

    /// <summary>Gets T4, the longest time a message stays in the network. Default 5 s.</summary>
    public TimeSpan T4 { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Gets how long an INVITE waits for any response from one resolved target before the next target is tried (RFC 3263
    /// section 4.3; typical for SBC pools that answer within milliseconds or never), or null to wait for Timer B. On the
    /// last target the transaction then ends with a timeout.
    /// </summary>
    public TimeSpan? InviteFailoverTimeout { get; init; }

    /// <summary>
    /// Gets how often an INVITE server transaction re-sends its last non-100 provisional response while the transaction
    /// user has not answered (RFC 3261 section 13.3.1.1: "every minute", so proxies do not give up on Timer C). Default 1 minute.
    /// </summary>
    public TimeSpan ProvisionalRefreshInterval { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Gets how long a non-INVITE request may wait for the transaction user's final response before the stack answers 500
    /// with <c>Retry-After: 5</c> itself, so the peer is not left to its Timer F. The stack answers at the earlier of this
    /// value and 60·<see cref="T1"/> (two seconds before the peer's Timer F at the default T1). Default 30 s.
    /// </summary>
    public TimeSpan NonInviteHandlerDeadline { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Gets the initial Timer A interval: <see cref="T1"/>.</summary>
    public TimeSpan TimerA => T1;

    /// <summary>Gets Timer B: 64·<see cref="T1"/>.</summary>
    public TimeSpan TimerB => T1 * 64;

    /// <summary>Gets the initial Timer E interval: <see cref="T1"/>.</summary>
    public TimeSpan TimerE => T1;

    /// <summary>Gets Timer F: 64·<see cref="T1"/>.</summary>
    public TimeSpan TimerF => T1 * 64;

    /// <summary>Gets the initial Timer G interval: <see cref="T1"/>.</summary>
    public TimeSpan TimerG => T1;

    /// <summary>Gets Timer H: 64·<see cref="T1"/>.</summary>
    public TimeSpan TimerH => T1 * 64;

    /// <summary>Gets Timer L: 64·<see cref="T1"/> (RFC 6026 section 8.7).</summary>
    public TimeSpan TimerL => T1 * 64;

    /// <summary>Gets Timer M: 64·<see cref="T1"/> (RFC 6026 section 8.4).</summary>
    public TimeSpan TimerM => T1 * 64;

    /// <summary>
    /// Gets the deadline after which the stack answers an unanswered non-INVITE request: the earlier of
    /// <see cref="NonInviteHandlerDeadline"/> and 60·<see cref="T1"/>.
    /// </summary>
    public TimeSpan EffectiveNonInviteHandlerDeadline => NonInviteHandlerDeadline < T1 * 60 ? NonInviteHandlerDeadline : T1 * 60;

    /// <summary>
    /// Gets Timer D: 0 on reliable transports; otherwise the larger of 32 s and 64·<see cref="T1"/>, so the client keeps
    /// absorbing final responses for as long as a server with the same T1 retransmits them (Timer H).
    /// </summary>
    public TimeSpan TimerD(bool reliable) => reliable ? TimeSpan.Zero : (TimerH > MinimumTimerD ? TimerH : MinimumTimerD);

    /// <summary>Gets Timer I: 0 on reliable transports, otherwise <see cref="T4"/>.</summary>
    public TimeSpan TimerI(bool reliable) => reliable ? TimeSpan.Zero : T4;

    /// <summary>Gets Timer J: 0 on reliable transports, otherwise 64·<see cref="T1"/>.</summary>
    public TimeSpan TimerJ(bool reliable) => reliable ? TimeSpan.Zero : T1 * 64;

    /// <summary>Gets Timer K: 0 on reliable transports, otherwise <see cref="T4"/>.</summary>
    public TimeSpan TimerK(bool reliable) => reliable ? TimeSpan.Zero : T4;

    /// <summary>Gets the next Timer A interval after <paramref name="current"/>: doubled, without a cap (RFC 3261 section 17.1.1.2).</summary>
    public TimeSpan NextTimerA(TimeSpan current) => current * 2;

    /// <summary>Gets the next Timer E or Timer G interval after <paramref name="current"/>: doubled, capped at <see cref="T2"/>.</summary>
    public TimeSpan NextCapped(TimeSpan current)
    {
        TimeSpan doubled = current * 2;
        return doubled < T2 ? doubled : T2;
    }

    /// <summary>Throws when a value is out of range: T1 must be positive, T2 at least T1, T4 positive, the deadlines positive.</summary>
    /// <exception cref="ArgumentOutOfRangeException">A value is out of range.</exception>
    public void Validate()
    {
        if (T1 <= TimeSpan.Zero || T1 > TimeSpan.FromMinutes(1))
        {
            throw new ArgumentOutOfRangeException(nameof(T1), T1, "T1 must be positive and at most one minute.");
        }

        if (T2 < T1)
        {
            throw new ArgumentOutOfRangeException(nameof(T2), T2, "T2 must be at least T1.");
        }

        if (T4 <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(T4), T4, "T4 must be positive.");
        }

        if (InviteFailoverTimeout is { } failover && (failover <= TimeSpan.Zero || failover > TimerB))
        {
            throw new ArgumentOutOfRangeException(nameof(InviteFailoverTimeout), failover, "The INVITE failover timeout must be positive and at most Timer B (64·T1).");
        }

        if (ProvisionalRefreshInterval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(ProvisionalRefreshInterval), ProvisionalRefreshInterval, "The provisional refresh interval must be positive.");
        }

        if (NonInviteHandlerDeadline <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(NonInviteHandlerDeadline), NonInviteHandlerDeadline, "The non-INVITE handler deadline must be positive.");
        }
    }
}

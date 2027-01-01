#nullable enable

namespace HPD.Media.RtpTransport;

/// <summary>
/// The one RTCP account of a transport (design section 3.8): the timing state that regular reports, early feedback and
/// reduced-size packets all charge, behind one small leaf lock so that the scheduler and the receive-feedback component can both use
/// it without holding each other's locks.
/// </summary>
/// <remarks>
/// <para>
/// <b>Lock order.</b> The lock is a leaf: it is taken while <c>scheduler.gate</c> or <c>feedbackGate</c> is held and calls out to nothing.
/// </para>
/// <para>
/// <b>Early feedback</b> follows RFC 4585 section 3.5.2 with <c>T_dither_max = 0</c> (point to point, section 3.4): feedback is sent at once
/// while <c>allow_early</c> holds; an early packet sets it false, moves <c>tn</c> to <c>tp + 2 * T_rr</c> and sets it again when the AVPF timer
/// next expires; what arrives while it is false waits for that expiry (stored, never dropped, section 3.5.2 step 3a). <c>T_rr</c> is the AVPF
/// timer's interval: the RFC 3550 interval with a minimum of 0 (sections 3.5.1 and 3.5.3), which the RTCP bandwidth (5% of the larger of
/// the session bandwidth, the target rate and the received rate) and the average packet size set, for the two ends of the path: how many
/// streams each has does not count, as one packet serves them all. The regular reports keep their own clock, the RFC 3550
/// timer with <see cref="RtpRtcpOptions.Interval"/> as the minimum interval between them (the role of <c>T_rr_interval</c>, never above 5 s,
/// RFC 8083 section 4.1); <c>trr-int</c> is not negotiated.
/// </para>
/// <para>
/// <b>Reduced size</b> (RFC 5506): regular reports are always compound (section 4); a reduced-size packet is early feedback only, never before
/// a compound packet was sent (section 4), and not once the delivery check has failed (section 4.2.1). <see cref="ReportNackRound"/> is that
/// check, with <see cref="OnPeerHeard"/>: <see cref="UnansweredRoundsToFallBack"/> consecutive NACK rounds that produced no retransmission, each
/// followed by proof that the peer got a report of ours sent after it, end reduced-size for the rest of the session.
/// </para>
/// </remarks>
internal sealed class RtpRtcpAccount
{
    /// <summary>RFC 5506 section 4.2.1: the consecutive unanswered NACK rounds that end reduced-size RTCP (design section 3.8).</summary>
    public const int UnansweredRoundsToFallBack = 3;

    private readonly object gate = new();
    private readonly RtpRtcpTiming timing;
    private bool compoundSent;
    private int unansweredRounds;
    private long? roundWaiting;
    private bool fallback;

    /// <summary>Creates the account.</summary>
    /// <param name="timing">The timing state; the account owns it from here: nothing else calls it.</param>
    public RtpRtcpAccount(RtpRtcpTiming timing) => this.timing = timing;

    /// <summary>Gets a value indicating whether the delivery check ended reduced-size RTCP for this session.</summary>
    public bool ReducedSizeFallback
    {
        get
        {
            lock (gate)
            {
                return fallback;
            }
        }
    }

    /// <summary>Gets a value indicating whether a compound RTCP packet was queued yet.</summary>
    public bool CompoundSent
    {
        get
        {
            lock (gate)
            {
                return compoundSent;
            }
        }
    }

    /// <summary>Gets the time the next regular report is due.</summary>
    public long NextDue
    {
        get
        {
            lock (gate)
            {
                return timing.NextDue;
            }
        }
    }

    /// <summary>Gets the time the AVPF timer next expires.</summary>
    public long EarlyNextDue
    {
        get
        {
            lock (gate)
            {
                return timing.EarlyNextDue;
            }
        }
    }

    /// <summary>Gets the session bandwidth the RTCP bandwidth is 5% of.</summary>
    public long SessionBandwidth
    {
        get
        {
            lock (gate)
            {
                return timing.SessionBandwidth;
            }
        }
    }

    /// <summary>Gets the average RTCP size in bytes.</summary>
    public double AverageSize
    {
        get
        {
            lock (gate)
            {
                return timing.AverageSize;
            }
        }
    }

    /// <summary>Gets the AVPF interval <c>T_rr</c> in timestamp ticks.</summary>
    public long EarlyInterval
    {
        get
        {
            lock (gate)
            {
                return timing.EarlyInterval;
            }
        }
    }

    /// <summary>Starts the timers at <paramref name="now"/>.</summary>
    public void Start(long now)
    {
        lock (gate)
        {
            timing.Start(now);
        }
    }

    /// <summary>Updates the group estimate the intervals scale with.</summary>
    public bool SetGroup(int members, int senders, bool weSent, long now)
    {
        lock (gate)
        {
            return timing.SetGroup(members, senders, weSent, now);
        }
    }

    /// <summary>A compound packet arrived (RFC 3550 section 6.3.3; RFC 4585 section 3.5.4).</summary>
    public void OnReceived(int size)
    {
        lock (gate)
        {
            timing.OnReceived(size);
        }
    }

    /// <summary>The regular timer expired: true when a report is to be sent now.</summary>
    public bool OnTimerExpired(long now)
    {
        lock (gate)
        {
            return timing.OnTimerExpired(now);
        }
    }

    /// <summary>A regular report of <paramref name="size"/> bytes was sent: it adds to the average size and ends the initial period.</summary>
    public void OnSent(int size)
    {
        lock (gate)
        {
            timing.OnSent(size);
            compoundSent = true;
        }
    }

    /// <summary>A compound packet was queued (a regular report, however it was triggered): reduced-size RTCP may follow it (RFC 5506 section 4).</summary>
    public void OnCompoundQueued()
    {
        lock (gate)
        {
            compoundSent = true;
        }
    }

    /// <summary>The participant timeout's basis (RFC 3550 section 6.3.5).</summary>
    public TimeSpan TimeoutBasis()
    {
        lock (gate)
        {
            return timing.TimeoutBasis();
        }
    }

    /// <summary>Raises the session bandwidth to the current target rate (design section 3.8); 0 or a lower value restores the configured one.</summary>
    public void SetBandwidth(long bitsPerSecond)
    {
        lock (gate)
        {
            timing.SetSessionBandwidth(bitsPerSecond);
        }
    }

    /// <summary>Raises the session bandwidth to the rate of the received media; a lower value restores the configured one and the target.</summary>
    public void SetReceivedBitrate(long bitsPerSecond)
    {
        lock (gate)
        {
            timing.SetReceivedBandwidth(bitsPerSecond);
        }
    }

    /// <summary>Whether early feedback may be sent at <paramref name="now"/> (RFC 4585 section 3.5.2 steps 3 and 4).</summary>
    public bool CanSendEarly(long now)
    {
        lock (gate)
        {
            return timing.AllowEarly(now);
        }
    }

    /// <summary>
    /// An early packet of <paramref name="size"/> bytes was queued (RFC 4585 section 3.5.2 step 6). <paramref name="compound"/> says it was
    /// a compound packet, which reduced-size RTCP needs before it starts.
    /// </summary>
    public void OnEarlySent(long now, int size, bool compound)
    {
        lock (gate)
        {
            timing.OnEarlySent(now, size);
            compoundSent |= compound;
        }
    }

    /// <summary>A further datagram of the same early slot, or a report a sender asked for between two regular ones: it adds to the average size and moves no timer.</summary>
    public void OnEarlyContinued(int size)
    {
        lock (gate)
        {
            timing.OnReceived(size);
        }
    }

    /// <summary>Whether an early packet goes out reduced-size: <paramref name="negotiated"/> by SDP, a compound sent before, and no fallback.</summary>
    public bool UseReducedSize(bool negotiated)
    {
        lock (gate)
        {
            return negotiated && compoundSent && !fallback;
        }
    }

    /// <summary>
    /// The delivery check of RFC 5506 section 4.2.1: a round of NACKs was answered by a retransmission, or had to be repeated. A repeated one
    /// waits for <see cref="OnPeerHeard"/>: on its own it says as little about reduced size as a path that is gone.
    /// </summary>
    /// <param name="retransmissionObserved">A retransmission arrived for the round's requests.</param>
    /// <param name="now">The time, in timestamp ticks.</param>
    public void ReportNackRound(bool retransmissionObserved, long now)
    {
        lock (gate)
        {
            if (retransmissionObserved)
            {
                unansweredRounds = 0;
                roundWaiting = null;
            }
            else
            {
                roundWaiting ??= now;
            }
        }
    }

    /// <summary>
    /// The peer reported on a compound report of ours. If that left after a round of NACKs that is still unanswered, the path carried
    /// our RTCP meanwhile, and the round counts. What waited counts once for each such report, so that the rounds of one short gap do not decide
    /// for the session.
    /// </summary>
    /// <param name="sentAt">When our report left, in timestamp ticks.</param>
    /// <returns>True when this ended reduced-size RTCP.</returns>
    public bool OnPeerHeard(long sentAt)
    {
        lock (gate)
        {
            if (fallback || roundWaiting is not { } since || sentAt <= since)
            {
                return false;
            }

            roundWaiting = null;
            fallback = ++unansweredRounds >= UnansweredRoundsToFallBack;
            return fallback;
        }
    }

    /// <summary>The path went silent: the rounds so far say nothing about the peer.</summary>
    public void ForgetNackRounds()
    {
        lock (gate)
        {
            unansweredRounds = 0;
            roundWaiting = null;
        }
    }
}

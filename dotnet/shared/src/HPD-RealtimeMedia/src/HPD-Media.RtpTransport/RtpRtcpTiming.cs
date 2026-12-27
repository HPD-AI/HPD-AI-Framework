#nullable enable

namespace HPD.Media.RtpTransport;

/// <summary>
/// The RTCP transmission timing of RFC 3550 sections 6.2 and 6.3: the calculated interval (6.3.1), the timer
/// reconsideration at expiry (6.3.6), and the reverse reconsideration when the group shrinks (6.3.4), with the reduced
/// minimum interval of section 6.2 and RFC 8834 section 4.1.
/// </summary>
/// <remarks>
/// Pure state and arithmetic on <see cref="TimeProvider"/> timestamp ticks and an injected random source, so it is
/// deterministic on fake time. Not thread-safe; <see cref="RtpRtcpScheduler"/> calls it under its lock.
/// </remarks>
internal sealed class RtpRtcpTiming
{
    /// <summary>RFC 3550 section 6.3.1 step 5: the constant <c>e - 3/2</c> that compensates for the reconsideration algorithm.</summary>
    internal const double ReconsiderationCompensation = 1.21828;

    /// <summary>RFC 3550 section 6.2: the fraction of the session bandwidth RTCP uses.</summary>
    internal const double RtcpBandwidthFraction = 0.05;

    /// <summary>RFC 3550 section 6.2: the fraction of the RTCP bandwidth data senders get.</summary>
    internal const double SenderBandwidthFraction = 0.25;

    /// <summary>RFC 3550 section 6.3.5: the timeout multiplier M.</summary>
    internal const int TimeoutMultiplier = 5;

    private readonly Func<double> random;
    private readonly double frequency;
    private readonly double fixedMinimumSeconds;
    private readonly double reducedMinimumSeconds;
    private readonly bool reduced;
    private readonly long configuredBandwidth;
    private double rtcpBytesPerSecond;
    private long targetBitrate;
    private long receivedBitrate;

    private long tp;
    private long tn;
    private int pmembers = 1;
    private int members = 1;
    private int senders;
    private bool weSent;
    private double averageSize;
    private bool initial = true;
    private long earlyTp;
    private long earlyTn;
    private bool allowEarly = true;

    public RtpRtcpTiming(RtpRtcpOptions options, long timestampFrequency, Func<double> random, int initialAverageSize)
    {
        this.random = random;
        frequency = timestampFrequency;
        fixedMinimumSeconds = options.Interval.TotalSeconds;
        reduced = options.ReducedMinimum;

        // RFC 3550 section 6.2: the recommended reduced minimum is 360 divided by the session bandwidth in kilobits per
        // second, in seconds; it never exceeds the fixed minimum.
        reducedMinimumSeconds = Math.Min(fixedMinimumSeconds, 360.0 / (options.SessionBandwidth / 1000.0));
        configuredBandwidth = options.SessionBandwidth;
        rtcpBytesPerSecond = options.SessionBandwidth * RtcpBandwidthFraction / 8.0;
        averageSize = initialAverageSize;
    }

    /// <summary>
    /// Gets the session bandwidth in bits per second the RTCP bandwidth is 5% of: the configured one, or the current target rate or the
    /// received rate when that is higher (design section 3.8).
    /// </summary>
    public long SessionBandwidth => (long)(rtcpBytesPerSecond * 8.0 / RtcpBandwidthFraction);

    /// <summary>Raises the session bandwidth to <paramref name="bitsPerSecond"/> when that exceeds the configured one; a lower value restores the configured one.</summary>
    /// <param name="bitsPerSecond">The current target rate, or 0 for none.</param>
    public void SetSessionBandwidth(long bitsPerSecond)
    {
        targetBitrate = bitsPerSecond;
        UpdateBandwidth();
    }

    /// <summary>
    /// Raises the session bandwidth to the rate of the media received when that exceeds the configured one and the target: an endpoint that mostly
    /// receives has no target that says how large its session is, and its feedback is a share of what it is feedback about.
    /// </summary>
    /// <param name="bitsPerSecond">The received media rate.</param>
    public void SetReceivedBandwidth(long bitsPerSecond)
    {
        receivedBitrate = bitsPerSecond;
        UpdateBandwidth();
    }

    private void UpdateBandwidth() =>
        rtcpBytesPerSecond = Math.Max(configuredBandwidth, Math.Max(targetBitrate, receivedBitrate)) * RtcpBandwidthFraction / 8.0;

    /// <summary>Gets the time the next report is due, in timestamp ticks.</summary>
    public long NextDue => tn;

    /// <summary>Gets the time of the last report, in timestamp ticks.</summary>
    public long LastSent => tp;

    /// <summary>Gets the average compound RTCP size in bytes.</summary>
    public double AverageSize => averageSize;

    /// <summary>Gets a value indicating whether no report was sent yet.</summary>
    public bool Initial => initial;

    /// <summary>Gets the estimated number of members the timer was last computed with.</summary>
    public int PreviousMembers => pmembers;

    /// <summary>RFC 3550 section 6.3.2: starts the session at <paramref name="now"/> and schedules the first report.</summary>
    public void Start(long now)
    {
        tp = now;
        tn = now + ToTicks(CalculatedInterval(randomize: true, forTimeout: false));
        earlyTp = now;
        earlyTn = now + Math.Max(1, ToTicks(CalculatedInterval(randomize: false, forTimeout: false, avpf: true)));
        allowEarly = true;
    }

    /// <summary>Gets the time the AVPF timer next expires, in timestamp ticks (the <c>tn</c> early feedback is scheduled against).</summary>
    public long EarlyNextDue => earlyTn;

    /// <summary>Gets the current AVPF interval <c>T_rr</c>, in timestamp ticks.</summary>
    public long EarlyInterval => earlyTn - earlyTp;

    /// <summary>
    /// RFC 4585 section 3.5.2 step 4: whether early feedback may be sent at <paramref name="now"/>. The AVPF interval is the deterministic
    /// calculated interval, without the randomization of RFC 3550 step 4: that spreads the members of a group, and a point-to-point
    /// session (<c>T_dither_max = 0</c>) has nothing to spread. The AVPF timer is the RFC 3550
    /// timer with the minimum interval 0 (sections 3.5.1 and 3.5.3 of RFC 4585): it expires every <c>T_rr</c>, which the RTCP bandwidth and the
    /// average packet size set. Each expiry, a regular transmission or its suppression, sets <c>allow_early</c> again.
    /// </summary>
    public bool AllowEarly(long now)
    {
        RollEarly(now);
        return allowEarly;
    }

    /// <summary>
    /// RFC 4585 section 3.5.2 step 6: an early packet of <paramref name="size"/> bytes is sent. It sets <c>allow_early</c> to false,
    /// moves <c>tn</c> to <c>tp + 2 * T_rr</c> and <c>tp</c> to the previous <c>tn</c>, and adds to the average size (section 3.5.4).
    /// </summary>
    public void OnEarlySent(long now, int size)
    {
        RollEarly(now);
        long trr = earlyTn - earlyTp;
        long previousTn = earlyTn;
        earlyTn = earlyTp + (2 * trr);
        earlyTp = previousTn;
        allowEarly = false;
        averageSize = (size / 16.0) + (15.0 / 16.0 * averageSize);
    }

    /// <summary>
    /// Undoes <see cref="OnEarlySent"/> when nothing was sent after all.
    /// </summary>
    public void RestoreEarly(long tpBefore, long tnBefore, bool allowBefore)
    {
        earlyTp = tpBefore;
        earlyTn = tnBefore;
        allowEarly = allowBefore;
    }

    /// <summary>Gets the AVPF state, for <see cref="RestoreEarly"/>.</summary>
    public (long Tp, long Tn, bool Allow) EarlyState => (earlyTp, earlyTn, allowEarly);

    private void RollEarly(long now)
    {
        if (now < earlyTn)
        {
            return;
        }

        // Every expiry sets allow_early again. After a long idle spell the timer restarts instead of counting every missed expiry.
        for (int guard = 0; earlyTn <= now; guard++)
        {
            if (guard >= 64)
            {
                earlyTp = now;
                earlyTn = now + Math.Max(1, ToTicks(CalculatedInterval(randomize: false, forTimeout: false, avpf: true)));
                break;
            }

            earlyTp = earlyTn;
            earlyTn += Math.Max(1, ToTicks(CalculatedInterval(randomize: false, forTimeout: false, avpf: true)));
        }

        allowEarly = true;
    }

    /// <summary>Updates the estimates of the group: members include this endpoint, senders include it when it sent recently.</summary>
    /// <returns>True when the group shrank and the reverse reconsideration moved the next report earlier.</returns>
    public bool SetGroup(int membersNow, int sendersNow, bool weSentNow, long now)
    {
        members = Math.Max(1, membersNow);
        senders = Math.Max(0, sendersNow);
        weSent = weSentNow;
        if (members < pmembers)
        {
            // RFC 3550 section 6.3.4, reverse reconsideration.
            double ratio = (double)members / pmembers;
            tn = now + (long)(ratio * (tn - now));
            tp = now - (long)(ratio * (now - tp));
            pmembers = members;
            return true;
        }

        return false;
    }

    /// <summary>RFC 3550 section 6.3.3: a compound packet arrived; it adds to the average size.</summary>
    public void OnReceived(int size) => averageSize = (size / 16.0) + (15.0 / 16.0 * averageSize);

    /// <summary>
    /// RFC 3550 section 6.3.6: the transmission timer expired at <paramref name="now"/>. Returns true when a report is to be
    /// sent now (and schedules the next); false when the reconsidered interval says to wait (and reschedules).
    /// </summary>
    public bool OnTimerExpired(long now)
    {
        long interval = ToTicks(CalculatedInterval(randomize: true, forTimeout: false));
        bool send;
        if (tp + interval <= now)
        {
            send = true;
            tp = now;
            tn = now + ToTicks(CalculatedInterval(randomize: true, forTimeout: false));
        }
        else
        {
            send = false;
            tn = tp + interval;
        }

        pmembers = members;
        return send;
    }

    /// <summary>RFC 3550 section 6.3.6: a report of <paramref name="size"/> bytes was sent; it adds to the average size and ends the initial period.</summary>
    public void OnSent(int size)
    {
        initial = false;
        averageSize = (size / 16.0) + (15.0 / 16.0 * averageSize);
    }

    /// <summary>
    /// The deterministic interval a receiver would use, with the fixed (not reduced) minimum: the basis of the participant
    /// timeout (RFC 3550 section 6.3.5, RFC 8834 section 4.1).
    /// </summary>
    public TimeSpan TimeoutBasis() => TimeSpan.FromSeconds(CalculatedInterval(randomize: false, forTimeout: true));

    /// <summary>The calculated interval of RFC 3550 section 6.3.1, in seconds.</summary>
    /// <param name="randomize">Whether the interval is randomized (steps 4 and 5).</param>
    /// <param name="forTimeout">Whether it is the timeout basis.</param>
    /// <param name="avpf">Whether it is the AVPF timer's: the minimum interval is 0 (RFC 4585 sections 3.5.1 and 3.5.3), and the members are the two ends of the path.</param>
    internal double CalculatedInterval(bool randomize, bool forTimeout, bool avpf = false)
    {
        double senderBandwidth = rtcpBytesPerSecond * SenderBandwidthFraction;
        double receiverBandwidth = rtcpBytesPerSecond - senderBandwidth;
        bool receiverOnly = forTimeout;
        int members = this.members;
        int senders = this.senders;
        if (avpf)
        {
            // Early feedback is the endpoint's: one timer and one packet for all its streams, on a path with one other end. Counted by SSRC, a
            // peer with sound, a camera, a screen and their repair streams makes six members, and the feedback of a call came 400 ms apart.
            int remoteSenders = senders - (weSent ? 1 : 0);
            members = Math.Min(members, 2);
            senders = Math.Min((weSent ? 1 : 0) + (remoteSenders > 0 ? 1 : 0), members);
        }

        double c;
        double n;
        if (senders <= members * SenderBandwidthFraction)
        {
            if (weSent && !receiverOnly)
            {
                c = averageSize / senderBandwidth;
                n = senders;
            }
            else
            {
                c = averageSize / receiverBandwidth;
                n = members - senders;
            }
        }
        else
        {
            c = averageSize / rtcpBytesPerSecond;
            n = members;
        }

        double minimum;
        if (avpf)
        {
            minimum = 0;
        }
        else if (forTimeout)
        {
            // The fixed minimum times participants out, whatever the transmit interval uses (RFC 8834 section 4.1).
            minimum = fixedMinimumSeconds;
        }
        else if (initial)
        {
            // RFC 3550 section 6.3.1 step 2: half the minimum before the first packet; zero with the reduced minimum for unicast (section 6.2).
            minimum = reduced ? 0 : fixedMinimumSeconds / 2;
        }
        else
        {
            minimum = reduced ? reducedMinimumSeconds : fixedMinimumSeconds;
        }

        double deterministic = Math.Max(minimum, n * c);
        if (!randomize)
        {
            return deterministic;
        }

        // Steps 4 and 5: uniform in [0.5, 1.5] times the interval, divided by e - 3/2.
        double interval = deterministic * (0.5 + random()) / ReconsiderationCompensation;
        return Math.Max(interval, 0.001);
    }

    private long ToTicks(double seconds) => (long)(seconds * frequency);
}

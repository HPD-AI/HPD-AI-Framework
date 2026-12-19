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
    private readonly double rtcpBytesPerSecond;

    private long tp;
    private long tn;
    private int pmembers = 1;
    private int members = 1;
    private int senders;
    private bool weSent;
    private double averageSize;
    private bool initial = true;

    public RtpRtcpTiming(RtpRtcpOptions options, long timestampFrequency, Func<double> random, int initialAverageSize)
    {
        this.random = random;
        frequency = timestampFrequency;
        fixedMinimumSeconds = options.Interval.TotalSeconds;
        reduced = options.ReducedMinimum;

        // RFC 3550 section 6.2: the recommended reduced minimum is 360 divided by the session bandwidth in kilobits per
        // second, in seconds; it never exceeds the fixed minimum.
        reducedMinimumSeconds = Math.Min(fixedMinimumSeconds, 360.0 / (options.SessionBandwidth / 1000.0));
        rtcpBytesPerSecond = options.SessionBandwidth * RtcpBandwidthFraction / 8.0;
        averageSize = initialAverageSize;
    }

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
    internal double CalculatedInterval(bool randomize, bool forTimeout)
    {
        double senderBandwidth = rtcpBytesPerSecond * SenderBandwidthFraction;
        double receiverBandwidth = rtcpBytesPerSecond - senderBandwidth;
        bool receiverOnly = forTimeout;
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
        if (forTimeout)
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

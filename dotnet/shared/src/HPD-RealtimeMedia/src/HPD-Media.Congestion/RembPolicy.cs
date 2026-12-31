#nullable enable

namespace HPD.Media.Congestion;

/// <summary>
/// Decides what REMB (draft-alvestrand-rmcat-remb-03) says and when, from a <see cref="ReceiveSideEstimator"/>. The rules follow what a
/// server was seen to do with it. It judges the path by the trend of its last twelve values, and counts a repeated one only every half
/// second: one low value repeated is acted on after about 5 s, while values that keep falling give it twelve in about a second, at one every
/// 100 ms. It goes on judging the path congested while the trend of what it holds is downward, and one that may stop the video starts its
/// estimation over, and sends the largest size again, when that lasts 5 s with the video stopped. It rises only through its probes.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Until an overload lasts, one fixed high value is repeated: a measured one that is low by chance would be acted on.</item>
/// <item>An overload lasts when a second overuse follows within 1.5 s, or the detector has not been back to normal in that time.</item>
/// <item>Then the estimate is sent, and for 7 s nothing goes above the level reached; a further fall begins the 7 s anew.</item>
/// <item>The falling series: the first fifteen values go out every 100 ms, each half a percent under the one before (about 7 % in all).
/// The last of them is the level. The estimate is not altered.</item>
/// <item>An estimate that falls more than 3 % under the level starts the falling series again from it, also in the same hold: without that
/// the server is slower to give the largest size back once the path is free (up to 21 s and not 15), though behind a queue of 2 s it adds
/// delay. A smaller fall is taken as it is, and a series that runs goes on from it. An overload that lasts again, with no lower estimate,
/// changes nothing.</item>
/// <item>The settling series goes out only when the media has stopped, as when a server pauses the video: no media packet for 500 ms (see
/// <see cref="OnMedia"/>), while the 7 s last or the path is limited, and after the falling series. It is twelve values every 100 ms, by
/// turns a little under the level and the level itself. They push the higher values out of the server's window, so that it stops judging
/// the path congested before that has lasted 5 s. The little is large enough to survive REMB's 18-bit mantissa, and nothing goes above the
/// level. It goes out once for a stop: media arms it again, and so does a fall, which the server would see as a new one.</item>
/// <item>After the 7 s the value follows the estimate upward; a later fall needs an overload that lasts, unless a probe runs.</item>
/// <item>A value goes out every 200 ms, every 100 ms in a series or while a probe runs, and at once when it falls by more than 3 %.</item>
/// <item>Nothing goes out while nothing has arrived for 2 s, except what is left of a settling series.</item>
/// </list>
/// Not thread safe; nothing is allocated.
/// </remarks>
public sealed class RembPolicy
{
    /// <summary>The value sent while no overload has lasted.</summary>
    public const long UnlimitedBitrate = 50_000_000;

    private const long IntervalUs = 200_000;
    private const long ProbeIntervalUs = 100_000;
    private const long OverloadWatchUs = 1_500_000;
    private const long HoldUs = 7_000_000;

    // Twelve falling values fill the server's window (its congestion trend); three more cover a lost packet. Half a percent is far above the
    // rounding of REMB's 18-bit mantissa, and fifteen of them stay under 8 % in all.
    private const int StepCount = 15;
    private const long StepDivisor = 200;

    // No media for this long is a stop. A source that does not move still repeats its picture about every 250 ms. A server starts over after 5 s
    // of video stopped and congested: a queue of 2 s delivers that long after the stop, the stop is seen within 0.7 s of the last media (a value
    // goes out every 200 ms) and the series takes 1.2 s, 3.9 s in all. Without other packets that is just inside the 2 s of silence, and a
    // falling series that was still running puts it beyond: so the silence does not cut the series off.
    private const long StopUs = 500_000;

    // Twelve values fill the window again. The least difference that was seen to work on a server is 16 bit/s; a 65536th is at least the
    // unit of the mantissa at every value, which is at most a 131072th.
    private const int SettleCount = 12;
    private const long MinSettleDip = 16;
    private const int SettleDipShift = 16;
    private const long SilenceUs = 2_000_000;
    private const double FallRatio = 1.03;

    private long watchStartUs = long.MinValue;
    private long seenOveruses;
    private bool backToNormal;
    private bool probeOverloaded;
    private long seenGoodProbes;
    private long mediaUs = long.MinValue;
    private bool settled;
    private bool measured;
    private long level = UnlimitedBitrate;
    private long value = UnlimitedBitrate;
    private long holdUntilUs = long.MinValue;
    private long lastSentUs = long.MinValue;
    private long lastSentValue;
    private bool silent = true;
    private long intervalUs = IntervalUs;
    private int stepsLeft;
    private int settleLeft;
    private bool stepped;
    private bool stepStarted;

    /// <summary>
    /// Gets whether the path is limited now: an overload lasted, and no probe since has shown much more room (half again as much, without
    /// an overload). It stays true while nothing arrives, as when a server holds the picture back.
    /// </summary>
    public bool IsLimited { get; private set; }

    /// <summary>Gets the value that is sent now.</summary>
    public long Value => value;

    /// <summary>
    /// Gets when the policy next has something to send without a new packet, in microseconds, or <see cref="long.MaxValue"/> while nothing
    /// arrives.
    /// </summary>
    public long NextDueMicroseconds { get; private set; } = long.MaxValue;

    /// <summary>
    /// Records that a media packet arrived: one of a stream the REMB names. Padding that probes the path on a repair stream is not media,
    /// and neither is a repeated packet.
    /// </summary>
    /// <param name="nowMicroseconds">The time it arrived, on the clock of <see cref="Update(ReceiveSideEstimator, long)"/>.</param>
    public void OnMedia(long nowMicroseconds)
    {
        mediaUs = nowMicroseconds;
        settled = false;
    }

    /// <summary>Takes the estimator's state at <paramref name="nowMicroseconds"/> and says whether a REMB is due.</summary>
    /// <param name="estimator">The estimator.</param>
    /// <param name="nowMicroseconds">The time now.</param>
    /// <returns>True when a REMB with <see cref="Value"/> is due; the caller says it was sent with <see cref="Sent"/>.</returns>
    public bool Update(ReceiveSideEstimator estimator, long nowMicroseconds)
    {
        ArgumentNullException.ThrowIfNull(estimator);
        estimator.Poll(nowMicroseconds);
        return Update(
            nowMicroseconds,
            new Input(
                estimator.Estimate,
                estimator.OveruseCount,
                estimator.IsNormal,
                estimator.IsProbing(nowMicroseconds),
                estimator.GoodProbeCount,
                estimator.LastPacketMicroseconds));
    }

    /// <summary>What the policy reads of an estimator, for tests of the rules alone.</summary>
    internal readonly record struct Input(long? Estimate, long Overuses, bool Normal, bool Probing, long GoodProbes, long? LastPacketUs);

    internal bool Update(long nowUs, in Input input)
    {
        bool newOveruse = input.Overuses > seenOveruses;
        seenOveruses = input.Overuses;
        if (input.GoodProbes > seenGoodProbes)
        {
            IsLimited = false;
        }

        seenGoodProbes = input.GoodProbes;

        // Whether the probe that runs has overloaded the path: the estimate may follow only some moments later.
        probeOverloaded = input.Probing && (probeOverloaded || newOveruse);

        bool lasting = false;
        if (watchStartUs != long.MinValue)
        {
            backToNormal |= input.Normal;
            if (newOveruse)
            {
                lasting = true;
            }
            else if (nowUs - watchStartUs >= OverloadWatchUs)
            {
                lasting = !backToNormal;
                watchStartUs = long.MinValue;
            }
        }
        else if (newOveruse)
        {
            watchStartUs = nowUs;
            backToNormal = false;
        }

        if (lasting)
        {
            watchStartUs = long.MinValue;
            IsLimited = true;
        }

        if (input.Estimate is { } estimate)
        {
            bool holding = measured && nowUs < holdUntilUs;
            if (!holding)
            {
                stepped = false;
                stepsLeft = 0;
            }

            if (lasting && !stepped)
            {
                // The series that lets the server see the fall soon.
                level = holding ? Math.Min(level, estimate) : estimate;
                measured = true;
                holdUntilUs = nowUs + HoldUs;
                StartSeries();
            }
            else if (measured)
            {
                if (estimate < level && (lasting || holding || probeOverloaded))
                {
                    bool far = estimate * FallRatio < level;
                    level = estimate;
                    holdUntilUs = nowUs + HoldUs;
                    settled = false;
                    settleLeft = 0;
                    if (far)
                    {
                        StartSeries();
                    }
                }
                else if (estimate > level && !holding)
                {
                    level = estimate;
                }
            }
        }

        bool stopped = mediaUs != long.MinValue && nowUs - mediaUs >= StopUs;
        if (stopped && !settled && measured && stepsLeft == 0 && (nowUs < holdUntilUs || IsLimited))
        {
            settled = true;
            settleLeft = SettleCount;
        }

        // In the settling series every other value is a little under the level: those with an even number still to go.
        value = settleLeft > 0 && (settleLeft & 1) == 0 ? level - Math.Max(MinSettleDip, level >> SettleDipShift) : level;

        silent = settleLeft == 0 && (input.LastPacketUs is not { } last || nowUs - last >= SilenceUs);
        if (silent)
        {
            NextDueMicroseconds = long.MaxValue;
            return false;
        }

        intervalUs = input.Probing || stepsLeft > 0 || settleLeft > 0 ? ProbeIntervalUs : IntervalUs;
        bool fell = lastSentUs != long.MinValue && value < lastSentValue / FallRatio;
        bool due = fell || lastSentUs == long.MinValue || nowUs - lastSentUs >= intervalUs;
        if (due && stepsLeft > 0 && stepStarted)
        {
            value = level = Math.Min(level, lastSentValue - (lastSentValue / StepDivisor));
        }

        NextDueMicroseconds = due ? nowUs : lastSentUs + intervalUs;
        return due;
    }

    /// <summary>Records that <see cref="Value"/> was sent.</summary>
    /// <param name="nowMicroseconds">The time it was sent.</param>
    public void Sent(long nowMicroseconds)
    {
        lastSentUs = nowMicroseconds;
        lastSentValue = value;
        if (stepsLeft > 0)
        {
            stepStarted = true;
            stepsLeft--;
        }
        else if (settleLeft > 0)
        {
            settleLeft--;
        }

        if (!silent)
        {
            NextDueMicroseconds = nowMicroseconds + (stepsLeft > 0 || settleLeft > 0 ? ProbeIntervalUs : intervalUs);
        }
    }

    private void StartSeries()
    {
        stepped = true;
        stepsLeft = StepCount;
        stepStarted = false;
        settleLeft = 0;
        settled = false;
    }

    /// <summary>Starts over, as for a new remote.</summary>
    public void Reset()
    {
        watchStartUs = long.MinValue;
        probeOverloaded = false;
        seenOveruses = seenGoodProbes = 0;
        measured = false;
        level = value = UnlimitedBitrate;
        holdUntilUs = long.MinValue;
        lastSentUs = long.MinValue;
        lastSentValue = 0;
        silent = true;
        intervalUs = IntervalUs;
        stepsLeft = settleLeft = 0;
        stepped = stepStarted = settled = false;
        mediaUs = long.MinValue;
        IsLimited = false;
        NextDueMicroseconds = long.MaxValue;
    }
}

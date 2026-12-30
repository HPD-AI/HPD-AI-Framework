#nullable enable

namespace HPD.Media.Congestion.Simulation;

/// <summary>
/// What a LiveKit 1.14.1 server with one video of three sizes (150, 500 and 1700 kbit/s) does with a subscriber's REMB: the rules of its
/// receive-side bandwidth estimation written anew, and checked against what a real server was measured to do
/// (V-S6-seeds/Z0-livekit-result.md and Z2's own runs).
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Outside a probe the values form a window of at most twelve, not older than 10 s, in which a repeat within 500 ms is not counted and
/// equal values at the front count once. The path is congested when Kendall's tau of the window is under -0.6, and the window holds twelve
/// values, or eight spanning more than 5 s. The capacity becomes the value only when it is under 95 % of what is being sent.</item>
/// <item>In a probe, three values with a downward trend are enough and nothing is collapsed. A congested probe is stopped at once, nothing
/// more is taken from the values until it is finalized, and it changes no capacity.</item>
/// <item>A probe is finalized five round trips (at least 250 ms) after it stopped. After a congested one the next waits 1.5 times as long, up
/// to 2 minutes, and lasts 200 ms again; after any other it waits 3 s and lasts half as long again, up to 20 s. A probe with three values
/// or more raises the capacity to the highest of them.</item>
/// </list>
/// The server's other path to congestion, the share of packets asked for twice, is left out: with it a real server would lower the picture
/// or stop a probe sooner than this model on a lossy bottleneck, so the queues here err to the long side.
/// </remarks>
public sealed class LiveKitServerModel
{
    private const long PingUs = 100_000;
    private const long CollapseUs = 500_000;
    private const long ValidityUs = 10_000_000;
    private const long MaxWaitUs = 5_000_000;
    private const long BaseIntervalUs = 3_000_000;
    private const long MaxIntervalUs = 120_000_000;
    private const long MinProbeUs = 200_000;
    private const long MaxProbeUs = 20_000_000;
    private const long PausedResetUs = 5_000_000;
    private const long Unbounded = 100_000_000;
    // What the publisher encodes, and what the server counts for it, RTP headers included: a real server counted 1737 kbit/s for the
    // largest, and its probe goals of 582 kbit/s and 1.9 Mbit/s (Z0, "Probes") are those figures plus a fifth more than the next step.
    private static readonly long[] Encoded = [150_000, 500_000, 1_700_000];
    private static readonly long[] Rates = [153_000, 511_000, 1_737_000];

    private enum Probe
    {
        None,
        Sending,
        Settling
    }

    private readonly bool allowPause;
    private readonly long roundTripUs;
    private readonly List<(long Value, long At)> window = new(13);
    private int counted;
    private long highest;
    private bool congested;
    private long committed = Unbounded;
    private Probe probe;
    private long probeStartedUs;
    private long probeEndsUs;
    private long settleFromUs;
    private long probeDesired;
    private long intervalUs = BaseIntervalUs;
    private long probeLengthUs = MinProbeUs;
    private long nextProbeUs;
    private long lastSentUs;
    private int size = 2;

    /// <summary>Creates a server that sends the largest size.</summary>
    /// <param name="roundTrip">The round trip to the subscriber.</param>
    /// <param name="allowPause">Whether the server may stop the video when not even the smallest size fits.</param>
    public LiveKitServerModel(TimeSpan roundTrip, bool allowPause)
    {
        roundTripUs = roundTrip.Ticks / 10;
        this.allowPause = allowPause;
    }

    /// <summary>Gets the size sent: -1 is paused, 0 the smallest, 2 the largest.</summary>
    public int Size => size;

    /// <summary>Gets the bitrate the publisher encodes the size sent at.</summary>
    public long MediaBitrate => size < 0 ? 0 : Encoded[size];

    private long Usage => size < 0 ? 0 : Rates[size];

    /// <summary>Gets the changes of the size.</summary>
    public List<(TimeSpan At, int Size)> SizeChanges { get; } = [];

    /// <summary>Gets when each probe began and whether it ended congested.</summary>
    public List<(TimeSpan At, TimeSpan Length, bool Congested)> Probes { get; } = [];

    /// <summary>Gets the bitrate a probe adds at <paramref name="nowUs"/>, or 0 while none sends.</summary>
    public long ProbeBitrate(long nowUs) => probe == Probe.Sending && nowUs < probeEndsUs ? probeDesired - Usage : 0;

    /// <summary>Says that media or a probe packet left the server.</summary>
    public void Sent(long nowUs) => lastSentUs = nowUs;

    /// <summary>Takes a REMB.</summary>
    public void OnRemb(long value, long nowUs)
    {
        Advance(nowUs);

        // A probe that congested keeps what it saw until it is finalized.
        if (congested && probe != Probe.None)
        {
            return;
        }

        bool probing = probe != Probe.None;
        Add(value, nowUs, probing);
        bool downward = Downward(probing);
        if (!congested)
        {
            if (downward && (probing || Commit(value)))
            {
                congested = true;
                Congested(nowUs);
            }
        }
        else if (!downward)
        {
            congested = false;
        }
        else if (Commit(value))
        {
            Congested(nowUs);
        }
    }

    /// <summary>The server's periodic check, every 100 ms.</summary>
    public void Tick(long nowUs)
    {
        Advance(nowUs);
        if (allowPause && size < 0 && congested && nowUs - lastSentUs > PausedResetUs)
        {
            Reset(nowUs);
        }

        // The goal: a value above what the next size needs, among three at least.
        if (probe != Probe.None && !congested && counted >= 3 && highest > probeDesired)
        {
            StopProbe(nowUs);
        }

        long settle = Math.Clamp(5 * roundTripUs, 250_000, 5_000_000);
        if (probe == Probe.Settling && nowUs - settleFromUs >= settle)
        {
            Finalize(nowUs);
        }

        if (size < 2 && probe == Probe.None && !congested && nowUs >= nextProbeUs)
        {
            long delta = Rates[size + 1] - Usage;
            probeDesired = Usage + Math.Max(delta * 12 / 10, 200_000);
            probe = Probe.Sending;
            probeStartedUs = nowUs;
            probeEndsUs = nowUs + probeLengthUs;
            NewWindow();
        }
    }

    private void Advance(long nowUs)
    {
        if (probe == Probe.Sending && nowUs >= probeEndsUs)
        {
            StopProbe(probeEndsUs);
        }
    }

    private void StopProbe(long nowUs)
    {
        if (probe == Probe.Sending)
        {
            probe = Probe.Settling;
            settleFromUs = nowUs;
        }
    }

    private void Finalize(long nowUs)
    {
        bool failed = congested;
        bool valid = counted >= 3;
        long top = highest;
        probe = Probe.None;
        congested = false;
        NewWindow();
        Probes.Add((Time(probeStartedUs), Time(settleFromUs - probeStartedUs), failed));
        if (failed)
        {
            intervalUs = Math.Min(intervalUs * 3 / 2, MaxIntervalUs);
            probeLengthUs = MinProbeUs;
        }
        else
        {
            intervalUs = BaseIntervalUs;
            probeLengthUs = Math.Min(probeLengthUs * 3 / 2, MaxProbeUs);
        }

        nextProbeUs = probeStartedUs + intervalUs;
        if (!failed && valid)
        {
            committed = Math.Max(committed, top);
            Boost(nowUs);
        }
    }

    // The path was judged congested: a probe stops, and outside one the sizes are given out again.
    private void Congested(long nowUs)
    {
        if (probe != Probe.None)
        {
            StopProbe(nowUs);
            return;
        }

        int chosen = -1;
        for (int i = 0; i < Rates.Length; i++)
        {
            if (Rates[i] <= committed)
            {
                chosen = i;
            }
        }

        SetSize(chosen < 0 && !allowPause ? 0 : chosen, nowUs);
    }

    private void Boost(long nowUs)
    {
        long headroom = committed - Usage;
        int chosen = size;
        while (chosen < 2 && Rates[chosen + 1] - (chosen < 0 ? 0 : Rates[chosen]) <= headroom)
        {
            headroom -= Rates[chosen + 1] - (chosen < 0 ? 0 : Rates[chosen]);
            chosen++;
        }

        SetSize(chosen, nowUs);
    }

    private void SetSize(int next, long nowUs)
    {
        if (next == size)
        {
            return;
        }

        size = next;
        SizeChanges.Add((Time(nowUs), size));

        // With the largest size nothing is missing: the estimation starts over.
        if (size == 2)
        {
            Reset(nowUs);
        }
    }

    private void Reset(long nowUs)
    {
        probe = Probe.None;
        congested = false;
        committed = Unbounded;
        intervalUs = BaseIntervalUs;
        probeLengthUs = MinProbeUs;
        nextProbeUs = nowUs + PingUs;
        NewWindow();
    }

    private bool Commit(long value)
    {
        if (value > Usage * 95 / 100 || committed == value)
        {
            return false;
        }

        committed = value;
        return true;
    }

    private void NewWindow()
    {
        window.Clear();
        counted = 0;
        highest = 0;
    }

    private void Add(long value, long nowUs, bool probing)
    {
        counted++;
        highest = Math.Max(highest, value);
        if (!probing && window.Count > 0 && window[^1].Value == value && nowUs - window[^1].At < CollapseUs)
        {
            return;
        }

        window.Add((value, nowUs));
        int required = probing ? 3 : 12;
        if (window.Count > required)
        {
            window.RemoveRange(0, window.Count - required);
        }

        int old = 0;
        while (old < window.Count - 1 && window[old].At <= nowUs - ValidityUs)
        {
            old++;
        }

        window.RemoveRange(0, old);
        int same = 0;
        while (same + 1 < window.Count && window[same + 1].Value == window[0].Value)
        {
            same++;
        }

        window.RemoveRange(0, same);
    }

    // "Spanning more than 5 s" is taken as 5 s or more: values sent at a whole fraction of it arrive a little over, and the real server
    // then counts them.
    private bool Downward(bool probing)
    {
        if (window.Count < (probing ? 3 : 8))
        {
            return false;
        }

        int up = 0;
        int down = 0;
        for (int i = 0; i < window.Count; i++)
        {
            for (int j = i + 1; j < window.Count; j++)
            {
                up += window[i].Value < window[j].Value ? 1 : 0;
                down += window[i].Value > window[j].Value ? 1 : 0;
            }
        }

        double tau = up + down == 0 ? 0 : (double)(up - down) / (up + down);
        return tau < (probing ? 0 : -0.6) && (window.Count >= (probing ? 3 : 12) || window[^1].At - window[0].At >= MaxWaitUs);
    }

    private static TimeSpan Time(long us) => TimeSpan.FromTicks(us * 10);
}

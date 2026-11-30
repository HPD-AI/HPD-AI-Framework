#nullable enable

using System.Globalization;
using System.Net;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HPD.Media.Sip;

/// <summary>What a per-source token bucket of <see cref="SipLimiter"/> limits.</summary>
internal enum SipLimitKind
{
    /// <summary>Every message received from the source, before parsing: the flood threshold (4x the new-request rate and burst).</summary>
    Messages = 0,

    /// <summary>New server transactions (<c>NewRequestsPerSecondPerSource</c>, <c>NewRequestBurstPerSource</c>).</summary>
    NewRequests = 1,

    /// <summary>Error responses sent without serving the request: stateless 400/481/482/503/513 and rate-limit 503s (<c>StatelessErrorsPerSecondPerSource</c>).</summary>
    StatelessErrors = 2,

    /// <summary>Inbound authentication rejections (rejections are rate limited per source).</summary>
    AuthenticationRejections = 3
}

/// <summary>
/// Per-source rate limits and flood protection: token buckets keyed by the source IP
/// address for every received message (flood threshold), for new server transactions, for stateless error responses,
/// and for authentication rejections.
/// </summary>
/// <remarks>
/// <para>
/// Buckets refill continuously from the stack's <see cref="TimeProvider"/> and hold at most their burst. The table is
/// sharded by address hash, each shard with a short lock (never held across a call out), and bounded: idle sources are
/// swept, and when a shard is full of active sources every new source shares one overflow bucket per shard, so a
/// spoofed-source UDP flood cannot grow memory or starve the known peers.
/// </para>
/// <para>
/// Every limit hit is counted; the first hit of a source in each minute is logged as a warning (counted always, logged
/// once per source per minute).
/// </para>
/// </remarks>
internal sealed class SipLimiter
{
    /// <summary>The most sources tracked per shard; beyond it new sources share the shard's overflow bucket.</summary>
    internal const int MaxSourcesPerShard = 4_096;

    private const int ShardCount = 16;
    private static readonly long WarningInterval = TimeSpan.FromMinutes(1).Ticks;
    private static readonly long IdleLifetime = TimeSpan.FromMinutes(2).Ticks;
    private static readonly long ForcedIdleLifetime = TimeSpan.FromSeconds(10).Ticks;

    private readonly Shard[] shards;
    private readonly TimeProvider time;
    private readonly BucketRule[] rules;
    private long hits;

    /// <summary>Creates the limiter from the stack limits.</summary>
    public SipLimiter(SipLimits limits, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(limits);
        ArgumentNullException.ThrowIfNull(time);
        this.time = time;
        rules =
        [
            new BucketRule(limits.NewRequestsPerSecondPerSource * 4.0, limits.NewRequestBurstPerSource * 4.0),
            new BucketRule(limits.NewRequestsPerSecondPerSource, limits.NewRequestBurstPerSource),
            new BucketRule(limits.StatelessErrorsPerSecondPerSource, Math.Max(1, limits.StatelessErrorsPerSecondPerSource * 2)),
            new BucketRule(limits.StatelessErrorsPerSecondPerSource, Math.Max(1, limits.StatelessErrorsPerSecondPerSource * 2))
        ];
        shards = new Shard[ShardCount];
        for (int i = 0; i < shards.Length; i++)
        {
            shards[i] = new Shard(rules.Length);
        }
    }

    /// <summary>Gets the logger of limit hits.</summary>
    public ILogger Logger { get; init; } = NullLogger.Instance;

    /// <summary>Gets how many times any limit refused a token.</summary>
    public long Hits => Interlocked.Read(ref hits);

    /// <summary>Gets the number of sources tracked (tests).</summary>
    internal int TrackedSources
    {
        get
        {
            int count = 0;
            foreach (Shard shard in shards)
            {
                lock (shard.Gate)
                {
                    count += shard.Sources.Count;
                }
            }

            return count;
        }
    }

    /// <summary>Takes one token of <paramref name="kind"/> for <paramref name="source"/>; false when the source is over its limit.</summary>
    public bool TryTake(SipLimitKind kind, IPAddress source)
    {
        ArgumentNullException.ThrowIfNull(source);
        IPAddress address = SipLocalAddresses.Normalize(source);
        Shard shard = shards[(address.GetHashCode() & int.MaxValue) % ShardCount];
        long now = time.GetTimestamp();
        bool warn = false;
        bool taken;
        lock (shard.Gate)
        {
            SourceState state = shard.Get(address, now, rules.Length, time.TimestampFrequency);
            taken = state.Buckets[(int)kind].TryTake(rules[(int)kind], now, time.TimestampFrequency);
            state.LastSeen = now;
            if (!taken && (state.LastWarning == 0 || ToTicks(now - state.LastWarning) >= WarningInterval))
            {
                state.LastWarning = now == 0 ? 1 : now;
                warn = true;
            }
        }

        if (!taken)
        {
            Interlocked.Increment(ref hits);
            if (warn)
            {
                SipStackLog.RateLimitReached(Logger, address, kind);
            }
        }

        return taken;

        long ToTicks(long timestamps) => (long)(timestamps * ((double)TimeSpan.TicksPerSecond / time.TimestampFrequency));
    }

    /// <summary>Removes sources idle for two minutes (called periodically by the stack).</summary>
    public void Sweep()
    {
        long now = time.GetTimestamp();
        foreach (Shard shard in shards)
        {
            lock (shard.Gate)
            {
                shard.Sweep(now, time.TimestampFrequency, IdleLifetime);
            }
        }
    }

    private readonly record struct BucketRule(double RatePerSecond, double Burst);

    private struct Bucket
    {
        private double tokens;
        private long updated;
        private bool started;

        public bool TryTake(BucketRule rule, long now, long frequency)
        {
            if (!started)
            {
                tokens = rule.Burst;
                updated = now;
                started = true;
            }
            else if (now > updated)
            {
                tokens = Math.Min(rule.Burst, tokens + ((now - updated) * rule.RatePerSecond / frequency));
                updated = now;
            }

            if (tokens >= 1)
            {
                tokens -= 1;
                return true;
            }

            return false;
        }
    }

    private sealed class SourceState(int kinds)
    {
        public readonly Bucket[] Buckets = new Bucket[kinds];

        public long LastSeen;

        public long LastWarning;
    }

    private sealed class Shard(int kinds)
    {
        public readonly object Gate = new();

        public readonly Dictionary<IPAddress, SourceState> Sources = [];

        private readonly SourceState overflow = new(kinds);

        public SourceState Get(IPAddress address, long now, int kinds, long frequency)
        {
            if (Sources.TryGetValue(address, out SourceState? state))
            {
                return state;
            }

            if (Sources.Count >= MaxSourcesPerShard)
            {
                Sweep(now, frequency, ForcedIdleLifetime);
                if (Sources.Count >= MaxSourcesPerShard)
                {
                    return overflow;
                }
            }

            state = new SourceState(kinds);
            Sources.Add(address, state);
            return state;
        }

        public void Sweep(long now, long frequency, long idleTicks)
        {
            List<IPAddress>? idle = null;
            foreach ((IPAddress address, SourceState state) in Sources)
            {
                if ((now - state.LastSeen) * (double)TimeSpan.TicksPerSecond / frequency >= idleTicks)
                {
                    (idle ??= []).Add(address);
                }
            }

            if (idle is null)
            {
                return;
            }

            foreach (IPAddress address in idle)
            {
                Sources.Remove(address);
            }
        }
    }

    /// <summary>Formats a Retry-After value for an overload 503: random 5-15 s.</summary>
    internal static string OverloadRetryAfter() =>
        System.Security.Cryptography.RandomNumberGenerator.GetInt32(5, 16).ToString(CultureInfo.InvariantCulture);
}

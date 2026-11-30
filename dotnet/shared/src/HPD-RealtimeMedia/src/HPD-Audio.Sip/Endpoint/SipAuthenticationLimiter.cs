#nullable enable

using System.Net;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HPD.Audio.Sip;

/// <summary>
/// Counts unauthenticated and failed INVITEs per source address in a sliding window (<see cref="SipAuthenticationLimits"/>),
/// the endpoint's counterpart of the stack's per-source rejection budget for its own inbound authentication. Thread-safe.
/// </summary>
/// <remarks>
/// The window is a sliding window counter: the failures of the current fixed window plus those of the previous one weighted
/// by how much of it still overlaps the sliding window. Entries idle for two windows are evicted (swept at most once per
/// window, and when the table is full); when the table is full of active sources, new sources share one overflow entry.
/// </remarks>
internal sealed class SipAuthenticationLimiter
{
    private static readonly TimeSpan WarningInterval = TimeSpan.FromMinutes(1);

    private readonly object gate = new();
    private readonly SipAuthenticationLimits limits;
    private readonly TimeProvider time;
    private readonly long windowTimestamps;
    private readonly Dictionary<IPAddress, Entry> sources = [];
    private readonly Entry overflow = new();
    private readonly ILogger logger;
    private readonly string endpoint;
    private long lastSweep;

    public SipAuthenticationLimiter(SipAuthenticationLimits limits, TimeProvider time, ILogger? logger = null, string endpoint = SipEndpointOptions.DefaultName)
    {
        this.limits = limits;
        this.time = time;
        this.logger = logger ?? NullLogger.Instance;
        this.endpoint = endpoint;
        windowTimestamps = Math.Max(1, (long)(limits.Window.TotalSeconds * time.TimestampFrequency));
        lastSweep = time.GetTimestamp();
    }

    /// <summary>Gets the number of sources tracked, the overflow entry not included.</summary>
    public int TrackedSources
    {
        get
        {
            lock (gate)
            {
                return sources.Count;
            }
        }
    }

    /// <summary>Gets whether <paramref name="source"/> is over its limit: it is not challenged and its credentials are not checked.</summary>
    public bool IsLimited(IPAddress source)
    {
        IPAddress address = Normalize(source);
        long now = time.GetTimestamp();
        bool warn = false;
        bool limited;
        lock (gate)
        {
            Entry? entry = sources.TryGetValue(address, out Entry? known) ? known : sources.Count >= limits.MaxSources ? overflow : null;
            if (entry is null)
            {
                return false;
            }

            limited = entry.Estimate(now, windowTimestamps) >= limits.MaxFailures;
            if (limited && (entry.LastWarning == 0 || time.GetElapsedTime(entry.LastWarning, now) >= WarningInterval))
            {
                entry.LastWarning = now == 0 ? 1 : now;
                warn = true;
            }
        }

        if (warn)
        {
            SipEndpointLog.SourceOverAuthenticationLimit(logger, endpoint, address, limits.MaxFailures, limits.Window);
        }

        return limited;
    }

    /// <summary>Counts an unauthenticated or failed INVITE from <paramref name="source"/>.</summary>
    public void RecordFailure(IPAddress source)
    {
        IPAddress address = Normalize(source);
        long now = time.GetTimestamp();
        lock (gate)
        {
            if (!sources.TryGetValue(address, out Entry? entry))
            {
                if (sources.Count >= limits.MaxSources || now - lastSweep >= windowTimestamps)
                {
                    Sweep(now);
                }

                if (sources.Count >= limits.MaxSources)
                {
                    entry = overflow;
                }
                else
                {
                    entry = new Entry();
                    sources.Add(address, entry);
                }
            }

            entry.Add(now, windowTimestamps);
        }
    }

    /// <summary>Forgets <paramref name="source"/>'s failures: its credentials verified.</summary>
    public void RecordSuccess(IPAddress source)
    {
        IPAddress address = Normalize(source);
        lock (gate)
        {
            sources.Remove(address);
        }
    }

    private void Sweep(long now)
    {
        lastSweep = now;
        List<IPAddress>? idle = null;
        foreach ((IPAddress address, Entry entry) in sources)
        {
            if (now - entry.LastSeen >= 2 * windowTimestamps)
            {
                (idle ??= []).Add(address);
            }
        }

        if (idle is not null)
        {
            foreach (IPAddress address in idle)
            {
                sources.Remove(address);
            }
        }
    }

    private static IPAddress Normalize(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    /// <summary>One source's sliding window counter.</summary>
    private sealed class Entry
    {
        private bool started;
        private long windowStart;
        private int current;
        private int previous;

        public long LastSeen;

        public long LastWarning;

        public void Add(long now, long window)
        {
            Advance(now, window);
            current++;
            LastSeen = now;
        }

        public double Estimate(long now, long window)
        {
            Advance(now, window);
            double overlap = 1.0 - ((double)(now - windowStart) / window);
            return current + (previous * Math.Max(0, overlap));
        }

        private void Advance(long now, long window)
        {
            if (!started)
            {
                started = true;
                windowStart = now;
                return;
            }

            long elapsed = now - windowStart;
            if (elapsed < window)
            {
                return;
            }

            if (elapsed < 2 * window)
            {
                previous = current;
                windowStart += window;
            }
            else
            {
                previous = 0;
                windowStart = now;
            }

            current = 0;
        }
    }
}

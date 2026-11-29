#nullable enable

namespace HPD.Media.Sip;

/// <summary>
/// The outcome of a cached lookup.
/// </summary>
internal enum SipDnsLookupStatus
{
    /// <summary>Records of the asked type exist.</summary>
    Found = 0,

    /// <summary>The name does not exist (NXDOMAIN; RFC 2308 section 2.1).</summary>
    NameError = 1,

    /// <summary>The name exists without records of the asked type (NODATA; RFC 2308 section 2.2).</summary>
    NoData = 2,

    /// <summary>The servers failed or answered unusably; never cached.</summary>
    ServerFailure = 3,

    /// <summary>No server answered; never cached.</summary>
    Timeout = 4,

    /// <summary>There are no name servers; never cached.</summary>
    NoNameServers = 5,

    /// <summary>The name is not a valid domain name; never cached.</summary>
    InvalidName = 6
}

/// <summary>
/// The result of resolving one name and type, after following CNAME aliases.
/// </summary>
internal sealed class SipDnsLookupResult
{
    /// <summary>Creates a result.</summary>
    public SipDnsLookupResult(SipDnsLookupStatus status, IReadOnlyList<SipDnsRecord> records, IReadOnlyList<SipDnsRecord> additionals, TimeSpan timeToLive)
    {
        Status = status;
        Records = records;
        Additionals = additionals;
        TimeToLive = timeToLive;
    }

    /// <summary>Gets the outcome.</summary>
    public SipDnsLookupStatus Status { get; }

    /// <summary>Gets the records of the asked type, owned by the final name of the alias chain.</summary>
    public IReadOnlyList<SipDnsRecord> Records { get; }

    /// <summary>Gets the SRV, A, and AAAA records of the response's additional section, kept to avoid follow-up queries.</summary>
    public IReadOnlyList<SipDnsRecord> Additionals { get; }

    /// <summary>
    /// Gets how long the result may be cached: the smallest TTL of the records used, or the negative-caching TTL; zero
    /// means not cacheable.
    /// </summary>
    public TimeSpan TimeToLive { get; }

    /// <summary>Gets a value indicating whether the result is cacheable.</summary>
    public bool IsCacheable => TimeToLive > TimeSpan.Zero && Status is SipDnsLookupStatus.Found or SipDnsLookupStatus.NameError or SipDnsLookupStatus.NoData;

    /// <summary>Creates a failure that is never cached.</summary>
    public static SipDnsLookupResult Failure(SipDnsLookupStatus status) => new(status, [], [], TimeSpan.Zero);
}

/// <summary>
/// A bounded, thread-safe cache of lookup results keyed by (name, type), expiring by TTL on a <see cref="TimeProvider"/>.
/// </summary>
/// <remarks>
/// Positive results live for the smallest TTL of the records used (<c>re/dns/client.c:333-363</c>); negative results
/// (NXDOMAIN, NODATA) for the SOA-derived TTL of RFC 2308 section 5. The resolver caps both before storing. When the
/// cache is full, expired entries are dropped first, then the entry closest to expiry.
/// </remarks>
internal sealed class SipDnsCache
{
    private readonly Dictionary<Key, Entry> entries = [];
    private readonly Lock gate = new();
    private readonly TimeProvider timeProvider;
    private long hits;
    private long misses;

    /// <summary>Creates the cache.</summary>
    /// <param name="capacity">The largest number of entries.</param>
    /// <param name="timeProvider">The clock TTLs are measured on.</param>
    public SipDnsCache(int capacity, TimeProvider timeProvider)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        ArgumentNullException.ThrowIfNull(timeProvider);
        Capacity = capacity;
        this.timeProvider = timeProvider;
    }

    /// <summary>Gets the largest number of entries.</summary>
    public int Capacity { get; }

    /// <summary>Gets the number of entries, including expired ones not yet removed.</summary>
    public int Count
    {
        get
        {
            lock (gate)
            {
                return entries.Count;
            }
        }
    }

    /// <summary>Gets the number of lookups answered from the cache.</summary>
    public long Hits => Interlocked.Read(ref hits);

    /// <summary>Gets the number of lookups the cache could not answer.</summary>
    public long Misses => Interlocked.Read(ref misses);

    /// <summary>Gets an unexpired result for <paramref name="name"/> and <paramref name="type"/>.</summary>
    public bool TryGet(string name, ushort type, out SipDnsLookupResult result)
    {
        var key = new Key(Normalize(name), type);
        long now = timeProvider.GetTimestamp();
        lock (gate)
        {
            if (entries.TryGetValue(key, out Entry entry))
            {
                if (now < entry.ExpiresAt)
                {
                    Interlocked.Increment(ref hits);
                    result = entry.Result;
                    return true;
                }

                entries.Remove(key);
            }
        }

        Interlocked.Increment(ref misses);
        result = null!;
        return false;
    }

    /// <summary>Stores <paramref name="result"/> for <paramref name="timeToLive"/>; results that are not cacheable are ignored.</summary>
    public void Set(string name, ushort type, SipDnsLookupResult result, TimeSpan timeToLive)
    {
        if (timeToLive <= TimeSpan.Zero || !(result.Status is SipDnsLookupStatus.Found or SipDnsLookupStatus.NameError or SipDnsLookupStatus.NoData))
        {
            return;
        }

        var key = new Key(Normalize(name), type);
        long now = timeProvider.GetTimestamp();
        long expiresAt = now + (long)(timeToLive.TotalSeconds * timeProvider.TimestampFrequency);
        lock (gate)
        {
            if (!entries.ContainsKey(key) && entries.Count >= Capacity)
            {
                Evict(now);
            }

            entries[key] = new Entry(result, expiresAt);
        }
    }

    /// <summary>Removes every entry.</summary>
    public void Clear()
    {
        lock (gate)
        {
            entries.Clear();
        }
    }

    private void Evict(long now)
    {
        List<Key>? expired = null;
        Key soonest = default;
        long soonestExpiry = long.MaxValue;
        foreach ((Key key, Entry entry) in entries)
        {
            if (entry.ExpiresAt <= now)
            {
                (expired ??= []).Add(key);
            }
            else if (entry.ExpiresAt < soonestExpiry)
            {
                soonestExpiry = entry.ExpiresAt;
                soonest = key;
            }
        }

        if (expired is not null)
        {
            foreach (Key key in expired)
            {
                entries.Remove(key);
            }

            return;
        }

        entries.Remove(soonest);
    }

    /// <summary>Lowercases ASCII and drops a trailing dot so equal names share an entry (RFC 4343).</summary>
    private static string Normalize(string name)
    {
        ReadOnlySpan<char> span = name.Length > 1 && name[^1] == '.' ? name.AsSpan(0, name.Length - 1) : name.AsSpan();
        bool lower = true;
        foreach (char c in span)
        {
            if (char.IsAsciiLetterUpper(c))
            {
                lower = false;
                break;
            }
        }

        if (lower)
        {
            return span.Length == name.Length ? name : span.ToString();
        }

        return string.Create(span.Length, name, static (chars, source) =>
        {
            for (int i = 0; i < chars.Length; i++)
            {
                char c = source[i];
                chars[i] = char.IsAsciiLetterUpper(c) ? (char)(c + 32) : c;
            }
        });
    }

    private readonly record struct Key(string Name, ushort Type);

    private readonly record struct Entry(SipDnsLookupResult Result, long ExpiresAt);
}

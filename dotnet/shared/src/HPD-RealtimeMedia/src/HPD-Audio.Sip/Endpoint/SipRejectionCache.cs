#nullable enable

using HPD.Media.Sip;

namespace HPD.Audio.Sip;

/// <summary>A final response the endpoint refused an INVITE with, replayed to retries of the same INVITE.</summary>
/// <param name="StatusCode">The status, 300-699.</param>
/// <param name="ReasonPhrase">The reason phrase, or null for the standard one.</param>
/// <param name="Headers">Headers the response carried beyond the stack's own (Warning, Contact, Retry-After).</param>
internal sealed record SipRejection(int StatusCode, string? ReasonPhrase, IReadOnlyList<SipHeader> Headers)
{
    public void Decorate(SipResponse response)
    {
        foreach (SipHeader header in Headers)
        {
            response.Headers.Add(header.Name, header.Value);
        }
    }
}

/// <summary>
/// Rejected INVITEs by Call-ID and From tag for 32 s (design section 6.1): a provider that retries the same INVITE on a new
/// branch after a final rejection gets the same answer without the decision running again (livekit,
/// <c>sip/pkg/sip/inbound.go:457-463</c>). The transaction layer already absorbs retransmissions of the same branch.
/// Bounded: past <see cref="Capacity"/> entries the oldest is dropped. Thread-safe.
/// </summary>
internal sealed class SipRejectionCache
{
    /// <summary>How long a rejection is replayed: 64·T1, as long as a retrying client keeps the INVITE alive.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(32);

    public const int Capacity = 10_000;

    private readonly object gate = new();
    private readonly TimeProvider time;
    private readonly Dictionary<(string CallId, string FromTag), Entry> entries = [];
    private readonly Queue<((string CallId, string FromTag) Key, long Expires)> order = new();

    public SipRejectionCache(TimeProvider time)
    {
        this.time = time;
    }

    /// <summary>Gets the number of cached rejections, expired ones not yet purged included (tests).</summary>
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

    /// <summary>Gets the key of an INVITE: its Call-ID and From tag; false when it has no From tag (RFC 2543 peers), which is never cached.</summary>
    public static bool TryGetKey(SipRequest invite, out (string CallId, string FromTag) key)
    {
        string? tag = invite.From.Tag;
        if (string.IsNullOrEmpty(tag))
        {
            key = default;
            return false;
        }

        key = (invite.CallId, tag);
        return true;
    }

    public void Add((string CallId, string FromTag) key, SipRejection rejection)
    {
        long now = time.GetTimestamp();
        long expires = now + (long)(Lifetime.TotalSeconds * time.TimestampFrequency);
        lock (gate)
        {
            Purge(now);
            while (entries.Count >= Capacity && order.TryDequeue(out var oldest))
            {
                if (entries.TryGetValue(oldest.Key, out Entry? entry) && entry.Expires == oldest.Expires)
                {
                    entries.Remove(oldest.Key);
                }
            }

            entries[key] = new Entry(rejection, expires);
            order.Enqueue((key, expires));
        }
    }

    public bool TryGet((string CallId, string FromTag) key, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out SipRejection? rejection)
    {
        long now = time.GetTimestamp();
        lock (gate)
        {
            if (entries.TryGetValue(key, out Entry? entry) && entry.Expires > now)
            {
                rejection = entry.Rejection;
                return true;
            }
        }

        rejection = null;
        return false;
    }

    private void Purge(long now)
    {
        while (order.TryPeek(out var head) && head.Expires <= now)
        {
            order.Dequeue();
            if (entries.TryGetValue(head.Key, out Entry? entry) && entry.Expires == head.Expires)
            {
                entries.Remove(head.Key);
            }
        }
    }

    private sealed record Entry(SipRejection Rejection, long Expires);
}

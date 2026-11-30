using System.Collections.Concurrent;

namespace HPD.Media.LiveKit;

/// <summary>
/// The grants one server API method needs (livekit <c>pkg/service/auth.go</c>): <c>roomCreate</c> for creating and deleting
/// rooms, <c>roomList</c> for listing them, <c>roomAdmin</c> of one room for its participants, tracks and data, and
/// <c>sip.call</c> for SIP calls.
/// </summary>
/// <param name="RoomCreate">The <c>video.roomCreate</c> grant.</param>
/// <param name="RoomList">The <c>video.roomList</c> grant.</param>
/// <param name="AdminRoom">The room of the <c>video.roomAdmin</c> grant, or null.</param>
/// <param name="SipCall">The <c>sip.call</c> grant.</param>
internal readonly record struct LiveKitServerGrant(bool RoomCreate, bool RoomList, string? AdminRoom, bool SipCall)
{
    public static LiveKitServerGrant Create => new(true, false, null, false);

    public static LiveKitServerGrant List => new(false, true, null, false);

    public static LiveKitServerGrant SipCalls => new(false, false, null, true);

    public static LiveKitServerGrant Admin(string room) => new(false, false, room, false);

    public static LiveKitServerGrant SipAdmin(string room) => new(false, false, room, true);
}

/// <summary>
/// Short-lived admin tokens of the server API, one per grant set: ten minutes long, reused until a minute before they expire,
/// so a busy client signs a token per grant set every nine minutes instead of per request.
/// </summary>
internal sealed class LiveKitServerTokens(LiveKitApiCredentials credentials, TimeProvider time)
{
    /// <summary>How long a minted admin token is valid.</summary>
    public static readonly TimeSpan TimeToLive = TimeSpan.FromMinutes(10);

    /// <summary>How long before its expiry a cached token is replaced.</summary>
    public static readonly TimeSpan RenewBefore = TimeSpan.FromMinutes(1);

    /// <summary>Above this many cached grant sets (one per administered room), expired ones are dropped.</summary>
    private const int TrimAbove = 256;

    private readonly ConcurrentDictionary<LiveKitServerGrant, Entry> cache = new();

    /// <summary>Gets the number of cached tokens.</summary>
    public int Count => cache.Count;

    /// <summary>Gets a valid token for the grant set, minted when none is cached or the cached one is about to expire.</summary>
    /// <param name="grant">The grants.</param>
    /// <param name="minted">Whether a new token was minted.</param>
    /// <returns>The token.</returns>
    public string Get(LiveKitServerGrant grant, out bool minted)
    {
        DateTimeOffset now = time.GetUtcNow();
        if (cache.TryGetValue(grant, out Entry? cached) && now < cached.ExpiresAt - RenewBefore)
        {
            minted = false;
            return cached.Token;
        }

        string token = LiveKitAccessToken.Create(credentials, new LiveKitTokenOptions
        {
            TimeToLive = TimeToLive,
            Video = grant.RoomCreate || grant.RoomList || grant.AdminRoom is not null
                ? new LiveKitVideoGrant
                {
                    RoomCreate = grant.RoomCreate,
                    RoomList = grant.RoomList,
                    RoomAdmin = grant.AdminRoom is not null,
                    Room = grant.AdminRoom
                }
                : null,
            Sip = grant.SipCall ? new LiveKitSipGrant { Call = true } : null
        }, time);
        cache[grant] = new Entry(token, now + TimeToLive);
        if (cache.Count > TrimAbove)
        {
            Trim(now);
        }

        minted = true;
        return token;
    }

    private void Trim(DateTimeOffset now)
    {
        foreach (KeyValuePair<LiveKitServerGrant, Entry> entry in cache)
        {
            if (now >= entry.Value.ExpiresAt - RenewBefore)
            {
                cache.TryRemove(entry);
            }
        }
    }

    private sealed record Entry(string Token, DateTimeOffset ExpiresAt);
}

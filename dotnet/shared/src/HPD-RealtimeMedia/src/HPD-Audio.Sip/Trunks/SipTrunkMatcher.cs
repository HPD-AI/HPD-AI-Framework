#nullable enable

using System.Diagnostics.CodeAnalysis;
using System.Net;
using HPD.Media.Sip;

namespace HPD.Audio.Sip;

/// <summary>The result of matching an incoming INVITE to a trunk (<see cref="SipTrunkMatcher.Match"/>).</summary>
public enum SipTrunkMatchStatus
{
    /// <summary>A trunk accepts the call: its source, number, authentication, and caller checks passed.</summary>
    Matched = 0,

    /// <summary>The source matches no trunk: answer <c>403 Forbidden</c>.</summary>
    UnknownSource = 1,

    /// <summary>A trunk accepts the source but no trunk accepts the called number: answer <c>404 Not Found</c>.</summary>
    NumberNotAccepted = 2,

    /// <summary>The trunk requires digest authentication and the request is not authenticated: challenge with <c>401</c> and <c>WWW-Authenticate</c>.</summary>
    AuthenticationRequired = 3,

    /// <summary>The request authenticated as another user than the trunk's: answer <c>403 Forbidden</c>.</summary>
    AuthenticationFailed = 4,

    /// <summary>The trunk does not allow the caller (<see cref="SipInboundTrunk.AllowedCallers"/>): answer <c>403 Forbidden</c>.</summary>
    CallerNotAllowed = 5
}

/// <summary>
/// The live state of a registration trunk that <see cref="SipTrunkMatcher.Match"/> uses: the Contact user it registered and
/// the connection its registration flow runs on.
/// </summary>
/// <param name="Trunk">The trunk's name.</param>
/// <param name="ContactUser">The user part of the Contact currently registered (<see cref="SipRegistration.Contact"/>), or null when unknown.</param>
/// <param name="ConnectionId">The stream connection the registration flow runs on (TCP, TLS), or null.</param>
public readonly record struct SipRegistrationBinding(string Trunk, string? ContactUser, string? ConnectionId);

/// <summary>What the endpoint knows about an incoming INVITE beyond the request itself, for <see cref="SipTrunkMatcher.Match"/>.</summary>
public readonly record struct SipTrunkMatchContext
{
    /// <summary>Gets the connection the INVITE arrived on, or null for the request's own <see cref="SipMessage.Transport"/>.</summary>
    public string? ConnectionId { get; init; }

    /// <summary>Gets the live state of the registration trunks, or null when none has registered yet.</summary>
    public IReadOnlyList<SipRegistrationBinding>? Registrations { get; init; }

    /// <summary>Gets the user name whose digest credentials the endpoint verified for this request, or null when it was not authenticated.</summary>
    public string? AuthenticatedUser { get; init; }
}

/// <summary>The outcome of matching an incoming INVITE to a trunk.</summary>
public sealed record SipTrunkMatch
{
    /// <summary>Gets the outcome.</summary>
    public required SipTrunkMatchStatus Status { get; init; }

    /// <summary>Gets the matched trunk; null for <see cref="SipTrunkMatchStatus.UnknownSource"/> and <see cref="SipTrunkMatchStatus.NumberNotAccepted"/>.</summary>
    public SipTrunk? Trunk { get; init; }

    /// <summary>Gets the called number (Request-URI user, else To user), or null when neither is a number.</summary>
    public SipPhoneNumber? CalledNumber { get; init; }

    /// <summary>Gets the caller number the caller filter used (asserted when the trunk is trusted, else the From user), or null.</summary>
    public SipPhoneNumber? CallerNumber { get; init; }

    /// <summary>Gets whether a trunk accepts the call.</summary>
    [MemberNotNullWhen(true, nameof(Trunk))]
    public bool IsMatched => Status == SipTrunkMatchStatus.Matched;

    /// <summary>
    /// Gets the response to send when the call is not accepted (403, 404, or the 401 challenge), or null when it matched.
    /// </summary>
    public int? ResponseStatus => Status switch
    {
        SipTrunkMatchStatus.Matched => null,
        SipTrunkMatchStatus.NumberNotAccepted => 404,
        SipTrunkMatchStatus.AuthenticationRequired => 401,
        _ => 403
    };
}

/// <summary>
/// Matches incoming INVITEs to trunks (design section 6.1 steps 2 to 4): the registration flow or Contact user, the source
/// address, and the called number pick the trunk; then its digest requirement and caller filter apply.
/// </summary>
/// <remarks>
/// <para>
/// A trunk with a <see cref="SipTrunk.Registration"/> matches the INVITEs its registrar delivers: those whose Request-URI user
/// is the registered Contact user or the address-of-record user, or that arrive on the registration's connection; a user
/// match outranks a connection match. Such a trunk matches nothing else; its <see cref="SipTrunk.Inbound"/> part, when
/// present, filters those calls (source <c>403</c>, number <c>404</c>). A registration match outranks every other trunk.
/// </para>
/// <para>
/// Other trunks with an <see cref="SipTrunk.Inbound"/> part match on source and called number, and the most specific one
/// wins. Specificity is, in order: a registration match (above); the longest matching source prefix, where any source match
/// beats an any-source trunk, so a trunk with <c>10.1.2.3/32</c> takes the calls from that address while a trunk with
/// <c>10.0.0.0/8</c> takes the rest of <c>10.x</c>; then a number match beats an any-number trunk. One trunk wins when it is at
/// least as specific as the other on both source and number and more specific on one.
/// </para>
/// <para>
/// Construction refuses trunk sets in which a call could match two trunks with neither winning: the same source range (or both
/// any source) with equal number specificity and overlapping numbers; or one trunk more specific in source and the other in
/// number (such as <c>10.0.0.0/8</c> with numbers against <c>10.1.2.3/32</c> without), unless a trunk with that exact source
/// range (or a narrower prefix containing it) and those numbers covers the overlap. Two registration trunks with the same
/// address-of-record user are refused too. So <see cref="Match"/> never has to guess.
/// </para>
/// <para>
/// No trunk: <see cref="SipTrunkMatchStatus.UnknownSource"/> (403) when no trunk accepts the source,
/// <see cref="SipTrunkMatchStatus.NumberNotAccepted"/> (404) when one does but none accepts the number. Then, in order: a
/// trunk with <see cref="SipInboundTrunk.Authentication"/> needs the request authenticated as its user
/// (<see cref="SipTrunkMatchStatus.AuthenticationRequired"/>, <see cref="SipTrunkMatchStatus.AuthenticationFailed"/>), and
/// <see cref="SipInboundTrunk.AllowedCallers"/> filters the caller (<see cref="SipTrunkMatchStatus.CallerNotAllowed"/>). The
/// caller filter runs only after authentication, so an unauthenticated request learns nothing about it.
/// </para>
/// <para>The matcher is immutable and thread-safe.</para>
/// </remarks>
public sealed class SipTrunkMatcher
{
    private readonly Entry[] inbound;
    private readonly Entry[] registered;
    private readonly SipTrunk[] trunks;

    /// <summary>Validates the trunks and builds the matcher.</summary>
    /// <param name="trunks">The trunks.</param>
    /// <exception cref="ArgumentException">A trunk is invalid, two trunks share a name or an address-of-record user, or two trunks can match the same call with equal specificity.</exception>
    public SipTrunkMatcher(IReadOnlyList<SipTrunk> trunks)
    {
        ArgumentNullException.ThrowIfNull(trunks);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var inboundEntries = new List<Entry>();
        var registeredEntries = new List<Entry>();
        this.trunks = new SipTrunk[trunks.Count];
        for (int i = 0; i < trunks.Count; i++)
        {
            SipTrunk trunk = trunks[i] ?? throw new ArgumentException($"Trunk {i} is null.", nameof(trunks));
            trunk.Validate();
            if (!names.Add(trunk.Name))
            {
                throw new ArgumentException($"Two trunks are named '{trunk.Name}'; trunk names must be unique (compared without regard to case).", nameof(trunks));
            }

            this.trunks[i] = trunk;
            if (trunk.Registration is null && trunk.Inbound is null)
            {
                continue;
            }

            var entry = new Entry(trunk);
            (trunk.Registration is null ? inboundEntries : registeredEntries).Add(entry);
        }

        for (int i = 0; i < registeredEntries.Count; i++)
        {
            for (int j = 0; j < i; j++)
            {
                if (string.Equals(registeredEntries[i].AorUser, registeredEntries[j].AorUser, StringComparison.Ordinal))
                {
                    throw new ArgumentException(
                        $"Trunks '{registeredEntries[j].Trunk.Name}' and '{registeredEntries[i].Trunk.Name}' register the same address-of-record user " +
                        $"'{registeredEntries[i].AorUser}', so calls addressed to it would match both.",
                        nameof(trunks));
                }
            }
        }

        for (int i = 0; i < inboundEntries.Count; i++)
        {
            for (int j = 0; j < i; j++)
            {
                CheckAmbiguity(inboundEntries[j], inboundEntries[i], inboundEntries);
            }
        }

        inbound = [.. inboundEntries];
        registered = [.. registeredEntries];
    }

    /// <summary>Gets the trunks, in configuration order.</summary>
    public IReadOnlyList<SipTrunk> Trunks => trunks;

    /// <summary>Finds a trunk by name (compared without regard to case).</summary>
    /// <param name="name">The trunk's name.</param>
    /// <param name="trunk">The trunk.</param>
    public bool TryGetTrunk(string name, [NotNullWhen(true)] out SipTrunk? trunk)
    {
        ArgumentNullException.ThrowIfNull(name);
        trunk = Array.Find(trunks, candidate => string.Equals(candidate.Name, name, StringComparison.OrdinalIgnoreCase));
        return trunk is not null;
    }

    /// <summary>
    /// Finds the trunk an outbound call goes through: the named trunk, or with a null name the only trunk that can place
    /// calls (one with an <see cref="SipTrunk.Outbound"/> or <see cref="SipTrunk.Registration"/> part).
    /// </summary>
    /// <param name="name">The trunk's name, or null.</param>
    /// <param name="trunk">The trunk.</param>
    /// <returns>False when the named trunk does not exist or cannot place calls, or when the name is null and not exactly one trunk can.</returns>
    public bool TryGetOutboundTrunk(string? name, [NotNullWhen(true)] out SipTrunk? trunk)
    {
        trunk = null;
        if (name is not null)
        {
            if (TryGetTrunk(name, out trunk) && CanPlaceCalls(trunk))
            {
                return true;
            }

            trunk = null;
            return false;
        }

        foreach (SipTrunk candidate in trunks)
        {
            if (!CanPlaceCalls(candidate))
            {
                continue;
            }

            if (trunk is not null)
            {
                trunk = null;
                return false;
            }

            trunk = candidate;
        }

        return trunk is not null;
    }

    /// <summary>Matches an incoming INVITE to a trunk and applies the trunk's authentication requirement and caller filter.</summary>
    /// <param name="source">The address the INVITE came from (the socket peer).</param>
    /// <param name="invite">The INVITE.</param>
    /// <param name="context">The arrival connection, the registration trunks' live state, and the authenticated user.</param>
    public SipTrunkMatch Match(IPEndPoint source, SipRequest invite, SipTrunkMatchContext context = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(invite);
        SipUri requestUri = invite.RequestUri;
        SipUri? toUri = invite.Headers.TryGet(SipHeaderFields.To, out SipNameAddress? to) ? to.Uri : null;
        SipPhoneNumber? called = SipCallIdentity.ReadCalledNumber(requestUri, toUri);

        if (MatchRegistration(requestUri, context.ConnectionId ?? invite.Transport?.ConnectionId, context.Registrations) is { } registration)
        {
            if (registration.Sources.Length > 0 && !registration.AcceptsSource(source.Address))
            {
                return new SipTrunkMatch { Status = SipTrunkMatchStatus.UnknownSource, CalledNumber = called };
            }

            if (registration.Numbers.Length > 0 && !registration.AcceptsNumber(called))
            {
                return new SipTrunkMatch { Status = SipTrunkMatchStatus.NumberNotAccepted, CalledNumber = called };
            }

            return Authorize(registration, invite, called, context);
        }

        // Construction guarantees that the matching trunks have a single most specific one, which dominates every other.
        Entry? best = null;
        int bestPrefix = 0;
        bool sourceAccepted = false;
        foreach (Entry entry in inbound)
        {
            if (entry.SourcePrefix(source.Address) is not { } prefix)
            {
                continue;
            }

            sourceAccepted = true;
            if (!entry.AcceptsNumber(called))
            {
                continue;
            }

            if (best is null || Dominates(prefix, entry.NumberSpecific, bestPrefix, best.NumberSpecific))
            {
                best = entry;
                bestPrefix = prefix;
            }
        }

        if (best is null)
        {
            return new SipTrunkMatch
            {
                Status = sourceAccepted ? SipTrunkMatchStatus.NumberNotAccepted : SipTrunkMatchStatus.UnknownSource,
                CalledNumber = called
            };
        }

        return Authorize(best, invite, called, context);
    }

    private static bool CanPlaceCalls(SipTrunk trunk) => trunk.Outbound is not null || trunk.Registration is not null;

    private static SipTrunkMatch Authorize(Entry entry, SipRequest invite, SipPhoneNumber? called, SipTrunkMatchContext context)
    {
        SipInboundTrunk? options = entry.Trunk.Inbound;
        if (options?.Authentication is { } credentials)
        {
            if (context.AuthenticatedUser is null)
            {
                return new SipTrunkMatch { Status = SipTrunkMatchStatus.AuthenticationRequired, Trunk = entry.Trunk, CalledNumber = called };
            }

            if (!string.Equals(context.AuthenticatedUser, credentials.UserName, StringComparison.Ordinal))
            {
                return new SipTrunkMatch { Status = SipTrunkMatchStatus.AuthenticationFailed, Trunk = entry.Trunk, CalledNumber = called };
            }
        }

        SipPhoneNumber? caller = SipCallIdentity.ReadCallerNumber(invite, options?.TrustIdentity == true);
        if (entry.Callers.Length > 0 && !entry.AcceptsCaller(caller))
        {
            return new SipTrunkMatch { Status = SipTrunkMatchStatus.CallerNotAllowed, Trunk = entry.Trunk, CalledNumber = called, CallerNumber = caller };
        }

        return new SipTrunkMatch { Status = SipTrunkMatchStatus.Matched, Trunk = entry.Trunk, CalledNumber = called, CallerNumber = caller };
    }

    // A user match (Contact user 4, address-of-record user 2) outranks a match on the registration's connection (1); equal
    // ranks keep configuration order.
    private Entry? MatchRegistration(SipUri requestUri, string? connectionId, IReadOnlyList<SipRegistrationBinding>? bindings)
    {
        Entry? best = null;
        int bestScore = 0;
        string? user = requestUri.IsSip ? requestUri.User : null;
        foreach (Entry entry in registered)
        {
            SipRegistrationBinding binding = default;
            if (bindings is not null)
            {
                foreach (SipRegistrationBinding candidate in bindings)
                {
                    if (string.Equals(candidate.Trunk, entry.Trunk.Name, StringComparison.OrdinalIgnoreCase))
                    {
                        binding = candidate;
                        break;
                    }
                }
            }

            int score = 0;
            if (user is not null && binding.ContactUser is not null && string.Equals(user, binding.ContactUser, StringComparison.Ordinal))
            {
                score += 4;
            }
            else if (user is not null && string.Equals(user, entry.AorUser, StringComparison.Ordinal))
            {
                score += 2;
            }

            if (connectionId is not null && binding.ConnectionId is not null && string.Equals(connectionId, binding.ConnectionId, StringComparison.Ordinal))
            {
                score += 1;
            }

            if (score > bestScore)
            {
                best = entry;
                bestScore = score;
            }
        }

        return best;
    }

    // Specificity of a trunk for one call: (matching source prefix, -1 for an any-source trunk; 1 when it lists numbers).
    private static bool Dominates(int xPrefix, int xNumber, int yPrefix, int yNumber) =>
        xPrefix >= yPrefix && xNumber >= yNumber && (xPrefix > yPrefix || xNumber > yNumber);

    // Every combination of sources and numbers both trunks accept must have a winner: one trunk more specific on both axes
    // there, or a third trunk that outranks both.
    private static void CheckAmbiguity(Entry a, Entry b, List<Entry> all)
    {
        List<SipPhoneNumber>? sharedNumbers = SharedNumbers(a, b, out bool anyNumber);
        if (!anyNumber && sharedNumbers!.Count == 0)
        {
            return;
        }

        foreach ((SipAddressRange? range, int aPrefix, int bPrefix) in SharedSources(a, b))
        {
            string from = range?.ToString() ?? "any source";
            string to = anyNumber ? "any number" : sharedNumbers![0].ToString();
            if (aPrefix == bPrefix && a.NumberSpecific == b.NumberSpecific)
            {
                throw new ArgumentException(
                    $"Trunks '{a.Trunk.Name}' and '{b.Trunk.Name}' can both match a call from {from} to {to} with equal specificity. " +
                    "Make their sources or numbers disjoint, or make one of them more specific.",
                    "trunks");
            }

            if (Dominates(aPrefix, a.NumberSpecific, bPrefix, b.NumberSpecific) || Dominates(bPrefix, b.NumberSpecific, aPrefix, a.NumberSpecific))
            {
                continue;
            }

            // One is more specific in source, the other in number (which lists numbers, so sharedNumbers is its list). A third
            // trunk with numbers and a source prefix at least as long, containing the whole shared range, outranks both.
            int prefix = Math.Max(aPrefix, bPrefix);
            Entry byNumber = a.NumberSpecific > b.NumberSpecific ? a : b;
            foreach (SipPhoneNumber number in sharedNumbers!)
            {
                if (!all.Exists(other => other.NumberSpecific > 0 && other.Covers(range!, prefix, number, byNumber.Trunk.DefaultCountryCode)))
                {
                    throw new ArgumentException(
                        $"Trunks '{a.Trunk.Name}' and '{b.Trunk.Name}' can both match a call from {range} to {number}, and neither is more " +
                        "specific (one has the longer source prefix, the other restricts numbers). Make their sources or numbers disjoint, " +
                        $"or add a trunk with the source {range} and that number.",
                        "trunks");
                }
            }
        }
    }

    // The source ranges both trunks accept, each with the prefix length either trunk matches it with (-1 for any source).
    // CIDR ranges either nest or are disjoint, so a shared range is the narrower of two overlapping ranges.
    private static IEnumerable<(SipAddressRange? Range, int APrefix, int BPrefix)> SharedSources(Entry a, Entry b)
    {
        if (a.Sources.Length == 0 && b.Sources.Length == 0)
        {
            yield return (null, -1, -1);
            yield break;
        }

        if (a.Sources.Length == 0 || b.Sources.Length == 0)
        {
            bool aAny = a.Sources.Length == 0;
            foreach (SipAddressRange range in (aAny ? b : a).Sources)
            {
                yield return aAny ? (range, -1, b.LongestContaining(range)) : (range, a.LongestContaining(range), -1);
            }

            yield break;
        }

        foreach (SipAddressRange x in a.Sources)
        {
            foreach (SipAddressRange y in b.Sources)
            {
                if (x.Overlaps(y))
                {
                    // Within the shared range each trunk matches with its longest range containing it.
                    SipAddressRange shared = x.PrefixLength >= y.PrefixLength ? x : y;
                    yield return (shared, a.LongestContaining(shared), b.LongestContaining(shared));
                }
            }
        }
    }

    // The numbers both trunks accept: anyNumber when neither lists numbers; else the listed numbers the other accepts.
    private static List<SipPhoneNumber>? SharedNumbers(Entry a, Entry b, out bool anyNumber)
    {
        anyNumber = a.Numbers.Length == 0 && b.Numbers.Length == 0;
        if (anyNumber)
        {
            return null;
        }

        if (a.Numbers.Length == 0 || b.Numbers.Length == 0)
        {
            return [.. (a.Numbers.Length == 0 ? b : a).Numbers];
        }

        var shared = new List<SipPhoneNumber>();
        foreach (SipPhoneNumber x in a.Numbers)
        {
            foreach (SipPhoneNumber y in b.Numbers)
            {
                if (x.Matches(y, a.Trunk.DefaultCountryCode) || x.Matches(y, b.Trunk.DefaultCountryCode))
                {
                    shared.Add(x);
                    break;
                }
            }
        }

        return shared;
    }

    private sealed class Entry
    {
        public Entry(SipTrunk trunk)
        {
            Trunk = trunk;
            SipInboundTrunk? options = trunk.Inbound;
            Sources = options is null ? [] : [.. options.AllowedSources];
            Numbers = options is null ? [] : SipTrunkValidation.Numbers(options.Numbers, trunk.DefaultCountryCode, trunk.Name, "trunk.Inbound.Numbers");
            Callers = options is null ? [] : SipTrunkValidation.Numbers(options.AllowedCallers, trunk.DefaultCountryCode, trunk.Name, "trunk.Inbound.AllowedCallers");
            AorUser = trunk.Registration?.AddressOfRecord.Uri.User;
        }

        public SipTrunk Trunk { get; }

        public SipAddressRange[] Sources { get; }

        public SipPhoneNumber[] Numbers { get; }

        public SipPhoneNumber[] Callers { get; }

        public string? AorUser { get; }

        public int NumberSpecific => Numbers.Length > 0 ? 1 : 0;

        // The longest prefix of this trunk's ranges containing the address, -1 for an any-source trunk, null for no match.
        public int? SourcePrefix(IPAddress address)
        {
            if (Sources.Length == 0)
            {
                return -1;
            }

            int? longest = null;
            foreach (SipAddressRange range in Sources)
            {
                if (range.Contains(address) && (longest is null || range.PrefixLength > longest))
                {
                    longest = range.PrefixLength;
                }
            }

            return longest;
        }

        // The longest prefix of this trunk's ranges containing all of shared (which overlaps one of them).
        public int LongestContaining(SipAddressRange shared)
        {
            int longest = -1;
            foreach (SipAddressRange range in Sources)
            {
                if (range.Contains(shared) && range.PrefixLength > longest)
                {
                    longest = range.PrefixLength;
                }
            }

            return longest;
        }

        public bool AcceptsSource(IPAddress address)
        {
            if (Sources.Length == 0)
            {
                return true;
            }

            foreach (SipAddressRange range in Sources)
            {
                if (range.Contains(address))
                {
                    return true;
                }
            }

            return false;
        }

        public bool AcceptsNumber(SipPhoneNumber? number) => Numbers.Length == 0 || Accepts(Numbers, number);

        // Whether every call from range to number reaches this trunk with a source prefix of at least prefix.
        public bool Covers(SipAddressRange range, int prefix, SipPhoneNumber number, string? otherCountryCode) =>
            Array.Exists(Sources, own => own.Contains(range) && own.PrefixLength >= prefix) &&
            Array.Exists(Numbers, own => own.Matches(number, Trunk.DefaultCountryCode) || own.Matches(number, otherCountryCode));

        public bool AcceptsCaller(SipPhoneNumber? number) => Callers.Length == 0 || Accepts(Callers, number);

        private bool Accepts(SipPhoneNumber[] list, SipPhoneNumber? number)
        {
            if (number is null)
            {
                return false;
            }

            foreach (SipPhoneNumber candidate in list)
            {
                if (candidate.Matches(number, Trunk.DefaultCountryCode))
                {
                    return true;
                }
            }

            return false;
        }
    }
}

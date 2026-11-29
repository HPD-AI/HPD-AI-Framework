#nullable enable

using System.Security.Cryptography;
using System.Text;

namespace HPD.Media.Sip;

/// <summary>
/// Answers digest challenges for one logical request and its retries, and for the later requests of a dialog when
/// credentials are sent pre-emptively (RFC 3261 section 22.2, RFC 7616, RFC 8760).
/// </summary>
/// <remarks>
/// <para>
/// Use: call <see cref="BeginRequest"/> when a new logical request starts; on each 401 or 407 call
/// <see cref="HandleChallenges(SipResponse)"/> with every challenge of the response; when it says
/// <see cref="SipDigestChallengeOutcome.Retry"/>, build the retry (same Call-ID and From tag, CSeq + 1, new branch) and
/// add the headers <see cref="WriteAuthorizations"/> produces. The client keeps the answered challenges, so the headers
/// for a proxy realm stay on the request when a registrar later challenges as well (<c>re/sip/auth.c:293-305</c>).
/// </para>
/// <para>
/// Rules: <c>WWW-Authenticate</c> is answered with <c>Authorization</c> and <c>Proxy-Authenticate</c> with
/// <c>Proxy-Authorization</c>; exactly one header per realm, choosing among a realm's challenges by
/// <see cref="SipCredentials.Selection"/> (pjsip answers every challenge, <c>pj/sip_auth_client.c:1746-1830</c>; that
/// breaks Asterisk 18.5 and FreeSWITCH 1.10.6 when SHA-256 comes first, <c>ss/core/SIP/SIPRequest.cs:358-364</c>);
/// <c>qop=auth</c> when offered, <c>auth-int</c> when it is the only qop offered, the RFC 2069 form without qop;
/// <c>nc</c> counts per nonce and <c>cnonce</c> is 16 random bytes per nonce (<c>pj/sip_auth_client.c:676-677, 746-803</c>);
/// <c>opaque</c> and <c>algorithm</c> are echoed as challenged and <c>algorithm</c> is omitted when the challenge omitted
/// it. A realm challenged again without <c>stale=true</c> after it was answered in this request means the credentials
/// were rejected (<c>pj/sip_auth_client.c:1655-1676</c>); <c>stale=true</c> with a new nonce retries without counting as a
/// failure, at most <see cref="MaxStaleRetries"/> times (<c>pj/sip_auth_client.c:1678-1690</c>); at most
/// <see cref="MaxRounds"/> challenge rounds per logical request.
/// </para>
/// <para>Instances are thread safe; the layers above use one per request or per dialog.</para>
/// </remarks>
internal sealed class SipDigestClient
{
    /// <summary>The most <c>stale=true</c> retries per logical request (<c>pjinc/sip_config.h:1358</c>).</summary>
    public const int MaxStaleRetries = 3;

    /// <summary>The most challenge rounds per logical request.</summary>
    public const int MaxRounds = 5;

    private readonly IReadOnlyList<SipCredentials> credentials;
    private readonly Func<string> createCnonce;
    private readonly List<RealmState> realms = [];
    private readonly Lock gate = new();
    private int generation;
    private int rounds;
    private int staleRetries;

    /// <summary>Creates a client that answers with <paramref name="credentials"/>.</summary>
    /// <exception cref="ArgumentException">The credentials are invalid.</exception>
    public SipDigestClient(SipCredentials credentials)
        : this([credentials])
    {
    }

    /// <summary>
    /// Creates a client that answers each realm with the first entry of <paramref name="credentials"/> that applies to it
    /// (<see cref="SipCredentials.Realm"/>) and can answer one of its challenges.
    /// </summary>
    /// <param name="credentials">The credentials, in lookup order.</param>
    /// <param name="createCnonce">Creates client nonces; null for 16 random bytes as hexadecimal. Tests pass fixed values.</param>
    /// <exception cref="ArgumentException">The list is empty or an entry is invalid.</exception>
    public SipDigestClient(IReadOnlyList<SipCredentials> credentials, Func<string>? createCnonce = null)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        if (credentials.Count == 0)
        {
            throw new ArgumentException("At least one SipCredentials is required.", nameof(credentials));
        }

        foreach (SipCredentials entry in credentials)
        {
            ArgumentNullException.ThrowIfNull(entry, nameof(credentials));
            entry.Validate(nameof(credentials));
        }

        this.credentials = credentials;
        this.createCnonce = createCnonce ?? CreateRandomCnonce;
    }

    /// <summary>Gets whether the client holds answered challenges it can send pre-emptively.</summary>
    public bool HasChallenges
    {
        get
        {
            lock (gate)
            {
                return realms.Count > 0;
            }
        }
    }

    /// <summary>
    /// Starts a new logical request: resets the round and stale counters. Answered challenges stay, so
    /// <see cref="WriteAuthorizations"/> can send them pre-emptively with the next nonce count;
    /// a challenge to a pre-emptive answer is handled as a first challenge, not as a rejection.
    /// </summary>
    public void BeginRequest()
    {
        lock (gate)
        {
            generation++;
            rounds = 0;
            staleRetries = 0;
        }
    }

    /// <summary>Forgets every answered challenge.</summary>
    public void Clear()
    {
        lock (gate)
        {
            realms.Clear();
        }
    }

    /// <summary>
    /// Processes the challenges of a 401 or 407 response (RFC 3261 section 22.2, RFC 8760 section 2.4).
    /// </summary>
    /// <param name="statusCode">The response status code, reported in failures.</param>
    /// <param name="challenges">Every Digest challenge of the response, <c>WWW-Authenticate</c> and <c>Proxy-Authenticate</c>, in header order.</param>
    /// <returns>Whether to retry, or why not.</returns>
    public SipDigestChallengeResult HandleChallenges(int statusCode, IReadOnlyList<SipDigestChallenge> challenges)
    {
        ArgumentNullException.ThrowIfNull(challenges);
        lock (gate)
        {
            if (++rounds > MaxRounds)
            {
                return new SipDigestChallengeResult(SipDigestChallengeOutcome.RoundLimit, challenges.Count > 0 ? challenges[0].Realm : null, statusCode);
            }

            bool answered = false;
            string? noCredentialsRealm = null, unsupportedRealm = null;
            var seen = new List<(bool Proxy, string Realm)>(2);
            foreach (SipDigestChallenge first in challenges)
            {
                if (seen.Contains((first.IsProxy, first.Realm)))
                {
                    continue;
                }

                seen.Add((first.IsProxy, first.Realm));
                (SipCredentials? credential, SipDigestChallenge? chosen, bool realmKnown) = Choose(challenges, first.IsProxy, first.Realm);
                if (chosen is null)
                {
                    if (realmKnown)
                    {
                        unsupportedRealm ??= first.Realm;
                    }
                    else
                    {
                        noCredentialsRealm ??= first.Realm;
                    }

                    continue;
                }

                int index = FindRealm(first.IsProxy, first.Realm);
                RealmState? existing = index >= 0 ? realms[index] : null;
                if (existing is not null && existing.Answered && existing.Generation == generation)
                {
                    // Answered in this request and challenged again: stale=true with a fresh nonce retries; anything else
                    // (no stale, or stale with the nonce we already used) means the credentials were rejected.
                    if (!chosen.Stale || string.Equals(chosen.Nonce, existing.Challenge.Nonce, StringComparison.Ordinal))
                    {
                        return new SipDigestChallengeResult(SipDigestChallengeOutcome.Rejected, first.Realm, statusCode);
                    }

                    if (++staleRetries > MaxStaleRetries)
                    {
                        return new SipDigestChallengeResult(SipDigestChallengeOutcome.StaleLimit, first.Realm, statusCode);
                    }
                }

                // A nonce keeps its cnonce and nonce count (the count only grows per nonce, RFC 7616 section 3.4); a new
                // nonce starts at 1 with a fresh cnonce.
                RealmState state = existing is not null && string.Equals(existing.Challenge.Nonce, chosen.Nonce, StringComparison.Ordinal)
                    ? new RealmState(chosen, credential!, generation) { Cnonce = existing.Cnonce, NonceCount = existing.NonceCount }
                    : NewState(chosen, credential!);
                if (index >= 0)
                {
                    realms[index] = state;
                }
                else
                {
                    realms.Add(state);
                }

                answered = true;
            }

            if (answered)
            {
                return new SipDigestChallengeResult(SipDigestChallengeOutcome.Retry, null, statusCode);
            }

            return unsupportedRealm is not null
                ? new SipDigestChallengeResult(SipDigestChallengeOutcome.NoUsableChallenge, unsupportedRealm, statusCode)
                : new SipDigestChallengeResult(
                    noCredentialsRealm is not null ? SipDigestChallengeOutcome.NoCredentials : SipDigestChallengeOutcome.NoUsableChallenge,
                    noCredentialsRealm,
                    statusCode);
        }
    }

    /// <summary>
    /// Processes a 401 or 407 response: every Digest challenge of its <c>WWW-Authenticate</c> and
    /// <c>Proxy-Authenticate</c> headers, in header order (see <see cref="HandleChallenges(int, IReadOnlyList{SipDigestChallenge})"/>).
    /// </summary>
    public SipDigestChallengeResult HandleChallenges(SipResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);
        var challenges = new List<SipDigestChallenge>(2);
        foreach (string value in response.Headers.GetAll(SipHeaderNames.WwwAuthenticate))
        {
            SipDigestChallenge.ParseAll(value, proxy: false, challenges);
        }

        foreach (string value in response.Headers.GetAll(SipHeaderNames.ProxyAuthenticate))
        {
            SipDigestChallenge.ParseAll(value, proxy: true, challenges);
        }

        return HandleChallenges(response.StatusCode, challenges);
    }

    /// <summary>
    /// Replaces the <c>Authorization</c> and <c>Proxy-Authorization</c> headers of <paramref name="request"/> with one
    /// value per answered realm, computed over its method, Request-URI as written, and body. Not for ACK (which copies
    /// the INVITE's credentials, RFC 3261 section 22.1) or CANCEL (never authenticated).
    /// </summary>
    /// <returns>The number of headers added.</returns>
    /// <exception cref="InvalidOperationException">The request is a received (read-only) message.</exception>
    public int Authorize(SipRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var headers = new List<SipDigestHeader>(2);
        WriteAuthorizations(request.Method.Name, request.RequestUri.ToString(), request.Body.Span, headers);
        request.Headers.Remove(SipHeaderNames.Authorization);
        request.Headers.Remove(SipHeaderNames.ProxyAuthorization);
        foreach (SipDigestHeader header in headers)
        {
            request.Headers.Add(header.Proxy ? SipHeaderNames.ProxyAuthorization : SipHeaderNames.Authorization, header.Value);
        }

        return headers.Count;
    }

    /// <summary>
    /// Writes one <c>Authorization</c> or <c>Proxy-Authorization</c> value per answered realm into
    /// <paramref name="destination"/>, advancing each nonce count.
    /// </summary>
    /// <param name="method">The request method (for ACK, the INVITE's credentials are copied instead; CANCEL is never authenticated).</param>
    /// <param name="requestUri">The Request-URI exactly as the request carries it (not the To URI).</param>
    /// <param name="body">The exact body bytes, hashed for <c>auth-int</c>; empty for no body.</param>
    /// <param name="destination">Receives the header values.</param>
    /// <returns>The number of values written.</returns>
    public int WriteAuthorizations(string method, string requestUri, ReadOnlySpan<byte> body, List<SipDigestHeader> destination)
    {
        ArgumentNullException.ThrowIfNull(method);
        ArgumentNullException.ThrowIfNull(requestUri);
        ArgumentNullException.ThrowIfNull(destination);
        lock (gate)
        {
            foreach (RealmState state in realms)
            {
                destination.Add(new SipDigestHeader(state.Challenge.IsProxy, Format(state, method, requestUri, body)));
                state.Answered = true;
            }

            return realms.Count;
        }
    }

    /// <summary>
    /// Computes the value of one <c>Authorization</c> header for <paramref name="challenge"/> with fixed client values:
    /// the computation <see cref="WriteAuthorizations"/> performs, exposed for vectors.
    /// </summary>
    internal static string FormatAuthorization(
        SipCredentials credentials, SipDigestChallenge challenge, string method, string requestUri, ReadOnlySpan<byte> body, string cnonce, uint nonceCount)
    {
        var state = new RealmState(challenge, credentials, 0) { Cnonce = cnonce, NonceCount = nonceCount - 1 };
        return Format(state, method, requestUri, body);
    }

    private (SipCredentials? Credential, SipDigestChallenge? Chosen, bool RealmKnown) Choose(
        IReadOnlyList<SipDigestChallenge> challenges, bool proxy, string realm)
    {
        bool realmKnown = false;
        foreach (SipCredentials credential in credentials)
        {
            if (!credential.AppliesTo(realm))
            {
                continue;
            }

            realmKnown = true;
            SipDigestChallenge? chosen = null;
            if (credential.Selection == SipDigestSelection.ServerOrder)
            {
                foreach (SipDigestChallenge challenge in challenges)
                {
                    if (Matches(challenge, proxy, realm) && challenge.IsUsable && credential.CanAnswer(challenge.Algorithm!.Value))
                    {
                        chosen = challenge;
                        break;
                    }
                }
            }
            else
            {
                foreach (SipDigestAlgorithm algorithm in credential.Algorithms)
                {
                    foreach (SipDigestChallenge challenge in challenges)
                    {
                        if (Matches(challenge, proxy, realm) && challenge.IsUsable && challenge.Algorithm == algorithm && credential.CanAnswer(algorithm))
                        {
                            chosen = challenge;
                            break;
                        }
                    }

                    if (chosen is not null)
                    {
                        break;
                    }
                }
            }

            if (chosen is not null)
            {
                return (credential, chosen, true);
            }
        }

        return (null, null, realmKnown);

        static bool Matches(SipDigestChallenge challenge, bool proxy, string realm) =>
            challenge.IsProxy == proxy && string.Equals(challenge.Realm, realm, StringComparison.Ordinal);
    }

    private int FindRealm(bool proxy, string realm)
    {
        for (int i = 0; i < realms.Count; i++)
        {
            if (realms[i].Challenge.IsProxy == proxy && string.Equals(realms[i].Challenge.Realm, realm, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
    }

    private static string Format(RealmState state, string method, string requestUri, ReadOnlySpan<byte> body)
    {
        SipDigestChallenge challenge = state.Challenge;
        SipDigestAlgorithm algorithm = challenge.Algorithm!.Value;
        string qop = !challenge.HasQop ? "" : challenge.QopAuth ? "auth" : "auth-int";
        bool session = SipDigest.IsSession(algorithm);

        // RFC 7616 section 3.4.2: the session A1 needs a cnonce even in the (non-standard) case of a challenge without qop.
        bool sendCnonce = qop.Length > 0 || session;
        Span<char> nc = stackalloc char[SipDigest.NonceCountLength];
        if (qop.Length > 0)
        {
            state.NonceCount++;
            SipDigest.WriteNonceCount(state.NonceCount, nc);
        }

        Span<char> baseHa1 = stackalloc char[SipDigest.MaxHexLength];
        Span<char> ha1 = stackalloc char[SipDigest.MaxHexLength];
        Span<char> response = stackalloc char[SipDigest.MaxHexLength];
        int baseLength = state.Credentials.WriteBaseHa1(algorithm, challenge.Realm, baseHa1);
        int ha1Length = SipDigest.ComputeHa1(algorithm, baseHa1[..baseLength], challenge.Nonce, state.Cnonce, ha1);
        int responseLength = SipDigest.ComputeResponse(
            algorithm, ha1[..ha1Length], challenge.Nonce, qop.Length > 0 ? nc : default, state.Cnonce, qop, method, requestUri, body, response);
        baseHa1.Clear();
        ha1.Clear();

        var builder = new StringBuilder(256);
        builder.Append("Digest username=");
        if (challenge.UserHash)
        {
            Span<char> userHash = stackalloc char[SipDigest.MaxHexLength];
            int userHashLength = SipDigest.ComputeUserHash(algorithm, state.Credentials.UserName, challenge.Realm, userHash);
            builder.Append('"').Append(userHash[..userHashLength]).Append('"');
        }
        else
        {
            SipAuthParamWriter.AppendQuoted(builder, state.Credentials.UserName);
        }

        builder.Append(", realm=");
        SipAuthParamWriter.AppendQuoted(builder, challenge.Realm);
        builder.Append(", nonce=");
        SipAuthParamWriter.AppendQuoted(builder, challenge.Nonce);

        // RFC 8760 section 2.6 item 2: uri is always quoted.
        builder.Append(", uri=");
        SipAuthParamWriter.AppendQuoted(builder, requestUri);
        builder.Append(", response=\"").Append(response[..responseLength]).Append('"');
        if (challenge.AlgorithmToken is not null)
        {
            builder.Append(", algorithm=").Append(challenge.AlgorithmToken);
        }

        if (sendCnonce)
        {
            builder.Append(", cnonce=");
            SipAuthParamWriter.AppendQuoted(builder, state.Cnonce);
        }

        if (challenge.Opaque is not null)
        {
            builder.Append(", opaque=");
            SipAuthParamWriter.AppendQuoted(builder, challenge.Opaque);
        }

        if (qop.Length > 0)
        {
            builder.Append(", qop=").Append(qop).Append(", nc=").Append(nc);
        }

        if (challenge.UserHash)
        {
            builder.Append(", userhash=true");
        }

        return builder.ToString();
    }

    private static string CreateRandomCnonce()
    {
        Span<byte> random = stackalloc byte[16];
        RandomNumberGenerator.Fill(random);
        return Convert.ToHexStringLower(random);
    }

    private sealed class RealmState
    {
        public RealmState(SipDigestChallenge challenge, SipCredentials credentials, int generation)
        {
            Challenge = challenge;
            Credentials = credentials;
            Generation = generation;
        }

        public SipDigestChallenge Challenge { get; }

        public SipCredentials Credentials { get; }

        // The cnonce and nonce count belong to the challenge's nonce; a new challenge creates a new state.
        public string Cnonce { get; init; } = "";

        public uint NonceCount { get; set; }

        public bool Answered { get; set; }

        // The request generation in which the challenge arrived; a pre-emptive answer in a later request does not change it.
        public int Generation { get; }
    }

    private RealmState NewState(SipDigestChallenge challenge, SipCredentials credential) =>
        new(challenge, credential, generation) { Cnonce = createCnonce() };
}

/// <summary>One <c>Authorization</c> (<see cref="Proxy"/> false) or <c>Proxy-Authorization</c> (true) header value.</summary>
internal readonly record struct SipDigestHeader(bool Proxy, string Value);

/// <summary>What a client does after a 401 or 407.</summary>
internal enum SipDigestChallengeOutcome
{
    /// <summary>Retry the request with <see cref="SipDigestClient.WriteAuthorizations"/>.</summary>
    Retry,

    /// <summary>No credentials apply to the challenged realm: the 401 or 407 is the final response.</summary>
    NoCredentials,

    /// <summary>
    /// No challenge can be answered: no Digest challenge, unknown algorithms or qop values only, or algorithms the
    /// credentials do not allow. The 401 or 407 is the final response.
    /// </summary>
    NoUsableChallenge,

    /// <summary>A realm answered in this request was challenged again without a fresh stale nonce: the credentials were rejected.</summary>
    Rejected,

    /// <summary>More than <see cref="SipDigestClient.MaxStaleRetries"/> stale nonces in one request.</summary>
    StaleLimit,

    /// <summary>More than <see cref="SipDigestClient.MaxRounds"/> challenge rounds in one request.</summary>
    RoundLimit
}

/// <summary>The outcome of <see cref="SipDigestClient.HandleChallenges(int, IReadOnlyList{SipDigestChallenge})"/>.</summary>
/// <param name="Outcome">What to do.</param>
/// <param name="Realm">The realm the failure concerns, or null.</param>
/// <param name="StatusCode">The challenge's status code (401 or 407).</param>
internal readonly record struct SipDigestChallengeResult(SipDigestChallengeOutcome Outcome, string? Realm, int StatusCode)
{
    /// <summary>
    /// Gets the exception that reports a final authentication failure (<see cref="SipDigestChallengeOutcome.Rejected"/>,
    /// <see cref="SipDigestChallengeOutcome.StaleLimit"/>, <see cref="SipDigestChallengeOutcome.RoundLimit"/>), or null.
    /// </summary>
    public SipAuthenticationFailedException? ToException() => Outcome switch
    {
        SipDigestChallengeOutcome.Rejected => new SipAuthenticationFailedException(Realm ?? "", StatusCode, SipAuthenticationFailureReason.CredentialsRejected),
        SipDigestChallengeOutcome.StaleLimit => new SipAuthenticationFailedException(Realm ?? "", StatusCode, SipAuthenticationFailureReason.StaleNonceLimit),
        SipDigestChallengeOutcome.RoundLimit => new SipAuthenticationFailedException(Realm ?? "", StatusCode, SipAuthenticationFailureReason.RoundLimit),
        _ => null
    };
}

/// <summary>Why digest authentication of a request failed.</summary>
public enum SipAuthenticationFailureReason
{
    /// <summary>The server challenged again after the credentials were sent: they were rejected.</summary>
    CredentialsRejected = 0,

    /// <summary>The server answered with <c>stale=true</c> more than three times in one request.</summary>
    StaleNonceLimit = 1,

    /// <summary>The request was challenged more than five times.</summary>
    RoundLimit = 2
}

/// <summary>
/// Thrown when a request fails digest authentication: the server rejected the credentials for a realm, kept answering
/// with stale nonces, or kept challenging. A 401 or 407 for a realm without credentials is not an authentication failure;
/// it is returned as the final response.
/// </summary>
public sealed class SipAuthenticationFailedException : Exception
{
    /// <summary>Creates the exception.</summary>
    /// <param name="realm">The realm whose authentication failed.</param>
    /// <param name="statusCode">The status code of the last challenge (401 or 407).</param>
    /// <param name="reason">Why it failed.</param>
    public SipAuthenticationFailedException(string realm, int statusCode, SipAuthenticationFailureReason reason)
        : base(CreateMessage(realm, statusCode, reason))
    {
        Realm = realm;
        StatusCode = statusCode;
        Reason = reason;
    }

    /// <summary>Gets the realm whose authentication failed.</summary>
    public string Realm { get; }

    /// <summary>Gets the status code of the last challenge (401 or 407).</summary>
    public int StatusCode { get; }

    /// <summary>Gets why authentication failed.</summary>
    public SipAuthenticationFailureReason Reason { get; }

    private static string CreateMessage(string realm, int statusCode, SipAuthenticationFailureReason reason) => reason switch
    {
        SipAuthenticationFailureReason.StaleNonceLimit => $"Digest authentication for realm \"{realm}\" failed: {statusCode} with stale nonces too many times.",
        SipAuthenticationFailureReason.RoundLimit => $"Digest authentication for realm \"{realm}\" failed: challenged ({statusCode}) too many times.",
        _ => $"Digest authentication for realm \"{realm}\" failed: the credentials were rejected ({statusCode})."
    };
}

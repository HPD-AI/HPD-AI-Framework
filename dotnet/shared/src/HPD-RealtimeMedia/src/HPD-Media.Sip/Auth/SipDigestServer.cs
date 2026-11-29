#nullable enable

using System.Buffers;
using System.Buffers.Binary;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;

namespace HPD.Media.Sip;

/// <summary>
/// Options of a <see cref="SipDigestServer"/>: the realm it challenges for, the nonce key, the algorithms it offers, and
/// nonce lifetime and replay protection.
/// </summary>
public sealed record SipDigestServerOptions
{
    private static readonly SipDigestAlgorithm[] DefaultAlgorithms = [SipDigestAlgorithm.Md5, SipDigestAlgorithm.Sha256];

    /// <summary>Gets the realm challenged for and accepted (RFC 3261 section 22.1).</summary>
    public required string Realm { get; init; }

    /// <summary>
    /// Gets the key that signs nonces: at least 32 random bytes. Servers that share the key verify each other's nonces,
    /// so a request may be challenged by one instance and verified by another.
    /// </summary>
    public required ReadOnlyMemory<byte> Key { get; init; }

    /// <summary>
    /// Gets the algorithms offered, one challenge each in this order, which is the order of preference (RFC 8760
    /// section 2.3). The default is MD5 then SHA-256: MD5 first because Asterisk and FreeSWITCH clients fail when a
    /// stronger algorithm comes first, SHA-256 for clients that prefer it.
    /// </summary>
    public IReadOnlyList<SipDigestAlgorithm> Algorithms { get; init; } = DefaultAlgorithms;

    /// <summary>
    /// Gets how long a nonce is accepted after it was issued. The default is 5 minutes; an older nonce gets a
    /// <c>stale=true</c> challenge (livekit uses 30 s, <c>lk/digest_nonce.go:29</c>, short enough to fail slow user agents).
    /// </summary>
    public TimeSpan NonceLifetime { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>Gets whether challenges offer <c>qop="auth"</c> (RFC 8760 section 2.6 item 8: a UAS always sends qop). The default is true.</summary>
    public bool QopAuth { get; init; } = true;

    /// <summary>Gets whether a nonce is bound to the Call-ID of the request it challenged, so it verifies only within that call. The default is true.</summary>
    public bool BindNonceToCallId { get; init; } = true;

    /// <summary>
    /// Gets how many nonces the replay cache tracks (the highest nonce count per nonce, or the CSeq numbers seen for a
    /// nonce used without qop). When it is full the least recently used entry is dropped, and nonces issued before a
    /// dropped live entry are answered as stale so they cannot be replayed. The default is 100,000.
    /// </summary>
    public int ReplayCacheCapacity { get; init; } = 100_000;

    /// <summary>Gets the clock that stamps and ages nonces.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;
}

/// <summary>
/// The secret of one user as a <see cref="SipDigestSecretLookup"/> returns it: the password, or precomputed HA1 values
/// H(username:realm:password) per algorithm. <see cref="ToString"/> never reveals either.
/// </summary>
public sealed record SipDigestSecret
{
    /// <summary>Gets the password, or null when only <see cref="Ha1"/> values are known.</summary>
    public string? Password { get; init; }

    /// <summary>
    /// Gets HA1 values as hexadecimal keyed by algorithm, or null. A session variant uses its own entry, else its base
    /// algorithm's. Used in preference to <see cref="Password"/>.
    /// </summary>
    public IReadOnlyDictionary<SipDigestAlgorithm, string>? Ha1 { get; init; }

    /// <summary>Returns which kinds of secret are present, never the secret itself.</summary>
    public override string ToString() =>
        $"SipDigestSecret {{ Password = {(Password is null ? "(none)" : "***")}, Ha1 = {(Ha1 is null ? "(none)" : "[" + string.Join(", ", Ha1.Keys) + "] = ***")} }}";

    internal string? FindHa1(SipDigestAlgorithm algorithm)
    {
        if (Ha1 is null)
        {
            return null;
        }

        if (Ha1.TryGetValue(algorithm, out string? value))
        {
            return value;
        }

        return SipDigest.IsSession(algorithm) && Ha1.TryGetValue(SipDigest.GetBase(algorithm), out value) ? value : null;
    }
}

/// <summary>Looks up the secret of <paramref name="userName"/> in <paramref name="realm"/>; null when the user is unknown.</summary>
/// <param name="userName">The username from the credentials.</param>
/// <param name="realm">The realm (always the server's realm).</param>
/// <param name="cancellationToken">Cancels the lookup.</param>
public delegate ValueTask<SipDigestSecret?> SipDigestSecretLookup(string userName, string realm, CancellationToken cancellationToken);

/// <summary>The outcome of verifying digest credentials.</summary>
public enum SipDigestVerificationStatus
{
    /// <summary>The credentials verified: right response, fresh nonce issued by this server for this call, not replayed.</summary>
    Valid = 0,

    /// <summary>The request carries no digest credentials for the server's realm; challenge it.</summary>
    Missing = 1,

    /// <summary>
    /// The credentials are malformed or inconsistent: a required parameter missing, <c>username</c> with
    /// <c>username*</c>, a bad <c>nc</c>, an unknown <c>qop</c>, <c>userhash</c> (never challenged for), or a <c>uri</c>
    /// that differs from the Request-URI (RFC 7616 section 3.4.6). Answer 400.
    /// </summary>
    Malformed = 2,

    /// <summary>The lookup found no such user.</summary>
    UnknownUser = 3,

    /// <summary>The response digest is wrong: wrong password, or a request altered on the way.</summary>
    WrongResponse = 4,

    /// <summary>The response is right but the nonce expired (or predates dropped replay state); challenge with <c>stale=true</c>.</summary>
    StaleNonce = 5,

    /// <summary>The nonce was not issued by a server holding the key, or was issued for another Call-ID.</summary>
    ForeignNonce = 6,

    /// <summary>The nonce count did not increase, or a nonce without qop was used again for the same request.</summary>
    Replayed = 7,

    /// <summary>The credentials use an algorithm the server does not offer, or one the user's secret has no HA1 for.</summary>
    AlgorithmNotAllowed = 8
}

/// <summary>The result of <see cref="SipDigestServer.VerifyAsync(SipRequest, SipDigestSecretLookup, bool, CancellationToken)"/>.</summary>
/// <param name="Status">The outcome.</param>
/// <param name="UserName">The username from the credentials, or null when none were parsed.</param>
/// <param name="Algorithm">The algorithm the credentials used, or null when none were parsed.</param>
public readonly record struct SipDigestVerification(SipDigestVerificationStatus Status, string? UserName, SipDigestAlgorithm? Algorithm)
{
    /// <summary>Gets whether the credentials verified.</summary>
    public bool IsValid => Status == SipDigestVerificationStatus.Valid;

    /// <summary>Gets whether the next challenge carries <c>stale=true</c> (<see cref="SipDigestVerificationStatus.StaleNonce"/>).</summary>
    public bool ChallengeStale => Status == SipDigestVerificationStatus.StaleNonce;
}

/// <summary>
/// Challenges requests and verifies digest credentials for one realm (inbound trunk and phone authentication; RFC 3261
/// section 22, RFC 7616, RFC 8760).
/// </summary>
/// <remarks>
/// <para>
/// Nonces are stateless: base64url(issued-at microseconds (8) ‖ random (12) ‖ HMAC-SHA256(key, issued-at ‖ random ‖ realm ‖
/// Call-ID)[0..16]). Any instance with the key verifies them; they are bound to the Call-ID like livekit's sealed nonce
/// (<c>lk/digest_nonce.go:35-48</c>) without encryption, since nothing in them is secret. pjsip never checks a nonce's
/// origin, age, or count (<c>pj/sip_auth_server.c:83-265</c>); this server checks all three.
/// </para>
/// <para>
/// Verification order: the HMAC (<see cref="SipDigestVerificationStatus.ForeignNonce"/>), the <c>uri</c>, the user, the
/// response compared in constant time (<see cref="CryptographicOperations.FixedTimeEquals(ReadOnlySpan{byte}, ReadOnlySpan{byte})"/>), the nonce age
/// (<see cref="SipDigestVerificationStatus.StaleNonce"/> only for a right response, RFC 2617 section 3.2.1), then replay:
/// with qop the nonce count must grow per nonce; without qop a nonce is accepted once per (Call-ID, CSeq).
/// Retransmissions never reach the verifier; the transaction layer absorbs them.
/// </para>
/// <para>Instances are thread safe.</para>
/// </remarks>
public sealed class SipDigestServer
{
    private const int IssuedLength = 8;
    private const int RandomLength = 12;
    private const int MacLength = 16;
    private const int NonceLength = IssuedLength + RandomLength + MacLength;

    // How far in the future a nonce's issue time may be, for instances whose clocks differ slightly.
    private static readonly long FutureSkewMicroseconds = (long)TimeSpan.FromSeconds(30).TotalMicroseconds;

    private readonly SipDigestServerOptions options;
    private readonly byte[] key;
    private readonly SipDigestAlgorithm[] algorithms;
    private readonly long lifetimeMicroseconds;
    private readonly ReplayCache replay;

    /// <summary>Creates a server.</summary>
    /// <exception cref="ArgumentException">An option is invalid.</exception>
    public SipDigestServer(SipDigestServerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrEmpty(options.Realm))
        {
            throw new ArgumentException("SipDigestServerOptions.Realm is required.", nameof(options));
        }

        if (options.Key.Length < 32)
        {
            throw new ArgumentException("SipDigestServerOptions.Key must hold at least 32 random bytes.", nameof(options));
        }

        if (options.Algorithms is null || options.Algorithms.Count == 0)
        {
            throw new ArgumentException("SipDigestServerOptions.Algorithms must list at least one algorithm.", nameof(options));
        }

        for (int i = 0; i < options.Algorithms.Count; i++)
        {
            if (!SipDigest.IsDefined(options.Algorithms[i]))
            {
                throw new ArgumentException($"SipDigestServerOptions.Algorithms contains an unknown algorithm ({(int)options.Algorithms[i]}).", nameof(options));
            }

            for (int j = 0; j < i; j++)
            {
                if (options.Algorithms[j] == options.Algorithms[i])
                {
                    // RFC 8760 section 2.3: challenges for one realm each use a different algorithm.
                    throw new ArgumentException($"SipDigestServerOptions.Algorithms lists {options.Algorithms[i]} twice.", nameof(options));
                }
            }
        }

        if (options.NonceLifetime <= TimeSpan.Zero)
        {
            throw new ArgumentException("SipDigestServerOptions.NonceLifetime must be positive.", nameof(options));
        }

        if (options.ReplayCacheCapacity < 1)
        {
            throw new ArgumentException("SipDigestServerOptions.ReplayCacheCapacity must be at least 1.", nameof(options));
        }

        ArgumentNullException.ThrowIfNull(options.TimeProvider, nameof(options));
        this.options = options;
        key = options.Key.ToArray();
        algorithms = [.. options.Algorithms];
        lifetimeMicroseconds = (long)options.NonceLifetime.TotalMicroseconds;
        replay = new ReplayCache(options.ReplayCacheCapacity);
    }

    /// <summary>Gets the realm.</summary>
    public string Realm => options.Realm;

    /// <summary>
    /// Creates the challenge for <paramref name="request"/>: a 401 with one <c>WWW-Authenticate</c> per configured algorithm
    /// in order, or with <paramref name="proxy"/> a 407 with <c>Proxy-Authenticate</c> (RFC 3261 sections 22.1 and 22.3),
    /// all sharing one fresh nonce bound to the request's Call-ID. The To tag is left to the layer that sends it.
    /// </summary>
    /// <param name="request">The request to challenge.</param>
    /// <param name="proxy">True for 407 Proxy Authentication Required, false for 401 Unauthorized.</param>
    /// <param name="stale">True after <see cref="SipDigestVerificationStatus.StaleNonce"/>: the client retries with the new nonce without asking for new credentials.</param>
    public SipResponse CreateChallenge(SipRequest request, bool proxy = false, bool stale = false)
    {
        ArgumentNullException.ThrowIfNull(request);
        SipResponse response = SipResponse.Create(request, proxy ? 407 : 401);
        string name = proxy ? SipHeaderNames.ProxyAuthenticate : SipHeaderNames.WwwAuthenticate;
        foreach (string value in CreateChallengeValues(request.CallId, stale))
        {
            response.Headers.Add(name, value);
        }

        return response;
    }

    /// <summary>
    /// Verifies the digest credentials of <paramref name="request"/>: its <c>Authorization</c> headers, or with
    /// <paramref name="proxy"/> its <c>Proxy-Authorization</c> headers, against its method, Request-URI, Call-ID, CSeq, and
    /// body. On <see cref="SipDigestVerificationStatus.Missing"/>, <see cref="SipDigestVerificationStatus.ForeignNonce"/>,
    /// and the failures, answer with <see cref="CreateChallenge"/>; on
    /// <see cref="SipDigestVerificationStatus.StaleNonce"/>, with <c>stale: true</c>; on
    /// <see cref="SipDigestVerificationStatus.Malformed"/>, with 400.
    /// </summary>
    /// <param name="request">The request.</param>
    /// <param name="lookup">Finds the user's secret.</param>
    /// <param name="proxy">True to read <c>Proxy-Authorization</c> (a proxy-style challenge was sent).</param>
    /// <param name="cancellationToken">Cancels the lookup.</param>
    public ValueTask<SipDigestVerification> VerifyAsync(
        SipRequest request, SipDigestSecretLookup lookup, bool proxy = false, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(lookup);
        IReadOnlyList<string> values = request.Headers.GetAll(proxy ? SipHeaderNames.ProxyAuthorization : SipHeaderNames.Authorization);
        var data = new SipDigestRequestData(request.Method.Name, request.RequestUri.ToString(), request.CallId, request.CSeq.Number, request.Body);
        return VerifyAsync(data, values, lookup, cancellationToken);
    }

    /// <summary>
    /// Creates the challenge header values for a request with Call-ID <paramref name="callId"/>: one per configured
    /// algorithm, in order, sharing one fresh nonce.
    /// </summary>
    /// <param name="callId">The request's Call-ID.</param>
    /// <param name="stale">True to set <c>stale=true</c> (after <see cref="SipDigestVerificationStatus.StaleNonce"/>).</param>
    /// <returns>The <c>WWW-Authenticate</c> or <c>Proxy-Authenticate</c> values.</returns>
    internal string[] CreateChallengeValues(string callId, bool stale)
    {
        ArgumentNullException.ThrowIfNull(callId);
        string nonce = CreateNonce(callId);
        var values = new string[algorithms.Length];
        for (int i = 0; i < algorithms.Length; i++)
        {
            values[i] = SipDigestChallenge.Create(options.Realm, nonce, algorithms[i], options.QopAuth, stale).ToHeaderValue();
        }

        return values;
    }

    /// <summary>Creates a nonce for <paramref name="callId"/> issued now.</summary>
    internal string CreateNonce(string callId)
    {
        Span<byte> nonce = stackalloc byte[NonceLength];
        BinaryPrimitives.WriteInt64BigEndian(nonce, NowMicroseconds());
        RandomNumberGenerator.Fill(nonce.Slice(IssuedLength, RandomLength));
        WriteMac(nonce[..(IssuedLength + RandomLength)], callId, nonce[(IssuedLength + RandomLength)..]);
        return Base64Url.EncodeToString(nonce);
    }

    /// <summary>
    /// Verifies the digest credentials of a request.
    /// </summary>
    /// <param name="request">The request's method, Request-URI, Call-ID, CSeq number, and body.</param>
    /// <param name="authorizationValues">Every <c>Authorization</c> (or, for a proxy, <c>Proxy-Authorization</c>) value of the request.</param>
    /// <param name="lookup">Finds the user's secret.</param>
    /// <param name="cancellationToken">Cancels the lookup.</param>
    internal async ValueTask<SipDigestVerification> VerifyAsync(
        SipDigestRequestData request, IReadOnlyList<string> authorizationValues, SipDigestSecretLookup lookup, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(authorizationValues);
        ArgumentNullException.ThrowIfNull(lookup);

        // RFC 8760 section 2.4: a client may send credentials for several realms; take the first for ours whose
        // algorithm we offer.
        SipDigestAuthorization? credentials = null;
        bool disallowed = false;
        foreach (string value in authorizationValues)
        {
            if (!string.Equals(SipDigestAuthorization.ReadRealm(value), options.Realm, StringComparison.Ordinal))
            {
                continue;
            }

            SipDigestAuthorizationParse parse = SipDigestAuthorization.TryParse(value, out SipDigestAuthorization? parsed);
            if (parse == SipDigestAuthorizationParse.NotDigest)
            {
                continue;
            }

            if (parse == SipDigestAuthorizationParse.Malformed)
            {
                return new SipDigestVerification(SipDigestVerificationStatus.Malformed, null, null);
            }

            if (parsed!.Algorithm is not { } used || Array.IndexOf(algorithms, used) < 0)
            {
                disallowed = true;
                continue;
            }

            credentials = parsed;
            break;
        }

        if (credentials is null)
        {
            return new SipDigestVerification(disallowed ? SipDigestVerificationStatus.AlgorithmNotAllowed : SipDigestVerificationStatus.Missing, null, null);
        }

        SipDigestAlgorithm algorithm = credentials.Algorithm!.Value;
        string userName = credentials.UserName;
        bool qopAuthInt = string.Equals(credentials.Qop, "auth-int", StringComparison.OrdinalIgnoreCase);
        if (credentials.UserHash
            || (credentials.Qop is not null && !qopAuthInt && !string.Equals(credentials.Qop, "auth", StringComparison.OrdinalIgnoreCase))
            || (SipDigest.IsSession(algorithm) && credentials.Cnonce is null))
        {
            return new SipDigestVerification(SipDigestVerificationStatus.Malformed, userName, algorithm);
        }

        if (!TryReadNonce(credentials.Nonce, request.CallId, out long issued))
        {
            return new SipDigestVerification(SipDigestVerificationStatus.ForeignNonce, userName, algorithm);
        }

        // RFC 7616 section 3.4.6 asks for the uri to match the Request-URI; RFC 8760 section 2.6 item 6 lets a UAS
        // accept a forwarded one, but a UA verifies requests addressed to it, so the uri must be the Request-URI.
        if (!string.Equals(credentials.Uri, request.RequestUri, StringComparison.Ordinal))
        {
            return new SipDigestVerification(SipDigestVerificationStatus.Malformed, userName, algorithm);
        }

        SipDigestSecret? secret = await lookup(userName, options.Realm, cancellationToken).ConfigureAwait(false);
        if (secret is null)
        {
            return new SipDigestVerification(SipDigestVerificationStatus.UnknownUser, userName, algorithm);
        }

        string? storedHa1 = secret.FindHa1(algorithm);
        if (storedHa1 is null && secret.Password is null)
        {
            return new SipDigestVerification(SipDigestVerificationStatus.AlgorithmNotAllowed, userName, algorithm);
        }

        if (storedHa1 is not null && !SipDigest.IsHexDigest(algorithm, storedHa1))
        {
            throw new InvalidOperationException($"The secret lookup returned an HA1 for {algorithm} that is not a {SipDigest.GetHexLength(algorithm)}-digit hexadecimal digest.");
        }

        if (!VerifyResponse(credentials, algorithm, storedHa1, secret.Password, request))
        {
            return new SipDigestVerification(SipDigestVerificationStatus.WrongResponse, userName, algorithm);
        }

        long now = NowMicroseconds();
        if (now - issued > lifetimeMicroseconds || issued - now > FutureSkewMicroseconds)
        {
            return new SipDigestVerification(SipDigestVerificationStatus.StaleNonce, userName, algorithm);
        }

        ReplayVerdict verdict = credentials.Qop is null
            ? replay.Accept(string.Concat(credentials.Nonce, "\n", request.CallId, "\n", request.CSeq.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                issued, counter: 1, counted: false, now - lifetimeMicroseconds)
            : replay.Accept(credentials.Nonce, issued, credentials.NonceCount, counted: true, now - lifetimeMicroseconds);
        return verdict switch
        {
            ReplayVerdict.Accepted => new SipDigestVerification(SipDigestVerificationStatus.Valid, userName, algorithm),
            ReplayVerdict.Replayed => new SipDigestVerification(SipDigestVerificationStatus.Replayed, userName, algorithm),
            _ => new SipDigestVerification(SipDigestVerificationStatus.StaleNonce, userName, algorithm)
        };
    }

    private static bool VerifyResponse(SipDigestAuthorization credentials, SipDigestAlgorithm algorithm, string? storedHa1, string? password, SipDigestRequestData request)
    {
        Span<char> baseHa1 = stackalloc char[SipDigest.MaxHexLength];
        Span<char> ha1 = stackalloc char[SipDigest.MaxHexLength];
        Span<char> expected = stackalloc char[SipDigest.MaxHexLength];
        try
        {
            int baseLength = storedHa1 is not null
                ? storedHa1.AsSpan().ToLowerInvariant(baseHa1)
                : SipDigest.ComputeBaseHa1(algorithm, credentials.UserName, credentials.Realm, password!, baseHa1);
            int ha1Length = SipDigest.ComputeHa1(algorithm, baseHa1[..baseLength], credentials.Nonce, credentials.Cnonce, ha1);
            int expectedLength = SipDigest.ComputeResponse(
                algorithm, ha1[..ha1Length], credentials.Nonce, credentials.NonceCountText, credentials.Cnonce, credentials.Qop,
                request.Method, credentials.Uri, request.Body.Span, expected);
            return SipDigest.FixedTimeHexEquals(expected[..expectedLength], credentials.Response);
        }
        finally
        {
            baseHa1.Clear();
            ha1.Clear();
        }
    }

    private bool TryReadNonce(string text, string callId, out long issued)
    {
        issued = 0;
        Span<byte> nonce = stackalloc byte[NonceLength + 3];
        if (text.Length != Base64Url.GetEncodedLength(NonceLength)
            || !Base64Url.IsValid(text)
            || !Base64Url.TryDecodeFromChars(text, nonce, out int written)
            || written != NonceLength)
        {
            return false;
        }

        Span<byte> mac = stackalloc byte[MacLength];
        WriteMac(nonce[..(IssuedLength + RandomLength)], callId, mac);
        if (!CryptographicOperations.FixedTimeEquals(mac, nonce.Slice(IssuedLength + RandomLength, MacLength)))
        {
            return false;
        }

        issued = BinaryPrimitives.ReadInt64BigEndian(nonce);
        return true;
    }

    // HMAC-SHA256(key, issued-at ‖ random ‖ realm ‖ 0x00 ‖ Call-ID)[0..16]. The zero byte separates realm and Call-ID so
    // that no two (realm, Call-ID) pairs produce the same input.
    private void WriteMac(ReadOnlySpan<byte> prefix, string callId, Span<byte> destination)
    {
        ReadOnlySpan<char> bound = options.BindNonceToCallId ? callId : default;
        int length = prefix.Length + Encoding.UTF8.GetByteCount(options.Realm) + 1 + Encoding.UTF8.GetByteCount(bound);
        byte[]? rented = null;
        Span<byte> input = length <= 512 ? stackalloc byte[512] : (rented = ArrayPool<byte>.Shared.Rent(length));
        try
        {
            prefix.CopyTo(input);
            int written = prefix.Length;
            written += Encoding.UTF8.GetBytes(options.Realm, input[written..]);
            input[written++] = 0;
            written += Encoding.UTF8.GetBytes(bound, input[written..]);
            Span<byte> mac = stackalloc byte[HMACSHA256.HashSizeInBytes];
            HMACSHA256.HashData(key, input[..written], mac);
            mac[..MacLength].CopyTo(destination);
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    private long NowMicroseconds() => (options.TimeProvider.GetUtcNow() - DateTimeOffset.UnixEpoch).Ticks / (TimeSpan.TicksPerMillisecond / 1000);

    private enum ReplayVerdict
    {
        Accepted,
        Replayed,
        Forgotten
    }

    // A bounded LRU of nonce (with qop) or nonce/Call-ID/CSeq (without qop) → highest nonce count. Entries expire with
    // their nonce. Dropping a live entry raises a watermark: nonces issued at or before it that are not in the cache are
    // reported as forgotten (answered stale), so a dropped entry can never be replayed.
    private sealed class ReplayCache(int capacity)
    {
        private readonly Dictionary<string, LinkedListNode<Entry>> map = new(StringComparer.Ordinal);
        private readonly LinkedList<Entry> order = new();
        private readonly Lock gate = new();
        private long watermark = long.MinValue;

        public ReplayVerdict Accept(string key, long issued, uint counter, bool counted, long expiredBefore)
        {
            lock (gate)
            {
                if (map.TryGetValue(key, out LinkedListNode<Entry>? node))
                {
                    if (!counted || counter <= node.Value.Counter)
                    {
                        return ReplayVerdict.Replayed;
                    }

                    node.Value.Counter = counter;
                    order.Remove(node);
                    order.AddFirst(node);
                    return ReplayVerdict.Accepted;
                }

                if (issued <= watermark)
                {
                    return ReplayVerdict.Forgotten;
                }

                while (order.Last is { } last && (last.Value.Issued < expiredBefore || map.Count >= capacity))
                {
                    if (last.Value.Issued >= expiredBefore)
                    {
                        watermark = Math.Max(watermark, last.Value.Issued);
                    }

                    order.RemoveLast();
                    map.Remove(last.Value.Key);
                }

                map[key] = order.AddFirst(new Entry(key, issued, counter));
                return ReplayVerdict.Accepted;
            }
        }

        private sealed class Entry(string key, long issued, uint counter)
        {
            public string Key { get; } = key;

            public long Issued { get; } = issued;

            public uint Counter { get; set; } = counter;
        }
    }
}

/// <summary>The parts of a request that digest verification reads.</summary>
/// <param name="Method">The request method.</param>
/// <param name="RequestUri">The Request-URI exactly as received.</param>
/// <param name="CallId">The Call-ID.</param>
/// <param name="CSeq">The CSeq sequence number.</param>
/// <param name="Body">The exact body bytes (for <c>auth-int</c>).</param>
internal readonly record struct SipDigestRequestData(string Method, string RequestUri, string CallId, uint CSeq, ReadOnlyMemory<byte> Body);

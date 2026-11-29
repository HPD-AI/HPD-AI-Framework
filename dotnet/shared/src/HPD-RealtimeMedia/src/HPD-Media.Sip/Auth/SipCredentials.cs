#nullable enable

using System.Text;

namespace HPD.Media.Sip;

/// <summary>
/// Credentials that answer digest challenges (401 <c>WWW-Authenticate</c>, 407 <c>Proxy-Authenticate</c>; RFC 3261
/// section 22, RFC 7616, RFC 8760): a username and either the password or precomputed HA1 values, the realm they apply to,
/// and the algorithms they may be used with.
/// </summary>
/// <remarks>
/// <para>
/// When a response carries several challenges for one realm, exactly one is answered: by default the first one, in the
/// server's order, whose algorithm is in <see cref="Algorithms"/> and for which a secret is available (RFC 8760 section 2.4;
/// <see cref="SipDigestSelection"/>). Answering a single challenge the server issued keeps interoperability with servers
/// that fail on several <c>Authorization</c> headers.
/// </para>
/// <para><see cref="ToString"/> never reveals the password or the HA1 values.</para>
/// </remarks>
public sealed record SipCredentials
{
    /// <summary>The default allowed algorithms: MD5, SHA-256, and SHA-512-256. Session variants are opt-in.</summary>
    private static readonly SipDigestAlgorithm[] DefaultAlgorithms = [SipDigestAlgorithm.Md5, SipDigestAlgorithm.Sha256, SipDigestAlgorithm.Sha512_256];

    /// <summary>Gets the username sent in the <c>username</c> parameter (or hashed, when the challenge asks for <c>userhash</c>).</summary>
    public required string UserName { get; init; }

    /// <summary>Gets the password, or null when only <see cref="Ha1"/> values are known.</summary>
    public string? Password { get; init; }

    /// <summary>
    /// Gets precomputed HA1 values, H(username:realm:password) as lower- or upper-case hexadecimal, keyed by algorithm, for
    /// stores that keep only HA1; or null. A session variant (<c>-sess</c>) uses the entry for itself, else the entry for its
    /// base algorithm, since its A1 builds on the same hash (RFC 7616 section 3.4.2). HA1 depends on the realm, so set
    /// <see cref="Realm"/> to the realm the values were computed for. Used in preference to <see cref="Password"/>.
    /// </summary>
    public IReadOnlyDictionary<SipDigestAlgorithm, string>? Ha1 { get; init; }

    /// <summary>
    /// Gets the realm these credentials answer, compared without regard to case, or <c>"*"</c> (the default) for any realm.
    /// </summary>
    public string Realm { get; init; } = "*";

    /// <summary>
    /// Gets the algorithms these credentials may answer with. The default is MD5, SHA-256, and SHA-512-256; add the
    /// <c>-sess</c> variants to allow them. A challenge without <c>algorithm</c> means MD5 (RFC 7616 section 3.3).
    /// </summary>
    public IReadOnlyList<SipDigestAlgorithm> Algorithms { get; init; } = DefaultAlgorithms;

    /// <summary>Gets how one challenge is chosen when a realm offers several. The default follows the server's order.</summary>
    public SipDigestSelection Selection { get; init; } = SipDigestSelection.ServerOrder;

    /// <summary>Returns the username, realm, algorithms, and which kind of secret is present; never the secret itself.</summary>
    public override string ToString()
    {
        var builder = new StringBuilder("SipCredentials { UserName = ");
        builder.Append(UserName).Append(", Realm = ").Append(Realm);
        builder.Append(", Password = ").Append(Password is null ? "(none)" : "***");
        builder.Append(", Ha1 = ");
        if (Ha1 is null)
        {
            builder.Append("(none)");
        }
        else
        {
            builder.Append('[');
            bool first = true;
            foreach (SipDigestAlgorithm algorithm in Ha1.Keys)
            {
                builder.Append(first ? "" : ", ").Append(algorithm).Append(" = ***");
                first = false;
            }

            builder.Append(']');
        }

        builder.Append(", Algorithms = [").AppendJoin(", ", Algorithms).Append("], Selection = ").Append(Selection).Append(" }");
        return builder.ToString();
    }

    /// <summary>Checks the credentials and throws when they cannot answer any challenge.</summary>
    /// <exception cref="ArgumentException">A value is missing or malformed.</exception>
    internal void Validate(string paramName)
    {
        if (string.IsNullOrEmpty(UserName))
        {
            throw new ArgumentException("SipCredentials.UserName is required.", paramName);
        }

        if (string.IsNullOrEmpty(Realm))
        {
            throw new ArgumentException("SipCredentials.Realm must be a realm or \"*\".", paramName);
        }

        if (Password is null && (Ha1 is null || Ha1.Count == 0))
        {
            throw new ArgumentException("SipCredentials needs a Password or at least one Ha1 value.", paramName);
        }

        if (Algorithms is null || Algorithms.Count == 0)
        {
            throw new ArgumentException("SipCredentials.Algorithms must list at least one algorithm.", paramName);
        }

        foreach (SipDigestAlgorithm algorithm in Algorithms)
        {
            if (!SipDigest.IsDefined(algorithm))
            {
                throw new ArgumentException($"SipCredentials.Algorithms contains an unknown algorithm ({(int)algorithm}).", paramName);
            }
        }

        if (!Enum.IsDefined(Selection))
        {
            throw new ArgumentException("SipCredentials.Selection is not a defined value.", paramName);
        }

        if (Ha1 is not null)
        {
            foreach (KeyValuePair<SipDigestAlgorithm, string> entry in Ha1)
            {
                if (!SipDigest.IsDefined(entry.Key) || entry.Value is null || !SipDigest.IsHexDigest(entry.Key, entry.Value))
                {
                    throw new ArgumentException(
                        $"SipCredentials.Ha1[{entry.Key}] must be a {(SipDigest.IsDefined(entry.Key) ? SipDigest.GetHexLength(entry.Key) : 0)}-digit hexadecimal digest.",
                        paramName);
                }
            }
        }
    }

    /// <summary>Gets whether these credentials answer <paramref name="realm"/>.</summary>
    internal bool AppliesTo(string realm) => Realm == "*" || string.Equals(Realm, realm, StringComparison.OrdinalIgnoreCase);

    /// <summary>Gets whether these credentials may answer with <paramref name="algorithm"/> and have a secret for it.</summary>
    internal bool CanAnswer(SipDigestAlgorithm algorithm)
    {
        if (!Contains(Algorithms, algorithm))
        {
            return false;
        }

        return Password is not null || FindHa1(algorithm) is not null;
    }

    /// <summary>
    /// Writes the base HA1, H(username:realm:password), for <paramref name="algorithm"/> into <paramref name="destination"/>
    /// in lower case: the stored value when there is one, else computed from the password.
    /// </summary>
    internal int WriteBaseHa1(SipDigestAlgorithm algorithm, string realm, Span<char> destination)
    {
        if (FindHa1(algorithm) is { } stored)
        {
            return stored.AsSpan().ToLowerInvariant(destination);
        }

        return SipDigest.ComputeBaseHa1(algorithm, UserName, realm, Password!, destination);
    }

    private string? FindHa1(SipDigestAlgorithm algorithm)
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

    private static bool Contains(IReadOnlyList<SipDigestAlgorithm> list, SipDigestAlgorithm algorithm)
    {
        for (int i = 0; i < list.Count; i++)
        {
            if (list[i] == algorithm)
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>
/// How a client chooses among several digest challenges for one realm (RFC 8760 section 2.4).
/// </summary>
public enum SipDigestSelection
{
    /// <summary>The first challenge, in the server's order, whose algorithm the credentials allow (the RFC 8760 recommendation).</summary>
    ServerOrder = 0,

    /// <summary>The first algorithm of <see cref="SipCredentials.Algorithms"/> that the server offered.</summary>
    ClientOrder = 1
}

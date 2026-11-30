#nullable enable

using HPD.Audio.Calls;
using HPD.Media.Sip;

namespace HPD.Audio.Sip;

/// <summary>
/// The calls a trunk sends us: which sources may send them, which numbers they may call, which callers are allowed, and
/// whether they must answer a digest challenge.
/// </summary>
/// <remarks>
/// <para>
/// Providers publish the address ranges they send from and say to allow all of them (Twilio per-edge /30 blocks, Plivo
/// per-region CIDRs, Telnyx two addresses per region, Bandwidth per-account SBC pairs), and most cannot answer a digest
/// challenge (Twilio documents none; Bandwidth cannot answer a 401; Plivo can, per origination URI). So a trunk trusts
/// sources (<see cref="AllowedSources"/>), digest (<see cref="Authentication"/>), or both; when both are set, a call must
/// pass both.
/// </para>
/// <para>
/// Matching (<see cref="SipTrunkMatcher"/>) prefers the most specific trunk: the longest matching source prefix (any source
/// match beats an any-source trunk, so one PBX address can sit inside a provider's broad range on its own trunk), then a
/// called-number match over an any-number trunk. Two trunks that can match the same call with neither more specific are a
/// configuration error.
/// </para>
/// </remarks>
public sealed record SipInboundTrunk
{
    /// <summary>Gets the addresses and CIDR blocks calls may come from. Empty (the default) accepts any source.</summary>
    public IReadOnlyList<SipAddressRange> AllowedSources { get; init; } = [];

    /// <summary>
    /// Gets the called numbers this trunk accepts, compared by digits (<see cref="PhoneNumber.Matches"/>). Empty (the
    /// default) accepts any number. The called number is the Request-URI user, else the To user.
    /// </summary>
    public IReadOnlyList<string> Numbers { get; init; } = [];

    /// <summary>
    /// Gets the caller numbers allowed to call through this trunk; others get <c>403 Forbidden</c>. Empty (the default)
    /// allows any caller. The caller number is the From user, or the asserted identity when <see cref="TrustIdentity"/> is set.
    /// </summary>
    public IReadOnlyList<string> AllowedCallers { get; init; } = [];

    /// <summary>
    /// Gets the credentials incoming calls must prove with digest authentication (<c>401</c> with <c>WWW-Authenticate</c>),
    /// or null for no challenge.
    /// </summary>
    public SipCredentials? Authentication { get; init; }

    /// <summary>
    /// Gets whether this trunk is inside our trust domain (RFC 3325 section 2.3), so its <c>P-Asserted-Identity</c> is used
    /// for the caller. Off by default: RFC 3325 section 8 forbids using an asserted identity from an untrusted source. Set it
    /// only for trunks whose sources or digest authenticate them.
    /// </summary>
    public bool TrustIdentity { get; init; }

    /// <summary>
    /// Gets the realm of the digest challenge, or null for the realm of <see cref="Authentication"/> when it names one (else
    /// the endpoint's default realm). Needs <see cref="Authentication"/>.
    /// </summary>
    public string? Realm { get; init; }

    /// <summary>Checks the inbound part and throws on the first problem.</summary>
    internal void Validate(string trunk, string? defaultCountryCode = null)
    {
        if (AllowedSources is null)
        {
            throw new ArgumentException($"Trunk '{trunk}': Inbound.AllowedSources must not be null; use an empty list.", "trunk.Inbound.AllowedSources");
        }

        for (int i = 0; i < AllowedSources.Count; i++)
        {
            if (AllowedSources[i] is null)
            {
                throw new ArgumentException($"Trunk '{trunk}': Inbound.AllowedSources[{i}] is null.", "trunk.Inbound.AllowedSources");
            }
        }

        SipTrunkValidation.Numbers(Numbers, defaultCountryCode, trunk, "trunk.Inbound.Numbers");
        SipTrunkValidation.Numbers(AllowedCallers, defaultCountryCode, trunk, "trunk.Inbound.AllowedCallers");
        if (Authentication is not null)
        {
            SipTrunkValidation.Credentials(Authentication, trunk, "trunk.Inbound.Authentication");
            if (Authentication.Password is null && Realm is not null && Authentication.Realm != "*" &&
                !string.Equals(Authentication.Realm, Realm, StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException(
                    $"Trunk '{trunk}': Inbound.Realm '{Realm}' differs from the realm the HA1 values were computed for ('{Authentication.Realm}').",
                    "trunk.Inbound.Realm");
            }
        }

        if (Realm is not null)
        {
            if (Authentication is null)
            {
                throw new ArgumentException($"Trunk '{trunk}': Inbound.Realm needs Inbound.Authentication.", "trunk.Inbound.Realm");
            }

            if (Realm.Length == 0 || Realm.AsSpan().ContainsAny("\"\\\r\n\0"))
            {
                throw new ArgumentException($"Trunk '{trunk}': Inbound.Realm must be non-empty text without quotes, backslashes, or line breaks.", "trunk.Inbound.Realm");
            }
        }
    }
}

#nullable enable

using HPD.Audio.Calls;
using HPD.Media.Sip;

namespace HPD.Audio.Sip;

/// <summary>
/// One relationship with a SIP provider or PBX, in both directions: the calls it sends us (<see cref="Inbound"/>), the calls
/// we send through it (<see cref="Outbound"/>), and an optional registration that receives calls on a registered contact
/// (<see cref="Registration"/>), as with a PBX extension or a Telnyx credential connection.
/// </summary>
/// <remarks>
/// <para>
/// A trunk has at least one of the three parts. Incoming INVITEs are matched to the most specific trunk
/// (<see cref="SipTrunkMatcher"/>); outbound calls name the trunk they go through. Trunks are configuration: immutable and
/// validated when the matcher or endpoint is built.
/// </para>
/// <para>
/// A trunk with <see cref="Registration"/> receives the calls its registrar delivers to the registered contact; its
/// <see cref="Inbound"/> part, when present, then restricts and authenticates those calls instead of matching others.
/// </para>
/// </remarks>
public sealed record SipTrunk
{
    /// <summary>Gets the trunk's name: unique among the endpoint's trunks (compared without regard to case), shown in status and call information.</summary>
    public required string Name { get; init; }

    /// <summary>Gets the calls this trunk sends us: who may call (sources, digest), which numbers it may call, and identity trust; or null.</summary>
    public SipInboundTrunk? Inbound { get; init; }

    /// <summary>Gets where our calls through this trunk go: address, transport, credentials, caller IDs, number format, and limits; or null.</summary>
    public SipOutboundTrunk? Outbound { get; init; }

    /// <summary>Gets the registration that receives calls on a registered contact, or null for trunks that do not register.</summary>
    public SipTrunkRegistration? Registration { get; init; }

    /// <summary>
    /// Gets the ITU-T E.164 country code (1 to 3 digits, no plus, such as <c>1</c> or <c>44</c>) of national numbers written
    /// without one, or null. With it, a decimal number without a plus matches E.164 numbers as a national number of this
    /// country, and outbound numbers without a plus get it in the E.164 formats. Without it, a number without a plus is
    /// taken as E.164 digits written without the plus (the form Telnyx sends), and a national number never matches an
    /// E.164 one.
    /// </summary>
    public string? DefaultCountryCode { get; init; }

    /// <summary>
    /// Gets the call options of this trunk's calls, in both directions, or null for the endpoint's: codecs (Telnyx prefers
    /// G.722, Opus only where the provider carries it), encryption (Twilio Secure Trunking ties SRTP to TLS), DTMF, timers,
    /// and the longest call.
    /// </summary>
    public SipAudioCallOptions? Media { get; init; }

    /// <summary>Checks the trunk and throws on the first problem.</summary>
    /// <exception cref="ArgumentException">A value is missing, malformed, or contradictory.</exception>
    internal void Validate()
    {
        if (string.IsNullOrWhiteSpace(Name) || Name.Trim().Length != Name.Length || Name.Any(char.IsControl))
        {
            throw new ArgumentException("A trunk needs a name without leading or trailing spaces or control characters.", "trunk.Name");
        }

        if (Inbound is null && Outbound is null && Registration is null)
        {
            throw new ArgumentException($"Trunk '{Name}' has no Inbound, Outbound, or Registration part.", "trunk");
        }

        if (DefaultCountryCode is not null && !PhoneNumber.IsValidCountryCode(DefaultCountryCode))
        {
            throw new ArgumentException(
                $"Trunk '{Name}': DefaultCountryCode must be 1 to 3 digits without a plus, not starting with 0.", "trunk.DefaultCountryCode");
        }

        if (Media is not null)
        {
            try
            {
                SipAudioCall.ValidateOptions(Media);
            }
            catch (ArgumentException exception)
            {
                throw new ArgumentException($"Trunk '{Name}': {exception.Message}", "trunk.Media", exception);
            }
        }

        Inbound?.Validate(Name, DefaultCountryCode);
        Outbound?.Validate(Name, DefaultCountryCode);
        Registration?.Validate(Name);
    }
}

/// <summary>Checks shared by the trunk records.</summary>
internal static class SipTrunkValidation
{
    /// <summary>
    /// Checks credentials the way the SIP stack does before it uses them (<c>SipCredentials.Validate</c>), so a trunk fails at
    /// configuration time rather than at the first challenge.
    /// </summary>
    public static void Credentials(SipCredentials credentials, string trunk, string paramName)
    {
        if (string.IsNullOrEmpty(credentials.UserName))
        {
            throw new ArgumentException($"Trunk '{trunk}': the credentials need a UserName.", paramName);
        }

        if (string.IsNullOrEmpty(credentials.Realm))
        {
            throw new ArgumentException($"Trunk '{trunk}': the credentials' Realm must be a realm or \"*\".", paramName);
        }

        if (credentials.Password is null && (credentials.Ha1 is null || credentials.Ha1.Count == 0))
        {
            throw new ArgumentException($"Trunk '{trunk}': the credentials need a Password or at least one Ha1 value.", paramName);
        }

        if (credentials.Algorithms is null || credentials.Algorithms.Count == 0)
        {
            throw new ArgumentException($"Trunk '{trunk}': the credentials must allow at least one algorithm.", paramName);
        }

        foreach (SipDigestAlgorithm algorithm in credentials.Algorithms)
        {
            if (!Enum.IsDefined(algorithm))
            {
                throw new ArgumentException($"Trunk '{trunk}': the credentials list an unknown algorithm ({(int)algorithm}).", paramName);
            }
        }

        if (!Enum.IsDefined(credentials.Selection))
        {
            throw new ArgumentException($"Trunk '{trunk}': the credentials' Selection is not defined.", paramName);
        }

        if (credentials.Ha1 is not null)
        {
            foreach (KeyValuePair<SipDigestAlgorithm, string> entry in credentials.Ha1)
            {
                int length = entry.Key is SipDigestAlgorithm.Md5 or SipDigestAlgorithm.Md5Sess ? 32 : 64;
                if (!Enum.IsDefined(entry.Key) || entry.Value is null || entry.Value.Length != length || !entry.Value.All(char.IsAsciiHexDigit))
                {
                    throw new ArgumentException(
                        $"Trunk '{trunk}': the credentials' Ha1[{entry.Key}] must be a {length}-digit hexadecimal digest.", paramName);
                }
            }
        }
    }

    /// <summary>Parses a list of numbers, refusing malformed entries and duplicates.</summary>
    public static PhoneNumber[] Numbers(IReadOnlyList<string>? numbers, string? defaultCountryCode, string trunk, string paramName)
    {
        if (numbers is null)
        {
            throw new ArgumentException($"Trunk '{trunk}': the list must not be null; use an empty list.", paramName);
        }

        var parsed = new PhoneNumber[numbers.Count];
        for (int i = 0; i < numbers.Count; i++)
        {
            if (!PhoneNumber.TryParse(numbers[i], out PhoneNumber? number))
            {
                throw new ArgumentException($"Trunk '{trunk}': '{numbers[i]}' is not a telephone number.", paramName);
            }

            for (int j = 0; j < i; j++)
            {
                if (parsed[j].Matches(number, defaultCountryCode))
                {
                    throw new ArgumentException($"Trunk '{trunk}': '{numbers[i]}' is listed twice (it matches '{numbers[j]}').", paramName);
                }
            }

            parsed[i] = number;
        }

        return parsed;
    }

    /// <summary>Gets whether <paramref name="text"/> is a SIP host (domain, IPv4, or IPv6 with or without brackets) usable in a header.</summary>
    public static bool IsHost(string text, bool allowPort, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out SipUri? parsed)
    {
        parsed = null;
        if (string.IsNullOrEmpty(text) || text.Contains('@') || text.Contains(';') || text.Contains('?') ||
            text.AsSpan().ContainsAny(" \t\r\n<>\""))
        {
            return false;
        }

        string host = text;
        if (text.Contains(':') && !text.StartsWith('[') && text.IndexOf(':') != text.LastIndexOf(':'))
        {
            host = "[" + text + "]"; // a bare IPv6 address
        }

        if (!SipUri.TryParse("sip:" + host, out SipUri? uri) || uri.User is not null || uri.Parameters.Count != 0 ||
            uri.Headers.Count != 0 || (!allowPort && uri.Port is not null) || IsUnspecified(uri))
        {
            return false;
        }

        parsed = uri;
        return true;
    }

    /// <summary>Gets whether the URI's host is 0.0.0.0 or ::, which never goes into a SIP header.</summary>
    public static bool IsUnspecified(SipUri uri) =>
        uri.HostKind is SipHostKind.IPv4 or SipHostKind.IPv6 &&
        System.Net.IPAddress.TryParse(uri.Host, out System.Net.IPAddress? address) &&
        (address.Equals(System.Net.IPAddress.Any) || address.Equals(System.Net.IPAddress.IPv6Any));
}

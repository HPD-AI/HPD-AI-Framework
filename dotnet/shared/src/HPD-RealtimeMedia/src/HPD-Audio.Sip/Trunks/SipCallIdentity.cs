#nullable enable

using HPD.Media.Sip;

namespace HPD.Audio.Sip;

/// <summary>
/// Who an incoming call is from and to, read from its INVITE (<see cref="FromInvite"/>): the caller and called numbers,
/// URIs, and display name; the asserted identity (RFC 3325); the privacy the caller asked for (RFC 3323); and how the call
/// was diverted on its way (Diversion, RFC 5806; History-Info, RFC 7044).
/// </summary>
/// <remarks>
/// <para>
/// The called number is the Request-URI user, else the To user. The caller is the From, or the
/// <c>P-Asserted-Identity</c> when the trunk is trusted (<see cref="SipInboundTrunk.TrustIdentity"/>): RFC 3325 section 8
/// forbids using an asserted identity from outside the trust domain, so an untrusted trunk's assertion is ignored and not
/// reported. When a trusted trunk asserts an identity and the caller asked for privacy, <see cref="CallerNumber"/> still
/// carries the asserted number (the application is inside the trust domain) and <see cref="IsPrivate"/> is true, so
/// applications do not display it.
/// </para>
/// </remarks>
public sealed record SipCallIdentity
{
    /// <summary>Gets the caller's number (asserted when trusted, else the From user), or null when the caller is anonymous or not a number.</summary>
    public SipPhoneNumber? CallerNumber { get; init; }

    /// <summary>Gets the called number (Request-URI user, else To user), or null when neither is a number.</summary>
    public SipPhoneNumber? CalledNumber { get; init; }

    /// <summary>Gets the From URI as received (an anonymous caller's is <c>sip:anonymous@anonymous.invalid</c>).</summary>
    public required SipUri CallerUri { get; init; }

    /// <summary>Gets the Request-URI: the address the call was delivered to.</summary>
    public required SipUri CalledUri { get; init; }

    /// <summary>Gets the To URI as received: the address the caller dialed.</summary>
    public required SipUri ToUri { get; init; }

    /// <summary>
    /// Gets the caller's display name: the trusted asserted identity's, else the From's; null when there is none or the From
    /// is anonymous.
    /// </summary>
    public string? CallerDisplayName { get; init; }

    /// <summary>
    /// Gets the <c>P-Asserted-Identity</c> values (at most one SIP or SIPS URI and one tel URI, RFC 3325 section 9.1) of a
    /// trusted trunk; empty when the trunk is not trusted or asserted nothing.
    /// </summary>
    public IReadOnlyList<SipNameAddress> AssertedIdentities { get; init; } = [];

    /// <summary>Gets the Privacy header (RFC 3323 section 4.2), or null when absent or malformed.</summary>
    public SipPrivacy? Privacy { get; init; }

    /// <summary>
    /// Gets whether the caller asked not to be identified: Privacy <c>id</c>, <c>user</c>, or <c>header</c>, or an anonymous
    /// From (user <c>anonymous</c> or host <c>anonymous.invalid</c>, RFC 3323 section 4.1.1.3).
    /// </summary>
    public bool IsPrivate { get; init; }

    /// <summary>
    /// Gets the Diversion entries, newest first (the top-most entry is the most recent diversion, RFC 5806 section 9.2):
    /// Twilio always adds one with the dialed number. Malformed entries are skipped.
    /// </summary>
    public IReadOnlyList<SipDiversion> Diversion { get; init; } = [];

    /// <summary>Gets the History-Info entries in received order, oldest first (RFC 7044 section 5). Malformed entries are skipped.</summary>
    public IReadOnlyList<SipHistoryInfoEntry> HistoryInfo { get; init; } = [];

    /// <summary>Reads the identity of an incoming INVITE.</summary>
    /// <param name="invite">The INVITE.</param>
    /// <param name="trustIdentity">Whether the trunk it came through is trusted (<see cref="SipInboundTrunk.TrustIdentity"/>).</param>
    /// <exception cref="ArgumentException">The request has no valid From or To.</exception>
    public static SipCallIdentity FromInvite(SipRequest invite, bool trustIdentity)
    {
        ArgumentNullException.ThrowIfNull(invite);
        SipNameAddress from = ReadAddress(invite, SipHeaderFields.From, "From");
        SipNameAddress to = ReadAddress(invite, SipHeaderFields.To, "To");
        IReadOnlyList<SipNameAddress> asserted = trustIdentity ? ReadAssertedIdentities(invite) : [];
        SipPrivacy? privacy = invite.Headers.TryGet(SipHeaderFields.Privacy, out SipPrivacy? value) ? value : null;
        bool anonymous = IsAnonymous(from.Uri);

        SipPhoneNumber? callerNumber = AssertedNumber(asserted);
        string? displayName = null;
        if (asserted.Count > 0)
        {
            displayName = asserted.Select(identity => identity.DisplayName).FirstOrDefault(name => !string.IsNullOrEmpty(name));
        }

        if (callerNumber is null && !anonymous)
        {
            SipPhoneNumber.TryFromUri(from.Uri, out callerNumber);
        }

        if (displayName is null && !anonymous && !string.IsNullOrEmpty(from.DisplayName))
        {
            displayName = from.DisplayName;
        }

        return new SipCallIdentity
        {
            CallerNumber = callerNumber,
            CalledNumber = ReadCalledNumber(invite.RequestUri, to.Uri),
            CallerUri = from.Uri,
            CalledUri = invite.RequestUri,
            ToUri = to.Uri,
            CallerDisplayName = displayName,
            AssertedIdentities = asserted,
            Privacy = privacy,
            IsPrivate = anonymous || (privacy is not null && (privacy.Id || privacy.User || privacy.Header)),
            Diversion = ReadList<SipDiversion>(invite, SipHeaderNames.Diversion, SipDiversion.TryParse),
            HistoryInfo = ReadList<SipHistoryInfoEntry>(invite, SipHeaderNames.HistoryInfo, SipHistoryInfoEntry.TryParse)
        };
    }

    /// <summary>Gets whether <paramref name="uri"/> is an anonymous URI: user <c>anonymous</c> or host <c>anonymous.invalid</c> (RFC 3323 section 4.1.1.3).</summary>
    /// <param name="uri">The URI, normally the From.</param>
    public static bool IsAnonymous(SipUri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        return uri.IsSip &&
               (string.Equals(uri.User, "anonymous", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(uri.Host, "anonymous.invalid", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The called number: the Request-URI user, else the To user (design 4.4).</summary>
    internal static SipPhoneNumber? ReadCalledNumber(SipUri requestUri, SipUri? toUri) =>
        SipPhoneNumber.TryFromUri(requestUri, out SipPhoneNumber? number) ? number
        : SipPhoneNumber.TryFromUri(toUri, out number) ? number
        : null;

    /// <summary>The caller number used for trunk caller filters: the trusted asserted number, else the From user unless anonymous.</summary>
    internal static SipPhoneNumber? ReadCallerNumber(SipRequest invite, bool trustIdentity)
    {
        if (trustIdentity && AssertedNumber(ReadAssertedIdentities(invite)) is { } asserted)
        {
            return asserted;
        }

        return invite.Headers.TryGet(SipHeaderFields.From, out SipNameAddress? from) && !IsAnonymous(from.Uri) &&
               SipPhoneNumber.TryFromUri(from.Uri, out SipPhoneNumber? number)
            ? number
            : null;
    }

    private static SipNameAddress ReadAddress(SipRequest invite, SipHeaderField<SipNameAddress> field, string name) =>
        invite.Headers.TryGet(field, out SipNameAddress? address)
            ? address
            : throw new ArgumentException($"The request has no valid {name} header.", nameof(invite));

    // PAssertedID-value = name-addr / addr-spec (RFC 3325 section 9.1); malformed values are skipped.
    private static IReadOnlyList<SipNameAddress> ReadAssertedIdentities(SipRequest invite) =>
        ReadList<SipNameAddress>(invite, SipHeaderNames.PAssertedIdentity, SipNameAddress.TryParse);

    // A tel URI states the number outright; a SIP URI only when its user part is a number.
    private static SipPhoneNumber? AssertedNumber(IReadOnlyList<SipNameAddress> asserted)
    {
        foreach (SipNameAddress identity in asserted)
        {
            if (identity.Uri.Scheme == SipUriScheme.Tel && SipPhoneNumber.TryFromUri(identity.Uri, out SipPhoneNumber? number))
            {
                return number;
            }
        }

        foreach (SipNameAddress identity in asserted)
        {
            if (identity.Uri.IsSip && !IsAnonymous(identity.Uri) && SipPhoneNumber.TryFromUri(identity.Uri, out SipPhoneNumber? number))
            {
                return number;
            }
        }

        return null;
    }

    private delegate bool ElementParser<T>(ReadOnlySpan<char> text, out T? value);

    private static IReadOnlyList<T> ReadList<T>(SipRequest invite, string header, ElementParser<T> parse)
        where T : class
    {
        IReadOnlyList<string> values = invite.Headers.GetAll(header);
        if (values.Count == 0)
        {
            return [];
        }

        var result = new List<T>(values.Count);
        foreach (string text in values)
        {
            if (parse(text.AsSpan().Trim(), out T? item) && item is not null)
            {
                result.Add(item);
            }
        }

        return result;
    }
}

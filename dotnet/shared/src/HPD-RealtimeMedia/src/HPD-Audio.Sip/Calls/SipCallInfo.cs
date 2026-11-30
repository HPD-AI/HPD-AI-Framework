#nullable enable

using HPD.Audio.Calls;
using HPD.Media.Sip;

namespace HPD.Audio.Sip;

/// <summary>
/// Who a SIP call is from and to, and how it reached this side (<see cref="SipAudioCall.Info"/>): the trunk, the caller and
/// called numbers and URIs, the caller's display name, the asserted identity (RFC 3325), privacy (RFC 3323), diversion
/// (RFC 5806) and history (RFC 7044), the INVITE itself, and the calls it replaces or was transferred from.
/// </summary>
/// <remarks>
/// <para>
/// For an incoming call the identity comes from the INVITE (<see cref="SipCallIdentity.FromInvite"/>): the called number is
/// the Request-URI user, else the To user; the caller is the From, or the <c>P-Asserted-Identity</c> when the trunk is
/// trusted (<see cref="SipInboundTrunk.TrustIdentity"/>). When a trusted trunk asserts an identity and the caller asked for
/// privacy, <see cref="CallerNumber"/> still carries the asserted number and <see cref="IsPrivate"/> is true, so applications
/// do not display it. For an outbound call the caller is this side's From and the called party its Request-URI.
/// </para>
/// </remarks>
public sealed record SipCallInfo
{
    /// <summary>Gets the trunk the call came through or was placed through, or null for a call without one.</summary>
    public SipTrunk? Trunk { get; init; }

    /// <summary>Gets which side placed the call.</summary>
    public AudioCallDirection Direction { get; init; }

    /// <summary>Gets the caller's number, or null when the caller is anonymous or not a number.</summary>
    public PhoneNumber? CallerNumber { get; init; }

    /// <summary>Gets the called number, or null when the called party is not a number.</summary>
    public PhoneNumber? CalledNumber { get; init; }

    /// <summary>Gets the caller's URI: the From of the INVITE (an anonymous caller's is <c>sip:anonymous@anonymous.invalid</c>).</summary>
    public required SipUri CallerUri { get; init; }

    /// <summary>Gets the called URI: the Request-URI of the INVITE.</summary>
    public required SipUri CalledUri { get; init; }

    /// <summary>Gets the To URI of the INVITE: the address the caller dialed.</summary>
    public required SipUri ToUri { get; init; }

    /// <summary>Gets the caller's display name, or null when there is none or the caller is anonymous.</summary>
    public string? CallerDisplayName { get; init; }

    /// <summary>
    /// Gets the <c>P-Asserted-Identity</c> values: of a trusted trunk for an incoming call (empty otherwise), or the identity
    /// this side asserted for an outbound call.
    /// </summary>
    public IReadOnlyList<SipNameAddress> AssertedIdentities { get; init; } = [];

    /// <summary>Gets the Privacy header (RFC 3323), or null.</summary>
    public SipPrivacy? Privacy { get; init; }

    /// <summary>Gets whether the caller asked not to be identified (Privacy <c>id</c>, <c>user</c>, <c>header</c>, or an anonymous From).</summary>
    public bool IsPrivate { get; init; }

    /// <summary>Gets the Diversion entries, newest first (RFC 5806).</summary>
    public IReadOnlyList<SipDiversion> Diversion { get; init; } = [];

    /// <summary>Gets the History-Info entries, oldest first (RFC 7044).</summary>
    public IReadOnlyList<SipHistoryInfoEntry> HistoryInfo { get; init; } = [];

    /// <summary>
    /// Gets the INVITE: as received for an incoming call, for any header not listed here (STIR/SHAKEN <c>Identity</c>,
    /// <c>X-</c> headers); as built before its first attempt for an outbound call (<see cref="SipAudioCall.SipSession"/>
    /// holds the INVITE as last sent).
    /// </summary>
    public required SipRequest Request { get; init; }

    /// <summary>Gets the call this call replaces (an incoming INVITE with Replaces, RFC 3891), or null.</summary>
    public SipAudioCall? Replaces { get; init; }

    /// <summary>Gets the call that was transferred to this one (an outbound call placed for an accepted REFER), or null.</summary>
    public SipAudioCall? TransferredFrom { get; init; }

    /// <summary>Builds the information of an incoming call.</summary>
    /// <param name="invite">The INVITE.</param>
    /// <param name="identity">Its identity, read with the trust of <paramref name="trunk"/>.</param>
    /// <param name="trunk">The trunk it matched, or null.</param>
    public static SipCallInfo ForIncoming(SipRequest invite, SipCallIdentity identity, SipTrunk? trunk)
    {
        ArgumentNullException.ThrowIfNull(invite);
        ArgumentNullException.ThrowIfNull(identity);
        return new SipCallInfo
        {
            Trunk = trunk,
            Direction = AudioCallDirection.Inbound,
            CallerNumber = identity.CallerNumber,
            CalledNumber = identity.CalledNumber,
            CallerUri = identity.CallerUri,
            CalledUri = identity.CalledUri,
            ToUri = identity.ToUri,
            CallerDisplayName = identity.CallerDisplayName,
            AssertedIdentities = identity.AssertedIdentities,
            Privacy = identity.Privacy,
            IsPrivate = identity.IsPrivate,
            Diversion = identity.Diversion,
            HistoryInfo = identity.HistoryInfo,
            Request = invite
        };
    }

    /// <summary>Builds the information of an outbound call from the INVITE it will send.</summary>
    /// <param name="invite">The INVITE as built (From, To, Request-URI, and the headers its options add).</param>
    /// <param name="trunk">The trunk it goes through, or null.</param>
    internal static SipCallInfo ForOutbound(SipRequest invite, SipTrunk? trunk)
    {
        SipNameAddress from = invite.From;
        SipNameAddress to = invite.To;
        bool anonymous = SipCallIdentity.IsAnonymous(from.Uri);
        IReadOnlyList<SipNameAddress> asserted = [];
        IReadOnlyList<string> values = invite.Headers.GetAll(SipHeaderNames.PAssertedIdentity);
        if (values.Count > 0)
        {
            var list = new List<SipNameAddress>(values.Count);
            foreach (string value in values)
            {
                if (SipNameAddress.TryParse(value.AsSpan().Trim(), out SipNameAddress? parsed))
                {
                    list.Add(parsed);
                }
            }

            asserted = list;
        }

        SipPrivacy? privacy = invite.Headers.TryGet(SipHeaderFields.Privacy, out SipPrivacy? value2) ? value2 : null;
        PhoneNumber? caller = null;
        if (!anonymous)
        {
            from.Uri.TryGetPhoneNumber(out caller);
        }

        return new SipCallInfo
        {
            Trunk = trunk,
            Direction = AudioCallDirection.Outbound,
            CallerNumber = caller,
            CalledNumber = SipCallIdentity.ReadCalledNumber(invite.RequestUri, to.Uri),
            CallerUri = from.Uri,
            CalledUri = invite.RequestUri,
            ToUri = to.Uri,
            CallerDisplayName = anonymous ? null : from.DisplayName,
            AssertedIdentities = asserted,
            Privacy = privacy,
            IsPrivate = anonymous || (privacy is not null && (privacy.Id || privacy.User || privacy.Header)),
            Request = invite
        };
    }

    /// <summary>
    /// Builds the common identity of the call (<see cref="AudioCall.From"/>, <see cref="AudioCall.To"/>,
    /// <see cref="AudioCall.Route"/>): numbers in E.164 with the trunk's default country code, URIs, and the caller's display
    /// name; the asserted identity of a trusted trunk wins over the From; a private caller has no number or URI and the
    /// display name <c>Anonymous</c>.
    /// </summary>
    internal AudioCallIdentity ToAudioCallIdentity() => BuildIdentity(
        Trunk,
        CallerNumber,
        CallerUri,
        CallerDisplayName,
        Direction == AudioCallDirection.Inbound ? AssertedIdentities : [],
        IsPrivate,
        CalledNumber,
        CalledUri,
        Request.To.DisplayName);

    /// <summary>
    /// Builds the common identity of an outbound call from the INVITE it will send, before the INVITE exists: the caller
    /// is the From, the called party the Request-URI (and its number the Request-URI user, else the To user). The headers
    /// <see cref="SipInviteOptions.Decorate"/> adds are read too, so a call that asks for privacy (<c>Privacy: id</c>,
    /// <c>user</c>, or <c>header</c>, set by an anonymous dial or by a trunk or call header) has an anonymous caller, the
    /// same as <see cref="IsPrivate"/> of its <see cref="SipAudioCall.Info"/>.
    /// </summary>
    /// <param name="invite">Where the INVITE goes and from whom.</param>
    /// <param name="trunk">The trunk it goes through, or null.</param>
    internal static AudioCallIdentity OutboundIdentity(SipInviteOptions invite, SipTrunk? trunk)
    {
        SipNameAddress from = invite.From;
        SipNameAddress to = invite.To ?? new SipNameAddress(invite.Target);
        bool isPrivate = SipCallIdentity.IsAnonymous(from.Uri) || AsksForPrivacy(invite);
        PhoneNumber? caller = null;
        if (!isPrivate)
        {
            from.Uri.TryGetPhoneNumber(out caller);
        }

        return BuildIdentity(
            trunk,
            caller,
            from.Uri,
            isPrivate ? null : from.DisplayName,
            [],
            isPrivate,
            SipCallIdentity.ReadCalledNumber(invite.Target, to.Uri),
            invite.Target,
            to.DisplayName);
    }

    // The Privacy the INVITE will carry: the decoration runs on a scratch request, since it only adds headers.
    private static bool AsksForPrivacy(SipInviteOptions invite)
    {
        if (invite.Decorate is not { } decorate)
        {
            return false;
        }

        var scratch = new SipRequest(SipMethod.Invite, invite.Target);
        decorate(scratch);
        return scratch.Headers.TryGet(SipHeaderFields.Privacy, out SipPrivacy? privacy) && (privacy.Id || privacy.User || privacy.Header);
    }

    private static AudioCallIdentity BuildIdentity(
        SipTrunk? trunk,
        PhoneNumber? callerNumber,
        SipUri callerUri,
        string? callerDisplayName,
        IReadOnlyList<SipNameAddress> asserted,
        bool isPrivate,
        PhoneNumber? calledNumber,
        SipUri calledUri,
        string? calledDisplayName)
    {
        AudioCallParty from;
        if (isPrivate)
        {
            from = new AudioCallParty { DisplayName = "Anonymous" };
        }
        else
        {
            SipNameAddress? assertedIdentity = null;
            foreach (SipNameAddress candidate in asserted)
            {
                if (candidate.Uri.IsSip)
                {
                    assertedIdentity = candidate;
                    break;
                }

                assertedIdentity ??= candidate;
            }

            from = new AudioCallParty
            {
                Number = E164(callerNumber, trunk),
                Uri = (assertedIdentity?.Uri ?? callerUri).ToString(),
                DisplayName = assertedIdentity?.DisplayName ?? callerDisplayName
            };
        }

        var to = new AudioCallParty
        {
            Number = E164(calledNumber, trunk),
            Uri = calledUri.ToString(),
            DisplayName = calledDisplayName
        };
        return new AudioCallIdentity(SipAudioCall.RouteName(trunk?.Name), from, to);
    }

    private static string? E164(PhoneNumber? number, SipTrunk? trunk)
    {
        string? countryCode = PhoneNumber.IsValidCountryCode(trunk?.DefaultCountryCode) ? trunk!.DefaultCountryCode : null;
        return number is not null && number.TryFormat(PhoneNumberFormat.E164WithPlus, countryCode, out string? text) ? text : null;
    }
}

#nullable enable

using HPD.Media.Sip;

namespace HPD.Audio.Sip;

/// <summary>
/// A registration that receives a trunk's calls on a registered contact (RFC 3261 section 10): a PBX extension, a Telnyx
/// credential connection, or a Twilio SIP Domain user. Twilio Elastic SIP Trunking, Plivo, and Bandwidth classic trunks do
/// not support REGISTER and authorize by address instead.
/// </summary>
/// <remarks>
/// <para>
/// The endpoint registers when it starts and keeps the binding up (<see cref="SipRegistration"/>: refreshes, retries with
/// backoff, NAT Contact rewrite, RFC 5626 outbound). An INVITE addressed to the registration's Contact user or to the
/// address-of-record user, or that arrives on the registration's connection, belongs to this trunk
/// (<see cref="SipTrunkMatcher"/>). Outbound calls through a registered trunk without an <see cref="SipTrunk.Outbound"/> part
/// go to the registrar's host, with the address of record as the From.
/// </para>
/// </remarks>
public sealed record SipTrunkRegistration
{
    /// <summary>Gets the registrar: the Request-URI of every REGISTER, normally <c>sip:domain</c>.</summary>
    public required SipUri Registrar { get; init; }

    /// <summary>Gets the address of record (the To of every REGISTER), such as <c>&lt;sip:1001@pbx.example.com&gt;</c>; it needs a user part.</summary>
    public required SipNameAddress AddressOfRecord { get; init; }

    /// <summary>Gets the credentials answering the registrar's challenges.</summary>
    public required SipCredentials Credentials { get; init; }

    /// <summary>Gets the requested binding lifetime in whole seconds. The default is 10 minutes; a 423 raises it to the registrar's Min-Expires.</summary>
    public TimeSpan Expires { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Gets advanced registration settings (refresh ratio, transport, outbound proxy, Contact rewrite, RFC 5626 instance id
    /// and reg-id, keep-alive, Contact parameters, decoration), or null for the defaults. Its <c>Registrar</c>,
    /// <c>AddressOfRecord</c>, <c>Credentials</c>, and <c>Expires</c> are replaced by this record's.
    /// </summary>
    public SipRegistrationOptions? Advanced { get; init; }

    /// <summary>
    /// Builds the options of the <see cref="SipRegistration"/> that keeps this trunk registered: <see cref="Advanced"/> (or the
    /// defaults) with this record's registrar, address of record, credentials, and lifetime.
    /// </summary>
    public SipRegistrationOptions ToRegistrationOptions() =>
        Advanced is null
            ? new SipRegistrationOptions
            {
                Registrar = Registrar,
                AddressOfRecord = AddressOfRecord,
                Credentials = Credentials,
                Expires = Expires
            }
            : Advanced with
            {
                Registrar = Registrar,
                AddressOfRecord = AddressOfRecord,
                Credentials = Credentials,
                Expires = Expires
            };

    /// <summary>Checks the registration and throws on the first problem.</summary>
    internal void Validate(string trunk)
    {
        if (Registrar is null || !Registrar.IsSip || SipTrunkValidation.IsUnspecified(Registrar))
        {
            throw new ArgumentException($"Trunk '{trunk}': Registration.Registrar must be a sip or sips URI with a usable host.", "trunk.Registration.Registrar");
        }

        if (AddressOfRecord is null || !AddressOfRecord.Uri.IsSip || AddressOfRecord.Uri.User is not { Length: > 0 })
        {
            throw new ArgumentException($"Trunk '{trunk}': Registration.AddressOfRecord must be a sip or sips URI with a user part.", "trunk.Registration.AddressOfRecord");
        }

        if (Credentials is null)
        {
            throw new ArgumentException($"Trunk '{trunk}': Registration.Credentials is required.", "trunk.Registration.Credentials");
        }

        SipTrunkValidation.Credentials(Credentials, trunk, "trunk.Registration.Credentials");
        if (Expires < TimeSpan.FromSeconds(1) || Expires.Ticks % TimeSpan.TicksPerSecond != 0 || Expires.TotalSeconds > uint.MaxValue)
        {
            throw new ArgumentOutOfRangeException("trunk.Registration.Expires", Expires, $"Trunk '{trunk}': Registration.Expires must be whole seconds, at least 1.");
        }

        if (Advanced is { } advanced)
        {
            // The rules SipRegistrationOptions applies when a registration is created, checked here so a trunk fails at
            // configuration time rather than when the endpoint starts.
            if (advanced.RefreshRatio is <= 0 or >= 1 || double.IsNaN(advanced.RefreshRatio))
            {
                throw new ArgumentOutOfRangeException("trunk.Registration.Advanced.RefreshRatio", advanced.RefreshRatio, $"Trunk '{trunk}': the refresh ratio must be between 0 and 1.");
            }

            if (advanced.Transport is { } transport && !Enum.IsDefined(transport))
            {
                throw new ArgumentException($"Trunk '{trunk}': Registration.Advanced.Transport is not defined.", "trunk.Registration.Advanced.Transport");
            }

            if (advanced.OutboundProxy is { IsSip: false })
            {
                throw new ArgumentException($"Trunk '{trunk}': Registration.Advanced.OutboundProxy must be a sip or sips URI.", "trunk.Registration.Advanced.OutboundProxy");
            }

            if ((advanced.InstanceId is null) != (advanced.RegId is null))
            {
                throw new ArgumentException($"Trunk '{trunk}': InstanceId and RegId enable RFC 5626 outbound together; set both or neither.", "trunk.Registration.Advanced.InstanceId");
            }

            if (advanced.InstanceId is not null &&
                (string.IsNullOrWhiteSpace(advanced.InstanceId) || advanced.InstanceId.AsSpan().IndexOfAny("\"\r\n ") >= 0))
            {
                throw new ArgumentException($"Trunk '{trunk}': the instance identifier must be a URN without quotes or spaces.", "trunk.Registration.Advanced.InstanceId");
            }

            if (advanced.RegId is < 1)
            {
                throw new ArgumentOutOfRangeException("trunk.Registration.Advanced.RegId", advanced.RegId, $"Trunk '{trunk}': the reg-id must be 1 or more.");
            }

            if (!Enum.IsDefined(advanced.KeepAlive) || !Enum.IsDefined(advanced.ContactRewrite))
            {
                throw new ArgumentException($"Trunk '{trunk}': unknown keep-alive or Contact rewrite mode.", "trunk.Registration.Advanced");
            }

            if (advanced.ContactParameters is null)
            {
                throw new ArgumentException($"Trunk '{trunk}': Registration.Advanced.ContactParameters must not be null.", "trunk.Registration.Advanced.ContactParameters");
            }
        }
    }
}

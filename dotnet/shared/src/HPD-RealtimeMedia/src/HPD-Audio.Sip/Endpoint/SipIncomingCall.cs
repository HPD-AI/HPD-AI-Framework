#nullable enable

using HPD.Audio.Calls;
using HPD.Media.Sip;

namespace HPD.Audio.Sip;

/// <summary>
/// An incoming SIP call before it is admitted, as <see cref="SipEndpointOptions.IncomingCall"/> sees it: the INVITE passed
/// the trunk match, authentication, the caller filter, the capacity check, and the offer check.
/// </summary>
public sealed class SipIncomingCall
{
    internal SipIncomingCall(SipCallInfo info, SipTransportInfo source)
    {
        Info = info;
        Source = source;
    }

    /// <summary>
    /// Gets who the call is from and to: the trunk, the caller and called numbers and URIs, the display name, the asserted
    /// identity (from trusted trunks only), privacy, diversion, history, and the INVITE itself.
    /// </summary>
    public SipCallInfo Info { get; }

    /// <summary>Gets the trunk the call came through, or null for a call accepted without one (<see cref="SipEndpointOptions.AcceptCallsWithoutTrunk"/>).</summary>
    public SipTrunk? Trunk => Info.Trunk;

    /// <summary>Gets the caller's number, or null when the caller is anonymous or not a number.</summary>
    public PhoneNumber? CallerNumber => Info.CallerNumber;

    /// <summary>Gets the called number, or null when the called party is not a number.</summary>
    public PhoneNumber? CalledNumber => Info.CalledNumber;

    /// <summary>Gets the INVITE, for any header not on <see cref="Info"/>.</summary>
    public SipRequest Request => Info.Request;

    /// <summary>Gets where the INVITE came from: the transport, the peer's address as seen on the socket, and the connection.</summary>
    public SipTransportInfo Source { get; }
}

#nullable enable

namespace HPD.Audio.Sip;

/// <summary>How an outbound trunk writes telephone numbers into the Request-URI, To, and From (<see cref="SipOutboundTrunk.NumberFormat"/>).</summary>
public enum SipNumberFormat
{
    /// <summary>
    /// E.164 with a leading plus, <c>+15551234567</c>: what Twilio Elastic SIP Trunking requires in the Request-URI
    /// (<c>sip:+E164@{trunk}.pstn.twilio.com</c>, else the request is dropped) and what Bandwidth expects. The default.
    /// </summary>
    E164WithPlus = 0,

    /// <summary>E.164 digits without the plus, <c>15551234567</c>: the form Telnyx uses by default.</summary>
    E164 = 1,

    /// <summary>
    /// The number as the application dialed it, with visual separators removed and no country code added: for PBX
    /// extensions, short codes, and dial plans that expect national or prefixed digits.
    /// </summary>
    AsDialed = 2
}

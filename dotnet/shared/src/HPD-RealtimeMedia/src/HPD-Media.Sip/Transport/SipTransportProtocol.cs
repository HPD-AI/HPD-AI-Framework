#nullable enable

namespace HPD.Media.Sip;

/// <summary>
/// Identifies a SIP transport (RFC 3261 section 18).
/// </summary>
public enum SipTransportProtocol
{
    /// <summary>UDP: unreliable, so transactions retransmit (RFC 3261 section 17).</summary>
    Udp = 0,

    /// <summary>TCP: reliable stream; messages are framed by Content-Length.</summary>
    Tcp = 1,

    /// <summary>TLS over TCP; required for <c>sips</c> URIs (RFC 3261 section 26.2).</summary>
    Tls = 2
}

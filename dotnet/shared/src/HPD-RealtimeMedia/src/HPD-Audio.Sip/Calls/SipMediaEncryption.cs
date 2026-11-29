#nullable enable

namespace HPD.Audio.Sip;

/// <summary>
/// How a SIP call encrypts its media with SDES-SRTP (RFC 4568). SDES keys travel in the SDP body, so a call offers or
/// accepts keys only over TLS signaling unless <see cref="SipAudioCallOptions.AllowKeysOverInsecureSignaling"/> is set.
/// </summary>
public enum SipMediaEncryption
{
    /// <summary>Plain RTP: offers carry no <c>a=crypto</c>, and an offer that requires SRTP (<c>RTP/SAVP</c>) is refused with 488.</summary>
    Off = 0,

    /// <summary>
    /// Offers use <c>RTP/AVP</c> with <c>a=crypto</c> lines; a peer that answers without a key gets plain RTP, and a peer
    /// that refuses the offer with 488 gets one more INVITE without crypto. Offers with keys are answered with SRTP.
    /// </summary>
    BestEffort = 1,

    /// <summary>Offers use <c>RTP/SAVP</c>, and offers or answers without a usable key fail the negotiation (488); never retried without crypto.</summary>
    Required = 2
}

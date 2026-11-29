#nullable enable

using HPD.Media.Sip;

namespace HPD.Audio.Sip;

/// <summary>
/// A transfer the peer asked for (an incoming REFER, RFC 3515), as <see cref="SipEndpointOptions.TransferRequested"/> sees
/// it. Accepting it answers 202, places a new outbound call to <see cref="Target"/> (with <see cref="SipCallInfo.TransferredFrom"/>
/// set to <see cref="Call"/>), reports that call's progress to the peer by NOTIFY, and ends <see cref="Call"/> with
/// <see cref="HPD.Audio.Calls.AudioCallEnd.Transferred"/> once the new call connects.
/// </summary>
public sealed class SipTransferRequest
{
    internal SipTransferRequest(SipAudioCall call, SipReferRequest refer, SipUri target)
    {
        Call = call;
        Request = refer.Request;
        Target = target;
        Replaces = refer.Replaces;
        ReferredBy = refer.ReferredBy;
    }

    /// <summary>Gets the call the REFER arrived on: the call that would be transferred.</summary>
    public SipAudioCall Call { get; }

    /// <summary>Gets the URI the new call goes to: the Refer-To address without its URI headers.</summary>
    public SipUri Target { get; }

    /// <summary>Gets the dialog the new call replaces at the target (an attended transfer, RFC 3891), or null for a blind transfer.</summary>
    public SipReplaces? Replaces { get; }

    /// <summary>Gets who asked for the transfer (<c>Referred-By</c>, RFC 3892), or null.</summary>
    public SipNameAddress? ReferredBy { get; }

    /// <summary>Gets the REFER, for any header not listed here.</summary>
    public SipRequest Request { get; }
}

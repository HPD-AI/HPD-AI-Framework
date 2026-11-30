#nullable enable

using Microsoft.Extensions.Logging;

namespace HPD.Media.Sip;

/// <summary>Log events of OPTIONS pingers: ids 2150-2199 (see <see cref="SipLogCategories"/>).</summary>
/// <remarks>The warning names the peer by host and port; the full target URI appears only at Debug.</remarks>
internal static partial class SipOptionsPingerLog
{
    [LoggerMessage(EventId = 2150, EventName = "SipPeerDown", Level = LogLevel.Warning,
        Message = "SIP peer {Peer} is down: {FailureThreshold} OPTIONS pings failed in a row.")]
    public static partial void PeerDown(ILogger logger, string peer, int failureThreshold);

    [LoggerMessage(EventId = 2151, EventName = "SipPeerHealthChanged", Level = LogLevel.Debug,
        Message = "SIP peer {Target} is now {Health}.")]
    public static partial void PeerHealthChanged(ILogger logger, SipUri target, SipPeerHealth health);
}

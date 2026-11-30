#nullable enable

namespace HPD.RealtimeMedia.AspNetCore;

/// <summary>The names and limits of the routes <c>MapAudioCalls</c> maps.</summary>
public static class AudioCallRoutes
{
    /// <summary>The OpenAPI document name the HPD realtime media clients are generated from.</summary>
    public const string OpenApiDocumentName = "hpd-realtime-media-v2";

    /// <summary>The signaling contract version, written to the document's <c>info.version</c>.</summary>
    public const string ContractVersion = "2.3.0";

    /// <summary>The tag on the WebRTC signaling operations, which the OpenAPI document holds.</summary>
    public const string WebRtcTag = "WebRtcAudioCalls";

    /// <summary>The tag on the carrier routes, which no OpenAPI document holds: carriers call them, not generated clients.</summary>
    public const string CarrierTag = "CarrierCalls";

    /// <summary>The largest carrier webhook body accepted, in bytes.</summary>
    public const int MaxWebhookBodyBytes = 64 * 1024;
}

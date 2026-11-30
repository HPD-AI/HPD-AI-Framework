using System.Text.Json.Serialization;

namespace HPD.Media.LiveKit;

/// <summary>The JWT claims of a LiveKit access token, named as the server's <c>ClaimGrants</c> JSON tags (protocol <c>grants.go</c>).</summary>
internal sealed class LiveKitTokenClaims
{
    [JsonPropertyName("iss")]
    public string? Issuer { get; set; }

    [JsonPropertyName("sub")]
    public string? Subject { get; set; }

    [JsonPropertyName("iat")]
    public long IssuedAt { get; set; }

    [JsonPropertyName("nbf")]
    public long NotBefore { get; set; }

    [JsonPropertyName("exp")]
    public long Expires { get; set; }

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("kind")]
    public string? Kind { get; set; }

    [JsonPropertyName("metadata")]
    public string? Metadata { get; set; }

    [JsonPropertyName("attributes")]
    public Dictionary<string, string>? Attributes { get; set; }

    [JsonPropertyName("video")]
    public LiveKitVideoGrantClaims? Video { get; set; }

    [JsonPropertyName("sip")]
    public LiveKitSipGrantClaims? Sip { get; set; }
}

/// <summary>The <c>video</c> grant, named as the server's <c>VideoGrant</c> JSON tags.</summary>
internal sealed class LiveKitVideoGrantClaims
{
    [JsonPropertyName("roomCreate")]
    public bool RoomCreate { get; set; }

    [JsonPropertyName("roomList")]
    public bool RoomList { get; set; }

    [JsonPropertyName("roomAdmin")]
    public bool RoomAdmin { get; set; }

    [JsonPropertyName("roomJoin")]
    public bool RoomJoin { get; set; }

    [JsonPropertyName("room")]
    public string? Room { get; set; }

    [JsonPropertyName("canPublish")]
    public bool? CanPublish { get; set; }

    [JsonPropertyName("canSubscribe")]
    public bool? CanSubscribe { get; set; }

    [JsonPropertyName("canPublishData")]
    public bool? CanPublishData { get; set; }

    [JsonPropertyName("canPublishSources")]
    public string[]? CanPublishSources { get; set; }

    [JsonPropertyName("canUpdateOwnMetadata")]
    public bool? CanUpdateOwnMetadata { get; set; }

    [JsonPropertyName("hidden")]
    public bool Hidden { get; set; }
}

/// <summary>The <c>sip</c> grant, named as the server's <c>SIPGrant</c> JSON tags.</summary>
internal sealed class LiveKitSipGrantClaims
{
    [JsonPropertyName("admin")]
    public bool Admin { get; set; }

    [JsonPropertyName("call")]
    public bool Call { get; set; }
}

/// <summary>A W3C <c>RTCIceCandidateInit</c>, as <c>TrickleRequest.candidateInit</c> carries it (protocol <c>signalling_utils.go</c>).</summary>
internal sealed class LiveKitCandidateInit
{
    [JsonPropertyName("candidate")]
    public string Candidate { get; set; } = "";

    [JsonPropertyName("sdpMid")]
    public string? SdpMid { get; set; }

    [JsonPropertyName("sdpMLineIndex")]
    public int? SdpMLineIndex { get; set; }

    [JsonPropertyName("usernameFragment")]
    public string? UsernameFragment { get; set; }
}

/// <summary>A Twirp error body (<c>{"code": "not_found", "msg": "…", "meta": {…}}</c>), as the server API answers a failed call.</summary>
internal sealed class LiveKitTwirpError
{
    [JsonPropertyName("code")]
    public string? Code { get; set; }

    [JsonPropertyName("msg")]
    public string? Message { get; set; }

    [JsonPropertyName("meta")]
    public Dictionary<string, string>? Meta { get; set; }
}

/// <summary>Source-generated JSON for tokens, trickled candidates and server API errors: no reflection, Native AOT safe.</summary>
[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault)]
[JsonSerializable(typeof(LiveKitTokenClaims))]
[JsonSerializable(typeof(LiveKitCandidateInit))]
[JsonSerializable(typeof(LiveKitTwirpError))]
internal sealed partial class LiveKitJsonContext : JsonSerializerContext;

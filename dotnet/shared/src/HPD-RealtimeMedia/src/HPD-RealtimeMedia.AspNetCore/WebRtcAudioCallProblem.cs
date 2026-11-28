#nullable enable

using System.Text.Json.Serialization;
using HPD.Audio.WebRTC;

namespace HPD.RealtimeMedia.AspNetCore;

/// <summary>
/// The <c>application/problem+json</c> body (RFC 9457) for a refused signaling request. Clients
/// branch on <c>reason</c>; the other members are for people.
/// </summary>
public sealed class WebRtcAudioCallProblem
{
    /// <summary>Gets the problem type: <c>urn:hpd:realtime-media:</c> followed by the reason.</summary>
    [JsonPropertyName("type")]
    public required string Type { get; init; }

    /// <summary>Gets a short summary of the problem type.</summary>
    [JsonPropertyName("title")]
    public required string Title { get; init; }

    /// <summary>Gets the HTTP status code.</summary>
    [JsonPropertyName("status")]
    [JsonNumberHandling(JsonNumberHandling.Strict)]
    public required int Status { get; init; }

    /// <summary>Gets what went wrong with this request.</summary>
    [JsonPropertyName("detail")]
    public string? Detail { get; init; }

    /// <summary>Gets why the request was refused.</summary>
    [JsonPropertyName("reason")]
    public required WebRtcAudioCallFailure Reason { get; init; }

    /// <summary>Gets the HTTP status a reason maps to.</summary>
    public static int StatusCodeFor(WebRtcAudioCallFailure reason) => reason switch
    {
        WebRtcAudioCallFailure.UnknownCall => 404,
        WebRtcAudioCallFailure.Busy or WebRtcAudioCallFailure.InvalidState => 409,
        WebRtcAudioCallFailure.IceFailed or WebRtcAudioCallFailure.DtlsFailed => 500,
        _ => 400
    };

    /// <summary>Creates the problem for a refused request.</summary>
    public static WebRtcAudioCallProblem From(WebRtcAudioCallException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        string reason = WebRtcAudioCallJsonNames.Of(exception.Reason);
        return new WebRtcAudioCallProblem
        {
            Type = "urn:hpd:realtime-media:" + reason,
            Title = reason.Replace('_', ' '),
            Status = StatusCodeFor(exception.Reason),
            Detail = exception.Message,
            Reason = exception.Reason
        };
    }
}

/// <summary>Source-generated JSON for the ASP.NET Core signaling surface.</summary>
[JsonSerializable(typeof(WebRtcAudioCallProblem))]
[JsonSerializable(typeof(WebRtcAudioCallFailure))]
public sealed partial class WebRtcAudioCallProblemJsonContext : JsonSerializerContext;

internal static class WebRtcAudioCallJsonNames
{
    public static string Of(WebRtcAudioCallFailure reason) =>
        System.Text.Json.JsonSerializer.Serialize(reason, WebRtcAudioCallProblemJsonContext.Default.WebRtcAudioCallFailure).Trim('"');
}

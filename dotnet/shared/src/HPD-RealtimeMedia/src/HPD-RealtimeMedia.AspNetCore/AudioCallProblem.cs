#nullable enable

using System.Text.Json.Serialization;
using HPD.Audio.Calls;

namespace HPD.RealtimeMedia.AspNetCore;

/// <summary>
/// The <c>application/problem+json</c> body (RFC 9457) for a refused signaling request, shared by
/// every HTTP signaling front end. Clients
/// branch on <c>reason</c>; the other members are for people.
/// </summary>
public sealed class AudioCallProblem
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
    public required AudioCallFailure Reason { get; init; }

    /// <summary>Gets the HTTP status a reason maps to.</summary>
    public static int StatusCodeFor(AudioCallFailure reason) => reason switch
    {
        AudioCallFailure.UnknownCall or AudioCallFailure.NotFound => 404,
        AudioCallFailure.Busy or AudioCallFailure.InvalidState or AudioCallFailure.RemoteBusy => 409,
        AudioCallFailure.IceFailed or AudioCallFailure.DtlsFailed => 500,
        AudioCallFailure.NoAnswer => 408,
        AudioCallFailure.Declined => 403,
        AudioCallFailure.Unreachable => 502,
        AudioCallFailure.AuthenticationFailed => 401,
        _ => 400
    };

    /// <summary>Creates the problem for a refused request.</summary>
    public static AudioCallProblem From(AudioCallException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        string reason = AudioCallJsonNames.Of(exception.Reason);
        return new AudioCallProblem
        {
            Type = "urn:hpd:realtime-media:" + reason,
            Title = reason.Replace('_', ' '),
            Status = StatusCodeFor(exception.Reason),
            Detail = exception.Message,
            Reason = exception.Reason
        };
    }
}

/// <summary>Source-generated JSON for refused signaling requests.</summary>
[JsonSerializable(typeof(AudioCallProblem))]
[JsonSerializable(typeof(AudioCallFailure))]
public sealed partial class AudioCallProblemJsonContext : JsonSerializerContext;

internal static class AudioCallJsonNames
{
    public static string Of(AudioCallFailure reason) =>
        System.Text.Json.JsonSerializer.Serialize(reason, AudioCallProblemJsonContext.Default.AudioCallFailure).Trim('"');
}

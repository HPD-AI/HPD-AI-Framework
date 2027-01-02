#nullable enable

using System.Text.Json.Serialization;
using HPD.Calls;

namespace HPD.RealtimeMedia.AspNetCore;

/// <summary>
/// The <c>application/problem+json</c> body (RFC 9457) for a refused signaling request, shared by
/// every HTTP signaling front end. Clients
/// branch on <c>reason</c>; the other members are for people.
/// </summary>
public sealed class CallProblem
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
    public required CallFailure Reason { get; init; }

    /// <summary>Gets the HTTP status a reason maps to.</summary>
    public static int StatusCodeFor(CallFailure reason) => reason switch
    {
        CallFailure.UnknownCall or CallFailure.NotFound => 404,
        CallFailure.Busy or CallFailure.InvalidState or CallFailure.RemoteBusy or CallFailure.ConnectionLost => 409,
        CallFailure.IceFailed or CallFailure.DtlsFailed => 500,
        CallFailure.NoAnswer => 408,
        CallFailure.Declined or CallFailure.ResumeDenied => 403,
        CallFailure.Unreachable => 502,
        CallFailure.AuthenticationFailed => 401,
        _ => 400
    };

    /// <summary>Creates the problem for a refused request.</summary>
    public static CallProblem From(CallException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        string reason = CallJsonNames.Of(exception.Reason);
        return new CallProblem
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
[JsonSerializable(typeof(CallProblem))]
[JsonSerializable(typeof(CallFailure))]
public sealed partial class CallProblemJsonContext : JsonSerializerContext;

internal static class CallJsonNames
{
    public static string Of(CallFailure reason) =>
        System.Text.Json.JsonSerializer.Serialize(reason, CallProblemJsonContext.Default.CallFailure).Trim('"');
}

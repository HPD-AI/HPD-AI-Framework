using HPD.Agent.Hosting.Lifecycle;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace HPD.Agent.AspNetCore.EndpointMapping.Endpoints;

/// <summary>
/// The one HTTP encoding of a failed <see cref="AgentServiceResult"/>: a ProblemDetails body with a <c>code</c>
/// extension and the full <c>errors</c> map. Every endpoint uses it, so a remote client decodes every failure the
/// same way and nothing the service said is lost.
/// </summary>
internal static class ServiceProblems
{
    /// <summary>
    /// A 404 problem. It carries <c>code</c> and <c>detail</c> only when the service attached them, so a not-found
    /// without either decodes remotely to the same result as in-process.
    /// </summary>
    internal static ProblemHttpResult NotFound(string? errorCode, string? errorMessage) =>
        TypedResults.Problem(
            title: "Not Found",
            detail: errorMessage,
            statusCode: StatusCodes.Status404NotFound,
            extensions: errorCode is null ? null : new Dictionary<string, object?> { ["code"] = errorCode });

    internal static ProblemHttpResult NotFound(AgentServiceResult result) => NotFound(result.ErrorCode, result.ErrorMessage);

    internal static ProblemHttpResult NotFound<T>(AgentServiceResult<T> result) => NotFound(result.ErrorCode, result.ErrorMessage);

    /// <summary>A 409 problem carrying the service's error code and messages.</summary>
    internal static ProblemHttpResult Conflict(
        AgentServiceStatus status,
        string? errorCode,
        string? errorMessage,
        IReadOnlyList<string>? errorMessages,
        IReadOnlyDictionary<string, string[]>? errors,
        string fallbackCode,
        string fallbackMessage)
    {
        var code = errorCode ?? fallbackCode;
        var messages = Messages(errorMessage, errorMessages, fallbackMessage);
        var extensions = new Dictionary<string, object?>
        {
            ["code"] = code,
            ["errors"] = errors ?? new Dictionary<string, string[]> { [code] = messages }
        };
        return TypedResults.Problem(
            title: "Conflict",
            detail: messages[0],
            statusCode: StatusCodes.Status409Conflict,
            extensions: extensions);
    }

    /// <summary>A 400 validation problem carrying the service's error code and the full errors map.</summary>
    internal static ValidationProblem Validation(
        string? errorCode,
        string? errorMessage,
        IReadOnlyList<string>? errorMessages,
        IReadOnlyDictionary<string, string[]>? errors,
        string fallbackCode,
        string fallbackMessage)
    {
        var code = errorCode ?? fallbackCode;
        var messages = Messages(errorMessage, errorMessages, fallbackMessage);
        var map = errors ?? new Dictionary<string, string[]> { [code] = messages };
        return TypedResults.ValidationProblem(
            map,
            extensions: new Dictionary<string, object?> { ["code"] = code });
    }

    internal static ProblemHttpResult Conflict(AgentServiceResult result, string fallbackCode, string fallbackMessage) =>
        Conflict(result.Status, result.ErrorCode, result.ErrorMessage, result.ErrorMessages, result.Errors, fallbackCode, fallbackMessage);

    internal static ProblemHttpResult Conflict<T>(AgentServiceResult<T> result, string fallbackCode, string fallbackMessage) =>
        Conflict(result.Status, result.ErrorCode, result.ErrorMessage, result.ErrorMessages, result.Errors, fallbackCode, fallbackMessage);

    internal static ValidationProblem Validation(AgentServiceResult result, string fallbackCode, string fallbackMessage) =>
        Validation(result.ErrorCode, result.ErrorMessage, result.ErrorMessages, result.Errors, fallbackCode, fallbackMessage);

    internal static ValidationProblem Validation<T>(AgentServiceResult<T> result, string fallbackCode, string fallbackMessage) =>
        Validation(result.ErrorCode, result.ErrorMessage, result.ErrorMessages, result.Errors, fallbackCode, fallbackMessage);

    /// <summary>A validation problem for an exception or a request the endpoint itself refused.</summary>
    internal static ValidationProblem Validation(string code, string message) =>
        Validation(code, message, null, null, code, message);

    private static string[] Messages(string? message, IReadOnlyList<string>? messages, string fallback) =>
        messages is { Count: > 0 } ? messages.ToArray() : [message ?? fallback];
}

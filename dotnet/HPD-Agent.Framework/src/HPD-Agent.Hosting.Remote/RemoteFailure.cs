using System.Net;
using HPD.Agent.Client;
using HPD.Agent.Hosting.Lifecycle;

namespace HPD.Agent.Hosting.Remote;

/// <summary>
/// The HTTP encoding of a failed <see cref="AgentServiceResult"/>, read back. The server encodes a not-found result as a
/// 404 problem that has the service's <c>code</c> and <c>detail</c> only when it attached them, a conflict as a 409
/// problem and a refusal as a 400 validation problem, the last two with the service's <c>code</c> and the full
/// <c>errors</c> map (<c>ServiceProblems</c> in HPD-Agent.AspNetCore).
/// </summary>
/// <remarks>
/// A problem whose <c>errors</c> map is just <c>{ code: messages }</c> is the server's own wrapping of
/// <see cref="AgentServiceResult.ErrorMessage"/> or <see cref="AgentServiceResult.ErrorMessages"/>; it decodes to the
/// single message (one message) or to <c>ErrorMessages</c> (several). Any other map was a keyed refusal
/// (<see cref="AgentServiceResult.Validation(IReadOnlyDictionary{string, string[]})"/>) and decodes with its
/// <c>Errors</c>. A service that answered one message as a one-item <c>ErrorMessages</c> list therefore decodes as
/// <c>ErrorMessage</c>: compare <c>ErrorMessage ?? ErrorMessages</c>, never one of them alone. Likewise a keyed refusal
/// with the single key <c>code</c> decodes without <c>Errors</c>, which <see cref="AgentServiceResult.Errors"/> documents
/// as the same refusal.
/// </remarks>
internal sealed record RemoteFailure(
    AgentServiceStatus Status,
    string? ErrorCode,
    string? ErrorMessage,
    IReadOnlyList<string>? ErrorMessages,
    IReadOnlyDictionary<string, string[]>? Errors)
{
    /// <summary>
    /// Reads a response as a service failure, or returns null when the response is not one a service answers with
    /// (authorization, server errors, unmapped routes): the caller rethrows it.
    /// </summary>
    internal static RemoteFailure? TryDecode(HpdAgentApiException exception)
    {
        switch (exception.StatusCode)
        {
            case HttpStatusCode.NotFound:
                // A 404 problem carries a code and detail only when the service attached them; its title is just the status text.
                return new RemoteFailure(
                    AgentServiceStatus.NotFound, exception.Problem?.Code, exception.Problem?.Detail, null, null);
            case HttpStatusCode.Conflict:
                return Decode(AgentServiceStatus.Conflict, exception);
            case HttpStatusCode.BadRequest:
                return Decode(AgentServiceStatus.ValidationError, exception);
            default:
                return null;
        }
    }

    private static RemoteFailure Decode(AgentServiceStatus status, HpdAgentApiException exception)
    {
        var errors = exception.Errors;
        var code = exception.Problem?.Code ?? errors?.Keys.FirstOrDefault() ?? exception.Code;
        if (errors is null || errors.Count == 0)
            return new RemoteFailure(status, code, exception.ProblemMessage, null, null);

        if (errors.Count == 1 && errors.TryGetValue(code, out var own))
        {
            return own.Length == 1
                ? new RemoteFailure(status, code, own[0], null, null)
                : new RemoteFailure(status, code, null, own, null);
        }
        return new RemoteFailure(
            status,
            code,
            null,
            errors.SelectMany(static pair => pair.Value).ToList(),
            errors);
    }

    internal AgentServiceResult ToResult() => new(Status, ErrorCode, ErrorMessage, ErrorMessages) { Errors = Errors };

    internal AgentServiceResult<T> ToResult<T>() => new(Status, default, ErrorCode, ErrorMessage, ErrorMessages) { Errors = Errors };
}

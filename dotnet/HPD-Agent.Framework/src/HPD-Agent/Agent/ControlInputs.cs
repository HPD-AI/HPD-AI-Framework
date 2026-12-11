// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

namespace HPD.Agent;

/// <summary>
/// Answers a pending request: a permission, continuation, question, client tool, or annotation request.
/// </summary>
/// <remarks>
/// <see cref="Response"/> is the typed response event for the request, for example a
/// <see cref="PermissionResponseEvent"/>. Its session, thread, and execution are taken from the
/// pending request. The result is <see cref="AgentInputResult.Responded"/>.
/// </remarks>
public sealed record RespondInputEvent : AgentInputEvent
{
    // The label that keeps ResponderId on the stored response.
    internal const string ResponderLabel = "request.responder";

    /// <summary>Gets the response event; it must implement <see cref="IAgentResponseEvent"/>.</summary>
    public required AgentEvent Response { get; init; }

    /// <summary>
    /// Gets who answered, such as a channel participant's ID. It is used when <see cref="Response"/> names no
    /// responder of its own, and it is stored with the response, so it reads the same live and after a restart.
    /// </summary>
    public string? ResponderId { get; init; }

    /// <summary>
    /// Stores <paramref name="responderId"/> on <paramref name="response"/> as a label, unless the response names a
    /// responder of its own. A response with no labels of its own takes <paramref name="runLabels"/> too, as it would
    /// have when committed.
    /// </summary>
    internal static AgentEvent WithResponder(
        AgentEvent response,
        string? responderId,
        IReadOnlyDictionary<string, string>? runLabels)
    {
        if (string.IsNullOrWhiteSpace(responderId) ||
            response is HPD.Events.IResponseEvent { ResponderId: { Length: > 0 } })
            return response;
        var labels = new Dictionary<string, string>(response.Labels ?? runLabels ?? new Dictionary<string, string>(),
            StringComparer.Ordinal)
        {
            [ResponderLabel] = responderId
        };
        return response with { Labels = labels };
    }
}

/// <summary>
/// Cancels a running thread execution or a background operation, whoever started it.
/// </summary>
/// <remarks>
/// Set exactly one target: <see cref="AgentInputEvent.ThreadExecutionId"/> together with
/// <see cref="AgentInputEvent.SessionId"/> and <see cref="AgentInputEvent.ThreadId"/> for an
/// execution, or <see cref="OperationId"/> for an operation. The caller of the run can also cancel
/// it with the cancellation token it passed to <c>RunAsync</c>. Give a cancel that may be retried a
/// <see cref="AgentInputEvent.ClientInputId"/> and a <see cref="AgentInputEvent.SessionId"/>: a repeat answers with the first
/// cancel's disposition.
/// <para>
/// Clients may submit it to a hosted thread. There the route supplies the session and thread, and the cancel may also
/// name no target: it then cancels the execution running on the thread when it arrives, and a repeat with the same
/// <see cref="AgentInputEvent.ClientInputId"/> never cancels an execution that started later. A hosted cancel only
/// reaches an execution or operation of its own thread.
/// </para>
/// </remarks>
[HPD.Agent.Serialization.AgentInput]
public sealed record CancelInputEvent : AgentInputEvent
{
    /// <summary>Gets the background operation to cancel.</summary>
    public string? OperationId { get; init; }

    /// <summary>Gets an optional reason recorded with the cancellation.</summary>
    public string? Reason { get; init; }
}

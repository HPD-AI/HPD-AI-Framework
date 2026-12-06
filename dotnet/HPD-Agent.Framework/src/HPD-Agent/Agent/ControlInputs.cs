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
    /// <summary>Gets the response event; it must implement <see cref="IAgentResponseEvent"/>.</summary>
    public required AgentEvent Response { get; init; }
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
/// </remarks>
public sealed record CancelInputEvent : AgentInputEvent
{
    /// <summary>Gets the background operation to cancel.</summary>
    public string? OperationId { get; init; }

    /// <summary>Gets an optional reason recorded with the cancellation.</summary>
    public string? Reason { get; init; }
}

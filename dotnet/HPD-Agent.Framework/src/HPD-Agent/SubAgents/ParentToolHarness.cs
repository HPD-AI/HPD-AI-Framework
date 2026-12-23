using System.ComponentModel;
using System.Text.Json.Serialization;
using HPD.Agent.Middleware;
using HPD.Agent.Serialization;
using Microsoft.Extensions.AI;

namespace HPD.Agent;

/// <summary>
/// Records that one child execution runs as a background operation of its parent's agent, so that
/// operation's status can follow the child's questions. It does not decide who the parent is.
/// </summary>
/// <remarks>The child execution is the event's <see cref="AgentEvent.ThreadExecutionId"/>.</remarks>
/// <param name="OperationId">The parent agent's operation running it.</param>
[HPD.Agent.Serialization.DurableEvent(Required = true)]
[HPD.Agent.Serialization.EventType("SUBAGENT_PARENT_OPERATION")]
public sealed record SubAgentParentOperationEvent(string OperationId) : AgentSubAgentEvent;

/// <summary>An explicit, immutable result one child execution submitted to its parent thread.</summary>
[HPD.Agent.Serialization.DurableEvent(Required = true)]
[HPD.Agent.Serialization.EventType("SUBAGENT_RESULT_SUBMITTED")]
/// <remarks>The submitting execution is the event's <see cref="AgentEvent.ThreadExecutionId"/>.</remarks>
public sealed record SubAgentResultSubmittedEvent(
    string CallId, ThreadKey Parent, string Report) : AgentSubAgentEvent;

/// <summary>Closed upward communication actions.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "action")]
[JsonDerivedType(typeof(CompleteParentAction), "complete")]
[JsonDerivedType(typeof(AskParentAction), "ask")]
public abstract record ParentAction;

[AIFunctionAction("ask")]
public sealed record AskParentAction(AgentQuestion[] Questions) : ParentAction;

/// <summary>Submit the final report and end this execution.</summary>
[AIFunctionAction("complete")]
public sealed record CompleteParentAction(
    [property: Description("The final report to the parent, including results and verification.")] string Report) : ParentAction;

/// <summary>Communication with the controller of the current child execution.</summary>
public sealed class ParentToolHarness
{
    internal const string CompletionKey = "hpd.subagent.result";

    [AIFunction(Name = "Parent", InvocationModePolicy = AgentInvocationModePolicy.SynchronousOnly)]
    [Description("Ask your immediate parent a question with ask, or submit your final result with complete when your delegated work is done. Only complete ends your execution; ask waits for an answer. Ordinary assistant prose does not submit a result. Call complete alone, without other tool calls in the same batch.")]
    public async Task<string> ParentAsync(ParentAction request, FunctionExecutionContext context,
        CancellationToken cancellationToken)
    {
        if (request is AskParentAction ask)
            return await ParentQuestions.AskAsync(ask.Questions, context, cancellationToken).ConfigureAwait(false);
        if (request is not CompleteParentAction complete)
            throw new InvalidOperationException("parent_action_invalid");
        ArgumentException.ThrowIfNullOrWhiteSpace(complete.Report);
        var store = context.GetParentSessionStore() ?? throw new InvalidOperationException("parent_store_required");
        var key = new ThreadKey(context.SessionId ?? throw new InvalidOperationException("parent_session_required"),
            context.ThreadId ?? throw new InvalidOperationException("parent_thread_required"));
        var execution = context.ThreadExecutionId ?? throw new InvalidOperationException("parent_execution_required");
        var result = await SubAgentResults.SubmitAsync(store, key, execution, context.CallId,
            complete.Report, cancellationToken).ConfigureAwait(false);
        context.ResultMetadata.Set(CompletionKey, result);
        return "Final result accepted.";
    }
}

internal static class SubAgentResults
{
    internal static async Task<List<AgentEvent>> ReadAsync(ISessionStore store, ThreadKey key,
        ThreadJournalCursor cursor, CancellationToken cancellationToken)
    {
        var events = new List<AgentEvent>();
        await foreach (var batch in store.ReadThreadEventsAsync(key,
            new ThreadEventReadRequest(ThreadJournalCursor.Start, cursor.SequenceNumber), cancellationToken)
            .ConfigureAwait(false)) events.AddRange(batch.Events);
        return events;
    }

    /// <summary>The thread that created this child thread, recorded with the child thread; null for a thread with no parent.</summary>
    internal static async Task<ThreadKey?> ParentAsync(ISessionStore store, ThreadKey child, CancellationToken cancellationToken)
    {
        var descriptor = await store.GetThreadAsync(child, cancellationToken).ConfigureAwait(false);
        return descriptor?.Parent;
    }

    /// <summary>The parent operation running this child execution, when its parent runs it in the background.</summary>
    internal static async Task<SubAgentParentOperationEvent?> ParentOperationAsync(ISessionStore store,
        ThreadKey child, string execution, CancellationToken cancellationToken)
    {
        var head = await store.GetThreadEventHeadAsync(child, cancellationToken).ConfigureAwait(false);
        if (head is null) return null;
        return (await ReadAsync(store, child, head.Cursor, cancellationToken).ConfigureAwait(false))
            .OfType<SubAgentParentOperationEvent>().LastOrDefault(e => e.ThreadExecutionId == execution);
    }

    /// <summary>The agent that registered <paramref name="operationId"/> on the parent thread, from the parent's own journal.</summary>
    internal static async Task<string?> OperationAgentAsync(ISessionStore store,
        ThreadKey parent, string operationId, CancellationToken cancellationToken)
    {
        var head = await store.GetThreadEventHeadAsync(parent, cancellationToken).ConfigureAwait(false);
        if (head is null) return null;
        return (await ReadAsync(store, parent, head.Cursor, cancellationToken).ConfigureAwait(false))
            .OfType<AgentOperationRegisteredEvent>()
            .FirstOrDefault(registered => registered.Operation.OperationId == operationId)?
            .Operation.Address.AgentId;
    }

    internal static async Task<SubAgentResultSubmittedEvent> SubmitAsync(ISessionStore store, ThreadKey key,
        string execution, string callId, string report, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(report);
        ArgumentException.ThrowIfNullOrWhiteSpace(callId);
        for (var attempt = 0; attempt < 16; attempt++)
        {
            var head = await store.GetThreadEventHeadAsync(key, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("parent_thread_missing");
            var events = await ReadAsync(store, key, head.Cursor, cancellationToken).ConfigureAwait(false);
            var existing = events.OfType<SubAgentResultSubmittedEvent>().LastOrDefault(e => e.ThreadExecutionId == execution);
            if (existing is not null)
            {
                if (existing.CallId == callId && existing.Report == report) return existing;
                throw new InvalidOperationException("parent_result_already_submitted");
            }
            if (events.OfType<ThreadExecutionStartedEvent>().LastOrDefault()?.ThreadExecutionId != execution ||
                events.OfType<ThreadExecutionFinishedEvent>().Any(e => e.ThreadExecutionId == execution))
                throw new InvalidOperationException("parent_execution_not_active");
            var parent = await ParentAsync(store, key, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("parent_thread_unknown");
            var result = new SubAgentResultSubmittedEvent(callId, parent, report)
            { SessionId = key.SessionId, ThreadId = key.ThreadId, ThreadExecutionId = execution };
            try
            {
                await store.AppendThreadEventsAsync(key, [result], new ThreadAppendCondition(head.Cursor), cancellationToken)
                    .ConfigureAwait(false);
                return result;
            }
            catch (ThreadAppendConflictException) when (attempt < 15) { }
        }
        throw new InvalidOperationException("parent_result_conflict");
    }

    internal static async Task<string?> ReadReportAsync(ISessionStore store, ThreadKey key, string execution,
        CancellationToken cancellationToken)
    {
        var head = await store.GetThreadEventHeadAsync(key, cancellationToken).ConfigureAwait(false);
        if (head is null) return null;
        return (await ReadAsync(store, key, head.Cursor, cancellationToken).ConfigureAwait(false))
            .OfType<SubAgentResultSubmittedEvent>().LastOrDefault(e => e.ThreadExecutionId == execution)?.Report;
    }
}

/// <summary>Shows the model the questions its subagents wait on, at the end of each request while they wait.</summary>
internal sealed class ParentQuestionContextMiddleware : IAgentMiddleware
{
    public Task BeforeIterationAsync(BeforeIterationContext context, CancellationToken cancellationToken) =>
        ParentQuestions.AddPendingContextAsync(context, cancellationToken);
}

internal sealed class ParentCommunicationMiddleware : IAgentMiddleware
{
    public async Task BeforeIterationAsync(BeforeIterationContext context, CancellationToken cancellationToken)
    {
        if (context.Options.Tools is null) return;
        var parentEnabled = context.RunConfig.EnableParentCommunication
            ?? context.AgentConfig?.EnableParentCommunication
            ?? false;
        var userQuestionsEnabled = context.RunConfig.AllowUserQuestions
            ?? context.AgentConfig?.AllowUserQuestions
            ?? false;
        // The Parent tool is offered on any run of a thread that has a parent.
        var eligible = parentEnabled &&
            context.RuntimeOptions?.SessionStore is { } store &&
            context.SessionId is { } session && context.ThreadId is { } thread &&
            await SubAgentResults.ParentAsync(store, new(session, thread), cancellationToken).ConfigureAwait(false) is not null;
        context.Options.Tools = context.Options.Tools
            .Where(t => (t.Name != "Parent" || eligible) &&
                (t.Name != "AskUser" || userQuestionsEnabled)).ToList();
    }

    public Task BeforeToolExecutionAsync(BeforeToolExecutionContext context, CancellationToken cancellationToken)
    {
        if (context.ToolCalls.Count > 1 && context.ToolCalls.Any(t => t.Name == "Parent"))
        {
            context.SkipToolExecution = true;
            context.OverrideResponse = new ChatMessage(ChatRole.Assistant,
                "Parent actions must be called alone; no tools in this batch were executed.");
        }
        return Task.CompletedTask;
    }

    public Task AfterFunctionAsync(AfterFunctionContext context, CancellationToken cancellationToken)
    {
        if (context.Exception is null && context.ResultMetadata.TryGet<SubAgentResultSubmittedEvent>(
            ParentToolHarness.CompletionKey, out _))
            context.UpdateState(s => s with { IsTerminated = true });
        return Task.CompletedTask;
    }
}

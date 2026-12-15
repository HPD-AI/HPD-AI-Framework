using System.Text.Json;
using HPD.Agent.Permissions;
using HPD.Agent.Providers;
using HPD.Agent.TUI.Threads;
using Microsoft.Extensions.AI;

namespace HPD.Agent.TUI.Tests.Threads;

/// <summary>Builds runtime events for projection tests, the way the TypeScript tests write event literals.</summary>
internal static class Ev
{
    internal static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    internal static DateTimeOffset At(int seconds) => T0.AddSeconds(seconds);

    /// <summary>Marks a content event as part of the message turn <paramref name="turn"/>; turn events already name theirs.</summary>
    internal static T In<T>(this T evt, string turn) where T : AgentEvent => (T)(AgentEvent)(evt switch
    {
        ContentAddedEvent e => e with { MessageTurnId = turn },
        TextMessageStartEvent e => e with { MessageTurnId = turn },
        TextDeltaEvent e => e with { MessageTurnId = turn },
        TextMessageEndEvent e => e with { MessageTurnId = turn },
        UserMessageEvent e => e with { MessageTurnId = turn },
        ReasoningMessageStartEvent e => e with { MessageTurnId = turn },
        ReasoningDeltaEvent e => e with { MessageTurnId = turn },
        ReasoningMessageEndEvent e => e with { MessageTurnId = turn },
        ToolCallStartEvent e => e with { MessageTurnId = turn },
        ToolCallArgsEvent e => e with { MessageTurnId = turn },
        ToolCallEndEvent e => e with { MessageTurnId = turn },
        ToolCallResultEvent e => e with { MessageTurnId = turn },
        MessageTurnStartedEvent or MessageTurnFinishedEvent or MessageTurnErrorEvent => evt,
        _ => throw new ArgumentException($"{evt.GetType().Name} does not carry a message turn.", nameof(evt))
    });

    /// <summary>Gives the event a journal position.</summary>
    internal static T Seq<T>(this T evt, long sequence) where T : AgentEvent => evt with { ThreadSequenceNumber = sequence };

    internal static T WithTime<T>(this T evt, DateTimeOffset at) where T : AgentEvent => evt with { Timestamp = at };

    internal static T Execution<T>(this T evt, string executionId) where T : AgentEvent => evt with { ThreadExecutionId = executionId };

    internal static T From<T>(this T evt, ThreadKey thread) where T : AgentEvent
        => evt with { SessionId = thread.SessionId, ThreadId = thread.ThreadId };

    internal static TextMessageStartEvent Start(
        string id,
        string role = "assistant",
        AgentMessageSource? source = null,
        AgentMessageVisibility visibility = AgentMessageVisibility.Transcript,
        string? clientInputId = null,
        string? authorName = null,
        AdditionalPropertiesDictionary? properties = null)
        => new(id, role, source ?? (role == "user" ? AgentMessageSource.UserInput : AgentMessageSource.AssistantOutput),
            visibility, AuthorName: authorName, ClientInputId: clientInputId, AdditionalProperties: properties);

    internal static TextDeltaEvent Delta(string id, string text) => new(text, id);

    internal static TextMessageEndEvent End(string id) => new(id);

    internal static AgentEvent[] Message(string id, string role, string text, string? flow = null)
    {
        AgentEvent[] events = [Start(id, role), Delta(id, text), End(id)];
        return flow is null ? events : events.Select(evt => evt.In(flow)).ToArray();
    }

    internal static ContentAddedEvent Content(string id, string role, AIContent content) => new(id, role, content);

    internal static UserMessageEvent User(string id, string text) => new(text, id);

    internal static ReasoningMessageStartEvent ReasoningStart(string id) => new(id, "assistant");

    internal static ReasoningDeltaEvent ReasoningDelta(string id, string text) => new(text, id);

    internal static ReasoningMessageEndEvent ReasoningEnd(string id) => new(id);

    internal static ThreadExecutionStartedEvent ExecutionStarted(string id, string agent = "agent") => new(id, agent, T0);

    internal static ThreadExecutionFinishedEvent ExecutionFinished(
        string id,
        ThreadExecutionOutcome outcome = ThreadExecutionOutcome.Succeeded,
        string? error = null,
        string agent = "agent")
        => new(id, agent, outcome, At(10), outcome == ThreadExecutionOutcome.Failed ? new ThreadExecutionError("Error", error ?? "failed") : null);

    internal static MessageTurnStartedEvent TurnStarted(string turn, string agentName = "Agent")
        => new MessageTurnStartedEvent(turn, "agent", agentName) { Timestamp = At(1) };

    internal static MessageTurnFinishedEvent TurnFinished(string turn, MessageTurnUsageSummary? usage = null)
        => new MessageTurnFinishedEvent(turn, "agent", "Agent", TimeSpan.FromSeconds(1), usage ?? MessageTurnUsageSummary.Empty)
        {
            Timestamp = At(2)
        };

    internal static MessageTurnErrorEvent TurnError(string turn, string message, MessageTurnUsageSummary? usage = null)
        => new(turn, message, usage ?? MessageTurnUsageSummary.Empty);

    internal static AgentTurnFinishedEvent AgentTurnFinished(
        string turn,
        int iteration,
        UsageDetails? usage,
        string? provider = null,
        string? model = null)
        => new(turn, iteration, $"op-{turn}-{iteration}", null, 1, ProviderClientFamily.Chat, ProviderOperationOutcome.Succeeded,
            usage, provider, model, null, ProviderAttemptKind.Initial, null);

    internal static MessageTurnUsageSummary Usage(params UsageDetails[] operations)
        => new(operations.Select((usage, index) => Measurement(usage, index)).ToArray());

    internal static MessageTurnUsageSummary Usage(params (UsageDetails Usage, string? Provider, string? Model)[] operations)
        => new(operations.Select((operation, index) => Measurement(operation.Usage, index, operation.Provider, operation.Model)).ToArray());

    private static ProviderUsageMeasurement Measurement(UsageDetails usage, int index, string? provider = null, string? model = null)
        => new($"event-{index}", "turn", index, $"op-{index}", null, 1, ProviderOperationKind.ChatModelResponse,
            ProviderClientFamily.Chat, ProviderOperationOutcome.Succeeded, usage, provider, model, null);

    internal static UsageDetails Tokens(long? input = null, long? output = null, long? total = null, long? cached = null, long? reasoning = null)
        => new()
        {
            InputTokenCount = input,
            OutputTokenCount = output,
            TotalTokenCount = total,
            CachedInputTokenCount = cached,
            ReasoningTokenCount = reasoning
        };

    internal static ToolCallStartEvent ToolStart(string callId, string name, string messageId = "a1")
        => new(callId, name, messageId);

    internal static ToolCallArgsEvent ToolArgs(string callId, string json) => new(callId, json);

    internal static ToolCallEndEvent ToolEnd(string callId, string name, string json = "{}", string messageId = "a1")
        => new(callId, messageId, name, json);

    internal static ToolCallResultEvent ToolResult(string callId, string? text = null, bool isError = false, JsonElement? json = null)
        => new(callId, new ToolResultPayload(text, json))
        {
            Disposition = isError ? FunctionInvocationDisposition.Failed : FunctionInvocationDisposition.Success
        };

    internal static SubAgentInvocationStartedEvent SubAgentStarted(
        string invocation,
        string parentCall,
        string childAgent,
        string childSession,
        string childThread,
        string role)
        => new(invocation, parentCall, childAgent, childSession, childThread, role, SubAgentContextPolicy.Handoff, AgentInvocationMode.Synchronous);

    internal static PermissionRequestEvent Permission(string id, string function = "ReadFile", string source = "permissions")
        => new(id, "call-" + id, source, "tools", null, null, null, "Read a file?", null,
            [
                new PermissionChoice("allow", "Allow", PermissionDecisionKind.Allow),
                new PermissionChoice("deny", "Deny", PermissionDecisionKind.Deny)
            ],
            FunctionName: function);

    internal static PermissionResponseEvent PermissionAnswer(string id, string choice = "allow", string source = "permissions")
        => new(id, source, choice);

    internal static UserQuestionRequestEvent Question(string id, params AgentQuestion[] questions)
        => new(id, "questions", questions.Length == 0 ? [new AgentQuestion("q1", "Which?")] : questions);

    internal static QuestionResponseEvent QuestionAnswer(string id, string text, string questionId = "q1")
        => new(id, "questions", QuestionOutcome.Answered, [new QuestionAnswer(questionId, [], text)]);

    internal static AgentRequestTerminatedEvent Terminated(string id, string reason = "stopped", string source = "permissions")
        => new(id, source, AgentRequestTerminalKind.Cancelled, reason, At(5));

    /// <summary>Applies every event, live.</summary>
    internal static ThreadProjection Project(this ThreadProjection projection, params AgentEvent[] events)
    {
        foreach (var evt in events)
            projection.Apply(evt);
        return projection;
    }

    internal static ThreadProjection Project(this ThreadProjection projection, IEnumerable<AgentEvent> events)
        => projection.Project(events.ToArray());

    internal static ThreadSnapshot Snapshot(params AgentEvent[] events)
        => new() { Events = events.Select(static evt => new ThreadSnapshotEvent(evt)).ToArray() };

    internal static ThreadSnapshot Snapshot(IEnumerable<AgentEvent> events) => Snapshot(events.ToArray());

    internal static string[] Ids(this ThreadProjection projection) => projection.Timeline.Select(static item => item.Id).ToArray();

    internal static ThreadTimelineItemKind[] Kinds(this ThreadProjection projection)
        => projection.Timeline.Select(static item => item.Kind).ToArray();

    internal static ThreadWorkPartKind[] PartKinds(this ThreadWorkGroup work) => work.Parts.Select(static part => part.Kind).ToArray();
}

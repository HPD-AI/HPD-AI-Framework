// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

using System.Text.Json.Serialization;
using HPD.Agent.Evaluations.Storage;
using Microsoft.Extensions.AI;
using HPD.Agent.Evaluations.Tracing;
using HPD.Agent.Middleware;

namespace HPD.Agent.Evaluations;

/// <summary>
/// Primary evaluation data object built by LiveEvaluationMiddleware from AfterMessageTurnContext
/// and handed to every evaluator. Rich, typed, zero-reconstruction — all data comes directly
/// from HPD's in-memory typed objects (ChatMessage, FunctionCallContent, etc.).
/// </summary>
public sealed class TurnEvaluationContext
{
    // ── Identity ─────────────────────────────────────────────────────────────

    /// <summary>The agent that answered. It is what scores are compared by; <see cref="AgentName"/> is for showing.</summary>
    public string AgentId { get; init; } = string.Empty;
    public string AgentName { get; init; } = string.Empty;
    public string SessionId { get; init; } = string.Empty;
    public string ThreadId { get; init; } = string.Empty;

    /// <summary>The turn within the thread.</summary>
    public string MessageTurnId { get; init; } = string.Empty;

    /// <summary>The batch, its case and repeat, from 1 on; null for a live or rescored turn.</summary>
    public string? Experiment { get; init; }
    public string? CaseId { get; init; }
    public int? Repeat { get; init; }

    // ── Input ─────────────────────────────────────────────────────────────────

    public string UserInput { get; init; } = string.Empty;

    /// <summary>User-authored input messages for this turn.</summary>
    public IReadOnlyList<ChatMessage> UserInputMessages { get; init; } = [];

    /// <summary>Hidden runtime context supplied for this turn, excluded from user-authored history.</summary>
    public IReadOnlyList<ChatMessage> RuntimeContextMessages { get; init; } = [];

    /// <summary>The semantic source that initiated this turn.</summary>
    public AgentTurnTriggerSource TriggerSource { get; init; }

    /// <summary>Prior turns — does not include the current turn's messages.</summary>
    public IReadOnlyList<ChatMessage> ConversationHistory { get; init; } = [];

    /// <summary>Complete model-visible messages captured for this evaluated turn.</summary>
    public IReadOnlyList<ChatMessage> EvaluationMessages { get; init; } = [];

    // ── Output ────────────────────────────────────────────────────────────────

    public string OutputText { get; init; } = string.Empty;
    public ChatResponse FinalResponse { get; init; } = null!;

    /// <summary>Aggregated reasoning/thinking tokens for this turn. Unique to HPD.</summary>
    public string? ReasoningText { get; init; }

    // ── Tool execution ────────────────────────────────────────────────────────

    public IReadOnlyList<ToolCallRecord> ToolCalls { get; init; } = [];
    public TurnTrace Trace { get; init; } = null!;

    // ── Performance ───────────────────────────────────────────────────────────

    public UsageDetails? TurnUsage { get; init; }
    /// <summary>Complete heterogeneous provider usage from the committed terminal event.</summary>
    public MessageTurnUsageSummary? MessageTurnUsage { get; init; }
    public IReadOnlyList<UsageDetails?> IterationUsage { get; init; } = [];
    public int IterationCount { get; init; }
    public TimeSpan Duration { get; init; }
    public string? ModelId { get; init; }
    public string? ResponseModelId { get; init; }
    public string? ProviderKey { get; init; }

    // ── Mid-run instrumentation (set via EvalContext.SetAttribute / IncrementMetric) ──

    [JsonConverter(typeof(NotedValuesConverter))]
    public IReadOnlyDictionary<string, object> Attributes { get; init; } =
        new Dictionary<string, object>();

    public IReadOnlyDictionary<string, double> Metrics { get; init; } =
        new Dictionary<string, double>();

    // ── Agent stop classification ──────────────────────────────────────────────

    /// <summary>
    /// Why Claude stopped at the end of this turn. Computed by TurnEvaluationContextBuilder
    /// from the final output text and the last iteration's FinishReason.
    /// Used by TurnAutonomyEvaluator and available for analytics.
    /// </summary>
    public AgentStopKind StopKind { get; init; }

    // ── CI / ground truth ─────────────────────────────────────────────────────

    public string? GroundTruth { get; init; }

    /// <summary>Experiment-level values captured from run context properties.</summary>
    [JsonConverter(typeof(NotedValuesConverter))]
    public IReadOnlyDictionary<string, object>? ExperimentContext { get; init; }
}

/// <summary>
/// Classifies why an agent turn ended. Distinguishes agent-initiated stops (clarification,
/// credential requests, confirmation gates) from task completion. Matches the categories
/// identified in Anthropic's "Measuring AI Agent Autonomy in Practice" (2026) study.
/// </summary>
public enum AgentStopKind
{
    /// <summary>Agent finished the task without asking for human input.</summary>
    Completed,

    /// <summary>
    /// Agent ended the turn with a question to the user (output ends in '?' or
    /// the last iteration finish reason signals a clarification pause).
    /// Correlates with lower autonomy scores.
    /// </summary>
    AskedClarification,

    /// <summary>Agent stopped because it needs credentials, tokens, or access it doesn't have.</summary>
    RequestedCredentials,

    /// <summary>Agent explicitly asked for user confirmation before proceeding.</summary>
    AwaitingConfirmation,

    /// <summary>Stop kind could not be determined from available context.</summary>
    Unknown,
}

/// <summary>
/// A read-only, evaluator-friendly projection of a single tool call and its result.
/// Constructed by TurnEvaluationContextBuilder from:
/// - FunctionCallContent + FunctionResultContent pairs in TurnHistory
/// - ToolCallStartEvent / ToolCallEndEvent timestamps buffered by LiveEvaluationMiddleware
/// - PermissionRequestEvent / PermissionResponseEvent pairs buffered by LiveEvaluationMiddleware
/// </summary>
public sealed record ToolCallRecord(
    string CallId,
    string Name,
    string? ToolHarnessName,
    string ArgumentsJson,
    string Result,
    TimeSpan Duration,
    bool WasPermissionDenied);

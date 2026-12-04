// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

using HPD.Agent;
using HPD.Agent.Serialization;
using Microsoft.Extensions.AI.Evaluation;

namespace HPD.Agent.Evaluations.Integration;

/// <summary>Emitted when an online evaluator completes scoring a turn.</summary>
[DurableEvent]
[EventType("EVAL_SCORE")]
public sealed record EvalScoreEvent : AgentEvaluationEvent
{
    public string EvaluatorName { get; init; } = string.Empty;
    public string EvaluatorVersion { get; init; } = string.Empty;
    public EvaluationResult Result { get; init; } = null!;
    public EvaluationSource Source { get; init; }
    public int TurnIndex { get; init; }
    public TimeSpan EvaluatorDuration { get; init; }
}

/// <summary>Emitted when an online evaluator throws an exception or times out.</summary>
[DurableEvent]
[EventType("EVAL_FAILED")]
public sealed record EvalFailedEvent : AgentEvaluationEvent, IErrorEvent
{
    public string EvaluatorName { get; init; } = string.Empty;
    public int TurnIndex { get; init; }
    public string ErrorMessage { get; init; } = string.Empty;
    public bool TimedOut { get; init; }
    internal Exception? Exception { get; init; }

    Exception? IErrorEvent.Exception => Exception;
}

/// <summary>Emitted when a completed evaluation cannot be written to the configured score store.</summary>
[DurableEvent]
[EventType("EVAL_PERSISTENCE_FAILED")]
public sealed record EvalPersistenceFailedEvent : AgentEvaluationEvent, IErrorEvent
{
    public string EvaluatorName { get; init; } = string.Empty;
    public EvaluationSource Source { get; init; }
    public int TurnIndex { get; init; }
    public string ErrorMessage { get; init; } = string.Empty;
    internal Exception? Exception { get; init; }

    Exception? IErrorEvent.Exception => Exception;
}

/// <summary>Emitted when a turn is flagged for human annotation.</summary>
[DurableEvent]
[EventType("ANNOTATION_REQUESTED")]
public sealed record AnnotationRequestedEvent : AgentEvaluationEvent, IAgentRequestEvent<AnnotationResponseEvent>
{
    public string AnnotationId { get; init; } = string.Empty;
    public int TurnIndex { get; init; }
    public string TriggerEvaluatorName { get; init; } = string.Empty;
    public double TriggerScore { get; init; }

    public string RequestId => AnnotationId;
    public string SourceName => "HPD.Agent.Evaluations.Annotation";
}

/// <summary>Human response to an annotation request.</summary>
[DurableEvent]
[EventType("ANNOTATION_RESPONSE")]
public sealed record AnnotationResponseEvent : AgentEvaluationEvent, IAgentResponseEvent
{
    public string AnnotationId { get; init; } = string.Empty;
    public string ReviewerId { get; init; } = string.Empty;
    public string Label { get; init; } = string.Empty;
    public double? Score { get; init; }
    public string? Comment { get; init; }
    public string? EvaluatorName { get; init; }
    public string? MetricName { get; init; }

    public string RequestId => AnnotationId;
    public string SourceName => "HPD.Agent.Evaluations.Annotation";
}

/// <summary>
/// Emitted when a MustAlwaysPass evaluator returns a failing metric in online mode.
/// Distinct from EvalFailedEvent (which signals evaluator exceptions/timeouts).
/// This signals that the evaluator ran successfully but the agent behavior was wrong.
/// </summary>
[DurableEvent]
[EventType("EVAL_POLICY_VIOLATION")]
public sealed record EvalPolicyViolationEvent : AgentEvaluationEvent
{
    public string EvaluatorName { get; init; } = string.Empty;
    public string MetricName { get; init; } = string.Empty;
    public int TurnIndex { get; init; }
    public EvaluationResult Result { get; init; } = null!;
}

// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

using HPD.Base;
using System.Text.Json.Serialization;

namespace HPD.Agent.Evaluations.HpdBase;

/// <summary>A stored check: what is asked for is in fields of its own, and everything is in the payload.</summary>
[BaseCollection(
    "hpd.evaluation.checks",
    typeof(HpdBaseEvaluationStoreJsonContext),
    Name = "HPD evaluation checks")]
public sealed partial record HpdBaseEvaluationCheck
{
    [BaseField("check-id", Operators = BaseFieldOperator.Equal | BaseFieldOperator.Order)]
    public required string CheckId { get; init; }

    [BaseField("check.version", Operators = BaseFieldOperator.Equal)]
    public required string Version { get; init; }

    [BaseField("check.status", Operators = BaseFieldOperator.Equal)]
    public required string Status { get; init; }

    [BaseField("check.source", Operators = BaseFieldOperator.Equal)]
    public required string Source { get; init; }

    [BaseField("check.agent-id", Operators = BaseFieldOperator.Equal)]
    public string? AgentId { get; init; }

    [BaseField("check.session-id", Operators = BaseFieldOperator.Equal)]
    public string? SessionId { get; init; }

    [BaseField("check.thread-id", Operators = BaseFieldOperator.Equal)]
    public string? ThreadId { get; init; }

    [BaseField("check.experiment", Operators = BaseFieldOperator.Equal)]
    public string? Experiment { get; init; }

    [BaseField("check.case-id", Operators = BaseFieldOperator.Equal)]
    public string? CaseId { get; init; }

    /// <summary>When it was judged. Not named CreatedAt: HPD Base takes a field of that name for when the record was written.</summary>
    [BaseField("check.judged-at", Operators = BaseFieldOperator.Order)]
    [JsonConverter(typeof(BaseUtcDateTimeJsonConverter))]
    public required DateTimeOffset JudgedAt { get; init; }

    [BaseField("check.payload")]
    public required string Payload { get; init; }
}

/// <summary>A stored run of a case: what is asked for is in fields of its own, and everything is in the payload.</summary>
[BaseCollection(
    "hpd.evaluation.case-runs",
    typeof(HpdBaseEvaluationStoreJsonContext),
    Name = "HPD evaluation runs of cases")]
public sealed partial record HpdBaseEvaluationRun
{
    [BaseField("run.experiment", Operators = BaseFieldOperator.Equal | BaseFieldOperator.Order)]
    public required string Experiment { get; init; }

    [BaseField("run.case-id", Operators = BaseFieldOperator.Equal | BaseFieldOperator.Order)]
    public required string CaseId { get; init; }

    [BaseField("run.repeat")]
    public required int Repeat { get; init; }

    [BaseField("run.outcome", Operators = BaseFieldOperator.Equal)]
    public required string Outcome { get; init; }

    [BaseField("run.agent-id", Operators = BaseFieldOperator.Equal)]
    public string? AgentId { get; init; }

    /// <summary>When it was done. Not named CreatedAt: HPD Base takes a field of that name for when the record was written.</summary>
    [BaseField("run.done-at", Operators = BaseFieldOperator.Order)]
    [JsonConverter(typeof(BaseUtcDateTimeJsonConverter))]
    public required DateTimeOffset DoneAt { get; init; }

    [BaseField("run.payload")]
    public required string Payload { get; init; }
}

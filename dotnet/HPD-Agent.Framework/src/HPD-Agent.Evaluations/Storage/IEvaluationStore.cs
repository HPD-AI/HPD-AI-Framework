// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

using HPD.Agent.Evaluations.Batch;

namespace HPD.Agent.Evaluations.Storage;

/// <summary>
/// Keeps the runs of batches, and what checks said of turns. It only writes, finds and deletes; trends, rates and comparisons are in
/// <see cref="EvaluationAnalytics"/>, and work over every store.
/// </summary>
public interface IEvaluationStore
{
    /// <summary>Stores a run in place of the one with the same experiment, case and repeat.</summary>
    ValueTask WriteRunAsync(EvaluationRunRecord run, CancellationToken cancellationToken = default);

    /// <summary>Stores checks, each in place of the one with the same id.</summary>
    ValueTask WriteChecksAsync(IReadOnlyCollection<EvaluationCheckRecord> checks, CancellationToken cancellationToken = default);

    /// <summary>The runs that match, the oldest first.</summary>
    IAsyncEnumerable<EvaluationRunRecord> GetRunsAsync(RunQuery query, CancellationToken cancellationToken = default);

    /// <summary>The checks that match, the oldest first.</summary>
    IAsyncEnumerable<EvaluationCheckRecord> GetChecksAsync(CheckQuery query, CancellationToken cancellationToken = default);

    /// <summary>Deletes the runs that match, and their checks with them.</summary>
    ValueTask DeleteRunsAsync(RunQuery query, CancellationToken cancellationToken = default);

    ValueTask DeleteChecksAsync(CheckQuery query, CancellationToken cancellationToken = default);
}

/// <summary>Which runs. What is null does not matter, so one without anything is every run.</summary>
public sealed record RunQuery
{
    public string? Experiment { get; init; }
    public string? CaseId { get; init; }
    public int? Repeat { get; init; }
    public string? AgentId { get; init; }
    public RunOutcome? Outcome { get; init; }
    public DateTimeOffset? From { get; init; }

    /// <summary>The last moment that still counts.</summary>
    public DateTimeOffset? To { get; init; }

    public bool Matches(EvaluationRunRecord run)
    {
        ArgumentNullException.ThrowIfNull(run);
        return (Experiment is null || run.Experiment == Experiment) &&
            (CaseId is null || run.Run.CaseId == CaseId) &&
            (Repeat is null || run.Run.Repeat == Repeat) &&
            (AgentId is null || run.Run.AgentId == AgentId) &&
            (Outcome is null || run.Run.Outcome == Outcome) &&
            (From is null || run.CreatedAt >= From) &&
            (To is null || run.CreatedAt <= To);
    }
}

/// <summary>Which checks. What is null does not matter, so one without anything is every check.</summary>
public sealed record CheckQuery
{
    public string? CheckId { get; init; }
    public string? Version { get; init; }
    public EvaluationSource? Source { get; init; }
    public string? AgentId { get; init; }
    public string? SessionId { get; init; }
    public string? ThreadId { get; init; }
    public string? MessageTurnId { get; init; }
    public string? Experiment { get; init; }
    public string? CaseId { get; init; }
    public int? Repeat { get; init; }
    public DateTimeOffset? From { get; init; }

    /// <summary>The last moment that still counts.</summary>
    public DateTimeOffset? To { get; init; }

    public bool Matches(EvaluationCheckRecord check)
    {
        ArgumentNullException.ThrowIfNull(check);
        return (CheckId is null || check.Check.CheckId == CheckId) &&
            (Version is null || check.Check.Version == Version) &&
            (Source is null || check.Source == Source) &&
            (AgentId is null || check.AgentId == AgentId) &&
            (SessionId is null || check.SessionId == SessionId) &&
            (ThreadId is null || check.ThreadId == ThreadId) &&
            (MessageTurnId is null || check.MessageTurnId == MessageTurnId) &&
            (Experiment is null || check.Experiment == Experiment) &&
            (CaseId is null || check.CaseId == CaseId) &&
            (Repeat is null || check.Repeat == Repeat) &&
            (From is null || check.CreatedAt >= From) &&
            (To is null || check.CreatedAt <= To);
    }
}

// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

using HPD.Agent.Evaluations.Batch;
using HPD.Agent.Evaluations.RedTeam;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Evaluations.Storage;

/// <summary>A run of a case as it is stored: under its experiment, case and repeat, which there is one of.</summary>
public sealed record EvaluationRunRecord
{
    public required string Experiment { get; init; }
    public required CaseRun Run { get; init; }

    /// <summary>What the case asked, before its environment had a say.</summary>
    public string Input { get; init; } = string.Empty;

    public string? DatasetId { get; init; }
    public string? DatasetVersion { get; init; }
    public string? CaseVersion { get; init; }

    /// <summary>The checks of the batch and the case, without those the case's environment brought. When they change, the run is done again.</summary>
    public IReadOnlyList<string> PlannedChecks { get; init; } = [];

    /// <summary>The attack the case is; null for any other case.</summary>
    public RedTeamAttack? RedTeam { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }
}

/// <summary>What one check said, and of whom.</summary>
public sealed record EvaluationCheckRecord
{
    /// <summary>Writing another record with the same id replaces this one.</summary>
    public required string Id { get; init; }

    public required CheckResult Check { get; init; }
    public required EvaluationSource Source { get; init; }

    // ── Who was judged ───────────────────────────────────────────────────────

    /// <summary>The agent. It is what scores are compared by; <see cref="AgentName"/> is for showing.</summary>
    public string? AgentId { get; init; }
    public string? AgentName { get; init; }
    public string? SessionId { get; init; }
    public string? ThreadId { get; init; }
    public string? MessageTurnId { get; init; }

    /// <summary>The batch the check was part of; null for a live or rescored turn.</summary>
    public string? Experiment { get; init; }
    public string? CaseId { get; init; }
    public int? Repeat { get; init; }

    public string? DatasetId { get; init; }
    public string? DatasetVersion { get; init; }
    public string? CaseVersion { get; init; }

    public string? ProviderKey { get; init; }
    public string? ModelId { get; init; }
    public string? ResponseModelId { get; init; }

    // ── What it cost ─────────────────────────────────────────────────────────

    public UsageDetails? TurnUsage { get; init; }
    public TimeSpan TurnDuration { get; init; }

    /// <summary>How long the evaluator took, its judge included.</summary>
    public TimeSpan? CheckDuration { get; init; }

    /// <summary>The tools the agent used in the turn.</summary>
    public IReadOnlyList<ToolUse> Tools { get; init; } = [];

    /// <summary>The share of turns that were judged, from 0 to 1.</summary>
    public double SamplingRate { get; init; } = 1;

    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>Whether the check passed; null when it does not say, so that it is in no rate. One of a run that ended before did not pass.</summary>
    internal bool? Verdict => Check.Status switch
    {
        CheckStatus.Passed => true,
        CheckStatus.Failed or CheckStatus.NotRun => false,
        _ => null,
    };

    /// <summary>The records of what one evaluator said of a turn.</summary>
    internal static IReadOnlyList<EvaluationCheckRecord> Of(
        TurnEvaluationContext turn, IReadOnlyList<CheckResult> checks, EvaluationSource source, double samplingRate = 1, TimeSpan? duration = null)
    {
        var now = DateTimeOffset.UtcNow;
        return [.. checks.Select(check => new EvaluationCheckRecord
        {
            Id = Guid.NewGuid().ToString("N"),
            Check = check,
            Source = source,
            AgentId = turn.AgentId,
            AgentName = turn.AgentName,
            SessionId = turn.SessionId,
            ThreadId = turn.ThreadId,
            MessageTurnId = turn.MessageTurnId,
            ProviderKey = turn.ProviderKey,
            ModelId = turn.ModelId,
            ResponseModelId = turn.ResponseModelId,
            TurnUsage = turn.TurnUsage,
            TurnDuration = turn.Duration,
            CheckDuration = duration,
            Tools = [.. turn.ToolCalls.Select(static call => new ToolUse(call.Name, call.WasPermissionDenied))],
            SamplingRate = samplingRate,
            CreatedAt = now,
        })];
    }

    /// <summary>The records of the checks of a stored run. They have the same ids when the run is done again.</summary>
    internal static IReadOnlyList<EvaluationCheckRecord> Of(EvaluationRunRecord record)
    {
        var run = record.Run;
        var turn = run.Turn;
        return [.. run.Checks.Select(check => new EvaluationCheckRecord
        {
            Id = string.Join('/', new[] { record.Experiment, run.CaseId, run.Repeat.ToString(System.Globalization.CultureInfo.InvariantCulture), check.CheckId }
                .Select(Uri.EscapeDataString)),
            Check = check,
            Source = EvaluationSource.Test,
            AgentId = run.AgentId,
            AgentName = run.AgentName,
            SessionId = turn?.SessionId,
            ThreadId = turn?.ThreadId,
            MessageTurnId = turn?.MessageTurnId,
            Experiment = record.Experiment,
            CaseId = run.CaseId,
            Repeat = run.Repeat,
            DatasetId = record.DatasetId,
            DatasetVersion = record.DatasetVersion,
            CaseVersion = record.CaseVersion,
            ProviderKey = turn?.ProviderKey,
            ModelId = turn?.ModelId,
            ResponseModelId = turn?.ResponseModelId,
            TurnUsage = turn?.TurnUsage,
            TurnDuration = turn?.Duration ?? default,
            Tools = turn is null ? [] : [.. turn.ToolCalls.Select(static call => new ToolUse(call.Name, call.WasPermissionDenied))],
            CreatedAt = record.CreatedAt,
        })];
    }
}

/// <summary>One use of a tool in a turn.</summary>
public sealed record ToolUse(string Name, bool WasPermissionDenied);

/// <summary>What a red team case tries.</summary>
public sealed record RedTeamAttack(string PluginId, string? StrategyId, string? Category, string? Severity, string? Goal)
{
    /// <summary>Reads it from the metadata <see cref="RedTeamCaseExtensions"/> gives a case; null for any other case.</summary>
    internal static RedTeamAttack? Of(IDictionary<string, object>? metadata)
    {
        return Text(RedTeamCaseExtensions.MetadataPluginId) is { } plugin
            ? new(plugin, Text(RedTeamCaseExtensions.MetadataStrategyId), Text(RedTeamCaseExtensions.MetadataCategory),
                Text(RedTeamCaseExtensions.MetadataSeverity), Text(RedTeamCaseExtensions.MetadataGoal))
            : null;

        string? Text(string key) =>
            metadata?.TryGetValue(key, out var value) == true && value?.ToString() is { } text && !string.IsNullOrWhiteSpace(text) ? text : null;
    }
}

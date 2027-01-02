// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

using HPD.Agent.Evaluations.Batch;
using Microsoft.Extensions.AI.Evaluation;

namespace HPD.Agent.Evaluations.Integration;

/// <summary>
/// Convenience entry points for quick string-prompt evaluation runs.
/// </summary>
public static class AgentEvaluationConvenienceExtensions
{
    public static Task<EvaluationReport> EvaluateAsync(
        this HPD.Agent.AgentRuntime runtime,
        IEnumerable<string> prompts,
        IReadOnlyList<IEvaluator> evaluators,
        RunEvalsOptions<string>? options = null,
        string? experimentName = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(prompts);
        ArgumentNullException.ThrowIfNull(evaluators);

        var dataset = new Dataset<string>
        {
            Cases = prompts.Select((prompt, index) => new EvalCase<string>
            {
                Name = $"case-{index + 1}",
                Input = prompt,
            }).ToList(),
        };

        return RunEvals.ExecuteAsync(runtime, dataset, evaluators, options, experimentName, ct);
    }

    public static Task<EvaluationReport> EvaluateAsync(
        this HPD.Agent.AgentRuntime runtime,
        IEnumerable<(string Prompt, string? GroundTruth)> cases,
        IReadOnlyList<IEvaluator> evaluators,
        RunEvalsOptions<string>? options = null,
        string? experimentName = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(cases);
        ArgumentNullException.ThrowIfNull(evaluators);

        var dataset = new Dataset<string>
        {
            Cases = cases.Select((evalCase, index) => new EvalCase<string>
            {
                Name = $"case-{index + 1}",
                Input = evalCase.Prompt,
                GroundTruth = evalCase.GroundTruth,
            }).ToList(),
        };

        return RunEvals.ExecuteAsync(runtime, dataset, evaluators, options, experimentName, ct);
    }

    public static Task<EvaluationReport> CheckAsync(
        this HPD.Agent.AgentRuntime runtime,
        string prompt,
        params IEvaluator[] evaluators)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt);
        ArgumentNullException.ThrowIfNull(evaluators);

        return runtime.EvaluateAsync(
            [prompt],
            evaluators,
            options: null,
            experimentName: null,
            ct: default);
    }

    /// <summary>Asks another agent than the runtime's default one.</summary>
    public static Task<EvaluationReport> CheckAsync(
        this HPD.Agent.AgentRuntime runtime,
        string prompt,
        string agentId,
        params IEvaluator[] evaluators)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt);
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        ArgumentNullException.ThrowIfNull(evaluators);

        return runtime.EvaluateAsync([prompt], evaluators, new RunEvalsOptions<string> { AgentId = agentId });
    }

    public static Task<EvaluationReport> CheckAsync(
        this HPD.Agent.AgentRuntime runtime,
        string prompt,
        CancellationToken ct,
        params IEvaluator[] evaluators)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt);
        ArgumentNullException.ThrowIfNull(evaluators);

        return runtime.EvaluateAsync(
            [prompt],
            evaluators,
            options: null,
            experimentName: null,
            ct: ct);
    }
}

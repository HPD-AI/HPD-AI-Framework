// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

using HPD.Agent.Evaluations.Evaluators;
using HPD.Agent.Evaluations.Integration;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.AI.Evaluation;

namespace HPD.Agent.Evaluations;

/// <summary>Names an evaluator, and says from where on its number is good.</summary>
public static class EvaluatorExtensions
{
    /// <summary>
    /// Gives the evaluator's metric this name, which tells it from another of its kind. Of an evaluator with several metrics it is the first
    /// part of each: <c>new RelevanceTruthAndCompletenessEvaluator().As("quality")</c> has <c>quality:Truth (RTC)</c>.
    /// </summary>
    public static IEvaluator As(this IEvaluator evaluator, string name)
    {
        ArgumentNullException.ThrowIfNull(evaluator);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return new AdjustedEvaluator(evaluator, name, null);
    }

    /// <summary>Passes when the evaluator's number is <paramref name="limit"/> or more, whatever the evaluator itself takes for good.</summary>
    public static IEvaluator AtLeast(this IEvaluator evaluator, double limit) => Marked(evaluator, PassMark.AtLeast(limit));

    /// <summary>Passes when the evaluator's number is <paramref name="limit"/> or less, whatever the evaluator itself takes for good.</summary>
    public static IEvaluator AtMost(this IEvaluator evaluator, double limit) => Marked(evaluator, PassMark.AtMost(limit));

    private static AdjustedEvaluator Marked(IEvaluator evaluator, PassMark mark)
    {
        ArgumentNullException.ThrowIfNull(evaluator);
        if (!double.IsFinite(mark.Limit))
            throw new ArgumentOutOfRangeException(nameof(mark), mark.Limit, "A limit is a number.");
        if (AdjustedEvaluator.Innermost(evaluator) is TaskOracleEvaluator)
            throw new ArgumentException("An oracle says itself whether the task was done. Return OracleResult.Pass for what is good enough.", nameof(evaluator));
        return new(evaluator, null, mark);
    }
}

/// <summary>Another evaluator with its own name or pass mark. Everything else stays as the other has it.</summary>
internal sealed class AdjustedEvaluator(IEvaluator inner, string? name, PassMark? mark) : HpdEvaluatorBase
{
    private readonly IReadOnlyDictionary<string, string>? _names = name is null ? null : Renamed(inner.EvaluationMetricNames, name);

    internal static IEvaluator Innermost(IEvaluator evaluator) => evaluator is AdjustedEvaluator adjusted ? Innermost(adjusted.Inner) : evaluator;

    internal IEvaluator Inner => inner;

    internal string? Name => name ?? (inner as AdjustedEvaluator)?.Name;

    public override string Version => EvaluationExecutionHelpers.ResolveEvaluatorVersion(inner);

    public override EvalPolicy DefaultPolicy => EvaluatorCatalog.GetDefaultPolicy(inner);

    public override bool NeedsJudge => EvaluationExecutionHelpers.NeedsJudge(inner);

    internal override string? NothingToJudge(IEnumerable<EvaluationContext>? additionalContext) =>
        (inner as HpdEvaluatorBase)?.NothingToJudge(additionalContext);

    public override IReadOnlyCollection<string> EvaluationMetricNames { get; } =
        name is null ? inner.EvaluationMetricNames : [.. Renamed(inner.EvaluationMetricNames, name).Values];

    public override async ValueTask<EvaluationResult> EvaluateAsync(
        IEnumerable<ChatMessage> messages,
        ChatResponse modelResponse,
        ChatConfiguration? chatConfiguration = null,
        IEnumerable<EvaluationContext>? additionalContext = null,
        CancellationToken cancellationToken = default)
    {
        var result = await inner.EvaluateAsync(messages, modelResponse, chatConfiguration, additionalContext, cancellationToken).ConfigureAwait(false);
        foreach (var metric in result.Metrics.Values)
            mark?.Apply(metric);
        if (_names is null)
            return result;

        return Rename(result, old => _names.GetValueOrDefault(old) ?? $"{name}:{old}");
    }

    internal static EvaluationResult Rename(EvaluationResult result, Func<string, string> rename)
    {
        var renamed = new EvaluationResult();
        foreach (var (old, metric) in result.Metrics)
        {
            metric.Name = rename(old);
            renamed.Metrics[metric.Name] = metric;
        }

        return renamed;
    }

    /// <summary>The first takes the name, and those named after it stay so: "tests" and "tests:claim" become "unit" and "unit:claim".</summary>
    private static Dictionary<string, string> Renamed(IReadOnlyCollection<string> names, string name)
    {
        var first = names.FirstOrDefault();
        var family = first is not null && names.All(other => other == first || other.StartsWith(first + ":", StringComparison.Ordinal));
        return names.ToDictionary(static old => old, old => family ? name + old[first!.Length..] : $"{name}:{old}", StringComparer.Ordinal);
    }
}

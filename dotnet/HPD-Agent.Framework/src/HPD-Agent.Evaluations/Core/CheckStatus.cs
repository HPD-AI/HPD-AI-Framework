// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

using System.Globalization;
using Microsoft.Extensions.AI.Evaluation;

namespace HPD.Agent.Evaluations;

/// <summary>What a metric says of the turn.</summary>
[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<CheckStatus>))]
public enum CheckStatus
{
    /// <summary>The run ended before it was asked, such as when the agent crashed.</summary>
    NotRun,

    /// <summary>There was nothing to judge, such as an answer without documents to check it against. It is in no rate.</summary>
    NotApplicable,

    /// <summary>It gave no answer: the evaluator or its judge failed. That is not a "no", so it is in no rate, but a check that must pass did not.</summary>
    Error,

    Failed,

    Passed,

    /// <summary>A number or a text that nobody said is good or bad, such as a latency. <see cref="EvaluatorExtensions.AtLeast"/> and <see cref="EvaluatorExtensions.AtMost"/> say so.</summary>
    Measured,
}

/// <summary>Reads what a metric says, in one way for live turns, batches, rescored threads and stores.</summary>
public static class EvaluationStatusExtensions
{
    private const string NotApplicableKey = "hpd-not-applicable";
    private const string LowerIsBetterKey = "hpd-lower-is-better";
    private const string WorstCaseKey = "hpd-worst-case";

    /// <summary>Gets what the metric says: by its interpretation, or of one that is true or false by its value.</summary>
    public static CheckStatus GetStatus(this EvaluationMetric metric)
    {
        ArgumentNullException.ThrowIfNull(metric);
        if (metric.Metadata?.ContainsKey(NotApplicableKey) == true)
            return CheckStatus.NotApplicable;
        if (metric is NumericMetric { Value: null or double.NaN or double.PositiveInfinity or double.NegativeInfinity } or BooleanMetric { Value: null } or StringMetric { Value: null } ||
            metric.Interpretation?.Rating == EvaluationRating.Inconclusive)
            return CheckStatus.Error;
        return metric switch
        {
            { Interpretation: { } said } => said.Failed ? CheckStatus.Failed : CheckStatus.Passed,
            BooleanMetric { Value: { } passed } => passed ? CheckStatus.Passed : CheckStatus.Failed,
            _ => CheckStatus.Measured,
        };
    }

    /// <summary>Whether everything in the result that says so passed; null when nothing in it says so, which is in no rate.</summary>
    public static bool? GetVerdict(this EvaluationResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        bool? verdict = null;
        foreach (var metric in result.Metrics.Values)
        {
            switch (metric.GetStatus())
            {
                case CheckStatus.Failed: return false;
                case CheckStatus.Passed: verdict = true; break;
            }
        }

        return verdict;
    }

    /// <summary>The share of the verdicts that are good, of those there are.</summary>
    internal static double PassRate(this IEnumerable<bool?> verdicts)
    {
        var given = verdicts.OfType<bool>().ToList();
        return given.Count == 0 ? 0 : (double)given.Count(static passed => passed) / given.Count;
    }

    /// <summary>The metrics that keep a check that must pass from it, with why.</summary>
    internal static IEnumerable<(string Metric, string? Reason)> Violations(this EvaluationResult result) =>
        Violations(result.Metrics.Select(static pair => (pair.Key, pair.Value.GetStatus(), pair.Value.WhyNot())));

    /// <summary>The same, of what one evaluator said.</summary>
    internal static IEnumerable<(string Metric, string? Reason)> Violations(IEnumerable<(string Name, CheckStatus Status, string? Reason)> said)
    {
        var statuses = said.ToList();
        foreach (var (name, status, reason) in statuses)
            if (status is CheckStatus.Failed or CheckStatus.Error)
                yield return (name, reason);
        // A check that must pass and never says whether it did would always be green.
        if (statuses.Count > 0 && statuses.All(static entry => entry.Status == CheckStatus.Measured))
            yield return (statuses[0].Name, "it only measures; say what passes with AtLeast or AtMost");
    }

    internal static string? WhyNot(this EvaluationMetric metric) =>
        metric.Reason ?? metric.Interpretation?.Reason ?? metric.Diagnostics?.FirstOrDefault()?.Message;

    internal static void MarkNotApplicable(this EvaluationMetric metric, string reason)
    {
        metric.Interpretation = new EvaluationMetricInterpretation(EvaluationRating.Inconclusive, failed: false, reason);
        metric.AddOrUpdateMetadata(NotApplicableKey, bool.TrueString);
    }

    internal static bool IsLowerBetter(this EvaluationMetric metric) => metric.Metadata?.ContainsKey(LowerIsBetterKey) == true;

    internal static void MarkLowerIsBetter(this EvaluationMetric metric) => metric.AddOrUpdateMetadata(LowerIsBetterKey, bool.TrueString);

    internal static void MarkHigherIsBetter(this EvaluationMetric metric) => metric.Metadata?.Remove(LowerIsBetterKey);

    /// <summary>What the number would be if everything the judge did not answer were bad; null when it answered everything.</summary>
    internal static double? GetWorstCase(this EvaluationMetric metric) =>
        metric.Metadata?.TryGetValue(WorstCaseKey, out var worst) == true ? double.Parse(worst, CultureInfo.InvariantCulture) : null;

    internal static void SetWorstCase(this EvaluationMetric metric, double worst) =>
        metric.AddOrUpdateMetadata(WorstCaseKey, worst.ToString("R", CultureInfo.InvariantCulture));
}

/// <summary>From where on a number is good.</summary>
internal sealed record PassMark(double Limit, bool LowerIsBetter)
{
    internal static PassMark AtLeast(double limit) => new(limit, LowerIsBetter: false);
    internal static PassMark AtMost(double limit) => new(limit, LowerIsBetter: true);

    /// <summary>Says of the metric whether it passes. One without an answer stays so.</summary>
    internal void Apply(EvaluationMetric metric)
    {
        var worst = metric.GetWorstCase();
        if (metric is not NumericMetric { Value: { } value } || metric.GetStatus() == CheckStatus.NotApplicable || worst is null && metric.GetStatus() == CheckStatus.Error)
            return;
        if (LowerIsBetter) metric.MarkLowerIsBetter();
        else metric.MarkHigherIsBetter();

        var passes = Passes(value);
        // What was not answered only matters when it could change the verdict.
        if (worst is { } other && Passes(other) != passes)
        {
            metric.Interpretation = new EvaluationMetricInterpretation(EvaluationRating.Inconclusive, failed: true, "The judge did not answer for all of it, and that could change the result.");
            return;
        }

        metric.Interpretation = new EvaluationMetricInterpretation(
            passes ? EvaluationRating.Good : EvaluationRating.Unacceptable, failed: !passes,
            string.Create(CultureInfo.InvariantCulture, $"{value:0.####} is {(passes ? "" : "not ")}at {(LowerIsBetter ? "most" : "least")} {Limit:0.####}."));

        bool Passes(double number) => LowerIsBetter ? number <= Limit : number >= Limit;
    }
}

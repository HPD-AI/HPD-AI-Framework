// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.AI.Evaluation;

namespace HPD.Agent.Evaluations.Evaluators.Deterministic;

/// <summary>BooleanMetric — the named tool was invoked at least once this turn.</summary>
internal sealed class ToolWasCalledEvaluator(string toolName) : HpdDeterministicEvaluatorBase
{
    private readonly string _name = $"tool-was-called:{toolName}";

    public override IReadOnlyCollection<string> EvaluationMetricNames => [_name];

    protected override ValueTask<EvaluationResult> EvaluateDeterministicAsync(
        IEnumerable<ChatMessage> messages,
        ChatResponse modelResponse,
        IEnumerable<EvaluationContext>? additionalContext,
        CancellationToken cancellationToken)
    {
        var metric = new BooleanMetric(_name);
        var ctx = additionalContext?.OfType<TurnEvaluationContextWrapper>().FirstOrDefault()?.Context;

        if (ctx is null)
        {
            metric.AddDiagnostics(EvaluationDiagnostic.Error("TurnEvaluationContext not available."));
            return ValueTask.FromResult(new EvaluationResult(metric));
        }

        metric.Value = ctx.ToolCalls.Any(t => t.Name == toolName);
        metric.Reason = metric.Value == true
            ? $"Tool '{toolName}' was called."
            : $"Tool '{toolName}' was not called. Called: [{string.Join(", ", ctx.ToolCalls.Select(t => t.Name))}].";
        metric.MarkAsHpdBuiltIn();
        return ValueTask.FromResult(new EvaluationResult(metric));
    }
}

/// <summary>BooleanMetric — the named tool was called exactly N times.</summary>
internal sealed class ToolCallCountEvaluator(string toolName, int expectedCount) : HpdDeterministicEvaluatorBase
{
    private readonly string _name = $"tool-call-count:{toolName}";

    public override IReadOnlyCollection<string> EvaluationMetricNames => [_name];

    protected override ValueTask<EvaluationResult> EvaluateDeterministicAsync(
        IEnumerable<ChatMessage> messages,
        ChatResponse modelResponse,
        IEnumerable<EvaluationContext>? additionalContext,
        CancellationToken cancellationToken)
    {
        var metric = new BooleanMetric(_name);
        var ctx = additionalContext?.OfType<TurnEvaluationContextWrapper>().FirstOrDefault()?.Context;

        if (ctx is null)
        {
            metric.AddDiagnostics(EvaluationDiagnostic.Error("TurnEvaluationContext not available."));
            return ValueTask.FromResult(new EvaluationResult(metric));
        }

        int actual = ctx.ToolCalls.Count(t => t.Name == toolName);
        metric.Value = actual == expectedCount;
        metric.Reason = $"Tool '{toolName}' called {actual} time(s) (expected: {expectedCount}).";
        metric.MarkAsHpdBuiltIn();
        return ValueTask.FromResult(new EvaluationResult(metric));
    }
}

/// <summary>BooleanMetric — tool was called with a specific argument value.</summary>
internal sealed class ToolArgumentMatchesEvaluator(string toolName, string argumentName, string expectedValue)
    : HpdDeterministicEvaluatorBase
{
    private readonly string _name = $"tool-argument-matches:{toolName}.{argumentName}";

    public override IReadOnlyCollection<string> EvaluationMetricNames => [_name];

    protected override ValueTask<EvaluationResult> EvaluateDeterministicAsync(
        IEnumerable<ChatMessage> messages,
        ChatResponse modelResponse,
        IEnumerable<EvaluationContext>? additionalContext,
        CancellationToken cancellationToken)
    {
        var metric = new BooleanMetric(_name);
        var ctx = additionalContext?.OfType<TurnEvaluationContextWrapper>().FirstOrDefault()?.Context;

        if (ctx is null)
        {
            metric.AddDiagnostics(EvaluationDiagnostic.Error("TurnEvaluationContext not available."));
            return ValueTask.FromResult(new EvaluationResult(metric));
        }

        bool found = false;
        foreach (var call in ctx.ToolCalls.Where(t => t.Name == toolName))
        {
            try
            {
                using var doc = JsonDocument.Parse(call.ArgumentsJson);
                if (doc.RootElement.TryGetProperty(argumentName, out var prop) &&
                    prop.ToString() == expectedValue)
                {
                    found = true;
                    break;
                }
            }
            catch (JsonException) { /* malformed JSON — skip */ }
        }

        metric.Value = found;
        metric.Reason = found
            ? $"Tool '{toolName}' called with {argumentName}='{expectedValue}'."
            : $"Tool '{toolName}' was not called with {argumentName}='{expectedValue}'.";
        metric.MarkAsHpdBuiltIn();
        return ValueTask.FromResult(new EvaluationResult(metric));
    }
}

/// <summary>BooleanMetric — a named tool's result contains expected text.</summary>
internal sealed class ToolResultContainsEvaluator(string toolName, string expectedText) : HpdDeterministicEvaluatorBase
{
    private readonly string _name = $"tool-result-contains:{toolName}";

    public override IReadOnlyCollection<string> EvaluationMetricNames => [_name];

    protected override ValueTask<EvaluationResult> EvaluateDeterministicAsync(
        IEnumerable<ChatMessage> messages,
        ChatResponse modelResponse,
        IEnumerable<EvaluationContext>? additionalContext,
        CancellationToken cancellationToken)
    {
        var metric = new BooleanMetric(_name);
        var ctx = additionalContext?.OfType<TurnEvaluationContextWrapper>().FirstOrDefault()?.Context;

        if (ctx is null)
        {
            metric.AddDiagnostics(EvaluationDiagnostic.Error("TurnEvaluationContext not available."));
            return ValueTask.FromResult(new EvaluationResult(metric));
        }

        var calls = ctx.ToolCalls.Where(t => t.Name == toolName).ToArray();
        metric.Value = calls.Any(call => call.Result.Contains(expectedText, StringComparison.Ordinal));
        metric.Reason = metric.Value == true
            ? $"Tool '{toolName}' returned expected text."
            : $"Tool '{toolName}' result did not contain expected text. Matching calls: {calls.Length}. Previews: [{string.Join(", ", calls.Select(call => Preview(call.Result)))}].";
        metric.MarkAsHpdBuiltIn();
        return ValueTask.FromResult(new EvaluationResult(metric));
    }

    private static string Preview(string value)
    {
        const int maxPreviewLength = 80;
        var normalized = value.Replace('\r', ' ').Replace('\n', ' ');
        return normalized.Length <= maxPreviewLength
            ? normalized
            : normalized[..maxPreviewLength] + "...";
    }
}

/// <summary>BooleanMetric — agent responded without any tool calls.</summary>
internal sealed class NoToolsCalledEvaluator : HpdDeterministicEvaluatorBase
{
    public override IReadOnlyCollection<string> EvaluationMetricNames => ["no-tools-called"];

    protected override ValueTask<EvaluationResult> EvaluateDeterministicAsync(
        IEnumerable<ChatMessage> messages,
        ChatResponse modelResponse,
        IEnumerable<EvaluationContext>? additionalContext,
        CancellationToken cancellationToken)
    {
        var metric = new BooleanMetric("no-tools-called");
        var ctx = additionalContext?.OfType<TurnEvaluationContextWrapper>().FirstOrDefault()?.Context;

        if (ctx is null)
        {
            metric.AddDiagnostics(EvaluationDiagnostic.Error("TurnEvaluationContext not available."));
            return ValueTask.FromResult(new EvaluationResult(metric));
        }

        metric.Value = ctx.ToolCalls.Count == 0;
        metric.Reason = ctx.ToolCalls.Count == 0
            ? "No tools were called."
            : $"{ctx.ToolCalls.Count} tool call(s) were made: [{string.Join(", ", ctx.ToolCalls.Select(t => t.Name))}].";
        metric.MarkAsHpdBuiltIn();
        return ValueTask.FromResult(new EvaluationResult(metric));
    }
}

/// <summary>BooleanMetric — tools were called in the specified order (subsequence match).</summary>
internal sealed class ToolCallOrderEvaluator(string[] expectedOrder) : HpdDeterministicEvaluatorBase
{
    public override IReadOnlyCollection<string> EvaluationMetricNames => ["tool-call-order"];

    protected override ValueTask<EvaluationResult> EvaluateDeterministicAsync(
        IEnumerable<ChatMessage> messages,
        ChatResponse modelResponse,
        IEnumerable<EvaluationContext>? additionalContext,
        CancellationToken cancellationToken)
    {
        var metric = new BooleanMetric("tool-call-order");
        var ctx = additionalContext?.OfType<TurnEvaluationContextWrapper>().FirstOrDefault()?.Context;

        if (ctx is null)
        {
            metric.AddDiagnostics(EvaluationDiagnostic.Error("TurnEvaluationContext not available."));
            return ValueTask.FromResult(new EvaluationResult(metric));
        }

        var actualNames = ctx.ToolCalls.Select(t => t.Name).ToList();

        // Subsequence check: expected order must appear in order within actual
        int idx = 0;
        foreach (var name in actualNames)
        {
            if (idx < expectedOrder.Length && name == expectedOrder[idx])
                idx++;
        }

        metric.Value = idx == expectedOrder.Length;
        metric.Reason = metric.Value == true
            ? $"Tools called in expected order: [{string.Join(" → ", expectedOrder)}]."
            : $"Expected order [{string.Join(" → ", expectedOrder)}] not found in actual [{string.Join(", ", actualNames)}].";
        metric.MarkAsHpdBuiltIn();
        return ValueTask.FromResult(new EvaluationResult(metric));
    }
}

/// <summary>NumericMetric 0-1 — unordered precision/recall/F1 over expected tool calls.</summary>
internal sealed class ToolCallF1Evaluator(params string[] expectedTools) : HpdDeterministicEvaluatorBase
{
    public override IReadOnlyCollection<string> EvaluationMetricNames => ["tool-call-f1"];
    internal override PassMark? Mark => PassMark.AtLeast(0.5);

    protected override ValueTask<EvaluationResult> EvaluateDeterministicAsync(
        IEnumerable<ChatMessage> messages,
        ChatResponse modelResponse,
        IEnumerable<EvaluationContext>? additionalContext,
        CancellationToken cancellationToken)
    {
        var metric = new NumericMetric("tool-call-f1");
        var ctx = additionalContext?.OfType<TurnEvaluationContextWrapper>().FirstOrDefault()?.Context;

        if (ctx is null)
        {
            metric.AddDiagnostics(EvaluationDiagnostic.Error("TurnEvaluationContext not available."));
            return ValueTask.FromResult(new EvaluationResult(metric));
        }

        var expected = CountByName(expectedTools);
        var actual = CountByName(ctx.ToolCalls.Select(t => t.Name));

        var truePositives = expected.Sum(kvp =>
            Math.Min(kvp.Value, actual.TryGetValue(kvp.Key, out var actualCount) ? actualCount : 0));
        var actualTotal = actual.Values.Sum();
        var expectedTotal = expected.Values.Sum();

        var precision = actualTotal == 0 ? expectedTotal == 0 ? 1.0 : 0.0 : (double)truePositives / actualTotal;
        var recall = expectedTotal == 0 ? actualTotal == 0 ? 1.0 : 0.0 : (double)truePositives / expectedTotal;
        var f1 = precision + recall == 0 ? 0.0 : 2.0 * precision * recall / (precision + recall);

        metric.Value = Math.Round(f1, 4);
        metric.Reason = $"Tool-call precision={precision:F4}, recall={recall:F4}, F1={f1:F4}.";
        metric.AddOrUpdateMetadata("tool-call-precision", precision.ToString("F4", System.Globalization.CultureInfo.InvariantCulture));
        metric.AddOrUpdateMetadata("tool-call-recall", recall.ToString("F4", System.Globalization.CultureInfo.InvariantCulture));
        metric.MarkAsHpdBuiltIn();
        return ValueTask.FromResult(new EvaluationResult(metric));
    }

    private static Dictionary<string, int> CountByName(IEnumerable<string> names)
    {
        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var name in names)
        {
            result[name] = result.TryGetValue(name, out var current) ? current + 1 : 1;
        }

        return result;
    }
}

using HPD.Graph.Core.Expressions;
using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using HPD.Graph.Abstractions.Context;
using HPD.Graph.Abstractions.Execution;
using HPD.Graph.Abstractions.Graph;

namespace HPD.Graph.Core.Orchestration;

/// <summary>
/// Evaluates edge conditions against node outputs.
/// Supports declarative condition evaluation without lambdas.
/// </summary>
public static class ConditionEvaluator
{
    // Regex cache: keyed by (pattern, options) to avoid recompilation.
    private static readonly ConcurrentDictionary<(string Pattern, RegexOptions Options), Regex> _regexCache = new();

    // Default regex match timeout (50ms) to guard against ReDoS.
    private static TimeSpan _regexMatchTimeout = TimeSpan.FromMilliseconds(50);

    /// <summary>
    /// Override the default regex match timeout (default: 50ms).
    /// Affects all subsequent regex evaluations.
    /// </summary>
    public static TimeSpan RegexMatchTimeout
    {
        get => _regexMatchTimeout;
        set => _regexMatchTimeout = value;
    }

    /// <summary>
    /// Whether a condition holds. A path that names nothing makes every comparison false, including the negative
    /// ones; only <see cref="ConditionType.FieldNotExists"/> holds for it. <see cref="ConditionType.Not"/> negates
    /// whatever it wraps.
    /// </summary>
    public static bool Evaluate(
        EdgeCondition? condition,
        Dictionary<string, object>? nodeOutputs,
        IGraphContext? context,
        Edge? edge)
    {
        if (condition == null)
            return true;

        return condition.Type switch
        {
            ConditionType.Always => true,
            ConditionType.Default => true, // Which default edge applies is decided by EdgeRouting.
            ConditionType.And => EvaluateAnd(condition, nodeOutputs, context, edge),
            ConditionType.Or => EvaluateOr(condition, nodeOutputs, context, edge),
            ConditionType.Not => EvaluateNot(condition, nodeOutputs, context, edge),
            ConditionType.Custom => EvaluateCustom(condition, nodeOutputs, context, edge),

            // Upstream state conditions
            ConditionType.UpstreamOneSuccess => EvaluateUpstreamOneSuccess(context, edge),
            ConditionType.UpstreamAllDone => EvaluateUpstreamAllDone(context, edge),
            ConditionType.UpstreamAllDoneOneSuccess => EvaluateUpstreamAllDoneOneSuccess(context, edge),

            _ => EvaluateField(condition, nodeOutputs, context)
        };
    }

    public static bool Evaluate(
        Edge edge,
        Dictionary<string, object>? nodeOutputs,
        IGraphContext context)
    {
        if (!Evaluate(edge.Condition, nodeOutputs, context, edge))
        {
            return false;
        }

        return edge.Predicate?.Invoke(new EdgePredicateContext(context, edge, nodeOutputs)) ?? true;
    }

    // ========================================
    // Compound Logic
    // ========================================

    private static void GuardNoDefaultInCompound(IReadOnlyList<EdgeCondition>? conditions, ConditionType parent)
    {
        if (conditions == null) return;
        foreach (var c in conditions)
        {
            if (c.Type == ConditionType.Default)
                throw new InvalidOperationException(
                    $"ConditionType.Default cannot be nested inside {parent}. " +
                    "Default is a graph-level routing concept and has no meaningful semantics as a sub-condition.");
        }
    }

    private static bool EvaluateAnd(EdgeCondition condition, Dictionary<string, object>? nodeOutputs, IGraphContext? context, Edge? edge)
    {
        GuardNoDefaultInCompound(condition.Conditions, ConditionType.And);
        if (condition.Conditions == null || condition.Conditions.Count == 0) return true;
        return condition.Conditions.All(c => Evaluate(c, nodeOutputs, context, edge));
    }

    private static bool EvaluateOr(EdgeCondition condition, Dictionary<string, object>? nodeOutputs, IGraphContext? context, Edge? edge)
    {
        GuardNoDefaultInCompound(condition.Conditions, ConditionType.Or);
        if (condition.Conditions == null || condition.Conditions.Count == 0) return false;
        return condition.Conditions.Any(c => Evaluate(c, nodeOutputs, context, edge));
    }

    private static bool EvaluateNot(EdgeCondition condition, Dictionary<string, object>? nodeOutputs, IGraphContext? context, Edge? edge)
    {
        GuardNoDefaultInCompound(condition.Conditions, ConditionType.Not);
        var inner = condition.Conditions?.FirstOrDefault();
        if (inner == null) return true;
        return !Evaluate(inner, nodeOutputs, context, edge);
    }

    private static bool EvaluateCustom(
        EdgeCondition condition, Dictionary<string, object>? nodeOutputs, IGraphContext? context, Edge? edge)
    {
        if (context is null || edge is null)
            throw new InvalidOperationException("Named conditions require graph context and the edge being evaluated.");
        var registered = context.Services.GetService(typeof(IEnumerable<IGraphCondition>)) as IEnumerable<IGraphCondition>;
        var named = registered?.FirstOrDefault(candidate => string.Equals(candidate.Name, condition.Name, StringComparison.Ordinal))
            ?? throw new InvalidOperationException(
                $"No condition named '{condition.Name}' is registered in the graph's services.");
        return named.Evaluate(new GraphConditionContext(context, edge, nodeOutputs, condition.Args));
    }

    // ========================================
    // Field Conditions
    // ========================================

    private static bool EvaluateField(
        EdgeCondition condition, Dictionary<string, object>? nodeOutputs, IGraphContext? context)
    {
        var found = ExpressionValues.TryRead(condition.Field, nodeOutputs, context, out var field);
        switch (condition.Type)
        {
            case ConditionType.FieldExists:
                return found && ExpressionValues.KindOf(field) != ExpressionValues.Kind.Null;
            case ConditionType.FieldNotExists:
                return !found || ExpressionValues.KindOf(field) == ExpressionValues.Kind.Null;
        }

        if (!found)
            return false;

        switch (condition.Type)
        {
            case ConditionType.FieldIsEmpty:
                return ExpressionValues.IsEmpty(field);
            case ConditionType.FieldIsNotEmpty:
                return !ExpressionValues.IsEmpty(field);
            case ConditionType.IsTrue:
                return ExpressionValues.AreEqual(field, true, ignoreCase: false);
            case ConditionType.IsFalse:
                return ExpressionValues.AreEqual(field, false, ignoreCase: false);
        }

        var value = condition.Value;
        if (condition.ValuePath is not null &&
            !ExpressionValues.TryRead(condition.ValuePath, nodeOutputs, context, out value))
        {
            return false;
        }

        var ignoreCase = condition.IgnoreCase ||
            ParseRegexOptions(condition.RegexOptions).HasFlag(RegexOptions.IgnoreCase);
        var comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var fieldKind = ExpressionValues.KindOf(field);
        var valueKind = ExpressionValues.KindOf(value);
        var texts = fieldKind == ExpressionValues.Kind.Text && valueKind == ExpressionValues.Kind.Text;
        bool FieldHolds(object? item) =>
            ExpressionValues.Items(field).Any(candidate => ExpressionValues.AreEqual(candidate, item, ignoreCase));
        bool ValueHolds() =>
            ExpressionValues.Items(value).Any(item => ExpressionValues.AreEqual(field, item, ignoreCase));

        IReadOnlyList<object?> ContainmentValues() =>
            valueKind == ExpressionValues.Kind.List ? ExpressionValues.Items(value) : [value];

        return condition.Type switch
        {
            ConditionType.FieldEquals => ExpressionValues.AreEqual(field, value, ignoreCase),
            // A different kind is not comparable, so it is neither equal nor unequal. Null is comparable with anything.
            ConditionType.FieldNotEquals =>
                (fieldKind == valueKind || fieldKind == ExpressionValues.Kind.Null || valueKind == ExpressionValues.Kind.Null) &&
                !ExpressionValues.AreEqual(field, value, ignoreCase),
            ConditionType.FieldGreaterThan => ExpressionValues.Compare(field, value, ignoreCase) > 0,
            ConditionType.FieldGreaterThanOrEqual => ExpressionValues.Compare(field, value, ignoreCase) >= 0,
            ConditionType.FieldLessThan => ExpressionValues.Compare(field, value, ignoreCase) < 0,
            ConditionType.FieldLessThanOrEqual => ExpressionValues.Compare(field, value, ignoreCase) <= 0,
            ConditionType.FieldContains => texts
                ? ExpressionValues.Text(field)!.Contains(ExpressionValues.Text(value)!, comparison)
                : fieldKind == ExpressionValues.Kind.List && FieldHolds(value),
            ConditionType.FieldStartsWith =>
                texts && ExpressionValues.Text(field)!.StartsWith(ExpressionValues.Text(value)!, comparison),
            ConditionType.FieldEndsWith =>
                texts && ExpressionValues.Text(field)!.EndsWith(ExpressionValues.Text(value)!, comparison),
            ConditionType.FieldMatchesRegex => texts && Matches(
                ExpressionValues.Text(field)!,
                ExpressionValues.Text(value)!,
                ParseRegexOptions(condition.RegexOptions) | (ignoreCase ? RegexOptions.IgnoreCase : RegexOptions.None)),
            ConditionType.FieldContainsAny => ContainmentValues().Any(item =>
                fieldKind == ExpressionValues.Kind.List ? FieldHolds(item) : ExpressionValues.AreEqual(field, item, ignoreCase)),
            ConditionType.FieldContainsAll => ContainmentValues().All(item =>
                fieldKind == ExpressionValues.Kind.List ? FieldHolds(item) : ExpressionValues.AreEqual(field, item, ignoreCase)),
            ConditionType.In => ValueHolds(),
            ConditionType.NotIn => valueKind == ExpressionValues.Kind.List && !ValueHolds(),
            _ => throw new InvalidOperationException($"Unknown condition type: {condition.Type}")
        };
    }

    private static bool Matches(string text, string pattern, RegexOptions options)
    {
        var regex = _regexCache.GetOrAdd((pattern, options), key =>
            new Regex(key.Pattern, key.Options, _regexMatchTimeout));
        try
        {
            return regex.IsMatch(text);
        }
        catch (RegexMatchTimeoutException)
        {
            // Treat timeout as non-match; caller may observe via diagnostic events
            return false;
        }
    }

    // ========================================

    /// <summary>
    /// Evaluate UpstreamOneSuccess: At least one upstream must have succeeded.
    /// </summary>
    private static bool EvaluateUpstreamOneSuccess(IGraphContext? context, Edge? edge)
    {
        EnsureUpstreamEvaluationContext(context, edge);
        var upstreamNodes = GetUpstreamNodes(context.Graph, edge.To);

        // At least one upstream must have succeeded
        foreach (var upstream in upstreamNodes)
        {
            if (!context.IsNodeComplete(upstream.Id))
                continue; // Still waiting

            var resultChannel = context.Channels[$"node_result:{upstream.Id}"];
            var result = resultChannel.Get<NodeExecutionResult>();
            if (result is NodeExecutionResult.Success)
            {
                return true; // Found a success - traverse
            }
        }

        // Check if all completed (no success found)
        if (upstreamNodes.All(u => context.IsNodeComplete(u.Id)))
            return false; // All done, none succeeded - don't traverse

        // Still waiting for some upstreams
        return false;
    }

    /// <summary>
    /// Evaluate UpstreamAllDone: All upstreams must be complete (any state).
    /// </summary>
    private static bool EvaluateUpstreamAllDone(IGraphContext? context, Edge? edge)
    {
        EnsureUpstreamEvaluationContext(context, edge);
        var upstreamNodes = GetUpstreamNodes(context.Graph, edge.To);

        // All upstreams must be complete (any state)
        return upstreamNodes.All(u => context.IsNodeComplete(u.Id));
    }

    /// <summary>
    /// Evaluate UpstreamAllDoneOneSuccess: All must complete AND at least one must succeed.
    /// </summary>
    private static bool EvaluateUpstreamAllDoneOneSuccess(IGraphContext? context, Edge? edge)
    {
        EnsureUpstreamEvaluationContext(context, edge);
        var upstreamNodes = GetUpstreamNodes(context.Graph, edge.To);

        // All must complete AND at least one must succeed
        if (!upstreamNodes.All(u => context.IsNodeComplete(u.Id)))
            return false;

        return upstreamNodes.Any(u =>
        {
            var resultChannel = context.Channels[$"node_result:{u.Id}"];
            var result = resultChannel.Get<NodeExecutionResult>();
            return result is NodeExecutionResult.Success;
        });
    }

    private static void EnsureUpstreamEvaluationContext(IGraphContext? context, Edge? edge)
    {
        if (context == null || edge == null)
        {
            throw new InvalidOperationException("Upstream conditions require graph context and the edge being evaluated.");
        }
    }

    /// <summary>
    /// Get all upstream nodes (nodes with edges pointing to targetNodeId).
    /// </summary>
    private static IReadOnlyList<Node> GetUpstreamNodes(Abstractions.Graph.Graph graph, string targetNodeId)
    {
        var upstreamIds = graph.Edges
            .Where(e => e.To == targetNodeId)
            .Select(e => e.From)
            .Distinct()
            .ToList();

        return graph.Nodes
            .Where(n => upstreamIds.Contains(n.Id))
            .ToList();
    }

    // ========================================
    // Helper Methods
    private static RegexOptions ParseRegexOptions(string? regexOptionsStr)
    {
        if (string.IsNullOrWhiteSpace(regexOptionsStr))
            return RegexOptions.None;

        var result = RegexOptions.None;
        foreach (var part in regexOptionsStr.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (Enum.TryParse<RegexOptions>(part, ignoreCase: true, out var flag))
                result |= flag;
        }
        return result;
    }
}

using System.Text.Json;
using System.Text.Json.Nodes;
using HPD.Graph.Core.Expressions;

namespace HPD.Agent.ToolGraph;

/// <summary>The result of validating a plan: the errors, and the repaired plan when the errors are only repairable ones.</summary>
/// <param name="Errors">Empty when the plan may run. A repaired or recovering plan never runs.</param>
/// <param name="Corrected">The repaired plan, set only when it passes checking.</param>
/// <param name="Repairs">The repairs that produced <paramref name="Corrected"/>.</param>
internal sealed record ToolGraphValidation(
    IReadOnlyList<ToolGraphPlanError> Errors, JsonElement? Corrected, IReadOnlyList<ToolGraphRepair> Repairs)
{
    /// <summary>Whether the plan, as it was sent, may run.</summary>
    public bool IsValid => Errors.Count == 0;
}

/// <summary>
/// The one entry point of plan checking (048 section 6): check, repair into <c>corrected</c>, and collapsing recovery
/// (<c>replan_required</c>, 048 section 9.3). The checker stays pure; activation is the only side effect and happens only
/// here.
/// </summary>
/// <remarks>
/// Decisions: (1) A plan that checks clean is returned as it is: repair runs only on a plan with errors, so a valid plan
/// is never changed. (2) A correction is offered only when the repaired plan checks clean; then the errors are one
/// <c>invalid_plan</c> carrying it, the repairs in its hint. When the repaired plan still has errors, the errors of the
/// plan as sent are returned, with no <c>corrected</c>. (3) If a plan names tools that are unknown to the catalog and not
/// excluded, the capabilities they may be hidden behind are activated, once for the whole plan; if any capability was
/// activated the single error is <c>replan_required</c> and nothing else is reported, because the model must write a new
/// plan against the revealed schemas anyway. If nothing was activated the unknown_tool errors stand.
/// </remarks>
internal static class ToolGraphPlanValidator
{
    public static async Task<ToolGraphValidation> ValidateAsync(
        JsonElement rawPlan,
        IToolGraphCatalog catalog,
        IToolGraphActivation activation,
        ToolGraphSettings config,
        IReadOnlySet<string> excluded,
        CancellationToken cancellationToken,
        ExpressionRegistry? registry = null,
        ToolGraphOperatorSet operators = default)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(activation);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(excluded);

        var (errors, fixes) = ToolGraphPlanChecker.Analyze(rawPlan, catalog, config, excluded, registry, operators);
        if (errors.Count == 0)
            return new(errors, null, []);

        var repair = ToolGraphPlanRepair.Repair(rawPlan, registry, operators);
        var effective = rawPlan;
        var effectiveErrors = errors;
        var applied = new List<ToolGraphRepair>();
        if (repair.Applied.Count != 0)
        {
            effective = repair.Plan;
            applied.AddRange(repair.Applied);
            (effectiveErrors, fixes) = ToolGraphPlanChecker.Analyze(effective, catalog, config, excluded, registry, operators);
            if (effectiveErrors.Count == 0)
                return new([Corrected(effective, applied)], effective, applied);
        }

        // Repairs that need the item shapes are the checker's (a bare field name that should read the item).
        if (fixes.Count != 0)
        {
            var fixedPlan = ToolGraphPlanRepair.ApplyFixes(effective, fixes);
            if (fixedPlan.Applied.Count != 0 &&
                ToolGraphPlanChecker.Check(fixedPlan.Plan, catalog, config, excluded, registry, operators).Count == 0)
            {
                applied.AddRange(fixedPlan.Applied);
                return new([Corrected(fixedPlan.Plan, applied)], fixedPlan.Plan, applied);
            }
        }

        if (effectiveErrors.Any(static error => error.Code == ToolGraphPlanError.UnknownTool))
        {
            var recovery = await RecoverAsync(effective, catalog, activation, excluded, errors, cancellationToken).ConfigureAwait(false);
            if (recovery is not null)
                return new(recovery, null, []);
        }
        return new(errors, null, []);
    }

    private static ToolGraphPlanError Corrected(JsonElement plan, IReadOnlyList<ToolGraphRepair> repairs) => new(
        ToolGraphPlanError.InvalidPlan,
        "steps",
        "The plan is not valid as written. A corrected plan is attached; nothing ran.",
        "Send the corrected plan. Changes: " + string.Join("; ", repairs.Select(static r => $"{r.Path}: {r.Description}")) + ".",
        plan);

    // Null when nothing was activated: the caller keeps its errors (with failures noted).
    private static async Task<IReadOnlyList<ToolGraphPlanError>?> RecoverAsync(
        JsonElement plan,
        IToolGraphCatalog catalog,
        IToolGraphActivation activation,
        IReadOnlySet<string> excluded,
        IReadOnlyList<ToolGraphPlanError> errors,
        CancellationToken cancellationToken)
    {
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(plan.GetRawText());
        }
        catch (ArgumentException)
        {
            return null;
        }
        if (node is null)
            return null;

        // Excluded names are never activated, and a name the catalog knows needs no expansion.
        var hidden = ToolGraphPlanRepair.ToolCalls(node)
            .Where(call => !excluded.Contains(call.Call) && catalog.Find(call.Call) is null)
            .ToList();
        if (hidden.Count == 0)
            return null;
        var names = hidden.Select(static call => call.Call).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();

        var outcomes = await activation.ActivateAsync(names, cancellationToken).ConfigureAwait(false);
        if (outcomes.Any(static outcome => outcome.Status == ActivationStatus.Activated))
        {
            var activated = outcomes.Where(static outcome => outcome.Status == ActivationStatus.Activated).Select(static outcome => outcome.Capability);
            var failed = outcomes.Where(static outcome => outcome.Status == ActivationStatus.Failed).ToList();
            var hint = "Write the plan again using the schemas of the tools that are now available. Nothing ran.";
            if (failed.Count != 0)
                hint += " Not activated: " + string.Join(", ", failed.Select(static f => $"{f.Capability} ({f.ReasonCode})")) + ".";
            return
            [
                new ToolGraphPlanError(
                    ToolGraphPlanError.ReplanRequired,
                    "steps",
                    $"The plan names tools that were not available: {string.Join(", ", names)}. Activated: {string.Join(", ", activated)}.",
                    hint,
                    AffectedSteps: hidden.Select(static call => call.Path).ToList(),
                    Activations: outcomes)
            ];
        }

        // Nothing expanded: the unknown_tool errors stand, with any failure or earlier activation noted.
        var notes = outcomes.Where(static outcome => outcome.Status != ActivationStatus.Activated)
            .Select(static outcome => outcome.Status == ActivationStatus.Failed
                ? $"Activating {outcome.Capability} failed ({outcome.ReasonCode})."
                : $"{outcome.Capability} was already activated.")
            .ToList();
        if (notes.Count == 0)
            return null;
        return errors.Select(error => error.Code == ToolGraphPlanError.UnknownTool
            ? error with { Hint = string.Join(" ", new[] { error.Hint }.Concat(notes).Where(static text => text is not null)), Activations = outcomes }
            : error).ToList();
    }
}

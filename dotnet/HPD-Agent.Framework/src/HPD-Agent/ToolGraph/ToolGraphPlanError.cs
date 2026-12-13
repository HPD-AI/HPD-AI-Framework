using System.Text.Json;
using HPD.Graph.Abstractions.Expressions;
using Microsoft.Extensions.AI;

namespace HPD.Agent.ToolGraph;

/// <summary>A plan problem found before any step runs (048 section 8.2).</summary>
/// <param name="Code">The stable error code (<see cref="ToolGraphPlanError"/> constants).</param>
/// <param name="Path">Where in the plan, JSON-path style: <c>steps[2].args.id</c>.</param>
/// <param name="Message">What is wrong.</param>
/// <param name="Hint">How to fix it, when known.</param>
/// <param name="Corrected">The full corrected plan when one can be derived: the plan after repair, which passes checking.</param>
/// <param name="AffectedSteps">For <c>replan_required</c>: the paths of the steps that call a hidden tool.</param>
/// <param name="Activations">For <c>replan_required</c>: how each capability activation ended.</param>
internal sealed record ToolGraphPlanError(
    string Code,
    string Path,
    string Message,
    string? Hint = null,
    JsonElement? Corrected = null,
    IReadOnlyList<string>? AffectedSteps = null,
    IReadOnlyList<ActivationOutcome>? Activations = null)
{
    public const string ReplanRequired = "replan_required";
    public const string InvalidPlan = "invalid_plan";
    public const string UnknownTool = "unknown_tool";
    public const string UnknownStep = "unknown_step";
    public const string InvalidPath = ToolGraphIssue.InvalidPath;
    public const string InvalidReference = ToolGraphIssue.InvalidReference;
    public const string UnknownShape = ToolGraphIssue.UnknownShape;
    public const string DependencyCycle = "dependency_cycle";
    public const string TypeMismatch = ToolGraphIssue.TypeMismatch;
    public const string ExcludedTool = "excluded_tool";
    public const string LimitExceeded = "limit_exceeded";
    public const string UnknownOperator = ExpressionErrors.UnknownOperator;
    public const string Arity = ExpressionErrors.Arity;
}

/// <summary>Resolves the tools a plan may name: the effective catalog of the call the plan runs in.</summary>
internal interface IToolGraphCatalog
{
    /// <summary>The tool with this exact name, or null.</summary>
    AIFunction? Find(string name);
}

/// <summary>The catalog of a body invocation scope: the tool list of the outer call.</summary>
internal sealed class BodyToolGraphCatalog(BodyInvocationScope scope) : IToolGraphCatalog
{
    public AIFunction? Find(string name) => scope.FindTool(name);
}

/// <summary>Activates the capabilities hidden tools are behind (048 section 9.3); the only side effect of plan validation.</summary>
internal interface IToolGraphActivation
{
    /// <summary>Activates the capabilities the exact, unique names resolve to; one outcome per capability.</summary>
    Task<IReadOnlyList<ActivationOutcome>> ActivateAsync(IReadOnlyCollection<string> names, CancellationToken cancellationToken);
}

/// <summary>Activation through the invocation scope of the body that checks the plan.</summary>
internal sealed class BodyToolGraphActivation(BodyInvocationScope scope) : IToolGraphActivation
{
    public Task<IReadOnlyList<ActivationOutcome>> ActivateAsync(IReadOnlyCollection<string> names, CancellationToken cancellationToken) =>
        scope.ActivateAsync(names, cancellationToken);
}

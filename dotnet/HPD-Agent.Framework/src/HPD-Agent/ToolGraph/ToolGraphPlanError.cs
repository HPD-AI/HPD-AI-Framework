using System.Text.Json;
using Microsoft.Extensions.AI;

namespace HPD.Agent.ToolGraph;

/// <summary>A plan problem found before any step runs (048 section 8.2).</summary>
/// <param name="Code">The stable error code (<see cref="ToolGraphPlanError"/> constants).</param>
/// <param name="Path">Where in the plan, JSON-path style: <c>steps[2].args.id</c>.</param>
/// <param name="Message">What is wrong.</param>
/// <param name="Hint">How to fix it, when known.</param>
/// <param name="Corrected">The full corrected plan when one can be derived. Always null until repair exists.</param>
internal sealed record ToolGraphPlanError(string Code, string Path, string Message, string? Hint = null, JsonElement? Corrected = null)
{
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

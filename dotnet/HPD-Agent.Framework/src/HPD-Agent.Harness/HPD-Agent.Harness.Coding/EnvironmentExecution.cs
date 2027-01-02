namespace HPD.Agent.ToolHarness.Coding;

using HPD.Agent.Middleware;
using HPD.Agent.Permissions;
using HPD.Environment.Contracts;

/// <summary>
/// The commands an agent was given, and which environment they belong to. What outlives a call, such as a language server or a
/// debugger, keeps it.
/// </summary>
public sealed record EnvironmentExecution
{
    /// <summary>The open environment, another one each time it opens.</summary>
    public required string EnvironmentId { get; init; }

    /// <summary>The name the application knows the environment by. It stays the same when the environment opens again.</summary>
    public string? EnvironmentName { get; init; }

    /// <summary>The name of the sandbox the commands run in.</summary>
    public string? Sandbox { get; init; }

    /// <summary>How programs are started there.</summary>
    public required EnvironmentCommandAccess Commands { get; init; }

    internal static EnvironmentExecution? Of(FunctionExecutionContext context) =>
        context.TryGetEnvironment(out var environment) ? Of(environment, context.EnvironmentName, context.EnvironmentId) : null;

    internal static EnvironmentExecution? Of(HookContext context) => Of(context.Environment, context.EnvironmentName, context.EnvironmentId);

    internal static EnvironmentExecution? Of(PermissionEvaluationContext context) => Of(context.Environment, context.EnvironmentName, context.EnvironmentId);

    private static EnvironmentExecution? Of(IAgentEnvironmentAccess? environment, string? name, string? id) => environment?.Commands is not { } commands ? null : new()
    {
        EnvironmentId = id ?? "",
        EnvironmentName = name,
        Sandbox = environment.Sandbox,
        Commands = commands,
    };
}

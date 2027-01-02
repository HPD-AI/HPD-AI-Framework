namespace HPD.Agent.ToolHarness.Coding;

using HPD.Agent.Middleware;
using HPD.Environment.Contracts;

/// <summary>
/// Resolves model-facing paths against the session workspace binding. No
/// physical path is returned to tool bodies; trusted execution paths are only
/// accepted as inputs and mapped back to logical addresses.
/// </summary>
internal static class CodingWorkspacePathAccess
{
    /// <summary>Gets the session binding when a sandbox workspace is active.</summary>
    public static bool TryGet(
        FunctionExecutionContext? context,
        out EnvironmentFileAccess binding)
    {
        binding = context is not null && context.TryGetEnvironment(out var environment) && environment.Files is { Folders.Count: > 0 } files ? files : null!;
        return binding is not null;
    }

    /// <summary>Resolves a tool path to a logical workspace address.</summary>
    public static EnvironmentPath Resolve(
        EnvironmentFileAccess binding,
        string path)
    {
        ArgumentNullException.ThrowIfNull(binding);
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException(
                "Workspace path is required.",
                nameof(path));
        }

        return binding.ResolvePath(path);
    }

    /// <summary>Gets root metadata for an access-checked logical path.</summary>
    public static EnvironmentFolder GetRoot(
        EnvironmentFileAccess binding,
        EnvironmentPath path)
    {
        // Session creation rejects duplicate root identifiers, so the first
        // matching root is the single authoritative access policy.
        EnvironmentFolder root = binding.Folders.FirstOrDefault(
                candidate => candidate.Id.Equals(path.RootId)) ??
            throw new UnauthorizedAccessException(
                $"Workspace root '{path.RootId.Value}' is not available in this session.");
        return root;
    }

    /// <summary>Gets a stable model-facing display path.</summary>
    public static string Display(
        EnvironmentFileAccess binding,
        EnvironmentPath path) =>
        binding.Folders.Count == 1
            ? path.RelativePath.Length == 0
                ? "."
                : path.RelativePath
            : path.ToString();
}

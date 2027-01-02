using HPD.Agent.Middleware;
using HPD.Environment.Contracts;
using Microsoft.Extensions.FileSystemGlobbing;

namespace HPDOS.ToolHarnesses.Middleware;

/// <summary>
/// Trusted filesystem operations for language-server discovery. All paths are
/// resolved through the session workspace and translated only at the adapter
/// boundary.
/// </summary>
internal static class LanguageServerWorkspaceAccess
{
    public static EnvironmentPath ResolvePath(
        RuntimeWorkspaceBinding workspace,
        string path) =>
        workspace.Paths.TryFromExecutionPath(
            new EnvironmentExecutionPath(path)) ??
        HPD.Agent.ToolHarness.Coding.CodingWorkspacePathAccess.Resolve(
            workspace,
            path);

    public static EnvironmentPath ResolveRelative(
        RuntimeWorkspaceBinding workspace,
        EnvironmentPath directory,
        string path)
    {
        if (Path.IsPathRooted(path) || path.StartsWith('@'))
        {
            return ResolvePath(workspace, path);
        }
        var segments = new List<string>();
        string combined = directory.RelativePath.Length == 0
            ? path
            : directory.RelativePath.TrimEnd('/') + "/" + path;
        foreach (string segment in combined.Replace('\\', '/').Split('/'))
        {
            if (segment.Length == 0 || segment == ".")
            {
                continue;
            }
            if (segment == "..")
            {
                if (segments.Count == 0)
                {
                    throw new UnauthorizedAccessException(
                        "The language-server tool path escapes its workspace root.");
                }
                segments.RemoveAt(segments.Count - 1);
                continue;
            }
            segments.Add(segment);
        }
        return new EnvironmentPath(
            directory.RootId,
            string.Join('/', segments));
    }

    public static async ValueTask<EnvironmentPath> ResolveDirectoryAsync(
        RuntimeWorkspaceBinding workspace,
        string path,
        CancellationToken cancellationToken)
    {
        EnvironmentPath resolved = ResolvePath(workspace, path);
        return await workspace.Files.GetInfoAsync(
                resolved,
                cancellationToken).ConfigureAwait(false) is
            { Kind: EnvironmentEntryKind.File }
                ? Parent(resolved) ??
                    new EnvironmentPath(
                        resolved.RootId,
                        string.Empty)
                : resolved;
    }

    public static async ValueTask<EnvironmentPath?> ResolveAsync(
        RuntimeWorkspaceBinding workspace,
        string path,
        CancellationToken cancellationToken)
    {
        EnvironmentPath logical =
            workspace.Paths.TryFromExecutionPath(
                new EnvironmentExecutionPath(path)) ??
            HPD.Agent.ToolHarness.Coding.CodingWorkspacePathAccess.Resolve(
                workspace,
                path);
        return await workspace.Files.GetInfoAsync(
                logical,
                cancellationToken).ConfigureAwait(false) is null
            ? null
            : logical;
    }

    public static async ValueTask<bool> MarkerExistsAsync(
        RuntimeWorkspaceBinding workspace,
        EnvironmentPath directory,
        string marker,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(marker) ||
            marker.Contains('/') ||
            marker.Contains('\\') ||
            marker.Contains("..", StringComparison.Ordinal) ||
            Path.IsPathRooted(marker))
        {
            throw new ArgumentException(
                "Language-server markers must be safe names or globs.",
                nameof(marker));
        }

        if (!marker.Contains('*') && !marker.Contains('?'))
        {
            EnvironmentPath candidate =
                ResolveRelative(
                    workspace,
                    directory,
                    marker);
            return await workspace.Files.GetInfoAsync(
                    candidate,
                    cancellationToken).ConfigureAwait(false) is not null;
        }

        EnvironmentListResultSet listing =
            await workspace.Files.ListAsync(
                directory,
                new EnvironmentListOptions
                {
                    Recursive = false,
                    MaxEntries = 256,
                },
                cancellationToken).ConfigureAwait(false);
        var matcher = new Matcher(
            workspace.Roots.Single(root =>
                    root.Id.Equals(directory.RootId))
                .PathSemantics.CaseSensitive
                ? StringComparison.Ordinal
                : StringComparison.OrdinalIgnoreCase);
        matcher.AddInclude(marker);
        return listing.Entries.Any(entry =>
        {
            int separator = entry.Path.RelativePath.LastIndexOf('/');
            string leaf = entry.Path.RelativePath[
                (separator + 1)..];
            return matcher.Match(leaf).HasMatches;
        });
    }

    public static EnvironmentPath? Parent(EnvironmentPath path)
    {
        if (path.RelativePath.Length == 0)
        {
            return null;
        }
        int separator = path.RelativePath.LastIndexOf('/');
        return new EnvironmentPath(
            path.RootId,
            separator < 0
                ? string.Empty
                : path.RelativePath[..separator]);
    }

    public static string ToExecutionPath(
        RuntimeWorkspaceBinding workspace,
        EnvironmentPath path) =>
        workspace.Paths.ToExecutionPath(path).Value;
}

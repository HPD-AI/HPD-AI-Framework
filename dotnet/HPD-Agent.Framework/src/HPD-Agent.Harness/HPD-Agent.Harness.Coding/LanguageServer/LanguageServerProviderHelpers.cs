namespace HPDOS.ToolHarnesses.Middleware;

using System.Text.Json.Nodes;
using HPD.Agent.ToolHarness.Coding;
using HPD.Environment.Contracts;
using HPD.Agent.Middleware;

public sealed class StaticCommandLanguageServerProvider(
    IReadOnlyList<string> markers,
    string executable,
    IReadOnlyList<string>? arguments = null,
    IReadOnlyList<string>? excludeMarkers = null,
    IReadOnlyDictionary<string, string>? environment = null,
    string? settings = null,
    LanguageServerTraits traits = LanguageServerTraits.None) : ILanguageServerProvider
{
    private readonly IReadOnlyList<string> _markers = markers;
    private readonly IReadOnlyList<string> _excludeMarkers = excludeMarkers ?? [];

    public string ConfigurationIdentity => string.Join("|", new[]
    {
        Encode(_markers),
        Encode([executable]),
        Encode(arguments ?? []),
        Encode(excludeMarkers ?? []),
        Encode((environment ?? new Dictionary<string, string>())
            .OrderBy(static pair => pair.Key, StringComparer.Ordinal)
            .Select(static pair => $"{pair.Key.Length}:{pair.Key}{pair.Value.Length}:{pair.Value}")),
        Encode([settings ?? string.Empty]),
        traits.ToString()
    });

    public async ValueTask<string?> ResolveRootAsync(
        LanguageServerRootContext context,
        CancellationToken cancellationToken = default)
    {
        EnvironmentPath start =
            await LanguageServerWorkspaceAccess.ResolveAsync(
                context.Workspace,
                context.Path,
                cancellationToken).ConfigureAwait(false) ??
            throw new InvalidOperationException(
                "The language-server document is outside the session workspace.");
        EnvironmentFileInfo info =
            await context.Workspace.Files.GetInfoAsync(
                start,
                cancellationToken).ConfigureAwait(false) ??
            throw new InvalidOperationException(
                "The language-server document disappeared.");
        EnvironmentPath? directory = info.Kind ==
            EnvironmentEntryKind.Directory
                ? start
                : LanguageServerWorkspaceAccess.Parent(start);
        EnvironmentPath workspaceRoot =
            HPD.Agent.ToolHarness.Coding.CodingWorkspacePathAccess.Resolve(
                context.Workspace,
                context.WorkspaceRoot);

        while (directory is { } current)
        {
            foreach (string marker in _excludeMarkers)
            {
                if (await LanguageServerWorkspaceAccess
                        .MarkerExistsAsync(
                            context.Workspace,
                            current,
                            marker,
                            cancellationToken)
                        .ConfigureAwait(false))
                {
                    return null;
                }
            }
            foreach (string marker in _markers)
            {
                if (await LanguageServerWorkspaceAccess
                        .MarkerExistsAsync(
                            context.Workspace,
                            current,
                            marker,
                            cancellationToken)
                        .ConfigureAwait(false))
                {
                    return LanguageServerWorkspaceAccess
                        .ToExecutionPath(
                            context.Workspace,
                            current);
                }
            }
            if (current.Equals(workspaceRoot))
            {
                break;
            }
            directory = LanguageServerWorkspaceAccess.Parent(current);
        }

        return _markers.Count == 0
            ? LanguageServerWorkspaceAccess.ToExecutionPath(
                context.Workspace,
                workspaceRoot)
            : null;
    }

    public async ValueTask<LanguageServerLaunchDescriptor?> ResolveLaunchAsync(
        LanguageServerLaunchContext context,
        CancellationToken cancellationToken = default)
    {
        var resolved = await context.ToolResolver
            .FindExecutableAsync(executable, context.Root, cancellationToken)
            .ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(resolved))
            return null;

        return new LanguageServerLaunchDescriptor
        {
            FileName = resolved,
            Arguments = arguments ?? [],
            Environment = environment ?? new Dictionary<string, string>(StringComparer.Ordinal),
            WorkingDirectory = context.Root,
            Traits = traits
        };
    }

    public ValueTask<LanguageServerInitialization> CreateInitializationAsync(
        LanguageServerInitializationContext context,
        CancellationToken cancellationToken = default)
        => ValueTask.FromResult(new LanguageServerInitialization
        {
            WorkspaceConfiguration = settings is null
                ? new Dictionary<string, object?>(StringComparer.Ordinal)
                : JsonNode.Parse(settings)!.AsObject()
                    .Where(section => !context.Options.WorkspaceConfiguration.ContainsKey(section.Key))
                    .ToDictionary(static section => section.Key, static section => (object?)section.Value, StringComparer.Ordinal)
        });

    private static string Encode(IEnumerable<string> values) =>
        string.Concat(values.Select(static value => $"{value.Length}:{value}"));
}

/// <summary>Finds what a language server is started with where the agent works: the project's own first, then on the <c>PATH</c>.</summary>
public sealed class EnvironmentLanguageServerToolResolver(
    RuntimeProcessExecutionBinding processExecution,
    RuntimeWorkspaceBinding workspace) : ILanguageServerToolResolver
{
    /// <inheritdoc />
    public async ValueTask<string?> FindExecutableAsync(
        string name,
        string root,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (Path.IsPathRooted(name) ||
            name.Contains('/') ||
            name.Contains('\\'))
        {
            EnvironmentPath executable =
                LanguageServerWorkspaceAccess.ResolvePath(
                    workspace,
                    name);
            return await workspace.Files.GetInfoAsync(
                    executable,
                    cancellationToken).ConfigureAwait(false) is
                { Kind: EnvironmentEntryKind.File }
                    ? workspace.Paths.ToExecutionPath(executable).Value
                    : null;
        }

        return (await EnvironmentPrograms.FindAsync(processExecution, workspace, [name], root, onPath: true, cancellationToken)
            .ConfigureAwait(false)).FirstOrDefault();
    }

    /// <inheritdoc />
    public async ValueTask<string?> FindNodeModuleAsync(
        string modulePath,
        string root,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modulePath);
        EnvironmentPath start =
            await LanguageServerWorkspaceAccess.ResolveDirectoryAsync(
                workspace,
                root,
                cancellationToken).ConfigureAwait(false);
        while (true)
        {
            EnvironmentPath candidate =
                LanguageServerWorkspaceAccess
                    .ResolveRelative(
                        workspace,
                        start,
                        "node_modules/" +
                            modulePath.Replace('\\', '/'));
            if (await workspace.Files.GetInfoAsync(
                    candidate,
                    cancellationToken).ConfigureAwait(false) is not null)
            {
                return workspace.Paths.ToExecutionPath(candidate).Value;
            }
            EnvironmentPath? parent =
                LanguageServerWorkspaceAccess.Parent(start);
            if (parent is null)
            {
                return null;
            }
            start = parent.Value;
        }
    }

    /// <inheritdoc />
    public async ValueTask<string?> FindLocalBinAsync(
        string name,
        string root,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return (await EnvironmentPrograms.FindAsync(processExecution, workspace, [name], root, onPath: false, cancellationToken)
            .ConfigureAwait(false)).FirstOrDefault();
    }
}

/// <summary>Notes what a language server's start asked for and did not get, to say it in words.</summary>
/// <param name="hidden">Where a program is that could not be found, when it is only out of sight.</param>
internal sealed class MissingToolNotes(ILanguageServerToolResolver tools, Func<string, string?>? hidden = null) : ILanguageServerToolResolver
{
    private readonly List<string> _missing = [];

    /// <summary>What was missing, as one sentence.</summary>
    internal string Explain() => _missing.Count == 0
        ? "It has nothing to start with in this project."
        : string.Join(" ", _missing.Distinct(StringComparer.Ordinal));

    public async ValueTask<string?> FindExecutableAsync(string name, string root, CancellationToken cancellationToken = default) =>
        Note(await tools.FindExecutableAsync(name, root, cancellationToken).ConfigureAwait(false),
            hidden?.Invoke(name) is { } path
                ? EnvironmentPrograms.Hidden(path)
                : $"'{name}' is neither in the project ({EnvironmentPrograms.Places}) nor on the PATH.");

    public async ValueTask<string?> FindNodeModuleAsync(string modulePath, string root, CancellationToken cancellationToken = default) =>
        Note(await tools.FindNodeModuleAsync(modulePath, root, cancellationToken).ConfigureAwait(false),
            $"The project does not have the package '{string.Join('/', modulePath.Split('/').Take(modulePath[0] == '@' ? 2 : 1))}' in node_modules.");

    public async ValueTask<string?> FindLocalBinAsync(string name, string root, CancellationToken cancellationToken = default) =>
        Note(await tools.FindLocalBinAsync(name, root, cancellationToken).ConfigureAwait(false),
            $"'{name}' is not in the project ({EnvironmentPrograms.Places}).");

    private string? Note(string? found, string missing)
    {
        if (string.IsNullOrWhiteSpace(found))
            _missing.Add(missing);
        return found;
    }
}

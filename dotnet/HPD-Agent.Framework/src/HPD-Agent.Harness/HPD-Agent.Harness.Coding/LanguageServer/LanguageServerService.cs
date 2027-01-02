using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using HPD.Agent.Middleware;
using HPD.Agent.ToolHarness.Coding;
using HPD.Environment.Contracts;
using HPDOS.ToolHarnesses.Middleware.Generated;

namespace HPDOS.ToolHarnesses.Middleware;

public sealed class LanguageServerService : ILanguageServerService
{
    private readonly LanguageServerOptions _options;
    private readonly IReadOnlyList<ILanguageServerRegistryProvider> _registryProviders;
    private readonly ILanguageServerToolResolver? _toolResolver;
    private ILanguageServerToolResolver? _environmentToolResolver;
    private readonly ConcurrentDictionary<string, ClientSession> _clients = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Task<ClientSession?>> _startupTasks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, LanguageServerStatus> _starting = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, LanguageServerUnavailableServer> _unavailable = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _bindingLock = new(1, 1);
    private RuntimeProcessExecutionBinding? _processExecution;
    private RuntimeWorkspaceBinding? _workspace;

    public LanguageServerService()
        : this(new LanguageServerOptions())
    {
    }

    public LanguageServerService(
        LanguageServerOptions options,
        IEnumerable<ILanguageServerRegistryProvider>? registryProviders = null,
        ILanguageServerToolResolver? toolResolver = null)
    {
        _options = options;
        _registryProviders = registryProviders?.Concat([new GeneratedLanguageServerRegistryProvider()]).ToArray()
            ?? [new GeneratedLanguageServerRegistryProvider()];
        _toolResolver = toolResolver;
    }

    /// <inheritdoc />
    public async ValueTask ConfigureRuntimeAsync(
        RuntimeProcessExecutionBinding processExecution,
        RuntimeWorkspaceBinding workspace,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(processExecution);
        ArgumentNullException.ThrowIfNull(workspace);
        await _bindingLock.WaitAsync(cancellationToken)
            .ConfigureAwait(false);
        try
        {
            bool changed =
                _processExecution?.EnvironmentRevision !=
                    processExecution.EnvironmentRevision ||
                !_processExecution.ExecutionTarget.Equals(
                    processExecution.ExecutionTarget) ||
                !string.Equals(
                    _workspace?.Content.Value,
                    workspace.Content.Value,
                    StringComparison.Ordinal);
            _processExecution = processExecution;
            _workspace = workspace;
            _environmentToolResolver = new EnvironmentLanguageServerToolResolver(
                processExecution,
                workspace);
            if (!changed)
            {
                return;
            }
            foreach (ClientSession client in _clients.Values)
            {
                await client.Client.DisposeAsync()
                    .ConfigureAwait(false);
            }
            _clients.Clear();
            _startupTasks.Clear();
            _unavailable.Clear();
        }
        finally
        {
            _bindingLock.Release();
        }
    }

    public ValueTask<IReadOnlyList<LanguageServerStatus>> GetStatusAsync(
        CancellationToken cancellationToken = default)
    {
        var statuses = new List<LanguageServerStatus>();
        statuses.AddRange(_starting.Values);
        foreach (var client in _clients.Values)
        {
            statuses.Add(new LanguageServerStatus
            {
                ServerId = client.Definition.Id,
                Root = client.Root,
                Status = client.Client.IsRunning ? LanguageServerStatusKind.Running : LanguageServerStatusKind.Stopped
            });
        }

        foreach (var unavailable in _unavailable.Values)
        {
            statuses.Add(new LanguageServerStatus
            {
                ServerId = unavailable.ServerId,
                Root = unavailable.Root,
                Status = LanguageServerStatusKind.Unavailable,
                Message = unavailable.Reason
            });
        }

        return ValueTask.FromResult<IReadOnlyList<LanguageServerStatus>>(statuses);
    }

    public async ValueTask<bool> HasServerForFileAsync(
        string path,
        CancellationToken cancellationToken = default)
        => (await ResolveDocumentAsync(path, cancellationToken).ConfigureAwait(false)).HasServers;

    public async ValueTask<LanguageServerDocumentResolution> ResolveDocumentAsync(
        string path,
        CancellationToken cancellationToken = default)
    {
        var candidates = await ResolveCandidatesAsync(path, cancellationToken).ConfigureAwait(false);
        if (candidates.Count == 0)
        {
            var normalizedPath = NormalizePath(path);
            return new LanguageServerDocumentResolution
            {
                Path = normalizedPath,
                Uri = ExecutionPaths.ToUri(normalizedPath)
            };
        }

        return new LanguageServerDocumentResolution
        {
            Path = candidates[0].Path,
            Uri = candidates[0].Uri,
            Servers = candidates.Select(candidate => new LanguageServerResolvedServer
            {
                ServerId = candidate.Definition.Id,
                Root = candidate.Root,
                LanguageId = candidate.LanguageId,
                ConfigVersion = _options.ConfigVersion
            }).ToArray()
        };
    }

    public async ValueTask<LanguageServerOpenResult> OpenDocumentAsync(
        LanguageServerDocumentOpenRequest request,
        CancellationToken cancellationToken = default)
    {
        var opened = false;
        var diagnostics = new List<LanguageServerDiagnosticSet>();
        var positionEncoding = request.PositionEncoding;

        await WithServersAsync(request.Path, async session =>
        {
            positionEncoding = session.Client.Capabilities.PositionEncoding;
            if (session.OpenDocuments.TryGetValue(request.Uri, out var existing) &&
                existing.LanguageId == request.LanguageId)
            {
                diagnostics.AddRange(session.Client.CurrentDiagnostics.Where(set => set.Path == request.Path));
                opened = true;
                return;
            }

            if (session.OpenDocuments.TryRemove(request.Uri, out existing))
            {
                await session.Client.DidCloseAsync(
                    new LanguageServerDocumentCloseRequest { Path = request.Path, Uri = request.Uri },
                    cancellationToken).ConfigureAwait(false);
            }

            var document = new OpenDocumentState(request.LanguageId, request.Version, request.Text);
            await session.Client.DidOpenAsync(
                request with { PositionEncoding = positionEncoding, LanguageId = GetLanguageId(session.Definition, Path.GetExtension(request.Path)) },
                cancellationToken).ConfigureAwait(false);
            session.OpenDocuments[request.Uri] = document;
            opened = true;
            diagnostics.AddRange(session.Client.CurrentDiagnostics.Where(set => set.Path == request.Path));
        }, cancellationToken).ConfigureAwait(false);

        return new LanguageServerOpenResult
        {
            Path = request.Path,
            Uri = request.Uri,
            LanguageId = request.LanguageId,
            Version = request.Version,
            Opened = opened,
            PositionEncoding = positionEncoding,
            Diagnostics = diagnostics
        };
    }

    public async ValueTask<LanguageServerChangeResult> ChangeDocumentAsync(
        LanguageServerDocumentChangeRequest request,
        CancellationToken cancellationToken = default)
    {
        var diagnostics = new List<LanguageServerDiagnosticSet>();

        await WithServersAsync(request.Path, async session =>
        {
            // One that was started after the file was opened, such as again, has not seen it.
            if (!session.OpenDocuments.TryGetValue(request.Uri, out var existing))
            {
                await session.Client.DidOpenAsync(
                    new LanguageServerDocumentOpenRequest
                    {
                        Path = request.Path,
                        Uri = request.Uri,
                        LanguageId = GetLanguageId(session.Definition, Path.GetExtension(request.Path)),
                        Text = request.Text,
                        Version = request.Version,
                        PositionEncoding = session.Client.Capabilities.PositionEncoding
                    },
                    cancellationToken).ConfigureAwait(false);
                session.OpenDocuments[request.Uri] = new OpenDocumentState(request.LanguageId, request.Version, request.Text);
                return;
            }

            await session.Client.DidChangeAsync(request, existing.Text, cancellationToken).ConfigureAwait(false);
            session.OpenDocuments[request.Uri] = existing with
            {
                Version = request.Version,
                Text = request.Text
            };
            diagnostics.AddRange(session.Client.CurrentDiagnostics.Where(set => set.Path == request.Path));
        }, cancellationToken).ConfigureAwait(false);

        return new LanguageServerChangeResult
        {
            Path = request.Path,
            Version = request.Version,
            Diagnostics = diagnostics
        };
    }

    public async ValueTask SaveDocumentAsync(
        LanguageServerDocumentSaveRequest request,
        CancellationToken cancellationToken = default)
    {
        await WithServersAsync(request.Path, async session =>
        {
            if (session.OpenDocuments.ContainsKey(request.Uri))
                await session.Client.DidSaveAsync(request, cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask CloseDocumentAsync(
        LanguageServerDocumentCloseRequest request,
        CancellationToken cancellationToken = default)
    {
        await WithServersAsync(request.Path, async session =>
        {
            if (session.OpenDocuments.TryRemove(request.Uri, out _))
                await session.Client.DidCloseAsync(request, cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask NotifyWatchedFileChangedAsync(
        LanguageServerWatchedFileChangeRequest request,
        CancellationToken cancellationToken = default)
    {
        await WithServersAsync(
            request.Path,
            session => session.Client.WantsOnlyTheText && request.Kind == LanguageServerWatchedFileChangeKind.Changed && session.OpenDocuments.ContainsKey(request.Uri)
                ? ValueTask.CompletedTask
                : session.Client.DidChangeWatchedFilesAsync(request, cancellationToken),
            cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<IReadOnlyList<LanguageServerDiagnosticSet>> GetDiagnosticsAsync(
        LanguageServerDiagnosticRequest request,
        CancellationToken cancellationToken = default)
    {
        var diagnostics = new List<LanguageServerDiagnosticSet>();
        var silent = await WithServersAsync(request.Path, async session =>
        {
            var pulled = await session.Client.PullDiagnosticsAsync(request, cancellationToken).ConfigureAwait(false);
            diagnostics.AddRange(pulled.Where(set => set.Path == request.Path).Select(set => set with { Trouble = session.Client.Trouble }));
        }, cancellationToken).ConfigureAwait(false);
        diagnostics.AddRange(silent.Select(session => new LanguageServerDiagnosticSet
        {
            Path = request.Path,
            ServerId = session.Definition.Id,
            Source = LanguageServerDiagnosticSource.DocumentPull,
            ReceivedAt = DateTimeOffset.UtcNow,
            Partial = true,
            Trouble = session.Client.Trouble
        }));

        return diagnostics;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var client in _clients.Values)
            await client.Client.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Asks each server of the file. What goes wrong with a server is not the tool call's fault and does not fail it.
    /// </summary>
    /// <returns>The servers that run and did not do it. One that ended is recorded as unavailable instead.</returns>
    private async ValueTask<IReadOnlyList<ClientSession>> WithServersAsync(
        string path,
        Func<ClientSession, ValueTask> use,
        CancellationToken cancellationToken)
    {
        var failed = new List<ClientSession>();
        foreach (var session in await EnsureClientsForDocumentAsync(path, cancellationToken).ConfigureAwait(false))
        {
            try
            {
                await use(session).ConfigureAwait(false);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested &&
                exception is IOException or InvalidOperationException or NotSupportedException or TimeoutException or OperationCanceledException)
            {
                if (session.Client.Ended is { } ended)
                    await DropAsync(session, ended).ConfigureAwait(false);
                else
                    failed.Add(session);
            }
        }
        return failed;
    }

    /// <summary>Lets go of a server that ended. It is started again after a while and not at once: it may end every time.</summary>
    private async ValueTask DropAsync(ClientSession session, string reason)
    {
        if (!_clients.TryRemove(new KeyValuePair<string, ClientSession>(CreateClientKey(session.Definition.Id, session.Root), session)))
            return;
        RecordUnavailable(session.Definition.Id, session.Root, reason, again: true);
        await session.Client.DisposeAsync().ConfigureAwait(false);
    }

    private async ValueTask<IReadOnlyList<ClientSession>> EnsureClientsForDocumentAsync(
        string path,
        CancellationToken cancellationToken)
    {
        var candidates = await ResolveCandidatesAsync(path, cancellationToken).ConfigureAwait(false);
        var sessions = new List<ClientSession>();
        foreach (var candidate in candidates)
        {
            var session = await EnsureClientAsync(candidate, cancellationToken).ConfigureAwait(false);
            if (session is not null)
                sessions.Add(session);
        }

        return sessions;
    }

    private async Task<ClientSession?> EnsureClientAsync(
        ResolvedLanguageServerCandidate candidate,
        CancellationToken cancellationToken)
    {
        var key = CreateClientKey(candidate.Definition.Id, candidate.Root);
        var unavailableKey = CreateUnavailableKey(candidate.Definition.Id, candidate.Root);
        if (_clients.TryGetValue(key, out var existing))
        {
            if (existing.Client.Ended is not { } ended)
                return existing;
            await DropAsync(existing, ended).ConfigureAwait(false);
        }

        if (_unavailable.TryGetValue(unavailableKey, out var unavailable) &&
            (!unavailable.TryAgain || DateTimeOffset.UtcNow - unavailable.LastAttemptedAt < LookAgainAfter))
            return null;

        var startup = _startupTasks.GetOrAdd(key, _ => StartClientAsync(candidate, key, unavailableKey, cancellationToken));
        try
        {
            return await startup.ConfigureAwait(false);
        }
        finally
        {
            _startupTasks.TryRemove(key, out _);
        }
    }

    private async Task<ClientSession?> StartClientAsync(
        ResolvedLanguageServerCandidate candidate,
        string key,
        string unavailableKey,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        _starting[key] = new LanguageServerStatus
        {
            ServerId = candidate.Definition.Id,
            Root = candidate.Root,
            Status = LanguageServerStatusKind.Starting
        };
        try
        {
            var tools = new MissingToolNotes(_toolResolver ?? _environmentToolResolver ??
                throw new InvalidOperationException("Language services require a process execution binding."),
                name => EnvironmentPrograms.HiddenFrom(_processExecution, [name]));
            var launch = await candidate.Definition.Provider.ResolveLaunchAsync(
                new LanguageServerLaunchContext
                {
                    Root = candidate.Root,
                    WorkspaceRoot = candidate.WorkspaceRoot,
                    Workspace = _workspace ??
                        throw new InvalidOperationException(
                            "Language services require a workspace binding."),
                    Definition = candidate.Definition,
                    Options = _options,
                    ToolResolver = tools
                },
                cancellationToken).ConfigureAwait(false);

            if (launch is null)
            {
                RecordUnavailable(candidate.Definition.Id, candidate.Root, tools.Explain(), again: true);
                return null;
            }
            if (launch.Traits.HasFlag(LanguageServerTraits.NeedsUnixSockets) && _processExecution is { } processes &&
                await EnvironmentPrograms.AreUnixSocketsForbiddenAsync(processes, candidate.Root, "/tmp", cancellationToken).ConfigureAwait(false))
            {
                RecordUnavailable(candidate.Definition.Id, candidate.Root, "It needs Unix sockets, which programs may not use here.");
                return null;
            }
            if (launch.Traits.HasFlag(LanguageServerTraits.NeedsUnixSockets) && _processExecution is { } isolated && EnvironmentPrograms.ArePipesForbidden(isolated))
            {
                RecordUnavailable(candidate.Definition.Id, candidate.Root, "It makes named pipes, which programs may not do in a sandbox on Windows. It needs a container.");
                return null;
            }
            if (launch.Traits.HasFlag(LanguageServerTraits.StartsProgramsFromNode) && _processExecution is { } places &&
                await EnvironmentPrograms.FindHangingNodeAsync(places, launch.WorkingDirectory ?? candidate.Root, launch.Environment, cancellationToken).ConfigureAwait(false) is { } node)
            {
                RecordUnavailable(candidate.Definition.Id, candidate.Root,
                    $"It runs on Node, and Node {node} hangs in a sandbox on Windows when it starts a program. Node 27 does not, and in a container none does.");
                return null;
            }

            var initialization = await candidate.Definition.Provider.CreateInitializationAsync(
                new LanguageServerInitializationContext
                {
                    Root = candidate.Root,
                    WorkspaceRoot = candidate.WorkspaceRoot,
                    Workspace = _workspace ??
                        throw new InvalidOperationException(
                            "Language services require a workspace binding."),
                    Definition = candidate.Definition,
                    Options = _options,
                    ToolResolver = tools
                },
                cancellationToken).ConfigureAwait(false);

            if (candidate.Definition.LanguageIds.Values.Contains("python", StringComparer.Ordinal))
                (launch, initialization) = await InPythonEnvironmentAsync(candidate.Root, launch, initialization, cancellationToken).ConfigureAwait(false);

            if (initialization.InitializationOptions.Count > 0)
                launch = launch with { InitializationOptions = MergeInitializationOptions(launch, initialization) };

            var client = new LanguageServerProtocolClient(
                candidate.Definition.Id,
                candidate.Root,
                launch,
                _options,
                initialization,
                _processExecution,
                _workspace);
            try
            {
                await client.StartAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await client.DisposeAsync().ConfigureAwait(false);
                throw;
            }
            var session = new ClientSession(candidate.Definition, candidate.Root, client);
            _clients[key] = session;
            _unavailable.TryRemove(unavailableKey, out _);
            stopwatch.Stop();
            return session;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException or TimeoutException or OperationCanceledException)
        {
            RecordUnavailable(candidate.Definition.Id, candidate.Root, ex.Message);
            return null;
        }
        finally
        {
            _starting.TryRemove(key, out _);
        }
    }

    /// <summary>How long a server that was not found is left alone. It may be installed meanwhile, also by the agent.</summary>
    internal TimeSpan LookAgainAfter { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Has a Python server work with the project's virtual environment, so that it finds the packages installed there. Some take it from the
    /// variable an activated environment sets, the others ask for the interpreter. What the developer configured stays.
    /// </summary>
    private async ValueTask<(LanguageServerLaunchDescriptor, LanguageServerInitialization)> InPythonEnvironmentAsync(
        string root,
        LanguageServerLaunchDescriptor launch,
        LanguageServerInitialization initialization,
        CancellationToken cancellationToken)
    {
        if (_processExecution is null || _workspace is null ||
            await EnvironmentPrograms.FindPythonEnvironmentAsync(_processExecution, _workspace, root, cancellationToken).ConfigureAwait(false) is not { } python)
            return (launch, initialization);

        var variables = new Dictionary<string, string>(launch.Environment, StringComparer.Ordinal);
        variables.TryAdd("VIRTUAL_ENV", python.Directory);
        var configuration = new Dictionary<string, object?>(initialization.WorkspaceConfiguration, StringComparer.Ordinal);
        if (!configuration.ContainsKey("python"))
        {
            var section = new Dictionary<string, object?>(StringComparer.Ordinal);
            if (_options.WorkspaceConfiguration.TryGetValue("python", out var configured))
            {
                if (configured is not JsonElement { ValueKind: JsonValueKind.Object } values)
                    return (launch with { Environment = variables }, initialization);
                foreach (var property in values.EnumerateObject())
                    section[property.Name] = property.Value;
            }
            section.TryAdd("pythonPath", python.Python);
            configuration["python"] = section;
        }
        return (launch with { Environment = variables }, initialization with { WorkspaceConfiguration = configuration });
    }

    private void RecordUnavailable(string serverId, string root, string reason, bool again = false)
    {
        _unavailable[CreateUnavailableKey(serverId, root)] = new LanguageServerUnavailableServer
        {
            ServerId = serverId,
            Root = root,
            ConfigVersion = _options.ConfigVersion,
            Reason = reason,
            TryAgain = again,
            LastAttemptedAt = DateTimeOffset.UtcNow
        };
    }

    private async ValueTask<IReadOnlyList<ResolvedLanguageServerCandidate>> ResolveCandidatesAsync(
        string path,
        CancellationToken cancellationToken)
    {
        var normalizedPath = NormalizePath(path);
        var uri = ExecutionPaths.ToUri(normalizedPath);
        if (!_options.Enabled)
            return [];

        var extension = Path.GetExtension(normalizedPath);
        if (string.IsNullOrEmpty(extension))
            return [];

        var workspaceRoot = ResolveWorkspaceRoot(normalizedPath);
        if (!IsInsideWorkspace(normalizedPath, workspaceRoot))
            return [];

        var resolved = new List<ResolvedLanguageServerCandidate>();
        var resolvedKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var definition in EnumerateDefinitions())
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!IsEnabled(definition) || !MatchesExtension(definition, extension))
                continue;

            var root = await definition.Provider.ResolveRootAsync(
                new LanguageServerRootContext
                {
                    Path = normalizedPath,
                    WorkspaceRoot = workspaceRoot,
                    Workspace = _workspace ??
                        throw new InvalidOperationException(
                            "Language services require a workspace binding."),
                    Definition = definition,
                    Options = _options
                },
                cancellationToken).ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(root) || !IsInsideWorkspace(root, workspaceRoot))
                continue;

            var normalizedRoot = ExecutionPaths.Full(root);
            var key = CreateClientKey(definition.Id, normalizedRoot);
            if (!resolvedKeys.Add(key))
                continue;

            resolved.Add(new ResolvedLanguageServerCandidate(
                normalizedPath,
                uri,
                definition,
                workspaceRoot,
                normalizedRoot,
                GetLanguageId(definition, extension)));
        }

        return resolved;
    }

    private IEnumerable<LanguageServerDefinition> EnumerateDefinitions()
    {
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var server in _options.Servers)
        {
            if (seenIds.Add(server.Id))
                yield return server;
        }

        foreach (var provider in _registryProviders)
        {
            foreach (var server in provider.GetAll())
            {
                if (seenIds.Add(server.Id))
                    yield return server;
            }
        }

    }

    private string NormalizePath(string path)
    {
        if (_workspace is not null)
        {
            EnvironmentPath logical =
                CodingWorkspacePathAccess.Resolve(
                    _workspace,
                    path);
            return ExecutionPaths.Full(_workspace.Paths
                .ToExecutionPath(logical)
                .Value);
        }
        throw new InvalidOperationException(
            "Language services require a configured workspace binding.");
    }

    private bool IsEnabled(LanguageServerDefinition definition)
    {
        if (_options.DisabledServers.Contains(definition.Id))
            return false;

        if (!definition.EnabledByDefault && !_options.EnabledServers.Contains(definition.Id))
            return false;

        return !definition.Experimental || _options.EnabledExperimentalServers.Contains(definition.Id);
    }

    private static bool MatchesExtension(LanguageServerDefinition definition, string extension)
        => definition.Extensions.Any(candidate => string.Equals(candidate, extension, StringComparison.OrdinalIgnoreCase));

    private static string GetLanguageId(LanguageServerDefinition definition, string extension)
    {
        foreach (var pair in definition.LanguageIds)
        {
            if (string.Equals(pair.Key, extension, StringComparison.OrdinalIgnoreCase))
                return pair.Value;
        }

        return extension.TrimStart('.').ToLowerInvariant();
    }

    private string ResolveWorkspaceRoot(string normalizedPath)
    {
        RuntimeWorkspaceBinding workspace =
            _workspace ??
            throw new InvalidOperationException(
                "Language services require a workspace binding.");
        EnvironmentPath logicalPath =
            workspace.Paths.TryFromExecutionPath(
                new EnvironmentExecutionPath(normalizedPath)) ??
            throw new UnauthorizedAccessException(
                "The language-server document is outside the session workspace.");
        foreach (var workspaceFolder in _options.WorkspaceFolders)
        {
            if (string.IsNullOrWhiteSpace(workspaceFolder))
                continue;

            EnvironmentPath folder =
                CodingWorkspacePathAccess.Resolve(
                    workspace,
                    workspaceFolder);
            if (folder.RootId.Equals(logicalPath.RootId) &&
                (folder.RelativePath.Length == 0 ||
                 string.Equals(
                     folder.RelativePath,
                     logicalPath.RelativePath,
                     StringComparison.Ordinal) ||
                 logicalPath.RelativePath.StartsWith(
                     folder.RelativePath.TrimEnd('/') + "/",
                     StringComparison.Ordinal)))
            {
                return workspace.Paths.ToExecutionPath(folder).Value;
            }
        }

        return workspace.Paths.ToExecutionPath(
            workspace.WorkingDirectory).Value;
    }

    private static bool IsInsideWorkspace(string path, string workspaceRoot)
    {
        var relative = ExecutionPaths.Relative(workspaceRoot, path);
        return relative == "." || (!relative.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(relative));
    }

    private static string CreateClientKey(string serverId, string root)
        => $"{serverId}\u001f{root}";

    private string CreateUnavailableKey(string serverId, string root)
        => $"{serverId}\u001f{root}\u001f{_options.ConfigVersion}";

    private static IReadOnlyDictionary<string, object?> MergeInitializationOptions(
        LanguageServerLaunchDescriptor launch,
        LanguageServerInitialization initialization)
    {
        var merged = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var pair in launch.InitializationOptions)
            merged[pair.Key] = pair.Value;

        foreach (var pair in initialization.InitializationOptions)
            merged[pair.Key] = pair.Value;

        return merged;
    }

    private sealed record ResolvedLanguageServerCandidate(
        string Path,
        string Uri,
        LanguageServerDefinition Definition,
        string WorkspaceRoot,
        string Root,
        string LanguageId);

    private sealed record OpenDocumentState(string LanguageId, int Version, string Text);

    private sealed record ClientSession(
        LanguageServerDefinition Definition,
        string Root,
        LanguageServerProtocolClient Client)
    {
        public ConcurrentDictionary<string, OpenDocumentState> OpenDocuments { get; } = new(StringComparer.Ordinal);
    }
}

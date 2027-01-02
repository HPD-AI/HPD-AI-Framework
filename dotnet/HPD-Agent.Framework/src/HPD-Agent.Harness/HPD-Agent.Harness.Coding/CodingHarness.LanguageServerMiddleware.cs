using System.Security.Cryptography;
using System.Text;
using HPD.Agent;
using HPD.Agent.Middleware;
using HPD.Agent.ToolHarness.Coding;
using HPD.Environment.Contracts;
using Microsoft.Extensions.AI;

namespace HPDOS.ToolHarnesses.Middleware;

/// <summary>Coordinates Coding ToolHarness file operations with an Agent-owned workspace language-server service.</summary>
public sealed class CodingLanguageServerMiddleware : IToolHarnessMiddleware, IAsyncDisposable
{
    private const int MaxOpenDocumentBytes = 1024 * 1024;
    private const int MaxDiagnosticSummariesPerEvent = 20;

    private static readonly HashSet<string> ObservedFunctionNames = new(StringComparer.Ordinal)
    {
        "ReadFile",
        "EditFile",
        "WriteFile"
    };

    private readonly IConfig<CodingHarnessConfig>? _config;
    private LanguageServerOptions? _options;
    private readonly ILanguageServerWorkspaceRegistry? _workspaceRegistry;
    private readonly object _leaseGate = new();
    private readonly LanguageServerDiagnosticFormatter _formatter;
    private ILanguageServerWorkspaceLease? _workspaceLease;
    private ILanguageServerService LanguageServerService => _workspaceLease!.Service;

    /// <summary>Creates execution-owned middleware for the resolved runtime workspace.</summary>
    /// <param name="workspaceRegistry">The registry owned by the built Agent.</param>
    /// <param name="config">The harness's configuration.</param>
    public CodingLanguageServerMiddleware(
        ILanguageServerWorkspaceRegistry workspaceRegistry,
        IConfig<CodingHarnessConfig> config)
    {
        _config = config;
        _workspaceRegistry = workspaceRegistry;
        _formatter = new LanguageServerDiagnosticFormatter();
    }

    internal static CodingLanguageServerMiddleware CreateForTesting(
        LanguageServerOptions options,
        ILanguageServerService service) => new(options, new BorrowedWorkspaceLease(service));

    internal CodingLanguageServerMiddleware(LanguageServerOptions options, ILanguageServerWorkspaceLease workspaceLease)
    {
        _options = options;
        _workspaceLease = workspaceLease;
        _formatter = new LanguageServerDiagnosticFormatter();
    }

    // An execution-owned instance sees one run, so its runtime options are resolved once from the first hook.
    private LanguageServerOptions Options => _options
        ?? throw new InvalidOperationException("Language-server options are resolved by the first hook of the execution.");

    private void EnsureOptions(IConfigContext context) => _options ??= _config!.For(context).LanguageServers.ToRuntime();

    private sealed class BorrowedWorkspaceLease(ILanguageServerService service) : ILanguageServerWorkspaceLease
    {
        public ILanguageServerService Service { get; } = service;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    public async Task BeforeFunctionAsync(
        BeforeFunctionContext context,
        CancellationToken cancellationToken)
    {
        EnsureOptions(context);
        if (!Options.Enabled || !IsObservedCodingFunction(context.ToolHarnessName, context.Function))
            return;

        if (_workspaceRegistry is { } registry)
        {
            if (!context.RuntimeCapabilities.TryGet<RuntimeProcessExecutionBinding>(out var process) ||
                !context.RuntimeCapabilities.TryGet<RuntimeWorkspaceBinding>(out var workspace))
                return;

            lock (_leaseGate)
            {
                _workspaceLease ??= registry.Acquire(
                    $"{process.BindingId:N}/{workspace.Content.Value}", Options);
            }
            await LanguageServerService.ConfigureRuntimeAsync(process, workspace, cancellationToken)
                .ConfigureAwait(false);
        }

        var path = TryGetPathArgument(context.Arguments);
        context.UpdateMiddlewareState<LanguageServerState>(state =>
        {
            var pendingOperations = state.PendingOperations
                .Where(operation => !string.Equals(operation.CallId, context.CallId, StringComparison.Ordinal))
                .Append(new LanguageServerPendingOperation
                {
                    CallId = context.CallId,
                    ToolName = context.Function!.Name,
                    Path = path,
                    ObservedAt = DateTimeOffset.UtcNow
                })
                .ToArray();

            return state with { PendingOperations = pendingOperations };
        });

        return;
    }

    public async Task<object?> WrapFunctionCallAsync(
        FunctionRequest request,
        Func<FunctionRequest, Task<object?>> handler,
        CancellationToken cancellationToken)
    {
        return await handler(request).ConfigureAwait(false);
    }

    public async Task AfterFunctionAsync(AfterFunctionContext context, CancellationToken cancellationToken)
    {
        EnsureOptions(context);
        if (!Options.Enabled || !context.IsSuccess || _workspaceLease is null)
            return;

        if (!context.ResultMetadata.TryGet<ReadFileSnapshot>(
                CodingToolMetadataKeys.ReadFileSnapshot,
                out var snapshot))
        {
            if (context.ResultMetadata.TryGet<CodingFileMutationSnapshot>(
                    CodingToolMetadataKeys.FileMutationSnapshot,
                    out var mutation))
            {
                await HandleFileMutationAsync(context, mutation, cancellationToken).ConfigureAwait(false);
            }

            return;
        }

        await OpenReadFileDocumentAsync(context, snapshot, cancellationToken).ConfigureAwait(false);
    }

    public Task AfterIterationAsync(AfterIterationContext context, CancellationToken cancellationToken)
    {
        EnsureOptions(context);
        if (!Options.Enabled)
            return Task.CompletedTask;

        context.UpdateMiddlewareState<LanguageServerState>(state =>
        {
            if (state.PendingOperations.Count == 0)
                return state;

            var completedCallIds = context.ToolResults
                .Select(result => result.CallId)
                .Where(callId => !string.IsNullOrWhiteSpace(callId))
                .ToHashSet(StringComparer.Ordinal);

            if (completedCallIds.Count == 0)
                return state;

            return state with
            {
                PendingOperations = state.PendingOperations
                    .Where(operation => !completedCallIds.Contains(operation.CallId))
                    .ToArray()
            };
        });

        return Task.CompletedTask;
    }

    public Task AfterMessageTurnAsync(AfterMessageTurnContext context, CancellationToken cancellationToken)
    {
        EnsureOptions(context);
        if (!Options.Enabled)
            return Task.CompletedTask;

        context.UpdateMiddlewareState<LanguageServerState>(state => state with
        {
            PendingOperations = []
        });

        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        if (_workspaceLease is { } lease)
            await lease.DisposeAsync().ConfigureAwait(false);
    }

    private async Task OpenReadFileDocumentAsync(
        AfterFunctionContext context,
        ReadFileSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        LanguageServerPathMap paths = MapPath(
            snapshot.Path,
            context.RuntimeCapabilities);
        var resolution = await LanguageServerService.ResolveDocumentAsync(
                paths.ExecutionPath,
                cancellationToken)
            .ConfigureAwait(false);
        if (!resolution.HasServers || resolution.PrimaryLanguageId is null)
            return;

        var text = await TryReadDocumentTextAsync(
                paths,
                cancellationToken)
            .ConfigureAwait(false);
        if (text == null)
            return;

        var existing = context.GetMiddlewareState<LanguageServerState>()?
            .DocumentsByPath
            .GetValueOrDefault(paths.LogicalPath);

        var languageId = resolution.PrimaryLanguageId;
        var uri = resolution.Uri;
        var version = existing?.LanguageId == languageId ? existing.Version : 0;

        var result = await LanguageServerService.OpenDocumentAsync(
            new LanguageServerDocumentOpenRequest
            {
                Path = resolution.Path,
                Uri = uri,
                LanguageId = languageId,
                Text = text,
                Version = version,
                PositionEncoding = existing?.PositionEncoding ?? "utf-16"
            },
            cancellationToken).ConfigureAwait(false);

        await RefreshUnavailableServersAsync(context, cancellationToken).ConfigureAwait(false);

        var diagnosticSets = result.Diagnostics
            .Select(set => set with
            {
                Path = paths.LogicalPath,
            })
            .ToArray();
        await context.PublishAsync(new LanguageServerDocumentOpenedEvent
        {
            SessionId = context.SessionId,
            ThreadId = context.ThreadId,
            Path = paths.LogicalPath,
            Uri = uri,
            LanguageId = languageId,
            DocumentVersion = result.Version
        }, cancellationToken).ConfigureAwait(false);

        context.UpdateMiddlewareState<LanguageServerState>(state =>
        {
            var documents = new Dictionary<string, LanguageServerDocumentSnapshot>(
                state.DocumentsByPath,
                StringComparer.Ordinal)
            {
                [paths.LogicalPath] = new LanguageServerDocumentSnapshot
                {
                    Path = paths.LogicalPath,
                    Uri = uri,
                    LanguageId = languageId,
                    Version = result.Version,
                    Opened = result.Opened,
                    PositionEncoding = result.PositionEncoding,
                    ContentHash = ComputeContentHash(text),
                    LastWriteTimeUtc = snapshot.LastWriteTimeUtc,
                    DirtySinceLastDiagnostics = diagnosticSets.Length == 0,
                    LastObservedAt = DateTimeOffset.UtcNow
                }
            };

            var diagnostics = new Dictionary<string, LanguageServerDiagnosticSet>(
                state.DiagnosticsByPath,
                StringComparer.Ordinal);

            foreach (var diagnosticSet in diagnosticSets)
                diagnostics[CreateDiagnosticStateKey(diagnosticSet)] = diagnosticSet;

            return state with
            {
                DocumentsByPath = documents,
                DiagnosticsByPath = diagnostics
            };
        });
    }

    private async Task HandleFileMutationAsync(
        AfterFunctionContext context,
        CodingFileMutationSnapshot mutation,
        CancellationToken cancellationToken)
    {
        LanguageServerPathMap paths = MapPath(
            mutation.Path,
            context.RuntimeCapabilities);
        var resolution = await LanguageServerService.ResolveDocumentAsync(
                paths.ExecutionPath,
                cancellationToken)
            .ConfigureAwait(false);
        if (!resolution.HasServers || resolution.PrimaryLanguageId is null)
            return;

        var existing = context.GetMiddlewareState<LanguageServerState>()?
            .DocumentsByPath
            .GetValueOrDefault(paths.LogicalPath);

        var languageId = resolution.PrimaryLanguageId;
        var uri = resolution.Uri;

        var watchedChangeKind = ToWatchedFileChangeKind(mutation.Kind);
        async ValueTask NotifyWatchedAsync()
        {
            await LanguageServerService.NotifyWatchedFileChangedAsync(
                new LanguageServerWatchedFileChangeRequest
                {
                    Path = resolution.Path,
                    Uri = uri,
                    Kind = watchedChangeKind
                },
                cancellationToken).ConfigureAwait(false);
            await context.PublishAsync(new LanguageServerWatchedFileChangedEvent
            {
                SessionId = context.SessionId,
                ThreadId = context.ThreadId,
                Path = paths.LogicalPath,
                Uri = uri,
                ChangeKind = watchedChangeKind
            }, cancellationToken).ConfigureAwait(false);
        }

        if (mutation.Kind == CodingFileMutationKind.Deleted)
        {
            await NotifyWatchedAsync().ConfigureAwait(false);
            if (existing is not null && existing.Opened)
            {
                await LanguageServerService.CloseDocumentAsync(
                    new LanguageServerDocumentCloseRequest
                    {
                        Path = resolution.Path,
                        Uri = uri
                    },
                    cancellationToken).ConfigureAwait(false);
                await context.PublishAsync(new LanguageServerDocumentClosedEvent
                {
                    SessionId = context.SessionId,
                    ThreadId = context.ThreadId,
                    Path = paths.LogicalPath,
                    Uri = uri
                }, cancellationToken).ConfigureAwait(false);
            }

            context.UpdateMiddlewareState<LanguageServerState>(state =>
            {
                var documents = new Dictionary<string, LanguageServerDocumentSnapshot>(
                    state.DocumentsByPath,
                    StringComparer.Ordinal);
                documents.Remove(paths.LogicalPath);

                var diagnostics = new Dictionary<string, LanguageServerDiagnosticSet>(
                    state.DiagnosticsByPath,
                    StringComparer.Ordinal);
                foreach (var key in diagnostics
                             .Where(pair => string.Equals(pair.Value.Path, paths.LogicalPath, StringComparison.Ordinal))
                             .Select(pair => pair.Key)
                             .ToArray())
                {
                    diagnostics.Remove(key);
                }

                return state with
                {
                    DocumentsByPath = documents,
                    DiagnosticsByPath = diagnostics
                };
            });

            return;
        }

        var text = mutation.Text ?? await TryReadDocumentTextAsync(
                paths,
                cancellationToken)
            .ConfigureAwait(false);
        if (text == null)
        {
            await NotifyWatchedAsync().ConfigureAwait(false);
            return;
        }

        var version = existing == null || existing.LanguageId != languageId
            ? 0
            : existing.Version + 1;

        var diagnosticStartedAt = DateTimeOffset.UtcNow;
        IReadOnlyList<LanguageServerDiagnosticSet> diagnostics;
        var opened = true;
        if (existing is null || !existing.Opened || existing.LanguageId != languageId)
        {
            var openResult = await LanguageServerService.OpenDocumentAsync(
                new LanguageServerDocumentOpenRequest
                {
                    Path = resolution.Path,
                    Uri = uri,
                    LanguageId = languageId,
                    Text = text,
                    Version = version,
                    PositionEncoding = existing?.PositionEncoding ?? "utf-16"
                },
                cancellationToken).ConfigureAwait(false);

            diagnostics = MapDiagnosticPaths(
                openResult.Diagnostics,
                paths);
            opened = openResult.Opened;
            await context.PublishAsync(new LanguageServerDocumentOpenedEvent
            {
                SessionId = context.SessionId,
                ThreadId = context.ThreadId,
                Path = paths.LogicalPath,
                Uri = uri,
                LanguageId = languageId,
                DocumentVersion = version
            }, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var changeResult = await LanguageServerService.ChangeDocumentAsync(
                new LanguageServerDocumentChangeRequest
                {
                    Path = resolution.Path,
                    Uri = uri,
                    LanguageId = languageId,
                    Text = text,
                    Version = version
                },
                cancellationToken).ConfigureAwait(false);

            diagnostics = MapDiagnosticPaths(
                changeResult.Diagnostics,
                paths);
            await context.PublishAsync(new LanguageServerDocumentChangedEvent
            {
                SessionId = context.SessionId,
                ThreadId = context.ThreadId,
                Path = paths.LogicalPath,
                Uri = uri,
                LanguageId = languageId,
                DocumentVersion = version
            }, cancellationToken).ConfigureAwait(false);
        }

        await LanguageServerService.SaveDocumentAsync(
            new LanguageServerDocumentSaveRequest
            {
                Path = resolution.Path,
                Uri = uri,
                Text = text
            },
            cancellationToken).ConfigureAwait(false);
        await context.PublishAsync(new LanguageServerDocumentSavedEvent
        {
            SessionId = context.SessionId,
            ThreadId = context.ThreadId,
            Path = paths.LogicalPath,
            Uri = uri
        }, cancellationToken).ConfigureAwait(false);

        // Last, for a server that reads the files again on this and would answer about the text before the change.
        await NotifyWatchedAsync().ConfigureAwait(false);

        diagnostics = MapDiagnosticPaths(
            await LanguageServerService.GetDiagnosticsAsync(
            new LanguageServerDiagnosticRequest
            {
                Path = resolution.Path,
                Uri = uri,
                Mode = LanguageServerDiagnosticMode.Document,
                DocumentVersion = version,
                StartedAt = diagnosticStartedAt
            },
            cancellationToken).ConfigureAwait(false),
            paths);
        await context.PublishAsync(new LanguageServerDiagnosticsReceivedEvent
        {
            SessionId = context.SessionId,
            ThreadId = context.ThreadId,
            Path = paths.LogicalPath,
            Uri = uri,
            DiagnosticSetCount = diagnostics.Count,
            ErrorCount = diagnostics.Sum(set => set.Diagnostics.Count(diagnostic =>
                diagnostic.Severity == LanguageServerDiagnosticSeverity.Error)),
            WarningCount = diagnostics.Sum(set => set.Diagnostics.Count(diagnostic =>
                diagnostic.Severity == LanguageServerDiagnosticSeverity.Warning)),
            InformationCount = diagnostics.Sum(set => set.Diagnostics.Count(diagnostic =>
                diagnostic.Severity == LanguageServerDiagnosticSeverity.Information)),
            HintCount = diagnostics.Sum(set => set.Diagnostics.Count(diagnostic =>
                diagnostic.Severity == LanguageServerDiagnosticSeverity.Hint)),
            Diagnostics = CreateDiagnosticSummaries(diagnostics, MaxDiagnosticSummariesPerEvent),
            DiagnosticsTruncated = diagnostics.Sum(set => set.Diagnostics.Count) > MaxDiagnosticSummariesPerEvent
        }, cancellationToken).ConfigureAwait(false);

        var unavailable = await RefreshUnavailableServersAsync(context, cancellationToken).ConfigureAwait(false);

        context.UpdateMiddlewareState<LanguageServerState>(state =>
        {
            var documents = new Dictionary<string, LanguageServerDocumentSnapshot>(
                state.DocumentsByPath,
                StringComparer.Ordinal)
            {
                [paths.LogicalPath] = new LanguageServerDocumentSnapshot
                {
                    Path = paths.LogicalPath,
                    Uri = uri,
                    LanguageId = languageId,
                    Version = version,
                    Opened = opened,
                    PositionEncoding = existing?.PositionEncoding ?? "utf-16",
                    ContentHash = ComputeContentHash(text),
                    LastWriteTimeUtc = mutation.LastWriteTimeUtc,
                    DirtySinceLastDiagnostics = diagnostics.Count == 0,
                    LastObservedAt = DateTimeOffset.UtcNow
                }
            };

            var diagnosticsByPath = new Dictionary<string, LanguageServerDiagnosticSet>(
                state.DiagnosticsByPath,
                StringComparer.Ordinal);

            foreach (var diagnosticSet in diagnostics)
                diagnosticsByPath[CreateDiagnosticStateKey(diagnosticSet)] = diagnosticSet;

            return state with
            {
                DocumentsByPath = documents,
                DiagnosticsByPath = diagnosticsByPath
            };
        });

        var formatted = _formatter.FormatMutationDiagnostics(
            paths.LogicalPath,
            mutation.ToolName,
            WithNewTroubles(context, diagnostics),
            Options.Feedback);

        if (!string.IsNullOrWhiteSpace(formatted))
            context.Result = AppendToResult(context.Result, formatted);
        else if (Options.Feedback.Enabled && UncheckedBecause(context, resolution, unavailable) is { } reason)
            context.Result = AppendToResult(context.Result, _formatter.FormatUnavailable(paths.LogicalPath, reason));
    }

    /// <summary>Leaves a server's trouble only where it matters, which is without an error in the file, and only when the agent does not know it.</summary>
    private static IReadOnlyList<LanguageServerDiagnosticSet> WithNewTroubles(HookContext context, IReadOnlyList<LanguageServerDiagnosticSet> diagnostics)
    {
        var silent = diagnostics
            .Where(static set => set.Trouble is not null)
            .GroupBy(static set => set.ServerId, StringComparer.Ordinal)
            .Where(static sets => !sets.Any(static set => set.Diagnostics.Any(static diagnostic => diagnostic.Severity == LanguageServerDiagnosticSeverity.Error)))
            .ToDictionary(static sets => sets.Key, static sets => sets.First().Trouble!, StringComparer.Ordinal);
        var untold = new HashSet<string>(StringComparer.Ordinal);
        if (silent.Count > 0)
            context.UpdateMiddlewareState<LanguageServerState>(state =>
            {
                untold.Clear();
                untold.UnionWith(silent.Where(pair => state.ToldTroubles.GetValueOrDefault(pair.Key) != pair.Value).Select(static pair => pair.Key));
                if (untold.Count == 0)
                    return state;
                var told = new Dictionary<string, string>(state.ToldTroubles, StringComparer.Ordinal);
                foreach (var server in untold)
                    told[server] = silent[server];
                return state with { ToldTroubles = told };
            });
        return diagnostics.Select(set => untold.Contains(set.ServerId) ? set : set with { Trouble = null }).ToArray();
    }

    /// <summary>
    /// Why no language server looked at the file, said once in a session for each server; otherwise an answer without errors reads as a file
    /// without errors. Null when one did, or when the agent was told already.
    /// </summary>
    private static string? UncheckedBecause(
        HookContext context,
        LanguageServerDocumentResolution resolution,
        IReadOnlyList<LanguageServerStatus> unavailable)
    {
        var missing = resolution.Servers
            .Select(server => unavailable.FirstOrDefault(status => status.ServerId == server.ServerId && status.Root == server.Root))
            .OfType<LanguageServerStatus>()
            .ToArray();
        if (missing.Length == 0 || missing.Length < resolution.Servers.Count)
            return null;

        var untold = false;
        context.UpdateMiddlewareState<LanguageServerState>(state =>
        {
            var servers = new Dictionary<string, LanguageServerUnavailableServer>(state.UnavailableServers, StringComparer.Ordinal);
            untold = false;
            foreach (var pair in state.UnavailableServers)
                if (!pair.Value.Told && missing.Any(status => status.ServerId == pair.Value.ServerId && status.Root == pair.Value.Root))
                {
                    untold = true;
                    servers[pair.Key] = pair.Value with { Told = true };
                }
            return untold ? state with { UnavailableServers = servers } : state;
        });
        return untold
            ? "No language server checked this file, so errors in it are not shown here. " +
              string.Join(" ", missing.Select(static status => $"{status.ServerId}: {status.Message}"))
            : null;
    }

    private async Task<IReadOnlyList<LanguageServerStatus>> RefreshUnavailableServersAsync(HookContext context, CancellationToken cancellationToken)
    {
        IReadOnlyList<LanguageServerStatus> statuses;
        try
        {
            statuses = await LanguageServerService.GetStatusAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return [];
        }

        await context.PublishAsync(new LanguageServerStatusSnapshotEvent
        {
            SessionId = context.SessionId,
            ThreadId = context.ThreadId,
            Servers = statuses.Select(static status => new LanguageServerStatusSnapshot
            {
                ServerId = status.ServerId,
                Root = status.Root,
                Status = status.Status,
                Message = status.Message
            }).ToArray()
        }, cancellationToken).ConfigureAwait(false);

        var unavailable = statuses
            .Where(status => status.Status == LanguageServerStatusKind.Unavailable)
            .ToArray();
        if (unavailable.Length == 0)
            return [];

        context.UpdateMiddlewareState<LanguageServerState>(state =>
        {
            var unavailableServers = new Dictionary<string, LanguageServerUnavailableServer>(
                state.UnavailableServers,
                StringComparer.Ordinal);

            foreach (var status in unavailable)
            {
                var unavailableServer = new LanguageServerUnavailableServer
                {
                    ServerId = status.ServerId,
                    Root = status.Root,
                    ConfigVersion = Options.ConfigVersion,
                    Reason = status.Message,
                    LastAttemptedAt = DateTimeOffset.UtcNow
                };
                var key = CreateUnavailableStateKey(unavailableServer);
                unavailableServers[key] = unavailableServer with { Told = unavailableServers.TryGetValue(key, out var known) && known.Told };
            }

            return state with { UnavailableServers = unavailableServers };
        });
        return unavailable;
    }

    private static LanguageServerPathMap MapPath(
        string path,
        IRuntimeCapabilityRegistry capabilities)
    {
        if (capabilities.TryGet<RuntimeWorkspaceBinding>(
                out var workspace))
        {
            EnvironmentPath logical =
                CodingWorkspacePathAccess.Resolve(workspace, path);
            return new LanguageServerPathMap(
                logical,
                workspace.Paths.ToExecutionPath(logical).Value,
                workspace);
        }
        return new LanguageServerPathMap(
            null,
            Path.GetFullPath(
                path,
                Directory.GetCurrentDirectory()),
            null);
    }

    private static IReadOnlyList<LanguageServerDiagnosticSet>
        MapDiagnosticPaths(
            IReadOnlyList<LanguageServerDiagnosticSet> diagnostics,
            LanguageServerPathMap paths)
    {
        if (paths.Workspace is null)
        {
            return diagnostics;
        }
        return diagnostics
            .Select(set => set with
            {
                Path = MapExecutionPath(
                    paths.Workspace,
                    set.Path),
            })
            .ToArray();
    }

    private static string MapExecutionPath(
        RuntimeWorkspaceBinding workspace,
        string path) =>
        workspace.Paths.TryFromExecutionPath(
                new EnvironmentExecutionPath(path)) is { } logical
            ? logical.ToString()
            : path;

    private static async Task<string?> TryReadDocumentTextAsync(
        LanguageServerPathMap paths,
        CancellationToken cancellationToken)
    {
        if (paths.Workspace is not null &&
            paths.Logical is { } logical)
        {
            EnvironmentTextSnapshot? snapshot =
                await paths.Workspace.Files.ReadTextAsync(
                    logical,
                    new EnvironmentTextReadOptions
                    {
                        StartLine = 1,
                        MaxLines = null,
                        MaxBytes = MaxOpenDocumentBytes,
                    },
                    cancellationToken).ConfigureAwait(false);
            return snapshot is null || snapshot.Truncated
                ? null
                : snapshot.Content;
        }
        try
        {
            var fileInfo = new FileInfo(paths.ExecutionPath);
            if (!fileInfo.Exists || fileInfo.Length > MaxOpenDocumentBytes)
                return null;

            return await File.ReadAllTextAsync(
                paths.ExecutionPath,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DecoderFallbackException)
        {
            return null;
        }
    }

    private sealed record LanguageServerPathMap(
        EnvironmentPath? Logical,
        string ExecutionPath,
        RuntimeWorkspaceBinding? Workspace)
    {
        public string LogicalPath =>
            Logical?.ToString() ?? ExecutionPath;
    }

    private static object AppendToResult(object? result, string appendix)
        => result switch
        {
            null => appendix,
            string text when string.IsNullOrWhiteSpace(text) => appendix,
            string text => $"{text}\n{appendix}",
            _ => $"{result}\n{appendix}"
        };

    private static string ComputeContentHash(string text)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private static IReadOnlyList<LanguageServerDiagnosticSummary> CreateDiagnosticSummaries(
        IReadOnlyList<LanguageServerDiagnosticSet> diagnostics,
        int maxSummaries)
    {
        if (diagnostics.Count == 0 || maxSummaries <= 0)
            return [];

        var summaries = new List<LanguageServerDiagnosticSummary>(Math.Min(maxSummaries, 8));

        foreach (var set in diagnostics)
        {
            foreach (var diagnostic in set.Diagnostics)
            {
                if (summaries.Count >= maxSummaries)
                    return summaries;

                summaries.Add(new LanguageServerDiagnosticSummary
                {
                    Path = set.Path,
                    ServerId = set.ServerId,
                    Source = set.Source,
                    Severity = diagnostic.Severity,
                    Line = diagnostic.Line,
                    Character = diagnostic.Character,
                    Code = diagnostic.Code,
                    Message = diagnostic.Message
                });
            }
        }

        return summaries;
    }

    private static bool IsObservedCodingFunction(string? toolharnessName, AIFunction? function)
    {
        if (function?.Name is not { } functionName || !ObservedFunctionNames.Contains(functionName))
            return false;
        if (string.Equals(toolharnessName, nameof(CodingToolHarness), StringComparison.Ordinal))
            return true;
        return function.AdditionalProperties?.TryGetValue(
                   HPDCapabilityMetadata.AdditionalPropertiesKey, out var value) == true &&
               value is HPDCapabilityMetadata metadata &&
               string.Equals(
                   metadata.DeclaringHarnessIdentity,
                   $"{typeof(CodingToolHarness).Assembly.GetName().Name}::{nameof(CodingToolHarness)}",
                   StringComparison.Ordinal);
    }

    private static string? TryGetPathArgument(IReadOnlyDictionary<string, object?> arguments)
    {
        foreach (var name in new[] { "path", "Path", "filePath", "FilePath" })
        {
            if (arguments.TryGetValue(name, out var value) && value is not null)
                return value.ToString();
        }

        return null;
    }

    private static string CreateDiagnosticStateKey(LanguageServerDiagnosticSet diagnosticSet)
        => string.Join('\u001f', diagnosticSet.ServerId, diagnosticSet.Path);

    private static string CreateUnavailableStateKey(LanguageServerUnavailableServer unavailableServer)
        => string.Join('\u001f', unavailableServer.ServerId, unavailableServer.Root, unavailableServer.ConfigVersion.ToString());

    private static LanguageServerWatchedFileChangeKind ToWatchedFileChangeKind(CodingFileMutationKind kind)
        => kind switch
        {
            CodingFileMutationKind.Created => LanguageServerWatchedFileChangeKind.Created,
            CodingFileMutationKind.Changed => LanguageServerWatchedFileChangeKind.Changed,
            CodingFileMutationKind.Deleted => LanguageServerWatchedFileChangeKind.Deleted,
            _ => LanguageServerWatchedFileChangeKind.Changed
        };
}

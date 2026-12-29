namespace HPD.Environment.Runtime.Workspaces;

using System.Text;
using HPD.Environment.Contracts;

/// <summary>
/// Optional workspace-search accelerator supplied by a provider. Implementations
/// execute ripgrep through the Environment process lane and return null when the
/// backend has no ripgrep binary.
/// </summary>
internal interface IWorkspaceRipgrepExecutor
{
    /// <summary>Runs ripgrep against the workspace the executor was made for.</summary>
    ValueTask<WorkspaceSearchResultSet?> ExecuteAsync(
        WorkspaceRootId rootId,
        WorkspaceSearchRequest request,
        CancellationToken cancellationToken);
}

/// <summary>
/// Executes workspace ripgrep searches through an Environment process provider.
/// The selected provider owns isolation, shells, and path visibility. A provider whose unit already is the limit passes
/// its own isolation; otherwise the search may read only the searched root.
/// </summary>
/// <param name="executionRoot">The workspace's root as the unit's processes see it.</param>
internal sealed class ProcessWorkspaceRipgrepExecutor(
    IProcessProvider processProvider,
    TargetHandle<ExecutionUnit> unit,
    string executionRoot,
    IWorkspaceRipgrepToolProvisioner? toolProvisioner = null,
    ProcessIsolationPolicy? isolation = null)
    : IWorkspaceRipgrepExecutor
{
    private const int MaximumOutputBytes = 4 * 1024 * 1024;
    private WorkspaceRipgrepTool? _tool;
    private bool _toolResolutionAttempted;

    public async ValueTask<WorkspaceSearchResultSet?> ExecuteAsync(
        WorkspaceRootId rootId,
        WorkspaceSearchRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(executionRoot) ||
            !executionRoot.StartsWith('/'))
        {
            return null;
        }
        // Patterns are relative to where the search starts, so it runs there. What it finds is named from the workspace's root.
        string directory = request.Root.RelativePath.Trim('/');
        string workingDirectory = directory.Length == 0 ? executionRoot : $"{executionRoot.TrimEnd('/')}/{directory}";
        IReadOnlyList<string> arguments =
            WorkspaceRipgrep.BuildArguments(request, ".");
        WorkspaceRipgrepTool? tool =
            await ResolveToolAsync(cancellationToken)
                .ConfigureAwait(false);
        string script = WorkspaceRipgrep.BuildCommand(
            tool,
            arguments);
        try
        {
            ProcessInvocationResult result =
                await processProvider.RunAsync(
                    new ProcessInvocationSpec
                    {
                        Target = unit,
                        Role = ProcessRole.Task,
                        Command = new ProcessCommandSpec
                        {
                            FileName = "/bin/sh",
                            Arguments = ["-c", script],
                            WorkingDirectory = workingDirectory,
                        },
                        Io = new ProcessIoSpec
                        {
                            StandardInput = ProcessInputSpec.None,
                            StandardOutput = new ProcessOutputSpec
                            {
                                Capture = true,
                                Stream = false,
                                MaxCapturedBytes =
                                    MaximumOutputBytes,
                            },
                            StandardError = new ProcessOutputSpec
                            {
                                Capture = true,
                                Stream = false,
                                MaxCapturedBytes = 64 * 1024,
                            },
                            MergeStandardError = false,
                        },
                        Policy = new ProcessInvocationPolicy
                        {
                            AllowBackground = false,
                            StopProcessTree = true,
                            StopOnRunCancellation = true,
                            Timeout = request.Timeout,
                        },
                        Isolation = isolation ?? new ProcessIsolationPolicy
                        {
                            Mode = ProcessIsolationMode.Isolated,
                            Filesystem = new FilesystemAccessPolicy
                            {
                                Rules =
                                [
                                    new PathAccessRule
                                    {
                                        Kind =
                                            PathAccessRuleKind.AllowRead,
                                        Path = new HostPath(
                                            executionRoot),
                                        PatternKind =
                                            PathPatternKind
                                                .LiteralOrSubpath,
                                        Reason =
                                            "Workspace-scoped ripgrep search",
                                    },
                                    .. tool is null
                                        ? Array.Empty<PathAccessRule>()
                                        :
                                        new[]
                                        {
                                            new PathAccessRule
                                            {
                                                Kind =
                                                    PathAccessRuleKind
                                                        .AllowRead,
                                                Path = new HostPath(
                                                    tool.RootPath),
                                                PatternKind =
                                                    PathPatternKind
                                                        .LiteralOrSubpath,
                                                Reason =
                                                    "Bundled ripgrep executable",
                                            },
                                        },
                                ],
                                Symlinks =
                                    SymlinkEvaluationPolicy
                                        .DenySymlinks,
                            },
                            Network = NetworkEgressPolicy.Blocked,
                        },
                        PersistResource = false,
                        ObservationRetention =
                            ObservationRetentionPolicy.None,
                    },
                    cancellationToken: cancellationToken)
                    .ConfigureAwait(false);

            if (result.CompletionKind ==
                    ProcessCompletionKind.FailedToStart ||
                result.ExitCode == 127 &&
                result.Output.Stdout.BytesObserved == 0)
            {
                return null;
            }
            bool timedOut =
                result.CompletionKind ==
                ProcessCompletionKind.TimedOut;
            bool cancelled =
                result.CompletionKind ==
                ProcessCompletionKind.Cancelled;
            if (cancelled)
            {
                throw new OperationCanceledException(
                    cancellationToken);
            }
            WorkspaceRipgrepParseResult parsed =
                WorkspaceRipgrep.Parse(
                    Encoding.UTF8.GetString(
                        result.Output.Stdout.CapturedBytes.Span),
                    request,
                    result.ExitCode,
                    timedOut,
                    cancelled: false,
                    Encoding.UTF8.GetString(
                        result.Output.Stderr.CapturedBytes.Span),
                    path => MapPath(rootId, directory, path));
            WorkspaceSearchResultSet resultSet =
                result.Output.Stdout.Truncated &&
                parsed.ResultSet.Status is
                    WorkspaceSearchStatus.Completed or
                    WorkspaceSearchStatus.NoMatches
                    ? parsed.ResultSet with
                    {
                        Status =
                            WorkspaceSearchStatus.Truncated,
                        Message = "output_limit",
                    }
                    : parsed.ResultSet;
            return resultSet with
            {
                Message = resultSet.Message ??
                    (timedOut ? "timeout" : null),
            };
        }
        catch (Exception exception) when (
            exception is IOException or
                InvalidOperationException or
                System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    private async ValueTask<WorkspaceRipgrepTool?>
        ResolveToolAsync(
            CancellationToken cancellationToken)
    {
        if (_toolResolutionAttempted)
        {
            return _tool;
        }
        if (toolProvisioner is null)
        {
            _toolResolutionAttempted = true;
            return null;
        }
        try
        {
            _tool = await toolProvisioner
                .EnsureAsync(cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (
            exception is IOException or
                InvalidOperationException or
                System.ComponentModel.Win32Exception)
        {
            _tool = null;
        }
        finally
        {
            _toolResolutionAttempted = true;
        }
        return _tool;
    }

    private static WorkspacePath? MapPath(
        WorkspaceRootId rootId,
        string directory,
        string path)
    {
        string normalized = $"{directory}/{path}";
        try
        {
            return new WorkspacePath(
                rootId,
                NormalizeRelative(normalized));
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string NormalizeRelative(string value)
    {
        var segments = new List<string>();
        foreach (string segment in value.Split('/'))
        {
            if (segment.Length == 0 || segment == ".")
            {
                continue;
            }
            if (segment == "..")
            {
                throw new UnauthorizedAccessException(
                    "Workspace path traversal is denied.");
            }
            segments.Add(segment);
        }
        return string.Join('/', segments);
    }

}

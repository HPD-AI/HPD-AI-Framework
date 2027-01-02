namespace HPD.Environment.Runtime;

using HPD.Environment.Contracts;

/// <summary>The folders of one open sandbox: file operations, paths, and the directory commands start in.</summary>
public sealed record ProvisionedFolders
{
    public required IEnvironmentFileStore Files { get; init; }
    public required IEnvironmentPathMapper Paths { get; init; }
    public required EnvironmentPath WorkingDirectory { get; init; }
    public required IReadOnlyList<EnvironmentFolder> Roots { get; init; }
    public required EnvironmentContentIdentity Content { get; init; }
}

/// <summary>One open sandbox: a provider's execution unit with the folders and policy it was created with.</summary>
public sealed class ProvisionedSandbox : IAsyncDisposable
{
    private readonly InMemoryEnvironmentRuntime runtime;
    private readonly ResourceRef<ExecutionUnit> unit;
    private readonly IReadOnlyList<SandboxWorkspaceProjection> _projections;
    private readonly IReadOnlyList<EnvironmentFileStoreAttachment> _workspaceAttachments;
    private readonly SandboxProcessSupervisor? _processes;
    private int _disposed;

    internal ProvisionedSandbox(
        InMemoryEnvironmentRuntime runtime,
        ResourceRef<ExecutionUnit> unit,
        IReadOnlyList<SandboxWorkspaceProjection> projections,
        IReadOnlyList<EnvironmentFileStoreAttachment> attachments,
        SandboxProcessSupervisor? processes)
    {
        this.runtime = runtime;
        this.unit = unit;
        _projections = projections.ToArray();
        _workspaceAttachments = attachments.ToArray();
        _processes = processes;
    }

    public required ProviderId ProviderId { get; init; }
    public required SandboxEnforcementLocation EnforcementLocation { get; init; }
    public required long Revision { get; init; }

    /// <summary>The commands of its programs, sorted.</summary>
    public IReadOnlyList<string> Programs { get; init; } = [];
    public PlatformSpec? Platform { get; init; }
    public required IProcessProvider Processes { get; init; }
    public required TargetHandle<ExecutionUnit> Target { get; init; }

    /// <summary>The policy every process of the sandbox runs under.</summary>
    public required ProcessIsolationPolicy Isolation { get; init; }

    /// <summary>The folders; null when the sandbox has none.</summary>
    public ProvisionedFolders? Folders { get; init; }
    public required SandboxBackendCapabilities Capabilities { get; init; }
    public IEnvironmentRuntime Runtime => runtime;
    /// <summary>The processes it was opened with; null when there are none.</summary>
    public ISandboxProcessMonitor? LongRunning => _processes;

    /// <summary>Opens the pipe of a process with <see cref="SandboxProcessRequest.Pipe"/>.</summary>
    public Stream OpenPipe(string process) => _processes?.OpenPipe(process) ??
        throw new SandboxRequestException(SandboxErrorCodes.RequestInvalid, $"The sandbox has no processes, so no '{process}'.");

    /// <summary>Connects to a port that one of the sandbox's processes named in <see cref="SandboxProcessRequest.Ports"/>.</summary>
    public ValueTask<Stream> ConnectAsync(int port, CancellationToken cancellationToken = default) => _processes?.ConnectAsync(port, cancellationToken) ??
        throw new SandboxRequestException(SandboxErrorCodes.RequestInvalid, $"The sandbox has no processes, so none offers port {port}.");

    /// <summary>
    /// Why the unit has ended although nobody closed it; null while it works. A provider that cannot be asked right now
    /// is not a unit that ended.
    /// </summary>
    internal async ValueTask<string?> FindEndAsync(CancellationToken cancellationToken)
    {
        var status = (await runtime.GetExecutionUnitAsync(unit, cancellationToken).ConfigureAwait(false)).Status;
        return status.UnitPhase is ExecutionUnitPhase.Failed or ExecutionUnitPhase.Stopped or ExecutionUnitPhase.Deleted
            ? status.Diagnostics.LastOrDefault()?.Message ?? $"The unit is {status.UnitPhase}."
            : null;
    }

    /// <summary>Stops the sandbox's processes in reverse order. Disposal also does it.</summary>
    public ValueTask StopProcessesAsync() => _processes?.StopAsync() ?? default;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        var failures = new List<Exception>();
        try
        {
            await StopProcessesAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            failures.Add(exception);
        }
        foreach (SandboxWorkspaceProjection projection in
                 _projections.Reverse())
        {
            if (projection.FinalizationPolicy is not (
                    FinalizationPolicy.None or
                    FinalizationPolicy.PromoteExplicitly))
            {
                try
                {
                    _ = await runtime.FinalizeAsync(
                            projection.Projection,
                            new FinalizationRequest
                            {
                                Kind =
                                    FinalizationKind.ManifestAndChangedContent,
                                IncludeProvenance = true,
                                IncludeDeletedEntries = true,
                                ProducerId =
                                    "hpd-agent-sandbox-session",
                            })
                        .ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    failures.Add(exception);
                }
            }
            try
            {
                await runtime.ReleaseAsync(projection.Projection)
                    .ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                failures.Add(exception);
            }
        }
        foreach (EnvironmentFileStoreAttachment attachment in
                 _workspaceAttachments.Reverse())
        {
            try
            {
                await attachment.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                failures.Add(exception);
            }
        }
        try
        {
            await runtime.DeleteExecutionUnitAsync(unit)
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            failures.Add(exception);
        }

        if (failures.Count > 0)
        {
            throw new AggregateException(
                "Sandbox session cleanup did not complete.",
                failures);
        }
    }
}

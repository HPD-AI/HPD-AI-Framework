namespace HPD.Environment.Runtime;

using HPD.Environment.Contracts;

/// <summary>A running desktop: its unit, and what the tools of its agents share on it.</summary>
internal sealed class OpenDesktop(
    string name,
    DesktopDefinition definition,
    DesktopPlan plan,
    ProvisionedUnit unit,
    IDisposable? claim,
    IReadOnlySet<string> folders,
    bool clientsConfined) : IOpenDesktop, IAsyncDisposable
{
    private readonly Lock _gate = new();
    private readonly Dictionary<Type, Task<IAsyncDisposable>> _attached = [];
    private readonly CancellationTokenSource _closing = new();
    private Task? _closed;

    public string Id { get; } = Guid.NewGuid().ToString("N");
    public string Name => name;
    public SandboxEnforcementLocation EnforcementLocation => unit.Sandbox.EnforcementLocation;
    public string? Account => definition.Account;
    public string? Home => plan.Home;
    public bool ClientsConfined => clientsConfined;

    // The unit can have more, such as an app's own files; those are not places to work in.
    public IReadOnlyList<string> Folders { get; } = unit.Sandbox.Workspace is { } workspace
        ? workspace.Roots.Where(root => folders.Contains(root.Id.Value)).Select(root => workspace.Paths.ToExecutionPath(new WorkspacePath(root.Id, "")).Value).ToArray()
        : [];

    internal ProvisionedSandbox Sandbox => unit.Sandbox;

    public async ValueTask<bool> IsRunningAsync(CancellationToken cancellationToken = default) =>
        await FindEndAsync(cancellationToken).ConfigureAwait(false) is null;

    /// <summary>Why it has ended; null while it runs.</summary>
    internal async ValueTask<string?> FindEndAsync(CancellationToken cancellationToken)
    {
        if (_closing.IsCancellationRequested)
            return "The desktop was closed.";
        if (await unit.Sandbox.FindEndAsync(cancellationToken).ConfigureAwait(false) is { } reason)
            return reason;
        return unit.Sandbox.Services?.Services.FirstOrDefault(service =>
            plan.Essential.Contains(service.Name) && service.State is SandboxServiceState.Failed or SandboxServiceState.Stopped) is { } ended
            ? $"Its part '{ended.Name}' {ended.Message ?? "ended"}."
            : null;
    }

    public ValueTask<IProcessInvocationHandle> StartAppAsync(string app, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(app);
        var found = definition.Apps.FirstOrDefault(candidate => candidate.Name == app) ?? throw new AgentEnvironmentException(
            EnvironmentErrorCodes.PartMissing, $"Desktop '{name}' has no app named '{app}'.");
        return StartAsync(new ProcessCommandSpec { FileName = found.Command[0], Arguments = found.Command.Skip(1).ToArray() },
            ProcessInputSpec.None, unit.Sandbox.Isolation, cancellationToken);
    }

    public ValueTask<IProcessInvocationHandle> StartClientAsync(DesktopClient client, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentException.ThrowIfNullOrWhiteSpace(client.FileName, nameof(client));
        var isolation = unit.Sandbox.Isolation;
        if (!clientsConfined)
            isolation = isolation with { Mode = ProcessIsolationMode.Disabled };
        else if (client.ReadablePaths.Count > 0 && EnforcementLocation == SandboxEnforcementLocation.Host)
        {
            isolation = isolation with
            {
                Filesystem = isolation.Filesystem with
                {
                    Rules =
                    [
                        .. isolation.Filesystem.Rules,
                        .. client.ReadablePaths.Select(path => new PathAccessRule
                        {
                            Kind = PathAccessRuleKind.AllowRead, Path = new HostPath(Path.GetFullPath(path)), Reason = "a desktop client needs it",
                        }),
                    ],
                },
            };
        }

        return StartAsync(
            new ProcessCommandSpec { FileName = client.FileName, Arguments = client.Arguments, Environment = client.Environment },
            new ProcessInputSpec { Kind = ProcessInputKind.Stream }, isolation, cancellationToken);
    }

    private ValueTask<IProcessInvocationHandle> StartAsync(
        ProcessCommandSpec command, ProcessInputSpec input, ProcessIsolationPolicy isolation, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_closing.IsCancellationRequested, this);
        cancellationToken.ThrowIfCancellationRequested();
        // Without the caller's token: a provider may end the process with it, and the process must outlive the call that started it.
        return unit.Sandbox.Processes.StartAsync(new ProcessInvocationSpec
        {
            Target = unit.Sandbox.Target,
            Role = ProcessRole.Sidecar,
            Command = command,
            // Streamed, not captured: it runs as long as the desktop, and its output is nobody's record.
            Io = new ProcessIoSpec
            {
                StandardInput = input,
                StandardOutput = new ProcessOutputSpec { Capture = false, Stream = true },
                StandardError = new ProcessOutputSpec { Capture = false, Stream = true },
                MergeStandardError = false,
            },
            Policy = new ProcessInvocationPolicy { AllowBackground = true, StopProcessTree = true, StopOnRunCancellation = false },
            Isolation = isolation,
            PersistResource = false,
            ObservationRetention = ObservationRetentionPolicy.None,
        }, cancellationToken: CancellationToken.None);
    }

    public async ValueTask<T> AttachAsync<T>(
        Func<IOpenDesktop, CancellationToken, ValueTask<T>> create, CancellationToken cancellationToken = default)
        where T : class, IAsyncDisposable
    {
        ArgumentNullException.ThrowIfNull(create);
        Task<IAsyncDisposable>? attached;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closing.IsCancellationRequested, this);
            if (!_attached.TryGetValue(typeof(T), out attached) || attached.IsFaulted || attached.IsCanceled)
                // Not this caller's token: others may be waiting for the same one.
                _attached[typeof(T)] = attached = Task.Run(async () => (IAsyncDisposable)await create(this, _closing.Token).ConfigureAwait(false));
        }

        return (T)await attached.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
            return new(_closed ??= CloseAsync());
    }

    private async Task CloseAsync()
    {
        // Under the lock of AttachAsync up to the first await, so nothing is attached after this list. The token's callbacks run outside it.
        var cancelled = _closing.CancelAsync();
        Task<IAsyncDisposable>[] attached = [.. _attached.Values];
        await Task.Yield();
        List<Exception> failures = [];
        try { await cancelled.ConfigureAwait(false); }
        catch (Exception error) { failures.Add(error); }
        foreach (var task in attached)
        {
            IAsyncDisposable made;
            try { made = await task.ConfigureAwait(false); }
            catch (Exception) { continue; } // Its callers were told; there is nothing to dispose.
            try { await made.DisposeAsync().ConfigureAwait(false); }
            catch (Exception error) { failures.Add(error); }
        }

        try { await unit.DisposeAsync().ConfigureAwait(false); }
        catch (Exception error) { failures.Add(error); }
        try { claim?.Dispose(); }
        catch (Exception error) { failures.Add(error); }
        if (failures.Count > 0)
            throw new AggregateException($"Desktop '{name}' did not close cleanly.", failures);
    }
}

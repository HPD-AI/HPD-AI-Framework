namespace HPD.Environment.Runtime;

using HPD.Environment.Contracts;

/// <summary>
/// Where the sandboxes and desktops of an environment run: one provider and its host. Each has a unit of its own, with its own folders, rules
/// and temporary files. The provider starts with the first of them and closes with the last, so one that is lost is replaced by a new one.
/// </summary>
internal sealed class ProvisionedPlace(Func<ISandboxProvisioningProvider> createProvider)
{
    private readonly Lock _lock = new();
    private Running? _running;

    public async Task<ProvisionedUnit> OpenAsync(SandboxSessionRequest request, CancellationToken cancellationToken = default)
    {
        Running running;
        lock (_lock)
        {
            running = _running ??= new Running(createProvider());
            running.Users++;
        }

        ProvisionedSandbox? sandbox = null;
        try
        {
            var plan = running.Provider.PrepareSandbox(new SandboxProvisioningRequest
            {
                Isolation = request.Isolation,
                Workspaces = request.Workspaces,
                Resources = request.Resources,
                Lifecycle = request.Lifecycle,
                Image = request.Image,
                Unit = request.Unit,
            }, cancellationToken);
            ProvisionedSandboxFactory factory;
            lock (_lock)
                factory = running.Factory ??= ProvisionedSandboxFactory.Compose(running.Provider, plan);
            sandbox = await factory.CreateSessionAsync(plan, request with
            {
                Workspaces = plan.Workspaces ?? request.Workspaces,
                Isolation = plan.Isolation ?? request.Isolation,
            }, cancellationToken).ConfigureAwait(false);
            if (plan.InitializeWorkspace is { } initialize && sandbox.Workspace is { } workspace)
                await initialize(workspace.Files, cancellationToken).ConfigureAwait(false);
            return new ProvisionedUnit(sandbox, plan, () => LeaveAsync(running));
        }
        catch
        {
            try
            {
                if (sandbox is not null)
                    await sandbox.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                await LeaveAsync(running).ConfigureAwait(false);
            }

            throw;
        }
    }

    private async ValueTask LeaveAsync(Running running)
    {
        lock (_lock)
        {
            if (--running.Users > 0)
                return;
            _running = null;
        }

        if (running.Factory is { } factory)
            await factory.DisposeAsync().ConfigureAwait(false);
        else if (running.Provider is IAsyncDisposable disposable)
            await disposable.DisposeAsync().ConfigureAwait(false);
    }

    private sealed class Running(ISandboxProvisioningProvider provider)
    {
        public ISandboxProvisioningProvider Provider => provider;
        public ProvisionedSandboxFactory? Factory { get; set; }
        public int Users { get; set; }
    }
}

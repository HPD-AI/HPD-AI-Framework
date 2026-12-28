namespace HPD.Environment.Runtime;

using HPD.Environment.Contracts;

/// <summary>A sandbox with the provider that made it. Closing it writes copied folders back and ends its processes.</summary>
internal sealed class ProvisionedUnit : IAsyncDisposable
{
    private readonly ProvisionedSandboxFactory _factory;
    private readonly SandboxProvisioningPlan _plan;
    private int _closed;

    private ProvisionedUnit(ProvisionedSandboxFactory factory, SandboxProvisioningPlan plan, ProvisionedSandbox sandbox) =>
        (_factory, _plan, Sandbox) = (factory, plan, sandbox);

    public ProvisionedSandbox Sandbox { get; }

    public static async Task<ProvisionedUnit> OpenAsync(
        ISandboxProvisioningProvider provider, SandboxSessionRequest request, CancellationToken cancellationToken = default)
    {
        ProvisionedSandboxFactory? factory = null;
        ProvisionedSandbox? sandbox = null;
        try
        {
            var plan = provider.PrepareSandbox(new SandboxProvisioningRequest
            {
                Isolation = request.Isolation,
                Workspaces = request.Workspaces,
                Resources = request.Resources,
                Lifecycle = request.Lifecycle,
                Image = request.Image,
                Unit = request.Unit,
            }, cancellationToken);
            factory = ProvisionedSandboxFactory.Compose(provider, plan);
            sandbox = await factory.CreateSessionAsync(request with
            {
                Workspaces = plan.Workspaces ?? request.Workspaces,
                Isolation = plan.Isolation ?? request.Isolation,
            }, cancellationToken).ConfigureAwait(false);
            if (plan.InitializeWorkspace is { } initialize && sandbox.Workspace is { } workspace)
                await initialize(workspace.Files, cancellationToken).ConfigureAwait(false);
            return new ProvisionedUnit(factory, plan, sandbox);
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
                if (factory is not null)
                    await factory.DisposeAsync().ConfigureAwait(false);
                else if (provider is IAsyncDisposable disposable)
                    await disposable.DisposeAsync().ConfigureAwait(false);
            }

            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
            return;
        List<Exception> failures = [];
        // Services stop before a copied folder is written back.
        await Try(Sandbox.StopServicesAsync).ConfigureAwait(false);
        await Try(async () =>
        {
            if (_plan.FinalizeWorkspace is { } finalize && Sandbox.Workspace is { } workspace)
                await finalize(workspace.Files).ConfigureAwait(false);
        }).ConfigureAwait(false);
        await Try(Sandbox.DisposeAsync).ConfigureAwait(false);
        await Try(_factory.DisposeAsync).ConfigureAwait(false);
        if (failures.Count > 0)
            throw new AggregateException("The sandbox did not close cleanly.", failures);

        async ValueTask Try(Func<ValueTask> step)
        {
            try { await step().ConfigureAwait(false); }
            catch (Exception error) { failures.Add(error); }
        }
    }
}

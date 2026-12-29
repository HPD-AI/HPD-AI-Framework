namespace HPD.Environment.Runtime;

using HPD.Environment.Contracts;

/// <summary>An open sandbox or desktop. Closing it writes copied folders back and ends its processes.</summary>
/// <param name="leave">Leaves the place it runs in.</param>
internal sealed class ProvisionedUnit(ProvisionedSandbox sandbox, SandboxProvisioningPlan plan, Func<ValueTask> leave) : IAsyncDisposable
{
    private int _closed;

    public ProvisionedSandbox Sandbox => sandbox;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
            return;
        List<Exception> failures = [];
        // Services stop before a copied folder is written back.
        await Try(sandbox.StopServicesAsync).ConfigureAwait(false);
        await Try(async () =>
        {
            if (plan.FinalizeWorkspace is { } finalize && sandbox.Workspace is { } workspace)
                await finalize(workspace.Files).ConfigureAwait(false);
        }).ConfigureAwait(false);
        await Try(sandbox.DisposeAsync).ConfigureAwait(false);
        await Try(leave).ConfigureAwait(false);
        if (failures.Count > 0)
            throw new AggregateException("The sandbox did not close cleanly.", failures);

        async ValueTask Try(Func<ValueTask> step)
        {
            try { await step().ConfigureAwait(false); }
            catch (Exception error) { failures.Add(error); }
        }
    }
}

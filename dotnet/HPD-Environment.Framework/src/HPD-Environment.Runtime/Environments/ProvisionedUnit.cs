namespace HPD.Environment.Runtime;


/// <summary>An open sandbox or desktop. Closing it ends its processes.</summary>
/// <param name="leave">Leaves the place it runs in.</param>
internal sealed class ProvisionedUnit(ProvisionedSandbox sandbox, Func<ValueTask> leave) : IAsyncDisposable
{
    private int _closed;

    public ProvisionedSandbox Sandbox => sandbox;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
            return;
        List<Exception> failures = [];
        await Try(sandbox.StopProcessesAsync).ConfigureAwait(false);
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

namespace HPD.Environment.Runtime;

using HPD.Environment.Contracts;

/// <summary>A desktop or a service that was started.</summary>
internal interface IOpenPart : IAsyncDisposable
{
    /// <summary>Why it has ended; null while it runs.</summary>
    ValueTask<string?> FindEndAsync(CancellationToken cancellationToken);
}

/// <summary>A started <see cref="ServiceDefinition"/> and the sandbox it opened.</summary>
internal sealed class OpenService(string name, object value, ProvisionedUnit? unit) : IOpenPart
{
    private int _closed;

    public object Value => value;

    public async ValueTask<string?> FindEndAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _closed) != 0)
            return "It was closed.";
        if (unit is null)
            return OwnEnd;
        if (await unit.Sandbox.FindEndAsync(cancellationToken).ConfigureAwait(false) is { } reason)
            return reason;
        return unit.Sandbox.LongRunning?.Processes.FirstOrDefault(static process =>
            process.State is SandboxProcessState.Failed or SandboxProcessState.Stopped) is { } ended
            ? $"Its process '{ended.Name}' {ended.Message ?? "ended"}."
            : OwnEnd;
    }

    private string? OwnEnd => value is IEndingService { Ended: { IsCompletedSuccessfully: true } ended } ? ended.Result : null;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
            return;
        List<Exception> failures = [];
        try
        {
            if (value is IAsyncDisposable disposable)
                await disposable.DisposeAsync().ConfigureAwait(false);
            else
                (value as IDisposable)?.Dispose();
        }
        catch (Exception error) { failures.Add(error); }
        try
        {
            if (unit is not null)
                await unit.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception error) { failures.Add(error); }
        if (failures.Count > 0)
            throw new AggregateException($"Service \'{name}' did not close cleanly.", failures);
    }
}

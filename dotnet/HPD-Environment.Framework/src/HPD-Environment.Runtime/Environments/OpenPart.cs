namespace HPD.Environment.Runtime;

using HPD.Environment.Contracts;

/// <summary>A desktop or a part of the application's own that was started.</summary>
internal interface IOpenPart : IAsyncDisposable
{
    /// <summary>Why it has ended; null while it runs.</summary>
    ValueTask<string?> FindEndAsync(CancellationToken cancellationToken);
}

/// <summary>A started <see cref="CustomPartDefinition"/> and the sandbox it opened.</summary>
internal sealed class OpenCustomPart(string name, object value, ProvisionedUnit? unit) : IOpenPart
{
    private int _closed;

    public object Value => value;

    public async ValueTask<string?> FindEndAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _closed) != 0)
            return "It was closed.";
        if (unit is null)
            return null;
        if (await unit.Sandbox.FindEndAsync(cancellationToken).ConfigureAwait(false) is { } reason)
            return reason;
        return unit.Sandbox.Services?.Services.FirstOrDefault(static service =>
            service.State is SandboxServiceState.Failed or SandboxServiceState.Stopped) is { } ended
            ? $"Its service '{ended.Name}' {ended.Message ?? "ended"}."
            : null;
    }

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
            throw new AggregateException($"Part '{name}' did not close cleanly.", failures);
    }
}

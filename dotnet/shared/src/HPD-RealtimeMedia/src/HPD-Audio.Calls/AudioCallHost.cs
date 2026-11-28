#nullable enable

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;

namespace HPD.Audio.Calls;

/// <summary>
/// Handles one call. The call ends when the handler returns or throws; <paramref name="cancellationToken"/>
/// is cancelled when the call ends first.
/// </summary>
public delegate Task AudioCallHandler(AudioCall call, CancellationToken cancellationToken);

/// <summary>Configures <see cref="AudioCallHost"/>.</summary>
public sealed class AudioCallHostOptions
{
    /// <summary>Gets how many calls may run at once, or null for no limit. A call beyond it is refused with <see cref="AudioCallFailure.Busy"/>.</summary>
    public int? MaxCalls { get; init; }

    /// <summary>
    /// Gets what to do when a handler throws before its call ends; the call then ends with
    /// <see cref="AudioCallEnd.HandlerFaulted"/>. By default the exception is written with <see cref="Trace.TraceError(string)"/>.
    /// </summary>
    public Action<AudioCall, Exception>? HandlerFailed { get; init; }
}

/// <summary>
/// Runs one <see cref="AudioCallHandler"/> per call, whatever signaling admitted the call. Signaling
/// front ends create calls through <see cref="AdmitAsync{TCall}"/>; the host runs the handler, ends
/// the call when the handler returns, and removes it when it ends.
/// </summary>
/// <remarks>
/// The host does not wait for a handler that keeps running after its call ended, so such a handler
/// cannot hold up ending calls or disposing the host.
/// </remarks>
public sealed class AudioCallHost : IAsyncDisposable
{
    private readonly AudioCallHandler handler;
    private readonly AudioCallHostOptions options;
    private readonly ConcurrentDictionary<string, Running> calls = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim admission = new(1, 1);
    private volatile bool disposed;

    /// <summary>Initializes a host that runs <paramref name="handler"/> for each call.</summary>
    public AudioCallHost(AudioCallHandler handler, AudioCallHostOptions? options = null)
    {
        this.handler = handler ?? throw new ArgumentNullException(nameof(handler));
        this.options = options ?? new AudioCallHostOptions();
        if (this.options.MaxCalls is <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxCalls must be positive.");
        }
    }

    /// <summary>Gets the number of calls in progress.</summary>
    public int ActiveCalls => calls.Count;

    /// <summary>
    /// Gets how many calls may run at once, or null for no limit. Signaling front ends compare it with
    /// <see cref="ActiveCalls"/> to refuse a call before it is set up.
    /// </summary>
    public int? MaxCalls => options.MaxCalls;

    /// <summary>Gets a running call by id.</summary>
    public bool TryGetCall(string id, [NotNullWhen(true)] out AudioCall? call)
    {
        ArgumentNullException.ThrowIfNull(id);
        if (calls.TryGetValue(id, out Running? running))
        {
            call = running.Call;
            return true;
        }

        call = null;
        return false;
    }

    /// <summary>
    /// Creates a call and runs the handler for it. Capacity is checked before <paramref name="create"/> runs.
    /// </summary>
    /// <param name="id">The call id; <paramref name="create"/> must create a call with it.</param>
    /// <param name="create">Creates the call.</param>
    /// <param name="cancellationToken">A token that cancels admission.</param>
    /// <exception cref="AudioCallException">The host is full (<see cref="AudioCallFailure.Busy"/>) or already runs a call with the id (<see cref="AudioCallFailure.InvalidState"/>).</exception>
    public async Task<TCall> AdmitAsync<TCall>(string id, Func<CancellationToken, Task<TCall>> create, CancellationToken cancellationToken = default)
        where TCall : AudioCall
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        ArgumentNullException.ThrowIfNull(create);
        await admission.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (calls.ContainsKey(id))
            {
                throw new AudioCallException(AudioCallFailure.InvalidState, $"A call '{id}' is already running.");
            }

            if (options.MaxCalls is { } max && calls.Count >= max)
            {
                throw new AudioCallException(AudioCallFailure.Busy, max == 1 ? "A call is already in progress." : $"The host already runs {max} calls.");
            }

            TCall call = await create(cancellationToken).ConfigureAwait(false);
            if (!string.Equals(call.Id, id, StringComparison.Ordinal))
            {
                await call.DisposeAsync().ConfigureAwait(false);
                throw new InvalidOperationException($"The created call has id '{call.Id}', not '{id}'.");
            }

            var running = new Running(call);
            calls[id] = running;
            running.Run = RunAsync(running);
            return call;
        }
        finally
        {
            admission.Release();
        }
    }

    /// <summary>Ends a call and waits until the host has removed it. Does nothing for an unknown id.</summary>
    public async ValueTask EndAsync(string id, AudioCallEnd reason)
    {
        ArgumentNullException.ThrowIfNull(id);
        if (calls.TryGetValue(id, out Running? running))
        {
            await running.Call.HangUpAsync(reason).ConfigureAwait(false);
            await running.Run.ConfigureAwait(false);
        }
    }

    /// <summary>Ends every call with <see cref="AudioCallEnd.HostStopped"/>; no call is admitted afterwards.</summary>
    public async ValueTask DisposeAsync()
    {
        await admission.WaitAsync().ConfigureAwait(false);
        try
        {
            disposed = true;
        }
        finally
        {
            admission.Release();
        }

        foreach (string id in calls.Keys)
        {
            await EndAsync(id, AudioCallEnd.HostStopped).ConfigureAwait(false);
        }
    }

    private async Task RunAsync(Running running)
    {
        // Let AdmitAsync return the call before the handler starts using it.
        await Task.Yield();
        AudioCall call = running.Call;
        Task handled = Task.Run(() => handler(call, running.Ending.Token));
        Task ended = call.WaitForEndAsync();
        AudioCallEnd reason = AudioCallEnd.HungUp;
        try
        {
            Task first = await Task.WhenAny(handled, ended).ConfigureAwait(false);
            if (ReferenceEquals(first, handled) && handled.IsFaulted && !ended.IsCompleted)
            {
                reason = AudioCallEnd.HandlerFaulted;
                Report(call, handled.Exception!.InnerExceptions.Count == 1 ? handled.Exception.InnerException! : handled.Exception);
            }
        }
        finally
        {
            running.Ending.Cancel();
            if (calls.TryGetValue(call.Id, out Running? stored) && ReferenceEquals(stored, running))
            {
                calls.TryRemove(call.Id, out _);
            }

            await call.HangUpAsync(reason).ConfigureAwait(false);

            // A handler that throws after its call ended, for example on a closed source, is not reported.
            _ = handled.ContinueWith(static task => _ = task.Exception, TaskScheduler.Default);
        }
    }

    private void Report(AudioCall call, Exception exception)
    {
        if (options.HandlerFailed is { } report)
        {
            try
            {
                report(call, exception);
            }
            catch (Exception)
            {
                // A failing report must not stop the call from ending.
            }

            return;
        }

        Trace.TraceError($"The handler for call '{call.Id}' failed: {exception}");
    }

    private sealed class Running(AudioCall call)
    {
        public AudioCall Call { get; } = call;

        public CancellationTokenSource Ending { get; } = new();

        public Task Run { get; set; } = Task.CompletedTask;
    }
}

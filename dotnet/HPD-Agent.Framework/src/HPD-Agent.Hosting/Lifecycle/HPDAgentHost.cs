namespace HPD.Agent.Hosting.Lifecycle;

/// <summary>
/// One hosted agent runtime: the <see cref="AgentRuntime"/> a profile builds, and the transport options the
/// hosting services apply to it. The handle holds no runtime state of its own.
/// </summary>
/// <remarks>
/// Services are created when endpoints are mapped, before the host starts, so they read
/// <see cref="Runtime"/> per request. <see cref="StartAsync"/> builds the runtime; disposal stops it.
/// </remarks>
public sealed class HPDAgentHost : IAsyncDisposable
{
    private readonly Func<CancellationToken, Task<AgentRuntime>>? _build;
    private readonly SemaphoreSlim _startGate = new(1, 1);
    private AgentRuntime? _runtime;
    private int _disposed;

    /// <summary>Hosts a runtime built when the host starts.</summary>
    public HPDAgentHost(string name, Func<CancellationToken, Task<AgentRuntime>> build, HPDAgentHostTransportOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(name);
        Name = name;
        _build = build ?? throw new ArgumentNullException(nameof(build));
        Options = options ?? new HPDAgentHostTransportOptions();
    }

    /// <summary>Hosts a runtime that is already built. The host disposes it.</summary>
    public HPDAgentHost(AgentRuntime runtime, HPDAgentHostTransportOptions? options = null, string name = "")
    {
        Name = name ?? string.Empty;
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        Options = options ?? new HPDAgentHostTransportOptions();
    }

    /// <summary>The runtime's name: the key the application hosts and maps it under. It is not an agent id.</summary>
    public string Name { get; }

    /// <summary>Transport options the hosting services apply.</summary>
    public HPDAgentHostTransportOptions Options { get; }

    /// <summary>The hosted runtime.</summary>
    /// <exception cref="InvalidOperationException">The host has not started.</exception>
    public AgentRuntime Runtime => _runtime ?? throw new InvalidOperationException($"The HPD agent host '{Name}' has not started.");

    /// <summary>The hosted runtime's session store.</summary>
    public ISessionStore Store => Runtime.SessionStore;

    /// <summary>Whether the host has a running runtime.</summary>
    public bool IsStarted => _runtime is not null;

    /// <summary>Builds and starts the runtime. Idempotent.</summary>
    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_runtime is not null)
            return;
        await _startGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _runtime ??= await _build!(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _startGate.Release();
        }
    }

    /// <summary>Stops and disposes the runtime.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        if (_runtime is { } runtime)
            await runtime.DisposeAsync().ConfigureAwait(false);
        _startGate.Dispose();
    }
}

/// <summary>Transport behavior of a hosted agent.</summary>
public sealed record HPDAgentHostTransportOptions
{
    /// <summary>Whether <c>DELETE …/threads/{id}?recursive=true</c> may delete a subtree.</summary>
    public bool AllowRecursiveThreadDelete { get; init; }
}

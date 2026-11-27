namespace HPD.Agent.Hosting.Lifecycle;

/// <summary>
/// One hosted agent runtime: the <see cref="Agent"/> a profile builds, and the transport options the
/// hosting services apply to it. The handle holds no runtime state of its own.
/// </summary>
/// <remarks>
/// Services are created when endpoints are mapped, before the host starts, so they read
/// <see cref="Agent"/> per request. <see cref="StartAsync"/> builds the agent; disposal stops it.
/// </remarks>
public sealed class HPDAgentHost : IAsyncDisposable
{
    private readonly Func<CancellationToken, Task<Agent>>? _build;
    private readonly SemaphoreSlim _startGate = new(1, 1);
    private Agent? _agent;
    private int _disposed;

    /// <summary>Hosts an agent built when the host starts.</summary>
    public HPDAgentHost(string name, Func<CancellationToken, Task<Agent>> build, HPDAgentHostTransportOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(name);
        Name = name;
        _build = build ?? throw new ArgumentNullException(nameof(build));
        Options = options ?? new HPDAgentHostTransportOptions();
    }

    /// <summary>Hosts an agent that is already built. The host disposes it.</summary>
    public HPDAgentHost(Agent agent, HPDAgentHostTransportOptions? options = null, string name = "")
    {
        Name = name ?? string.Empty;
        _agent = agent ?? throw new ArgumentNullException(nameof(agent));
        Options = options ?? new HPDAgentHostTransportOptions();
    }

    /// <summary>The profile name.</summary>
    public string Name { get; }

    /// <summary>Transport options the hosting services apply.</summary>
    public HPDAgentHostTransportOptions Options { get; }

    /// <summary>The hosted runtime.</summary>
    /// <exception cref="InvalidOperationException">The host has not started.</exception>
    public Agent Agent => _agent ?? throw new InvalidOperationException($"The HPD agent host '{Name}' has not started.");

    /// <summary>The hosted runtime's session store.</summary>
    public ISessionStore Store => Agent.SessionStore;

    /// <summary>Whether the host has a running agent.</summary>
    public bool IsStarted => _agent is not null;

    /// <summary>Builds and starts the agent. Idempotent.</summary>
    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_agent is not null)
            return;
        await _startGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _agent ??= await _build!(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _startGate.Release();
        }
    }

    /// <summary>Stops and disposes the agent.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        if (_agent is { } agent)
            await agent.DisposeAsync().ConfigureAwait(false);
        _startGate.Dispose();
    }
}

/// <summary>Transport behavior of a hosted agent.</summary>
public sealed record HPDAgentHostTransportOptions
{
    /// <summary>Whether <c>DELETE …/threads/{id}?recursive=true</c> may delete a subtree.</summary>
    public bool AllowRecursiveThreadDelete { get; init; }

    /// <summary>Limits applied to definitions created or updated over HTTP.</summary>
    public HPD.Agent.Validation.AgentConfigValidationLimits? ValidationLimits { get; init; }
}

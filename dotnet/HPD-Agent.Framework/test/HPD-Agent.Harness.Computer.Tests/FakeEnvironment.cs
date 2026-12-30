using HPD.Environment.Contracts;

namespace HPD.Agent.ToolHarness.Computer.Tests;

/// <summary>A desktop without a unit behind it. It keeps what is attached to it, as the real one does.</summary>
internal sealed class FakeDesktop(params string[] apps) : IOpenDesktop, IAgentDesktop, IAsyncDisposable
{
    private readonly Dictionary<Type, object> _attached = [];
    private bool _opened;

    public string Id { get; } = Guid.NewGuid().ToString("N");
    public string Name { get; init; } = "qa";
    public SandboxEnforcementLocation EnforcementLocation { get; init; } = SandboxEnforcementLocation.Host;
    public string? Account { get; init; }
    public string? Home { get; init; } = "/home/agent";
    public IReadOnlyList<string> Folders { get; init; } = [];
    public bool ClientsConfined => Account is null;
    public IReadOnlyList<DesktopApp> Apps { get; } = [.. apps.Select(name => new DesktopApp(name, ["/bin/" + name]))];
    public IOpenDesktop? Opened => _opened ? this : null;
    public IOpenDesktop? Running { get; set; }
    public List<string> Started { get; } = [];
    public Action? OnStart { get; set; }
    /// <summary>Why it does not start; null when it does.</summary>
    public Func<Exception>? OnOpen { get; set; }
    public List<DesktopClient> Clients { get; } = [];

    public ValueTask<IOpenDesktop> OpenAsync(CancellationToken cancellationToken = default)
    {
        if (OnOpen is { } fails) throw fails();
        _opened = true;
        Running = this;
        return new(this);
    }

    /// <summary>Whether it ended by itself.</summary>
    public bool Ended { get; set; }

    public ValueTask<bool> IsRunningAsync(CancellationToken cancellationToken = default) => new(!Ended);

    public ValueTask<IProcessInvocationHandle> StartAppAsync(string app, CancellationToken cancellationToken = default)
    {
        Started.Add(app);
        OnStart?.Invoke();
        return new(new FakeProcess());
    }

    public ValueTask<IProcessInvocationHandle> StartClientAsync(DesktopClient client, CancellationToken cancellationToken = default)
    {
        Clients.Add(client);
        throw new IOException("no helper in a test");
    }

    public async ValueTask<T> AttachAsync<T>(Func<IOpenDesktop, CancellationToken, ValueTask<T>> create, CancellationToken cancellationToken = default)
        where T : class, IAsyncDisposable
    {
        if (!_attached.TryGetValue(typeof(T), out var made)) _attached[typeof(T)] = made = await create(this, cancellationToken);
        return (T)made;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var made in _attached.Values) await ((IAsyncDisposable)made).DisposeAsync();
    }
}

/// <summary>An app that runs until it is stopped or <see cref="End"/> is called.</summary>
internal sealed class FakeProcess : IProcessInvocationHandle
{
    private readonly TaskCompletionSource<ProcessInvocationResult> _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public bool Disposed { get; private set; }
    public void End() => _ended.TrySetResult(null!);

    public TargetHandle<ProcessInvocation> Handle => throw new NotSupportedException();
    public ResourceRef<ProcessInvocation>? Resource => null;
    public ProcessInvocationSpec Spec => throw new NotSupportedException();
    public ValueTask WriteStdinAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken = default) => default;
    public ValueTask CloseStdinAsync(CancellationToken cancellationToken = default) => default;
    public ValueTask SignalAsync(ProcessSignal signal, CancellationToken cancellationToken = default) => default;
    public ValueTask StopAsync(ProcessStopRequest request, CancellationToken cancellationToken = default) => default;
    public ValueTask ResizeTerminalAsync(TerminalSpec size, CancellationToken cancellationToken = default) => default;
    public ValueTask<ProcessInvocationResult> WaitAsync(CancellationToken cancellationToken = default) => new(_ended.Task.WaitAsync(cancellationToken));
    public async IAsyncEnumerable<ProcessOutputChunk> ReadOutputAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default) { await Task.CompletedTask; yield break; }
    public ValueTask DisposeAsync() { Disposed = true; return default; }
}

/// <summary>An environment that is nothing but one desktop, given to every agent that asks for it.</summary>
internal sealed class FakeEnvironment(FakeDesktop desktop) : IAgentEnvironment, IEnvironmentSession
{
    public EnvironmentFeatures Features { get; } = new([new EnvironmentFeature(EnvironmentFeatureIds.Desktop)
    {
        Parts = [new EnvironmentFeaturePart(desktop.Name) { Facts = new Dictionary<string, string> { [EnvironmentFeatureFacts.Apps] = string.Join(' ', desktop.Apps.Select(a => a.Name)) } }],
    }]);

    /// <summary>The desktop agents get now. A real environment gives another one when the last ended.</summary>
    public FakeDesktop Desktop { get; set; } = desktop;

    public string Id => "fake";
    public EnvironmentHealth Health => EnvironmentHealth.Ready;
    public ValueTask<IEnvironmentSession> OpenAsync(EnvironmentOpenRequest request, CancellationToken cancellationToken = default) => new(this);
    public ValueTask<IAgentEnvironmentAccess> ForAgentAsync(AgentEnvironmentSettings settings, CancellationToken cancellationToken = default) =>
        new(new Access(settings.Desktop?.Name == Desktop.Name ? Desktop : null));
    public ValueTask DisposeAsync() => Desktop.DisposeAsync();

    private sealed record Access(IAgentDesktop? Desktop) : IAgentEnvironmentAccess
    {
        public string Sandbox => "default";
        public EnvironmentFileAccess? Files => null;
        public EnvironmentCommandAccess? Commands => null;
        public IReadOnlyList<IAgentEnvironmentPart> Parts => [];
    }
}

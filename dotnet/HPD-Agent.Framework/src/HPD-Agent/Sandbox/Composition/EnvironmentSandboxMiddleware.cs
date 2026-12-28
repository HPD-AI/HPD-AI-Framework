namespace HPD.Agent.Sandbox;

using HPD.Agent.Middleware;
using HPD.Environment.Contracts;
using HPD.Environment.Runtime;

/// <summary>Publishes matching workspace and execution bindings from one Environment session.</summary>
public sealed class EnvironmentSandboxMiddleware(
    ISandboxProvisioningProvider provider,
    SandboxSessionRequest request,
    Action<string>? serviceDiagnostics = null)
    : IAgentOwnedMiddleware
{
    private readonly ISandboxProvisioningProvider _provider = provider ?? throw new ArgumentNullException(nameof(provider));
    private readonly SandboxSessionRequest _request = request ?? throw new ArgumentNullException(nameof(request));
    private readonly SemaphoreSlim _gate = new(1, 1);
    private ActiveSession? _current;
    private bool _disposed;

    public bool IsInitialized => _current is not null;
    public ISandboxSession? Session => _current?.Session;
    public EnvironmentProviderRegistry? Registry => _current?.Factory.Registry;
    public IEnvironmentRuntime? Runtime => _current?.Factory.Runtime;

    public Task InitializeAsync(CancellationToken cancellationToken = default) =>
        BindAsync(null, cancellationToken);

    // The session is created by the first turn that runs, not when the agent starts: building an
    // agent does not provision its sandbox.
    public Task BeforeMessageTurnAsync(BeforeMessageTurnContext context, CancellationToken cancellationToken) =>
        BindAsync(context.RuntimeCapabilities, cancellationToken);

    public Task AfterStoppedAsync(AfterStoppedContext context, CancellationToken cancellationToken) =>
        ReleaseAsync(dispose: false);

    public async ValueTask DisposeAsync() => await ReleaseAsync(dispose: true).ConfigureAwait(false);

    private async Task BindAsync(
        IRuntimeCapabilityRegistry? capabilities,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var active = _current ??= await CreateSessionAsync(cancellationToken).ConfigureAwait(false);
            if (capabilities is not null)
            {
                capabilities.Set(active.Factory.Registry!);
                capabilities.Set(active.Factory.Runtime!);
                capabilities.Set(active.Session);
                capabilities.Set(active.Session.Execution);
                capabilities.Set(active.Session.Workspace);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<ActiveSession> CreateSessionAsync(CancellationToken cancellationToken)
    {
        var module = _provider.CreateSessionProvider();
        EnvironmentSandboxBackendFactory? factory = null;
        ISandboxSession? session = null;
        try
        {
            var plan = module.PrepareSandbox(new SandboxProvisioningRequest
            {
                Isolation = _request.Isolation,
                Workspaces = _request.Workspaces,
                Resources = _request.Resources,
                Lifecycle = _request.Lifecycle,
                Image = _request.Image,
                Unit = _request.Unit,
            }, cancellationToken);
            factory = EnvironmentSandboxBackendFactory.Compose(module, plan, serviceDiagnostics);
            session = await factory.CreateSessionAsync(
                _request with
                {
                    Workspaces = plan.Workspaces ?? _request.Workspaces,
                    Isolation = plan.Isolation ?? _request.Isolation,
                },
                cancellationToken).ConfigureAwait(false);
            if (plan.InitializeWorkspace is { } initialize)
                await initialize(session.Workspace.Files, cancellationToken).ConfigureAwait(false);
            return new ActiveSession(factory, plan, session);
        }
        catch
        {
            try
            {
                if (session is not null)
                    await session.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                if (factory is not null)
                    await factory.DisposeAsync().ConfigureAwait(false);
                else if (module is IAsyncDisposable disposable)
                    await disposable.DisposeAsync().ConfigureAwait(false);
            }
            throw;
        }
    }

    private async Task ReleaseAsync(bool dispose)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            _disposed |= dispose;
            List<Exception> failures = [];
            if (Interlocked.Exchange(ref _current, null) is { } active)
            {
                // Services stop, in reverse order, before anything is finalized.
                try { await active.Session.StopServicesAsync().ConfigureAwait(false); }
                catch (Exception error) { failures.Add(error); }
                try
                {
                    if (active.Plan.FinalizeWorkspace is { } finalize)
                        await finalize(active.Session.Workspace.Files).ConfigureAwait(false);
                }
                catch (Exception error) { failures.Add(error); }
                try { await active.Session.DisposeAsync().ConfigureAwait(false); }
                catch (Exception error) { failures.Add(error); }
                try { await active.Factory.DisposeAsync().ConfigureAwait(false); }
                catch (Exception error) { failures.Add(error); }
            }
            if (failures.Count > 0)
                throw new AggregateException("Sandbox session cleanup did not complete.", failures);
        }
        finally
        {
            _gate.Release();
        }
    }

    private sealed record ActiveSession(
        EnvironmentSandboxBackendFactory Factory,
        SandboxProvisioningPlan Plan,
        ISandboxSession Session);
}

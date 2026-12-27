namespace HPD.Agent.Sandbox;

using HPD.Agent.Middleware;
using HPD.Environment.Contracts;
using HPD.Environment.Runtime;

/// <summary>Gives a sandbox opened by <see cref="ProvisionedSandboxFactory"/> the bindings agent tools use.</summary>
public sealed class EnvironmentSandboxBackendFactory : ISandboxBackendFactory, IAsyncDisposable
{
    private readonly ProvisionedSandboxFactory _factory;

    public EnvironmentSandboxBackendFactory(EnvironmentSandboxBackendDefinition definition) =>
        _factory = new ProvisionedSandboxFactory(definition);

    private EnvironmentSandboxBackendFactory(ProvisionedSandboxFactory factory) => _factory = factory;

    public static EnvironmentSandboxBackendFactory Compose(
        ISandboxProvisioningProvider provider,
        SandboxProvisioningPlan plan,
        Action<string>? serviceDiagnostics = null) =>
        new(ProvisionedSandboxFactory.Compose(provider, plan, serviceDiagnostics));

    /// <inheritdoc />
    public SandboxEnforcementLocation EnforcementLocation => _factory.EnforcementLocation;

    /// <summary>Provider selected by this factory.</summary>
    public ProviderId ProviderId => _factory.ProviderId;

    /// <summary>Registered Environment provider surface.</summary>
    public EnvironmentProviderRegistry? Registry => _factory.Registry;

    /// <summary>Environment runtime used to create session resources.</summary>
    public IEnvironmentRuntime? Runtime => _factory.Runtime;

    /// <summary>Registers and activates the provider without creating a host or an execution unit.</summary>
    public Task InitializeAsync(CancellationToken cancellationToken = default) =>
        _factory.InitializeAsync(cancellationToken);

    /// <inheritdoc />
    public ValueTask<SandboxBackendCapabilities> GetCapabilitiesAsync(
        SandboxCapabilitiesQuery query, CancellationToken cancellationToken = default) =>
        _factory.GetCapabilitiesAsync(query, cancellationToken);

    /// <inheritdoc />
    public async ValueTask<ISandboxSession> CreateSessionAsync(
        SandboxSessionRequest request, CancellationToken cancellationToken = default) =>
        new EnvironmentSandboxSession(
            await _factory.CreateSessionAsync(request, cancellationToken).ConfigureAwait(false));

    /// <inheritdoc />
    public ValueTask DisposeAsync() => _factory.DisposeAsync();
}

internal sealed class EnvironmentSandboxSession : ISandboxSession
{
    private readonly ProvisionedSandbox _sandbox;

    public EnvironmentSandboxSession(ProvisionedSandbox sandbox)
    {
        _sandbox = sandbox;
        Workspace = sandbox.Workspace is { } workspace
            ? new RuntimeWorkspaceBinding
            {
                Files = workspace.Files,
                Paths = workspace.Paths,
                WorkingDirectory = workspace.WorkingDirectory,
                Roots = workspace.Roots,
                Content = workspace.Content,
            }
            : EmptyRuntimeWorkspaceBinding.Create(sandbox.ProviderId);
        Execution = new RuntimeProcessExecutionBinding
        {
            EnvironmentId = sandbox.ProviderId.Value,
            EnvironmentRevision = sandbox.Revision,
            Platform = sandbox.Platform,
            EnforcementLocation = sandbox.EnforcementLocation,
            ProcessProvider = sandbox.Processes,
            EnvironmentRuntime = sandbox.Runtime,
            ExecutionTarget = sandbox.Target,
            WorkspaceContent = Workspace.Content,
            Isolation = sandbox.Isolation,
        };
    }

    public SandboxEnforcementLocation EnforcementLocation => _sandbox.EnforcementLocation;
    public RuntimeProcessExecutionBinding Execution { get; }
    public RuntimeWorkspaceBinding Workspace { get; }
    public SandboxBackendCapabilities Capabilities => _sandbox.Capabilities;
    public ISandboxServiceMonitor? Services => _sandbox.Services;
    public ValueTask StopServicesAsync() => _sandbox.StopServicesAsync();
    public ValueTask DisposeAsync() => _sandbox.DisposeAsync();
}

namespace HPD.Environment.Runtime;

using HPD.Environment.Contracts;

/// <summary>
/// Provider-specific inputs required by the backend-neutral sandbox composer.
/// </summary>
public sealed record EnvironmentSandboxBackendDefinition
{
    /// <summary>Concrete Environment provider module.</summary>
    public required IProviderModule Module { get; init; }

    /// <summary>Component that enforces the sandbox policy.</summary>
    public required SandboxEnforcementLocation EnforcementLocation { get; init; }

    /// <summary>Constructs a provider-specific runtime-host request.</summary>
    public required Func<SandboxSessionRequest, RuntimeHostSpec>
        HostSpecFactory { get; init; }

    /// <summary>Constructs an execution-unit request after the host exists.</summary>
    public Func<SandboxSessionRequest, ResourceRef<RuntimeHost>,
        ExecutionUnitSpec> UnitSpecFactory { get; init; } =
        static (_, host) => new ExecutionUnitSpec
        {
            PreferredHost = host,
        };

    /// <summary>
    /// Builds the activation request for provider activators. Backends with
    /// activators must provide this factory; in-process backends may omit it.
    /// </summary>
    public Func<IProviderActivator, ProviderActivationSpec>?
        ActivationSpecFactory { get; init; }

    /// <summary>Refines the provider report for the requested sandbox policy.</summary>
    public Func<SandboxCapabilitiesQuery, ProviderCapabilityReport, ProviderCapabilityReport>?
        RefineCapabilities { get; init; }

    /// <summary>Receives process output and supervision diagnostics.</summary>
    public Action<string>? ProcessDiagnostics { get; init; }
}

/// <summary>
/// Opens sandboxes on one provider. They share its runtime host, which is made for the first of them and deleted with the
/// factory; each has an execution unit, folders and rules of its own.
/// </summary>
public sealed class ProvisionedSandboxFactory : IAsyncDisposable
{
    private readonly EnvironmentSandboxBackendDefinition _definition;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private readonly SemaphoreSlim _hostLock = new(1, 1);
    private readonly List<(
        IProviderActivator Activator,
        TargetHandle<ProviderActivation> Handle)> _activations = [];
    private EnvironmentProviderRegistry? _registry;
    private InMemoryEnvironmentRuntime? _runtime;
    private ResourceSnapshot<RuntimeHost, RuntimeHostSpec, RuntimeHostStatus>? _host;
    private bool _disposed;

    public ProvisionedSandboxFactory(
        EnvironmentSandboxBackendDefinition definition)
    {
        _definition = definition ??
            throw new ArgumentNullException(nameof(definition));
    }

    public static ProvisionedSandboxFactory Compose(
        ISandboxProvisioningProvider provider,
        SandboxProvisioningPlan plan,
        Action<string>? processDiagnostics = null) =>
        new(Define(provider, plan, processDiagnostics));

    private static EnvironmentSandboxBackendDefinition Define(
        IProviderModule provider, SandboxProvisioningPlan plan, Action<string>? processDiagnostics) => new()
        {
            Module = provider,
            EnforcementLocation = plan.EnforcementLocation,
            HostSpecFactory = _ => plan.Host,
            RefineCapabilities = (_, report) => plan.RefineCapabilities?.Invoke(report) ?? report,
            UnitSpecFactory = (_, host) => plan.CreateUnit?.Invoke(host) ?? new ExecutionUnitSpec { PreferredHost = host },
            ActivationSpecFactory = plan.Activation is { } activation ? _ => activation : null,
            ProcessDiagnostics = processDiagnostics,
        };

    /// <summary>Component that enforces the policy.</summary>
    public SandboxEnforcementLocation EnforcementLocation => _definition.EnforcementLocation;

    /// <summary>Provider selected by this factory.</summary>
    public ProviderId ProviderId => _definition.Module.Descriptor.Id;

    /// <summary>Registered Environment provider surface.</summary>
    public EnvironmentProviderRegistry? Registry => _registry;

    /// <summary>Environment runtime used to create session resources.</summary>
    public IEnvironmentRuntime? Runtime => _runtime;

    /// <summary>
    /// Registers and activates the selected Environment provider without
    /// creating a runtime host or execution unit.
    /// </summary>
    public Task InitializeAsync(
        CancellationToken cancellationToken = default) =>
        EnsureInitializedAsync(cancellationToken);

    /// <summary>Reports what the provider can enforce for a prospective sandbox.</summary>
    public ValueTask<SandboxBackendCapabilities>
        GetCapabilitiesAsync(
            SandboxCapabilitiesQuery query,
            CancellationToken cancellationToken = default) =>
        GetCapabilitiesAsync(_definition, query, cancellationToken);

    private async ValueTask<SandboxBackendCapabilities>
        GetCapabilitiesAsync(
            EnvironmentSandboxBackendDefinition definition,
            SandboxCapabilitiesQuery query,
            CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        ProviderCapabilityReport report = await _registry!
            .GetCapabilitiesAsync(
                ProviderId,
                new ProviderCapabilityQuery(
                    HostPlatform: null,
                    GuestPlatform: null,
                    Scope: null),
                cancellationToken)
            .ConfigureAwait(false);
        report = definition.RefineCapabilities?.Invoke(query, report) ?? report;
        return new SandboxBackendCapabilities(
            report,
            report.Capabilities
                .Where(fact =>
                    fact.Id.Value.StartsWith(
                        StandardSandboxEnvironmentCapabilities.Prefix,
                        StringComparison.Ordinal) ||
                    fact.Id.Value.StartsWith(
                        StandardWorkspaceEnvironmentCapabilities.Prefix,
                        StringComparison.Ordinal))
                .Select(fact => new SandboxCapabilityFact(
                    fact,
                    definition.EnforcementLocation))
                .ToArray());
    }

    /// <summary>Opens a sandbox, or throws before creating anything when a requirement cannot be enforced.</summary>
    public ValueTask<ProvisionedSandbox> CreateSessionAsync(
        SandboxSessionRequest request,
        CancellationToken cancellationToken = default) =>
        CreateSessionAsync(_definition, request, cancellationToken);

    /// <summary>Opens a sandbox the provider planned separately. Its host is the factory's, whatever the plan says of one.</summary>
    internal ValueTask<ProvisionedSandbox> CreateSessionAsync(
        SandboxProvisioningPlan plan,
        SandboxSessionRequest request,
        CancellationToken cancellationToken) =>
        CreateSessionAsync(Define(_definition.Module, plan, _definition.ProcessDiagnostics), request, cancellationToken);

    private async ValueTask<ProvisionedSandbox> CreateSessionAsync(
        EnvironmentSandboxBackendDefinition definition,
        SandboxSessionRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateWorkspaceRequests(request.Workspaces);

        SandboxCapabilitiesQuery capabilityQuery = new()
        {
            Isolation = request.Isolation,
            Process = request.Process,
            Workspaces = request.Workspaces,
            Resources = request.Resources,
            PreferredProvider = request.PreferredProvider,
        };
        SandboxBackendCapabilities capabilities =
            await GetCapabilitiesAsync(
                definition,
                capabilityQuery,
                cancellationToken).ConfigureAwait(false);
        SandboxCapabilityAdmission.EnsureAdmitted(request, capabilities);
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

        RuntimeHostSpec hostSpec =
            definition.HostSpecFactory(request);
        ensurePreferredProvider(hostSpec);
        var host = await HostAsync(hostSpec, cancellationToken).ConfigureAwait(false);
        ResourceRef<RuntimeHost> hostRef = new(
            host.Metadata.Id,
            host.Metadata.Scope,
            host.Metadata.Generation);
        ResourceRef<ExecutionUnit>? unitRef = null;
        SandboxProcessSupervisor? processes = null;
        var projections = new List<SandboxWorkspaceProjection>();
        var attachments = new List<WorkspaceFileStoreAttachment>();
        try
        {
            ExecutionUnitSpec unitSpec =
                definition.UnitSpecFactory(request, hostRef);
            ResourceSnapshot<
                ExecutionUnit,
                ExecutionUnitSpec,
                ExecutionUnitStatus> unit =
                await _runtime!.EnsureExecutionUnitAsync(
                    unitSpec with { PreferredHost = hostRef },
                    cancellationToken).ConfigureAwait(false);
            EnsureUnitReady(unit);
            unitRef = new ResourceRef<ExecutionUnit>(
                unit.Metadata.Id,
                unit.Metadata.Scope,
                unit.Metadata.Generation);

            IProcessProvider processProvider =
                _registry!.ProcessProviders.Single(provider =>
                    provider.ProviderId.Equals(ProviderId));
            ProvisionedWorkspace? workspace =
                await CreateWorkspaceBindingAsync(
                        request.Workspaces,
                        hostRef,
                        unitRef.Value,
                        unit.Status.Handle!.Value,
                        projections,
                        attachments,
                        cancellationToken)
                    .ConfigureAwait(false);
            TargetHandle<ExecutionUnit> target = unit.Status.Handle!.Value;
            if (request.Processes.Count > 0)
            {
                // After the unit and its workspaces exist, before the session is returned.
                processes = await SandboxProcessSupervisor.StartAsync(
                        processProvider,
                        target,
                        request.Isolation,
                        request.Processes,
                        definition.ProcessDiagnostics,
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            return new ProvisionedSandbox(_runtime, unitRef.Value, projections, attachments, processes)
            {
                ProviderId = ProviderId,
                EnforcementLocation = definition.EnforcementLocation,
                Revision = host.Metadata.Generation.Value,
                Platform = host.Spec.Platform,
                Processes = processProvider,
                Target = target,
                Isolation = request.Isolation,
                Workspace = workspace,
                Programs = request.Programs.SelectMany(static program => program.Commands.Keys).Order(StringComparer.Ordinal).ToArray(),
                Capabilities = capabilities,
            };
        }
        catch
        {
            if (processes is not null)
                await processes.DisposeAsync().ConfigureAwait(false);
            await CleanupFailedSessionAsync(
                    unitRef,
                    projections,
                    attachments)
                .ConfigureAwait(false);
            throw;
        }

        void ensurePreferredProvider(RuntimeHostSpec spec)
        {
            if (spec.PreferredProvider is { } preferred &&
                !preferred.Equals(ProviderId))
            {
                throw new SandboxCapabilityAdmissionException(
                    new SandboxCapabilityAssessment(
                        false,
                        [
                            new SandboxCapabilityIssue(
                                StandardSandboxEnvironmentCapabilities
                                    .ProcessExecution,
                                CapabilityState.Unsupported,
                                $"Backend factory '{ProviderId.Value}' cannot create the requested provider '{preferred.Value}'.",
                                definition.EnforcementLocation),
                        ]));
            }
        }
    }

    private async ValueTask<ResourceSnapshot<RuntimeHost, RuntimeHostSpec, RuntimeHostStatus>> HostAsync(
        RuntimeHostSpec spec, CancellationToken cancellationToken)
    {
        await _hostLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_host is not null)
                return _host;
            var host = await _runtime!.EnsureHostAsync(spec, cancellationToken).ConfigureAwait(false);
            EnsureHostReady(host.Metadata.Id, await WaitUntilReadyAsync(spec, host.Status, cancellationToken).ConfigureAwait(false));
            return _host = host;
        }
        finally
        {
            _hostLock.Release();
        }
    }

    private async ValueTask<ProvisionedWorkspace?>
        CreateWorkspaceBindingAsync(
            IReadOnlyList<SandboxWorkspaceRequest> requests,
            ResourceRef<RuntimeHost> host,
            ResourceRef<ExecutionUnit> unit,
            TargetHandle<ExecutionUnit> unitHandle,
            ICollection<SandboxWorkspaceProjection> projections,
            ICollection<WorkspaceFileStoreAttachment> attachments,
            CancellationToken cancellationToken)
    {
        if (requests.Count == 0)
        {
            return null;
        }

        IWorkspaceFileStoreProvider fileStoreProvider =
            _registry!.WorkspaceFileStoreProviders.SingleOrDefault(
                provider => provider.ProviderId.Equals(ProviderId)) ??
            throw new NotSupportedException(
                $"Provider '{ProviderId.Value}' does not expose workspace file access.");
        var roots = new List<WorkspaceRootBinding>(requests.Count);
        foreach (SandboxWorkspaceRequest request in requests)
        {
            ResourceSnapshot<
                ContentProjection,
                ContentProjectionSpec,
                ContentProjectionStatus> projection =
                await _runtime!.EnsureAsync(
                        new ContentProjectionSpec
                        {
                            Source = request.Source,
                            Target = new ContentProjectionTarget
                            {
                                Host = host,
                                Unit = unit,
                            },
                            View = new ProjectionView
                            {
                                Kind = ProjectionViewKind.FilesystemTree,
                                GuestPath = new GuestPath(
                                    request.ExecutionPath.Value),
                            },
                            Role = request.Role,
                            AccessMode = request.Root.Access,
                            SyncPolicy = request.SyncPolicy,
                            Lifecycle =
                                ContentProjectionLifecycle.ExecutionUnit,
                            FinalizationPolicy =
                                request.FinalizationPolicy,
                            SecurityPolicy = request.SecurityPolicy,
                        },
                        cancellationToken)
                    .ConfigureAwait(false);
            var projectionRef = new ResourceRef<ContentProjection>(
                projection.Metadata.Id,
                projection.Metadata.Scope,
                projection.Metadata.Generation);
            projections.Add(new SandboxWorkspaceProjection(
                projectionRef,
                request.FinalizationPolicy));

            WorkspaceFileStoreAttachment attachment =
                await fileStoreProvider.OpenAsync(
                        new WorkspaceFileStoreSpec
                        {
                            RootId = request.Root.Id,
                            Source = request.Source,
                            ExecutionPath =
                                request.ExecutionPath,
                            Access = request.Root.Access,
                            PathSemantics =
                                request.Root.PathSemantics,
                        },
                        unitHandle,
                        cancellationToken)
                    .ConfigureAwait(false);
            attachments.Add(attachment);
            WorkspaceExecutionPath defaultExecutionPath =
                attachment.Paths.ToExecutionPath(
                    request.Root.DefaultExecutionPath);
            if (!IsExecutionDirectoryWithin(
                    defaultExecutionPath,
                    request.ExecutionPath,
                    request.Root.PathSemantics.CaseSensitive))
            {
                throw new InvalidOperationException(
                    $"Workspace root '{request.Root.Id.Value}' maps its default directory outside the verified projection.");
            }
            roots.Add(request.Root);
        }

        WorkspaceRootBinding firstRoot = roots[0];
        WorkspaceFileStoreRegistration[] registrations =
            requests.Select((request, index) =>
                    new WorkspaceFileStoreRegistration(
                        request.Root.Id,
                        attachments.ElementAt(index)))
                .ToArray();
        return new ProvisionedWorkspace
        {
            Files = attachments.Count == 1
                ? attachments.First().Files
                : new CompositeWorkspaceFileStore(registrations),
            Paths = attachments.Count == 1
                ? attachments.First().Paths
                : new CompositeWorkspacePathMapper(registrations),
            WorkingDirectory = firstRoot.DefaultExecutionPath,
            Roots = roots,
            Content = firstRoot.Content,
        };
    }

    private static void ValidateWorkspaceRequests(
        IReadOnlyList<SandboxWorkspaceRequest> workspaces)
    {
        HashSet<WorkspaceRootId> rootIds = [];
        foreach (SandboxWorkspaceRequest workspace in workspaces)
        {
            if (workspace.Root.Id.Value.Length == 0)
            {
                throw new ArgumentException(
                    "Every sandbox workspace requires a non-empty logical root identifier.",
                    nameof(workspaces));
            }
            if (!rootIds.Add(workspace.Root.Id))
            {
                throw new ArgumentException(
                    $"Sandbox workspace root '{workspace.Root.Id.Value}' is duplicated.",
                    nameof(workspaces));
            }
            if (workspace.ExecutionPath.Value.Length == 0)
            {
                throw new ArgumentException(
                    "Every sandbox workspace requires an execution path.",
                    nameof(workspaces));
            }
        }
    }

    private static bool IsExecutionDirectoryWithin(
        WorkspaceExecutionPath directory,
        WorkspaceExecutionPath root,
        bool caseSensitive)
    {
        static string Normalize(string value) =>
            value.Replace('\\', '/')
                .TrimEnd('/');
        string candidate = Normalize(directory.Value);
        string boundary = Normalize(root.Value);
        StringComparison comparison = caseSensitive
            ? StringComparison.Ordinal
            : StringComparison.OrdinalIgnoreCase;
        return string.Equals(candidate, boundary, comparison) ||
            candidate.StartsWith(boundary + "/", comparison);
    }

    private async ValueTask CleanupFailedSessionAsync(
        ResourceRef<ExecutionUnit>? unit,
        IReadOnlyList<SandboxWorkspaceProjection> projections,
        IReadOnlyList<WorkspaceFileStoreAttachment> attachments)
    {
        foreach (WorkspaceFileStoreAttachment attachment in
                 attachments.Reverse())
        {
            await attachment.DisposeAsync().ConfigureAwait(false);
        }
        foreach (SandboxWorkspaceProjection projection in
                 projections.Reverse())
        {
            await _runtime!.ReleaseAsync(
                    projection.Projection)
                .ConfigureAwait(false);
        }
        if (unit is { } unitRef)
        {
            await _runtime!.DeleteExecutionUnitAsync(unitRef)
                .ConfigureAwait(false);
        }
    }

    private async Task EnsureInitializedAsync(
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_runtime is not null)
        {
            return;
        }

        await _initLock.WaitAsync(cancellationToken)
            .ConfigureAwait(false);
        try
        {
            if (_runtime is not null)
            {
                return;
            }

            EnvironmentProviderRegistry registry = new();
            registry.RegisterModule(_definition.Module);
            foreach (IProviderActivator activator in
                     registry.ProviderActivators)
            {
                ProviderActivationSpec spec =
                    _definition.ActivationSpecFactory?.Invoke(activator) ??
                    throw new InvalidOperationException(
                        $"Sandbox backend '{ProviderId.Value}' has provider activators but no activation specification factory.");
                ResourceSnapshot<
                    ProviderActivation,
                    ProviderActivationSpec,
                    ProviderActivationStatus> activation =
                    await activator.ActivateAsync(
                        spec,
                        cancellationToken).ConfigureAwait(false);
                if (activation.Status.ActivationPhase !=
                    ProviderActivationPhase.Ready ||
                    activation.Status.ActivationHandle is null)
                {
                    throw new InvalidOperationException(
                        $"Sandbox provider activation failed for '{ProviderId.Value}': " +
                        string.Join(
                            " | ",
                            activation.Status.Diagnostics.Select(
                                diagnostic =>
                                    $"{diagnostic.Code.Value}: {diagnostic.Message}")));
                }

                _activations.Add((
                    activator,
                    activation.Status.ActivationHandle.Value));
            }

            _registry = registry;
            _runtime = new InMemoryEnvironmentRuntime(registry);
        }
        finally
        {
            _initLock.Release();
        }
    }

    /// <summary>A host that boots is started long before it is ready; the provider's readiness gates say how long to ask.</summary>
    private async ValueTask<RuntimeHostStatus> WaitUntilReadyAsync(
        RuntimeHostSpec spec, RuntimeHostStatus status, CancellationToken cancellationToken)
    {
        if (spec.Bootstrap?.ReadinessGates is not { Count: > 0 } gates || status.Handle is not { } handle)
            return status;
        IRuntimeHostProvider provider = _registry!.RuntimeHostProviders.Single(candidate => candidate.ProviderId.Equals(ProviderId));
        RetryPolicy retry = gates.MaxBy(gate => gate.Retry.MaxAttempts * (gate.Retry.Delay ?? TimeSpan.Zero))!.Retry;
        for (int attempt = 0; attempt < retry.MaxAttempts && status.HostPhase is
                 RuntimeHostPhase.Declared or RuntimeHostPhase.Preparing or RuntimeHostPhase.Starting or RuntimeHostPhase.Running; attempt++)
        {
            await Task.Delay(retry.Delay ?? TimeSpan.Zero, cancellationToken).ConfigureAwait(false);
            status = await provider.GetStatusAsync(handle, cancellationToken).ConfigureAwait(false);
        }

        return status;
    }

    private static void EnsureHostReady(ResourceId<RuntimeHost> id, RuntimeHostStatus status)
    {
        if (status.HostPhase == RuntimeHostPhase.Ready && status.Handle is not null)
            return;

        throw new InvalidOperationException(
            $"Runtime host '{id.Value}' is not ready but {status.HostPhase}. " +
            string.Join(" | ", status.Diagnostics.Select(diagnostic => $"{diagnostic.Code.Value}: {diagnostic.Message}")));
    }

    private void EnsureUnitReady(
        ResourceSnapshot<
            ExecutionUnit,
            ExecutionUnitSpec,
            ExecutionUnitStatus> unit)
    {
        if (unit.Status.UnitPhase == ExecutionUnitPhase.Ready &&
            unit.Status.Handle is not null)
        {
            return;
        }

        throw new InvalidOperationException(
            $"Execution unit '{unit.Metadata.Id.Value}' is not ready: " +
            string.Join(
                " | ",
                unit.Status.Diagnostics.Select(diagnostic =>
                    $"{diagnostic.Code.Value}: {diagnostic.Message}")));
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        List<Exception> failures = [];
        try
        {
            if (_runtime is not null && await _runtime.DeleteHostAsync().ConfigureAwait(false) is { Deleted: false } kept)
                failures.Add(new InvalidOperationException($"The host was not removed: {string.Join(" ", kept.Diagnostics.Select(diagnostic => diagnostic.Message))}"));
        }
        catch (Exception error) { failures.Add(error); }
        foreach (var (activator, handle) in _activations.AsEnumerable().Reverse())
        {
            try
            {
                await activator.StopAsync(
                    handle,
                    new ProviderStopOptions(
                        TimeSpan.FromSeconds(2),
                        Force: true,
                        Reason: "sandbox backend factory dispose"))
                    .ConfigureAwait(false);
            }
            catch (Exception error) { failures.Add(error); }
        }

        _activations.Clear();
        _runtime = null;
        _registry = null;
        _host = null;
        try
        {
            if (_definition.Module is IAsyncDisposable disposable)
                await disposable.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception error) { failures.Add(error); }
        finally
        {
            _initLock.Dispose();
            _hostLock.Dispose();
        }

        if (failures.Count != 0)
            throw new AggregateException("Sandbox provider cleanup did not complete.", failures);
    }
}

namespace HPD.Environment.HostProcess.Tests;

using System.Reflection;
using HPD.Environment.Contracts;
using HPD.Environment.Runtime;

/// <summary>An environment whose units can end on their own, as a container can.</summary>
public sealed class EnvironmentHealthTests : IDisposable
{
    private readonly string _folder = Directory.CreateDirectory(
        Path.Combine(AppContext.BaseDirectory, "health", Guid.NewGuid().ToString("N"))).FullName;
    private readonly Units _units = new();

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public async Task AUnitThatEnded_IsReplaced_AndTheOthersStay()
    {
        await using var session = await OpenAsync();
        var reader = new AgentEnvironmentSettings { Files = AgentFileAccess.ReadOnly };
        var writer = new AgentEnvironmentSettings();
        var first = await session.ForAgentAsync(writer);
        var other = await session.ForAgentAsync(reader);

        _units.End(first.Commands!.Target);
        var second = await session.ForAgentAsync(writer);

        Assert.NotEqual(first.Commands.Target, second.Commands!.Target);
        Assert.Equal(second.Commands.Target, (await session.ForAgentAsync(writer)).Commands!.Target);
        Assert.Equal(other.Commands!.Target, (await session.ForAgentAsync(reader)).Commands!.Target);
        Assert.Equal(EnvironmentHealthState.Ready, session.Health.State);
    }

    [Fact]
    public async Task AUnitThatCannotBeReplaced_IsReported_UntilItIs()
    {
        await using var session = await OpenAsync();
        var settings = new AgentEnvironmentSettings();
        var first = await session.ForAgentAsync(settings);

        _units.End(first.Commands!.Target);
        _units.RefuseNew = true;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            await Assert.ThrowsAnyAsync<Exception>(async () => await session.ForAgentAsync(settings));
            Assert.Equal(EnvironmentHealthState.Degraded, session.Health.State);
            var failed = Assert.Single(session.Health.Failed);
            Assert.Equal(new EnvironmentPartRef(EnvironmentPartKinds.Sandbox, EnvironmentPartNames.Default), failed.Part);
            Assert.Equal("The unit ended.", failed.Message);
        }

        _units.RefuseNew = false;
        await session.ForAgentAsync(settings);
        Assert.Equal(EnvironmentHealthState.Ready, session.Health.State);
    }

    [Fact]
    public async Task ARestartedUnitThatCannotBeReplaced_IsLost_UntilItIs()
    {
        await using var session = await OpenAsync();
        var settings = new AgentEnvironmentSettings();
        _units.RefuseNew = true;
        // Nobody had one yet, so nothing is lost.
        Assert.NotEqual(EnvironmentErrorCodes.Lost, CodeOf(await Record.ExceptionAsync(async () => await session.ForAgentAsync(settings))));

        _units.RefuseNew = false;
        await session.ForAgentAsync(settings);
        await ((IEnvironmentManager)session).RestartAsync(new(EnvironmentPartKinds.Sandbox, EnvironmentPartNames.Default));
        _units.RefuseNew = true;
        for (int attempt = 0; attempt < 2; attempt++)
            Assert.Equal(EnvironmentErrorCodes.Lost, CodeOf(await Record.ExceptionAsync(async () => await session.ForAgentAsync(settings))));

        _units.RefuseNew = false;
        await session.ForAgentAsync(settings);
        Assert.Equal(EnvironmentHealthState.Ready, session.Health.State);

        static string? CodeOf(Exception? error) => (Assert.IsAssignableFrom<Exception>(error) as AgentEnvironmentException)?.Code;
    }

    [Fact]
    public async Task AProviderThatCannotBeAsked_LosesNothing()
    {
        await using var session = await OpenAsync();
        var settings = new AgentEnvironmentSettings();
        var first = await session.ForAgentAsync(settings);

        _units.Unreachable = true;
        Assert.Equal(first.Commands!.Target, (await session.ForAgentAsync(settings)).Commands!.Target);
        _units.Unreachable = false;
        Assert.Equal(first.Commands.Target, (await session.ForAgentAsync(settings)).Commands!.Target);
    }

    private ValueTask<IEnvironmentSession> OpenAsync() =>
        new FragileEnvironment(_folder, _units).OpenAsync(new EnvironmentOpenRequest { RuntimeId = "health" });

    private sealed class Units
    {
        private readonly HashSet<TargetHandle<ExecutionUnit>> _ended = [];
        internal bool RefuseNew { get; set; }
        internal bool Unreachable { get; set; }
        internal void End(TargetHandle<ExecutionUnit> unit) => _ended.Add(unit);
        internal bool HasEnded(TargetHandle<ExecutionUnit> unit) => _ended.Contains(unit);
    }

    private sealed class FragileEnvironment(string folder, Units units) : ProvisionedEnvironment(folder)
    {
        protected override IReadOnlyList<NetworkEgressMode> InternetModes { get; } = [NetworkEgressMode.Blocked];
        protected override ProcessIsolationPolicy BaseIsolation { get; } =
            ProcessIsolationPolicy.Default with { Mode = ProcessIsolationMode.Isolated };
        protected override ISandboxProvisioningProvider CreateProvider() =>
            new FragileProvider(new HostProcessProviderModule(), units);
        protected override string ExecutionPath(string name, FolderDefinition folder) => folder.Path;
    }

    private sealed class FragileProvider(ISandboxProvisioningProvider inner, Units units) : ISandboxProvisioningProvider, IAsyncDisposable
    {
        public ProviderDescriptor Descriptor => inner.Descriptor;
        public void RegisterJsonTypes(IProviderJsonTypeRegistry registry) => inner.RegisterJsonTypes(registry);
        public SandboxProvisioningPlan PrepareSandbox(SandboxProvisioningRequest request, CancellationToken cancellationToken = default) =>
            inner.PrepareSandbox(request, cancellationToken);

        public void Register(IProviderRegistrationBuilder builder)
        {
            var wrapping = DispatchProxy.Create<IProviderRegistrationBuilder, WrappingBuilder>();
            ((WrappingBuilder)(object)wrapping).Set(builder, units);
            inner.Register(wrapping);
        }

        public ValueTask DisposeAsync() => inner is IAsyncDisposable disposable ? disposable.DisposeAsync() : default;
    }

    public class WrappingBuilder : DispatchProxy
    {
        private IProviderRegistrationBuilder _inner = null!;
        private Units _units = null!;

        internal void Set(IProviderRegistrationBuilder inner, object units) => (_inner, _units) = (inner, (Units)units);

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (args is [IExecutionUnitProvider provider])
                args = [new FragileUnits(provider, _units)];
            return method!.Invoke(_inner, args);
        }
    }

    private sealed class FragileUnits(IExecutionUnitProvider inner, Units units) : IExecutionUnitProvider
    {
        public ProviderId ProviderId => inner.ProviderId;

        public ValueTask<ExecutionUnitStatus> EnsureAsync(ResourceMetadata<ExecutionUnit> metadata, ExecutionUnitSpec spec,
            ExecutionUnitStatus? observed, CancellationToken cancellationToken = default) =>
            units.RefuseNew ? throw new InvalidOperationException("No room.") : inner.EnsureAsync(metadata, spec, observed, cancellationToken);

        public ValueTask<ExecutionUnitStatus> StopAsync(TargetHandle<ExecutionUnit> unit, StopPolicy policy, CancellationToken cancellationToken = default) =>
            inner.StopAsync(unit, policy, cancellationToken);

        public ValueTask DeleteAsync(ResourceRef<ExecutionUnit> unit, CancellationToken cancellationToken = default) =>
            inner.DeleteAsync(unit, cancellationToken);

        public async ValueTask<ExecutionUnitStatus> GetStatusAsync(TargetHandle<ExecutionUnit> unit, CancellationToken cancellationToken = default)
        {
            if (units.Unreachable)
                throw new InvalidOperationException("The engine does not answer.");
            var status = await inner.GetStatusAsync(unit, cancellationToken);
            return !units.HasEnded(unit) ? status : status with
            {
                Phase = ResourcePhase.Failed,
                UnitPhase = ExecutionUnitPhase.Failed,
                Diagnostics = [new Diagnostic { Severity = DiagnosticSeverity.Error, Code = new DiagnosticCode("ended"), Message = "The unit ended." }],
            };
        }
    }
}

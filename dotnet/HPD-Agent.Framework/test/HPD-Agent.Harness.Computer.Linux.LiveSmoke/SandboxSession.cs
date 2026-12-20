using HPD.Agent.Middleware;
using HPD.Environment.Contracts;
using HPD.Environment.HostProcess;
using HPD.Environment.Runtime;

namespace HPD.Agent.ToolHarness.Computer.LiveSmoke;

/// <summary>
/// An HPD Environment session on the host (the HostProcess provider: registry, runtime, host, execution unit), and the
/// process binding the Agent's sandbox would publish for it. Isolation is Disabled on purpose: driving the host's own
/// desktop is host authority (HostProcess sandboxing hides the display, the session bus and AT-SPI), so the smoke states
/// it instead of carving holes in a sandbox. A container or VM unit is where isolation and a desktop meet.
/// </summary>
internal sealed class SandboxSession : IAsyncDisposable
{
    private readonly HostProcessProviderModule _module;
    private readonly InMemoryEnvironmentRuntime _runtime;
    private readonly ResourceRef<ExecutionUnit> _unit;

    private SandboxSession(HostProcessProviderModule module, InMemoryEnvironmentRuntime runtime, ResourceRef<ExecutionUnit> unit, RuntimeProcessExecutionBinding binding)
    {
        _module = module;
        _runtime = runtime;
        _unit = unit;
        Binding = binding;
    }

    public RuntimeProcessExecutionBinding Binding { get; }

    public static async Task<SandboxSession> CreateAsync()
    {
        var module = new HostProcessProviderModule();
        var registry = new EnvironmentProviderRegistry();
        registry.RegisterModule(module);
        var runtime = new InMemoryEnvironmentRuntime(registry);
        var host = await runtime.EnsureHostAsync(new RuntimeHostSpec
        {
            PreferredProvider = HostProcessProviderDescriptor.ProviderId,
            Platform = HostProcessProviderDescriptor.CurrentPlatform(),
        });
        var hostRef = new ResourceRef<RuntimeHost>(host.Metadata.Id, host.Metadata.Scope, host.Metadata.Generation);
        var unit = await runtime.EnsureExecutionUnitAsync(new ExecutionUnitSpec { PreferredHost = hostRef });
        var unitRef = new ResourceRef<ExecutionUnit>(unit.Metadata.Id, unit.Metadata.Scope, unit.Metadata.Generation);
        var binding = new RuntimeProcessExecutionBinding
        {
            EnvironmentId = "computer-smoke",
            EnvironmentRevision = 1,
            ProcessProvider = module.ProcessProvider,
            EnvironmentRuntime = runtime,
            ExecutionTarget = unit.Status.Handle!.Value,
            Isolation = ProcessIsolationPolicy.Default with { Mode = ProcessIsolationMode.Disabled },
        };
        return new SandboxSession(module, runtime, unitRef, binding);
    }

    /// <summary>The desktop session variables the helper needs, passed explicitly (the unit's environment is not assumed).</summary>
    public static IReadOnlyDictionary<string, string?> DesktopEnvironment() =>
        new[] { "DISPLAY", "WAYLAND_DISPLAY", "XDG_RUNTIME_DIR", "SWAYSOCK", "DBUS_SESSION_BUS_ADDRESS", "DOTNET_ROOT", "PATH", "HOME" }
            .Select(n => (n, v: System.Environment.GetEnvironmentVariable(n)))
            .Where(x => x.v is not null)
            .ToDictionary(x => x.n, x => x.v, StringComparer.Ordinal);

    public async ValueTask DisposeAsync()
    {
        await _runtime.DeleteExecutionUnitAsync(_unit);
        await _runtime.DeleteHostAsync();
        await _module.DisposeAsync();
    }
}

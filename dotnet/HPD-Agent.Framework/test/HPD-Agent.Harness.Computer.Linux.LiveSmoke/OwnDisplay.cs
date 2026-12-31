using HPD.Environment.Contracts;
using HPD.Environment.HostProcess;
using HPD.Environment.Runtime;

namespace HPD.Agent.ToolHarness.Computer.LiveSmoke;

/// <summary>
/// The display this program runs on, as a desktop: a client is a process of a Host Process unit. Isolation is Disabled on purpose: driving the
/// host's own desktop is host authority (Host Process sandboxing hides the display, the session bus and AT-SPI), so the smoke states it instead
/// of carving holes in a sandbox. No environment offers this; a desktop of its own is where isolation and a desktop meet.
/// </summary>
internal sealed class OwnDisplay : IOpenDesktop, IAsyncDisposable
{
    // The unit's environment is not assumed.
    private static readonly string[] Passed = ["DISPLAY", "WAYLAND_DISPLAY", "XDG_RUNTIME_DIR", "SWAYSOCK", "DBUS_SESSION_BUS_ADDRESS", "DOTNET_ROOT", "PATH", "HOME"];

    private readonly HostProcessProviderModule _module;
    private readonly InMemoryEnvironmentRuntime _runtime;
    private readonly ResourceRef<ExecutionUnit> _unit;
    private readonly TargetHandle<ExecutionUnit> _target;

    private OwnDisplay(HostProcessProviderModule module, InMemoryEnvironmentRuntime runtime, ResourceRef<ExecutionUnit> unit, TargetHandle<ExecutionUnit> target) =>
        (_module, _runtime, _unit, _target) = (module, runtime, unit, target);

    public string Id { get; } = Guid.NewGuid().ToString("N");
    public string Name => "own-display";
    public SandboxEnforcementLocation EnforcementLocation => SandboxEnforcementLocation.Host;
    public string? Account => null;
    public string? Home => System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile);
    public IReadOnlyList<string> Folders => [];
    public bool ClientsConfined => false;

    public static async Task<OwnDisplay> CreateAsync()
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
        return new OwnDisplay(module, runtime, new(unit.Metadata.Id, unit.Metadata.Scope, unit.Metadata.Generation), unit.Status.Handle!.Value);
    }

    public ValueTask<bool> IsRunningAsync(CancellationToken cancellationToken = default) => new(true);

    public ValueTask<IProcessInvocationHandle> StartAppAsync(string app, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public ValueTask<IProcessInvocationHandle> StartClientAsync(DesktopClient client, CancellationToken cancellationToken = default)
    {
        var environment = new Dictionary<string, string?>(client.Environment, StringComparer.Ordinal);
        foreach (var name in Passed)
            if (System.Environment.GetEnvironmentVariable(name) is { } value) environment.TryAdd(name, value);
        return _module.ProcessProvider.StartAsync(new ProcessInvocationSpec
        {
            Target = _target,
            Role = ProcessRole.Sidecar,
            Command = new ProcessCommandSpec { FileName = client.FileName, Arguments = client.Arguments, Environment = environment },
            Io = new ProcessIoSpec
            {
                StandardInput = new ProcessInputSpec { Kind = ProcessInputKind.Stream },
                StandardOutput = new ProcessOutputSpec { Capture = false, Stream = true },
                StandardError = new ProcessOutputSpec { Capture = false, Stream = true },
                MergeStandardError = false,
            },
            Policy = new ProcessInvocationPolicy { AllowBackground = true, StopProcessTree = true, StopOnRunCancellation = false },
            Isolation = ProcessIsolationPolicy.Default with { Mode = ProcessIsolationMode.Disabled },
            PersistResource = false,
            ObservationRetention = ObservationRetentionPolicy.None,
        }, cancellationToken: cancellationToken);
    }

    public ValueTask<T> AttachAsync<T>(Func<IOpenDesktop, CancellationToken, ValueTask<T>> create, CancellationToken cancellationToken = default)
        where T : class, IAsyncDisposable => throw new NotSupportedException();

    public async ValueTask DisposeAsync()
    {
        await _runtime.DeleteExecutionUnitAsync(_unit);
        await _runtime.DeleteHostAsync();
        await _module.DisposeAsync();
    }
}

namespace HPD.Environment.HostProcess.Tests.ProcessIsolation;

using System.Text;
using FluentAssertions;
using HPD.Environment.Contracts;
using HPD.Environment.HostProcess;
using HPD.Environment.Runtime;

/// <summary>
/// The Linux sandbox's /tmp and /var/tmp: one private directory per execution unit, shared by the unit's processes,
/// invisible to other units, and deleted with the unit; the host's /tmp is never mounted in (lessons ledger O51).
/// </summary>
public sealed class HostProcessPrivateTempTests : IAsyncLifetime
{
    private HostProcessProviderModule _module = null!;
    private InMemoryEnvironmentRuntime _runtime = null!;
    private ResourceRef<RuntimeHost> _host;

    private static ProcessIsolationPolicy Isolated { get; } = new()
    {
        Mode = ProcessIsolationMode.Isolated,
        Filesystem = new FilesystemAccessPolicy
        {
            DangerousPaths = DangerousPathPolicy.Default with { ProtectSensitiveDefaults = false },
        },
        Network = new NetworkEgressPolicy { Mode = NetworkEgressMode.Unrestricted },
        Violations = ProcessViolationPolicy.Default with { Action = ProcessViolationAction.ObserveOnly },
    };

    public async Task InitializeAsync()
    {
        _module = new HostProcessProviderModule();
        var registry = new EnvironmentProviderRegistry();
        registry.RegisterModule(_module);
        _runtime = new InMemoryEnvironmentRuntime(registry);
        var host = await _runtime.EnsureHostAsync(new RuntimeHostSpec
        {
            PreferredProvider = HostProcessProviderDescriptor.ProviderId,
            Platform = HostProcessProviderDescriptor.CurrentPlatform(),
        });
        _host = new ResourceRef<RuntimeHost>(host.Metadata.Id, host.Metadata.Scope, host.Metadata.Generation);
    }

    public async Task DisposeAsync()
    {
        await _runtime.DeleteHostAsync();
        await _module.DisposeAsync();
    }

    private async Task<(TargetHandle<ExecutionUnit> Target, ResourceRef<ExecutionUnit> Ref)> UnitAsync()
    {
        var unit = await _runtime.EnsureExecutionUnitAsync(new ExecutionUnitSpec { PreferredHost = _host });
        return (unit.Status.Handle!.Value, new ResourceRef<ExecutionUnit>(unit.Metadata.Id, unit.Metadata.Scope, unit.Metadata.Generation));
    }

    private async Task<(int? Exit, string Output)> ShAsync(TargetHandle<ExecutionUnit> unit, string script)
    {
        var result = await _module.ProcessProvider.RunAsync(new ProcessInvocationSpec
        {
            Target = unit,
            Command = new ProcessCommandSpec { FileName = "/bin/sh", Arguments = ["-c", script] },
            Isolation = Isolated,
        });
        return (result.ExitCode, Encoding.UTF8.GetString(result.Output.Stdout.CapturedBytes.Span).Trim());
    }

    private static async Task RequireLinuxSandboxAsync()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "The private unit /tmp is the Linux sandbox's.");
        using var probe = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("/bin/sh", ["-c", "command -v bwrap"]) { RedirectStandardOutput = true })!;
        await probe.WaitForExitAsync();
        Skip.If(probe.ExitCode != 0, "bubblewrap is required for local Linux process isolation.");
    }

    [SkippableFact]
    public async Task The_hosts_tmp_is_not_visible()
    {
        await RequireLinuxSandboxAsync();
        var (unit, _) = await UnitAsync();
        var hostFile = Path.Combine("/tmp", "hpd-host-only-" + Guid.NewGuid().ToString("N"));
        await File.WriteAllTextAsync(hostFile, "host");
        try
        {
            (await ShAsync(unit, $"cat {hostFile} 2>/dev/null || echo hidden")).Output.Should().Be("hidden");
            (await ShAsync(unit, $"ls /tmp /var/tmp")).Output.Should().NotContain(Path.GetFileName(hostFile));
        }
        finally
        {
            File.Delete(hostFile);
        }
    }

    [SkippableFact]
    public async Task Processes_of_one_unit_share_tmp_and_another_unit_does_not_see_it()
    {
        await RequireLinuxSandboxAsync();
        var (first, _) = await UnitAsync();
        var (second, _) = await UnitAsync();
        (await ShAsync(first, "echo shared > /tmp/note; echo kept > /var/tmp/note")).Exit.Should().Be(0);
        (await ShAsync(first, "cat /tmp/note /var/tmp/note")).Output.Should().Be("shared\nkept");
        (await ShAsync(second, "cat /tmp/note 2>/dev/null || echo absent")).Output.Should().Be("absent");
    }

    [SkippableFact]
    public async Task The_units_tmp_is_deleted_with_the_unit()
    {
        await RequireLinuxSandboxAsync();
        var (unit, unitRef) = await UnitAsync();
        var marker = "marker-" + Guid.NewGuid().ToString("N");
        (await ShAsync(unit, $"touch /tmp/{marker}")).Exit.Should().Be(0);
        var onHost = Directory.EnumerateDirectories(Path.GetTempPath(), "hpd-unit-*")
            .Single(dir => File.Exists(Path.Combine(dir, "tmp", marker)));
        await _runtime.DeleteExecutionUnitAsync(unitRef);
        Directory.Exists(onHost).Should().BeFalse();
    }
}

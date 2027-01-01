namespace HPD.Environment.HostProcess.Tests.ProcessIsolation;

using System.Text;
using FluentAssertions;
using HPD.Environment.Contracts;
using HPD.Environment.HostProcess;
using HPD.Environment.Runtime;

/// <summary>Tests that change the machine for a moment in a way others would notice: a socket in /opt has every desktop refused.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ChangesTheMachine
{
    public const string Name = "Changes the machine";
}

/// <summary>
/// A sandboxed process's temp directory: one directory per execution unit, shared by the unit's processes, not another
/// unit's, and deleted with the unit. Linux binds it at /tmp and /var/tmp, and the host's own are never visible; macOS
/// (Seatbelt cannot remap paths) points TMPDIR at it and leaves /tmp the host's. The scripts use $TMPDIR, which is /tmp
/// under the Linux sandbox.
/// </summary>
[Collection(ChangesTheMachine.Name)]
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
        Skip.IfNot(OperatingSystem.IsLinux() || OperatingSystem.IsMacOS(), "The private unit temp is the Linux and macOS sandboxes'.");
        var tool = OperatingSystem.IsLinux() ? "bwrap" : "sandbox-exec";
        using var probe = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("/bin/sh", ["-c", $"command -v {tool}"]) { RedirectStandardOutput = true })!;
        await probe.WaitForExitAsync();
        Skip.If(probe.ExitCode != 0, $"{tool} is required for local process isolation.");
    }

    [SkippableFact]
    public async Task The_hosts_tmp_is_not_visible_on_Linux()
    {
        await RequireLinuxSandboxAsync();
        Skip.IfNot(OperatingSystem.IsLinux(), "macOS keeps the host's /tmp: Programs_that_name_tmp_themselves_work.");
        var (unit, _) = await UnitAsync();
        var hostFile = Path.Combine("/tmp", "hpd-host-only-" + Guid.NewGuid().ToString("N"));
        await File.WriteAllTextAsync(hostFile, "host");
        try
        {
            (await ShAsync(unit, $"cat {hostFile} 2>/dev/null || echo hidden")).Output.Should().Be("hidden");
            (await ShAsync(unit, "ls /tmp /var/tmp 2>/dev/null")).Output.Should().NotContain(Path.GetFileName(hostFile));
            (await ShAsync(unit, $"touch /tmp/{Path.GetFileName(hostFile)}-from-sandbox 2>/dev/null; echo done")).Exit.Should().Be(0);
            File.Exists(hostFile + "-from-sandbox").Should().BeFalse("a sandboxed process cannot write the host's /tmp");
        }
        finally
        {
            File.Delete(hostFile);
        }
    }

    [SkippableFact]
    public async Task Programs_that_name_tmp_themselves_work()
    {
        await RequireLinuxSandboxAsync();
        var (unit, _) = await UnitAsync();
        var name = "/tmp/hpd-named-" + Guid.NewGuid().ToString("N");
        (await ShAsync(unit, $"mkdir {name} && echo kept > {name}/note && cat {name}/note && rm -r {name}")).Output.Should().Be("kept");
        if (OperatingSystem.IsMacOS())
            (await ShAsync(unit, "echo \"$TMPDIR\"")).Output.Should().Contain("/hpd-unit-", "a program that asks for the temp directory gets the unit's");
    }

    [SkippableFact]
    public async Task Processes_of_one_unit_share_tmp_and_another_unit_does_not_see_it()
    {
        await RequireLinuxSandboxAsync();
        var (first, _) = await UnitAsync();
        var (second, _) = await UnitAsync();
        (await ShAsync(first, "echo shared > \"$TMPDIR/note\"")).Exit.Should().Be(0);
        (await ShAsync(first, "cat \"$TMPDIR/note\"")).Output.Should().Be("shared");
        (await ShAsync(second, "cat \"$TMPDIR/note\" 2>/dev/null || echo absent")).Output.Should().Be("absent");
        if (OperatingSystem.IsLinux())
        {
            (await ShAsync(first, "echo kept > /var/tmp/note")).Exit.Should().Be(0);
            (await ShAsync(first, "cat /var/tmp/note")).Output.Should().Be("kept");
        }
    }

    [SkippableFact]
    public async Task A_system_only_view_shows_the_system_directories_and_nothing_else_of_the_host()
    {
        await RequireLinuxSandboxAsync();
        Skip.IfNot(OperatingSystem.IsLinux(), "The system-only view is the Linux sandbox's.");
        var (unit, _) = await UnitAsync();
        var view = Isolated with { Filesystem = Isolated.Filesystem with { RootView = FilesystemRootView.SystemOnly } };
        async Task<string> InView(string script)
        {
            var result = await _module.ProcessProvider.RunAsync(new ProcessInvocationSpec
            {
                Target = unit,
                Command = new ProcessCommandSpec { FileName = "/bin/sh", Arguments = ["-c", script], WorkingDirectory = "/" },
                Isolation = view,
            });
            return Encoding.UTF8.GetString(result.Output.Stdout.CapturedBytes.Span).Trim();
        }
        (await InView("test -x /usr/bin/env && echo programs")).Should().Be("programs");
        (await InView("ls -A / | tr '\\n' ' '")).Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Should().NotContain(["home", "root", "run", "mnt", "media", "srv"]);
        (await InView("ls -A /var")).Should().Be("tmp", "/var holds only the unit's private /var/tmp");
        (await InView("touch ~/note && echo ~")).Should().Be("/tmp", "a program needs a home folder it can write in");
        (await InView("find / \\( -path /proc -o -path /tmp -o -path /dev -o -path /sys \\) -prune -o -type s -print 2>/dev/null | head -1"))
            .Should().BeEmpty("no host socket exists in the view");
        // The same process under the whole-host view sees /home (when the host has one).
        if (Directory.Exists("/home"))
            (await ShAsync(unit, "test -d /home && echo host")).Output.Should().Be("host");
    }

    [SkippableFact]
    public async Task A_system_only_view_is_refused_while_something_listens_on_a_socket_inside_it()
    {
        await RequireLinuxSandboxAsync();
        Skip.IfNot(OperatingSystem.IsLinux(), "The system-only view is the Linux sandbox's.");
        var socketPath = Path.Combine("/opt", "hpd-view-probe-" + Guid.NewGuid().ToString("N")[..8] + ".sock");
        System.Net.Sockets.Socket listener;
        try
        {
            listener = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.Unix, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Unspecified);
            listener.Bind(new System.Net.Sockets.UnixDomainSocketEndPoint(socketPath));
            listener.Listen(1);
        }
        catch (Exception error) when (error is System.Net.Sockets.SocketException or UnauthorizedAccessException or IOException)
        {
            throw new SkipException($"needs write access to /opt to bind a probe socket ({error.Message})");
        }
        try
        {
            var (unit, _) = await UnitAsync();
            var view = Isolated with { Filesystem = Isolated.Filesystem with { RootView = FilesystemRootView.SystemOnly } };
            var act = () => _module.ProcessProvider.RunAsync(new ProcessInvocationSpec
            {
                Target = unit,
                Command = new ProcessCommandSpec { FileName = "/bin/true", WorkingDirectory = "/" },
                Isolation = view,
            }).AsTask();
            (await act.Should().ThrowAsync<Exception>()).Which.ToString().Should().Contain(socketPath);
        }
        finally
        {
            listener.Dispose();
            File.Delete(socketPath);
        }
    }

    [SkippableFact]
    public async Task The_units_tmp_is_deleted_with_the_unit()
    {
        await RequireLinuxSandboxAsync();
        var (unit, unitRef) = await UnitAsync();
        var marker = "marker-" + Guid.NewGuid().ToString("N");
        (await ShAsync(unit, $"touch \"$TMPDIR/{marker}\"")).Exit.Should().Be(0);
        var onHost = Directory.EnumerateDirectories(Path.GetTempPath(), "hpd-unit-*")
            .Single(dir => File.Exists(Path.Combine(dir, "tmp", marker)));
        await _runtime.DeleteExecutionUnitAsync(unitRef);
        Directory.Exists(onHost).Should().BeFalse();
    }
}

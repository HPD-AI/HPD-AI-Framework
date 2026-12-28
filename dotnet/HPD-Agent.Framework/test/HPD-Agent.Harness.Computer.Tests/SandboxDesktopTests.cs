using FluentAssertions;
using HPD.Agent.Sandbox.Desktop;
using HPD.Agent.ToolHarness.Computer.Sandbox;
using HPD.Environment.Contracts;
using HPD.Environment.Runtime;

namespace HPD.Agent.ToolHarness.Computer.Tests;

public sealed class SandboxDesktopTests
{
    [Fact]
    public void The_desktop_is_services_in_start_order_each_gated_on_its_own_readiness()
    {
        var unit = SandboxDesktop.LinuxUnit();
        unit.Services.Select(s => s.Name).Should().Equal("display", "session-bus", "a11y-bus", "a11y-registry", "window-manager");
        foreach (var service in unit.Services)
        {
            service.Command.Should().Equal("/opt/hpd/bin/hpd-desktop", service.Name);
            service.ReadinessCommand.Should().Equal("/opt/hpd/bin/hpd-desktop", "ready", service.Name);
            service.Restart.Should().Be(SandboxServiceRestart.OnFailure);
        }
        unit.Validate();
    }

    [Fact]
    public void The_unit_is_read_only_with_private_tmp_and_home_and_room_for_shared_memory()
    {
        var unit = SandboxDesktop.LinuxUnit();
        unit.ReadOnlyRootFilesystem.Should().BeTrue();
        unit.ScratchMounts.Select(m => m.Path).Should().Equal("/tmp", SandboxDesktop.Home);
        unit.SharedMemory!.Value.Value.Should().BeGreaterThanOrEqualTo(256L << 20);
        unit.StartCommand.Should().BeNull("the services are the desktop; the unit keeps its keep-alive");
        unit.User.Should().BeNull("the image runs as its agent account");
    }

    [Fact]
    public void Applications_start_after_the_desktop_and_the_window_manager_is_optional()
    {
        var app = SandboxDesktop.Application("editor", ["gedit", "--new-window"], "/tmp/editor.pid");
        var unit = SandboxDesktop.LinuxUnit(new LinuxDesktopOptions(WindowManager: false, Applications: [app]));
        unit.Services.Select(s => s.Name).Should().Equal("display", "session-bus", "a11y-bus", "a11y-registry", "editor");
        app.Command.Should().Equal("/bin/sh", "-c", "echo $$ > \"$0\"; exec \"$@\"", "/tmp/editor.pid", "gedit", "--new-window");
        app.Restart.Should().Be(SandboxServiceRestart.Never);
    }

    [Fact]
    public void A_request_gets_the_image_and_unit_and_keeps_its_own_policy()
    {
        var request = new SandboxSessionRequest { Isolation = ProcessIsolationPolicy.Default with { Mode = ProcessIsolationMode.Isolated } };
        var image = new SandboxImageRequest { Reference = "ghcr.io/acme/desktop@sha256:" + new string('a', 64) };
        var desktop = request.WithLinuxDesktop(image, new LinuxDesktopOptions(SecurityProfile: SandboxSecurityProfile.BrowserSandbox));
        desktop.Image.Should().Be(image);
        desktop.Isolation.Should().Be(request.Isolation);
        desktop.Unit.SecurityProfile.Should().Be(SandboxSecurityProfile.BrowserSandbox);
        desktop.Unit.RequiredCapabilities().Should().Contain([
            StandardSandboxEnvironmentCapabilities.Services,
            StandardSandboxEnvironmentCapabilities.UnitScratchMounts,
            StandardSandboxEnvironmentCapabilities.UnitSharedMemory,
            StandardSandboxEnvironmentCapabilities.BrowserSandbox,
        ]);
    }
}

public sealed class SandboxHostDesktopTests
{
    private static SandboxSessionRequest Request() =>
        new SandboxSessionRequest { Isolation = ProcessIsolationPolicy.Default }
            .WithLinuxHostDesktop(new HostDesktopOptions([new HostDesktopApp("editor", ["gedit", "--new-window"])], ["/opt/tools", "/srv/apps"]));

    [Fact]
    public void The_desktop_and_its_apps_are_one_service_so_their_process_ids_share_a_namespace()
    {
        var service = Request().Unit.Services.Should().ContainSingle().Subject;
        service.Name.Should().Be("desktop");
        service.Command.Should().Equal("/bin/sh", SandboxDesktop.HostScriptPath, "session", "--app", "editor='gedit' '--new-window'");
        service.ReadinessCommand.Should().Equal("/bin/sh", SandboxDesktop.HostScriptPath, "ready", "session");
        File.Exists(SandboxDesktop.HostScriptPath).Should().BeTrue("the script ships next to the assembly");
    }

    [Fact]
    public void Sockets_are_allowed_only_with_the_network_blocked_and_a_system_only_view()
    {
        var isolation = Request().Isolation;
        isolation.Mode.Should().Be(ProcessIsolationMode.Isolated);
        isolation.UnixSockets.AllowAll.Should().BeTrue();
        isolation.Network.Mode.Should().Be(NetworkEgressMode.Blocked);
        isolation.Filesystem.RootView.Should().Be(FilesystemRootView.SystemOnly);
        isolation.Filesystem.Rules.Where(r => r.Kind == PathAccessRuleKind.AllowRead).Select(r => r.Path.Value)
            .Should().Contain([Path.GetFullPath("/opt/tools"), Path.GetFullPath("/srv/apps"), Path.GetDirectoryName(SandboxDesktop.HostScriptPath)!]);
        isolation.Environment.InjectedVariables.Should().ContainKeys("DISPLAY", "DBUS_SESSION_BUS_ADDRESS", "XDG_RUNTIME_DIR", "HPD_APP_PIDS")
            .And.Contain("HOME", "/tmp/home");
    }
}

public sealed class SandboxWindowsHostDesktopTests
{
    private static SandboxSessionRequest Request() =>
        new SandboxSessionRequest { Isolation = ProcessIsolationPolicy.Default }
            .WithWindowsHostDesktop(new HostDesktopOptions(
                [new HostDesktopApp("editor", [@"C:\apps\editor.exe", "--new"])], [Path.GetTempPath()]));

    [Fact]
    public void The_unit_gets_a_desktop_of_its_own_and_its_apps_run_sandboxed_on_it()
    {
        var request = Request();
        request.Isolation.Mode.Should().Be(ProcessIsolationMode.Isolated);
        request.Isolation.Interactive.PrivateDesktop.Should().BeTrue();
        request.Isolation.Network.Mode.Should().Be(NetworkEgressMode.Blocked);
        request.Isolation.Filesystem.Rules.Should().BeEmpty("an AppContainer takes no path rules; files come as workspaces");
        request.Unit.Services.Should().ContainSingle().Which.Command.Should().Equal(@"C:\apps\editor.exe", "--new");
        request.Workspaces.Should().ContainSingle().Which.Root.Access.Should().Be(AccessMode.ReadOnly);
        HPD.Environment.Runtime.SandboxCapabilityAdmission.RequiredFor(request).Select(id => id.Value)
            .Should().Contain(StandardSandboxEnvironmentCapabilities.PrivateDesktop.Value);
    }
}

public sealed class SandboxMacHostDesktopTests
{
    private static SandboxSessionRequest Request() =>
        new SandboxSessionRequest { Isolation = ProcessIsolationPolicy.Default }
            .WithMacHostDesktop(new HostDesktopOptions(
                [new HostDesktopApp("editor", ["/Users/Shared/hpd/editor", "--new"])], ["/Users/Shared/hpd"], Account: "hpdagent"));

    [Fact]
    public void The_apps_run_sandboxed_in_the_agent_accounts_session()
    {
        var request = Request();
        request.Isolation.Mode.Should().Be(ProcessIsolationMode.Isolated);
        request.Isolation.Interactive.SessionAccount.Should().Be("hpdagent");
        request.Isolation.Network.Mode.Should().Be(NetworkEgressMode.Blocked);
        request.Unit.Services.Should().ContainSingle().Which.Command.Should().Equal("/Users/Shared/hpd/editor", "--new");
        HPD.Environment.Runtime.SandboxCapabilityAdmission.RequiredFor(request).Select(id => id.Value)
            .Should().Contain(StandardSandboxEnvironmentCapabilities.SessionAccount.Value);
    }

    [Fact]
    public void Nothing_under_Users_is_readable_but_the_accounts_home_and_the_readable_paths()
    {
        var rules = Request().Isolation.Filesystem.Rules.Select(r => (r.Kind, r.Path.Value)).ToList();
        rules.Should().Contain((PathAccessRuleKind.DenyRead, "/Users"));
        rules.Should().Contain((PathAccessRuleKind.AllowRead, "/Users/hpdagent"));
        rules.Should().Contain((PathAccessRuleKind.AllowWrite, "/Users/hpdagent"));
        rules.Should().Contain((PathAccessRuleKind.AllowRead, Path.GetFullPath("/Users/Shared/hpd")));
        rules.Should().NotContain(r => r.Kind == PathAccessRuleKind.AllowWrite && r.Value != "/Users/hpdagent");
    }

    [Fact]
    public void A_macOS_host_desktop_names_its_account()
    {
        var act = () => new SandboxSessionRequest { Isolation = ProcessIsolationPolicy.Default }.WithMacHostDesktop(new HostDesktopOptions());
        act.Should().Throw<ArgumentException>().WithMessage("*agent account*");
    }

    [Fact]
    public void The_helper_runs_unconfined_in_the_same_session()
    {
        var helper = SandboxDesktop.ClientIsolation(Request().Isolation);
        helper.Mode.Should().Be(ProcessIsolationMode.Disabled);
        helper.Interactive.SessionAccount.Should().Be("hpdagent");
    }
}

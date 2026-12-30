using FluentAssertions;
using HPD.Agent.Sandbox.Desktop;
using HPD.Agent.ToolHarness.Computer.Sandbox;
using HPD.Environment.Contracts;

namespace HPD.Agent.ToolHarness.Computer.Tests;

/// <summary>Where the helper is found when the host does not name it, and the policy it then runs under.</summary>
[Collection(nameof(HelperLocatorTests))] // sets a process-wide variable
public sealed class HelperLocatorTests
{
    private static readonly ProcessIsolationPolicy Isolated = ProcessIsolationPolicy.Default with { Mode = ProcessIsolationMode.Isolated };

    [Fact]
    public void A_container_desktop_uses_the_images_copy() =>
        HelperLocator.Find(new SandboxBindingTests.FakeSession(Isolated, location: SandboxEnforcementLocation.Container))
            .Should().Be(SandboxDesktop.HelperPath);

    [Fact]
    public void A_virtual_machine_has_no_known_place_and_says_so()
    {
        var act = () => HelperLocator.Find(new SandboxBindingTests.FakeSession(Isolated, location: SandboxEnforcementLocation.Guest));
        act.Should().Throw<InvalidOperationException>().WithMessage("*virtual machine*name it*");
    }

    [Fact]
    public void An_agent_account_needs_the_installed_copy()
    {
        if (File.Exists(HelperLocator.SessionInstalledPath)) return;
        var account = Isolated with { Interactive = ProcessInteractivePolicy.Default with { SessionAccount = "hpdagent" } };
        var act = () => HelperLocator.Find(new SandboxBindingTests.FakeSession(account));
        act.Should().Throw<InvalidOperationException>().WithMessage("*hpd-session-launcher setup --account hpdagent --grant*");
    }

    [Fact]
    public void On_the_host_the_variable_comes_first_and_the_helper_is_made_executable()
    {
        if (OperatingSystem.IsWindows()) return;
        var dir = Directory.CreateTempSubdirectory("hpd-helper-");
        var helper = Path.Combine(dir.FullName, HelperLocator.FileName);
        File.WriteAllText(helper, "#!/bin/sh\n");
        File.SetUnixFileMode(helper, UnixFileMode.UserRead | UnixFileMode.UserWrite); // as a package can leave it
        var before = System.Environment.GetEnvironmentVariable(HelperLocator.EnvironmentVariable);
        try
        {
            System.Environment.SetEnvironmentVariable(HelperLocator.EnvironmentVariable, helper);
            HelperLocator.Find(new SandboxBindingTests.FakeSession(Isolated)).Should().Be(helper);
            File.GetUnixFileMode(helper).Should().HaveFlag(UnixFileMode.UserExecute);
        }
        finally
        {
            System.Environment.SetEnvironmentVariable(HelperLocator.EnvironmentVariable, before);
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void Not_found_says_where_it_looked_and_what_to_do()
    {
        var before = System.Environment.GetEnvironmentVariable(HelperLocator.EnvironmentVariable);
        try
        {
            System.Environment.SetEnvironmentVariable(HelperLocator.EnvironmentVariable, null);
            // PATH is not changed here: other tests run processes meanwhile. A helper on it, or next to the tests,
            // is simply found, and then there is nothing to check.
            if (HelperLocator.HostCandidates().Any(File.Exists)) return;
            var act = () => HelperLocator.Find(new SandboxBindingTests.FakeSession(Isolated));
            act.Should().Throw<InvalidOperationException>()
                .WithMessage($"*was not found*{HelperLocator.EnvironmentVariable}*ComputerHarnessConfig.HelperPath*");
        }
        finally { System.Environment.SetEnvironmentVariable(HelperLocator.EnvironmentVariable, before); }
    }

    [Fact]
    public void A_confined_helper_on_the_host_may_read_its_own_directory_and_only_it_gains_that()
    {
        var unit = Isolated with
        {
            Filesystem = FilesystemAccessPolicy.Default with { RootView = FilesystemRootView.SystemOnly },
        };
        var session = new SandboxBindingTests.FakeSession(unit);
        var helper = Path.Combine(Path.GetTempPath(), "tools", HelperLocator.FileName);
        var policy = HelperLocator.IsolationFor(session, helper);
        policy.Filesystem.Rules.Should().ContainSingle(r => r.Kind == PathAccessRuleKind.AllowRead)
            .Which.Path.Value.Should().Be(Path.GetDirectoryName(helper));
        session.Execution.Isolation.Filesystem.Rules.Should().BeEmpty("the unit's own policy is untouched");
    }

    [Fact]
    public void An_unconfined_helper_and_a_containers_helper_keep_their_policy()
    {
        var account = Isolated with { Interactive = ProcessInteractivePolicy.Default with { SessionAccount = "hpdagent" } };
        HelperLocator.IsolationFor(new SandboxBindingTests.FakeSession(account), "/usr/local/libexec/hpd/hpd-computer-helper")
            .Mode.Should().Be(ProcessIsolationMode.Disabled);
        HelperLocator.IsolationFor(new SandboxBindingTests.FakeSession(Isolated, location: SandboxEnforcementLocation.Container), SandboxDesktop.HelperPath)
            .Filesystem.Rules.Should().BeEmpty();
    }
}

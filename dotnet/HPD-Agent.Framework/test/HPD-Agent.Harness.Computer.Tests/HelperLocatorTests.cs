using FluentAssertions;
using HPD.Environment.Contracts;

namespace HPD.Agent.ToolHarness.Computer.Tests;

/// <summary>Where the helper is found when the host does not name it.</summary>
[Collection(nameof(HelperLocatorTests))] // sets a process-wide variable
public sealed class HelperLocatorTests
{
    [Fact]
    public void A_container_desktop_uses_the_images_copy() =>
        HelperLocator.Find(new FakeDesktop { EnforcementLocation = SandboxEnforcementLocation.Container })
            .Should().Be("/opt/hpd/bin/hpd-computer-helper");

    [Fact]
    public void A_virtual_machine_has_no_known_place_and_says_so()
    {
        var act = () => HelperLocator.Find(new FakeDesktop { EnforcementLocation = SandboxEnforcementLocation.Guest });
        act.Should().Throw<InvalidOperationException>().WithMessage("*virtual machine*name it*");
    }

    [Fact]
    public void An_agent_account_needs_the_installed_copy()
    {
        if (File.Exists(HelperLocator.SessionInstalledPath)) return;
        var act = () => HelperLocator.Find(new FakeDesktop { Account = "hpdagent" });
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
            HelperLocator.Find(new FakeDesktop()).Should().Be(helper);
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
            var act = () => HelperLocator.Find(new FakeDesktop());
            act.Should().Throw<InvalidOperationException>()
                .WithMessage($"*was not found*{HelperLocator.EnvironmentVariable}*ComputerHostOptions.HelperPath*");
        }
        finally { System.Environment.SetEnvironmentVariable(HelperLocator.EnvironmentVariable, before); }
    }
}

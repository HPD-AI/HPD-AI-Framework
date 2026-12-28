using FluentAssertions;
using HPD.Environment.Contracts;
using HPD.Environment.Runtime;

namespace HPD.Environment.HostProcess.Tests;

/// <summary>What a desktop asks the operating system for. The plans of every system are checked on any of them.</summary>
public sealed class LocalDesktopPlanTests
{
    private static readonly SandboxSessionRequest Request = new()
    {
        Isolation = ProcessIsolationPolicy.Default with { Network = ProcessIsolationPolicy.Default.Network with { Mode = NetworkEgressMode.Blocked } },
        Workspaces = [],
    };

    [Fact]
    public void Linux_TheDesktopAndItsAppsAreOneService_AndSocketsComeWithABlockedNetworkAndASystemOnlyView()
    {
        var plan = LocalDesktops.Linux(new DesktopDefinition
        {
            Apps = [new("editor", ["gedit", "--new-window"]) { StartWithDesktop = true }, new("later", ["later"])],
            ReadablePaths = ["/opt/tools"],
        }, Request);

        // One service, so that the process ids of the desktop and its apps share a namespace.
        var service = plan.Request.Unit.Services.Should().ContainSingle().Subject;
        service.Command.Should().ContainInOrder("--app", "editor='gedit' '--new-window'");
        string.Join(' ', service.Command).Should().NotContain("later");
        plan.Essential.Should().Equal(service.Name);

        var isolation = plan.Request.Isolation;
        isolation.UnixSockets.AllowAll.Should().BeTrue();
        isolation.Network.Mode.Should().Be(NetworkEgressMode.Blocked);
        isolation.Filesystem.RootView.Should().Be(FilesystemRootView.SystemOnly);
        isolation.Filesystem.Rules.Where(rule => rule.Kind == PathAccessRuleKind.AllowRead).Select(rule => rule.Path.Value)
            .Should().Contain([Path.GetFullPath("/opt/tools"), Path.GetDirectoryName(LocalDesktops.ScriptPath)!]);
        isolation.Environment.InjectedVariables.Should().Contain("HOME", plan.Home!);
    }

    [Fact]
    public void Windows_TheUnitGetsADesktopOfItsOwn_AndReadablePathsAreReadOnlyFolders()
    {
        var plan = LocalDesktops.Windows(new DesktopDefinition
        {
            Apps = [new("editor", [@"C:\apps\editor.exe", "--new"]) { StartWithDesktop = true }],
            ReadablePaths = [Path.GetTempPath()],
        }, Request);

        plan.Request.Isolation.Interactive.PrivateDesktop.Should().BeTrue();
        plan.Request.Isolation.Network.Mode.Should().Be(NetworkEgressMode.Blocked);
        plan.Request.Unit.Services.Should().ContainSingle().Which.Command.Should().Equal(@"C:\apps\editor.exe", "--new");
        plan.Request.Workspaces.Should().ContainSingle().Which.Root.Access.Should().Be(AccessMode.ReadOnly);
        SandboxCapabilityAdmission.RequiredFor(plan.Request).Should().Contain(StandardSandboxEnvironmentCapabilities.PrivateDesktop);
    }

    [Fact]
    public void Mac_AppsRunInTheAccountsSession_AndReadNothingElseUnderUsers()
    {
        var plan = LocalDesktops.Mac(new DesktopDefinition { Account = "hpdagent", ReadablePaths = ["/Users/Shared/hpd"] }, Request);

        plan.Request.Isolation.Interactive.SessionAccount.Should().Be("hpdagent");
        plan.Request.Isolation.Network.Mode.Should().Be(NetworkEgressMode.Blocked);
        SandboxCapabilityAdmission.RequiredFor(plan.Request).Should().Contain(StandardSandboxEnvironmentCapabilities.SessionAccount);
        var rules = plan.Request.Isolation.Filesystem.Rules.Select(rule => (rule.Kind, rule.Path.Value)).ToList();
        rules.Should().Contain((PathAccessRuleKind.DenyRead, "/Users"));
        rules.Should().Contain((PathAccessRuleKind.AllowRead, "/Users/hpdagent"));
        rules.Should().Contain((PathAccessRuleKind.AllowRead, Path.GetFullPath("/Users/Shared/hpd")));
        rules.Where(rule => rule.Kind == PathAccessRuleKind.AllowWrite && rule.Value.StartsWith("/Users", StringComparison.Ordinal))
            .Should().Equal((PathAccessRuleKind.AllowWrite, "/Users/hpdagent"));
    }
}

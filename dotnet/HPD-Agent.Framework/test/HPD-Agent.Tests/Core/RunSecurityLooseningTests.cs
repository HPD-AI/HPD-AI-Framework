using HPD.Agent.Permissions;

namespace HPD.Agent.Tests.Core;

public sealed class RunSecurityLooseningTests
{
    [Fact]
    public void FindsLooseningAtEveryLevel()
    {
        var loose = new AgentSecuritySettingsOverrides
        {
            Approval = AgentApprovalPolicy.AutoApprove,
            PermissionOverrides = System.Collections.Immutable.ImmutableArray.Create(
                new PermissionOverride(new PermissionOverrideSelector("Strict"), RequiresPermission: true),
                new PermissionOverride(new PermissionOverrideSelector("Loose"), RequiresPermission: false))
        };

        var found = RunSecurityLoosenings.Find(
            new AgentRunConfig { Security = loose },
            [
                new SubAgentRunConfig { Security = loose },
                new SubAgentRunConfig { DescendantDefaults = new SubAgentRunDefaults { Security = loose } }
            ]);

        Assert.Equal(
        [
            "runConfig.security.approval",
            "runConfig.security.permissionOverrides[1]",
            "subAgentRunConfigs[0].security.approval",
            "subAgentRunConfigs[0].security.permissionOverrides[1]",
            "subAgentRunConfigs[1].descendantDefaults.security.approval",
            "subAgentRunConfigs[1].descendantDefaults.security.permissionOverrides[1]"
        ], found.Select(static value => value.Path));
    }

    [Fact]
    public void StricterSettingsAreNotLoosening()
    {
        var strict = new AgentSecuritySettingsOverrides
        {
            Sandbox = new AgentSandboxSettingsOverrides { Escape = AgentSandboxEscapePolicy.Deny },
            PermissionOverrides = System.Collections.Immutable.ImmutableArray.Create(new PermissionOverride(new PermissionOverrideSelector("Tool"), RequiresPermission: true))
        };

        Assert.Empty(RunSecurityLoosenings.Find(
            new AgentRunConfig { Security = strict },
            [new SubAgentRunConfig { Security = strict }]));
        Assert.Empty(RunSecurityLoosenings.Find(null));
    }
}

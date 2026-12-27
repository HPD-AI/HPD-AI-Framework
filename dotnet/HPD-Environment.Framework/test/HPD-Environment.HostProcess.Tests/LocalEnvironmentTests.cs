namespace HPD.Environment.HostProcess.Tests;

using HPD.Environment.Contracts;
using HPD.Environment.ProviderConformance;
using HPD.Environment.Runtime;

public sealed class LocalEnvironmentTests : AgentEnvironmentConformanceTests
{
    protected override void RequireProvider()
    {
        Skip.If(OperatingSystem.IsWindows(), "The shared tests use a POSIX shell.");
        Skip.If(OperatingSystem.IsLinux() && !File.Exists("/usr/bin/bwrap"), "Needs bubblewrap.");
    }

    protected override ProvisionedEnvironment Create(string? folder = null, SandboxInternet? internet = null) =>
        new LocalEnvironment(folder) { Internet = internet ?? SandboxInternet.Blocked, AllowEscape = false };

    [Fact]
    public void WhatThisMachineCannotDo_IsRefusedWhenItIsDeclared()
    {
        var environment = new LocalEnvironment();

        Assert.Throws<AgentEnvironmentException>(() => environment.Sandboxes["gpu"] = new SandboxDefinition { Image = "cuda" });
        Assert.Throws<AgentEnvironmentException>(() => environment.Folders["copied"] = new FolderDefinition(Project) { Copy = true });
        Assert.True(environment.Features.Has(EnvironmentFeatureIds.Escape));
    }
}

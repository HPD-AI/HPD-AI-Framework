namespace HPD.Environment.HostProcess.Tests;

using HPD.Environment.Contracts;
using HPD.Environment.ProviderConformance;
using HPD.Environment.Runtime;

public sealed class LocalEnvironmentTests : LinuxSandboxConformanceTests
{
    protected override void RequireProvider()
    {
        Skip.If(OperatingSystem.IsWindows(), "The shared tests use a POSIX shell.");
        Skip.If(OperatingSystem.IsLinux() && !File.Exists("/usr/bin/bwrap"), "Needs bubblewrap.");
    }

    protected override ProvisionedEnvironment Create(string? folder = null, SandboxInternet? internet = null) =>
        new LocalEnvironment(folder) { Internet = internet ?? SandboxInternet.Blocked, AllowEscape = false };

    [SkippableFact]
    public async Task APartWithUnixSockets_CannotReachThoseOfTheMachine_AndIsRefusedWhereItCould()
    {
        RequireProvider();
        string path = Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile), $".hpd-{Guid.NewGuid():N}");
        using var machine = new System.Net.Sockets.Socket(
            System.Net.Sockets.AddressFamily.Unix, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Unspecified);
        machine.Bind(new System.Net.Sockets.UnixDomainSocketEndPoint(path));
        machine.Listen();
        try
        {
            var environment = Create(Project);
            environment.Parts["safe"] = new EchoDefinition { Sandbox = EchoSandbox, UnixSockets = true };
            environment.Parts["all"] = new EchoDefinition { Sandbox = new() { Folders = [], Internet = SandboxInternet.All }, UnixSockets = true };
            await using var session = await OpenAsync(environment);

            Assert.Equal(EnvironmentErrorCodes.FeatureMissing,
                (await Assert.ThrowsAsync<AgentEnvironmentException>(() => OpenEchoAsync(session, "all"))).Code);
            if (!OperatingSystem.IsLinux())
            {
                Assert.Equal(EnvironmentErrorCodes.FeatureMissing,
                    (await Assert.ThrowsAsync<AgentEnvironmentException>(() => OpenEchoAsync(session, "safe"))).Code);
                return;
            }

            Assert.Equal("out: No such file or directory", (await RunAsync(await OpenEchoAsync(session, "safe"), Knock(path))).Output);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void WhatThisMachineCannotDo_IsRefusedWhenItIsDeclared()
    {
        var environment = new LocalEnvironment();

        Assert.Throws<AgentEnvironmentException>(() => environment.Folders["copied"] = new FolderDefinition(Project) { Copy = true });
        Assert.True(environment.Features.Has(EnvironmentFeatureIds.Escape));
    }
}

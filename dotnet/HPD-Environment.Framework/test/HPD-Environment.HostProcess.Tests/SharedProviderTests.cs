namespace HPD.Environment.HostProcess.Tests;

using HPD.Environment.Contracts;
using HPD.Environment.Runtime;

/// <summary>Several sandboxes on one provider, as in an environment on this machine.</summary>
public sealed class SharedProviderTests
{
    [SkippableFact]
    public async Task ClosingOneSandbox_LeavesTheOthers_AndTheFilterTheyShare()
    {
        Skip.IfNot(OperatingSystem.IsLinux() && File.Exists("/usr/bin/bwrap") && File.Exists("/usr/bin/socat"), "Needs bubblewrap and socat.");
        var module = new HostProcessProviderModule();
        var place = new ProvisionedPlace(() => module);
        var first = await place.OpenAsync(Request("example.com"));
        await using var second = await place.OpenAsync(Request("example.com"));
        await using var other = await place.OpenAsync(Request("other.example"));
        Assert.Equal(3, new[] { first, second, other }.Select(unit => unit.Sandbox.Target).Distinct().Count());

        int[] exits = await Task.WhenAll(RunAsync(first), RunAsync(second), RunAsync(other));
        Assert.All(exits, exit => Assert.Equal(0, exit));
        Assert.Equal(2, module.Isolation.ActiveCount);

        await first.DisposeAsync();
        Assert.Equal(2, module.Isolation.ActiveCount);
        Assert.Equal(0, await RunAsync(second));
        await Assert.ThrowsAnyAsync<Exception>(() => RunAsync(first));

        await other.DisposeAsync();
        Assert.Equal(1, module.Isolation.ActiveCount);
        await second.DisposeAsync();
        Assert.Equal(0, module.Isolation.ActiveCount);
    }

    private static SandboxSessionRequest Request(string domain) => new()
    {
        Isolation = ProcessIsolationPolicy.Default with
        {
            Mode = ProcessIsolationMode.Isolated,
            Network = new NetworkEgressPolicy
            {
                Mode = NetworkEgressMode.Filtered,
                AllowedDomains = [new DomainRule { Pattern = domain }],
                RequireProxyMediation = true,
            },
        },
    };

    private static async Task<int> RunAsync(ProvisionedUnit unit) => (await unit.Sandbox.Processes.RunAsync(new ProcessInvocationSpec
    {
        Target = unit.Sandbox.Target,
        Command = new ProcessCommandSpec { FileName = "/bin/true" },
        Isolation = unit.Sandbox.Isolation,
    })).ExitCode ?? -1;
}

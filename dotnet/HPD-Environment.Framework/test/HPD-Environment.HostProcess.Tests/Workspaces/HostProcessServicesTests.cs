namespace HPD.Environment.HostProcess.Tests.Workspaces;

using FluentAssertions;
using Xunit;
using HPD.Environment.Contracts;
using HPD.Environment.Runtime;

/// <summary>Services on Host Process: sidecar processes under the host's own OS sandbox (proposal §4.5, §5.2).</summary>
public sealed class HostProcessServicesTests
{
    private static SandboxServiceRequest Service(string root, string name, string? readyFile = null) => new()
    {
        Name = name,
        Command =
        [
            "/bin/sh", "-c",
            $"trap 'echo {name} stopped >> {root}/log; exit 0' TERM; echo {name} started >> {root}/log; " +
            (readyFile is null ? "" : $"sleep 1; touch {root}/{readyFile}; ") +
            "while :; do sleep 0.1; done",
        ],
        ReadinessCommand = readyFile is null ? null : ["/bin/sh", "-c", $"test -f {root}/{readyFile}"],
        ReadinessTimeout = TimeSpan.FromSeconds(15),
    };

    private static SandboxSessionRequest Request(string root) =>
        new() { Isolation = ProcessIsolationPolicy.Default, Workspaces = [SandboxWorkspaceRequest.HostDirectory(root)] };

    [SkippableFact]
    public async Task Services_start_in_order_inside_the_os_sandbox_and_stop_in_reverse_before_release()
    {
        Skip.If(OperatingSystem.IsWindows(), "POSIX shell services.");
        Skip.If(OperatingSystem.IsLinux() && !File.Exists("/usr/bin/bwrap"), "Needs bubblewrap.");
        string root = Path.Combine(Path.GetTempPath(), "hpd-hostprocess-services-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var request = Request(root) with
            {
                Unit = new SandboxUnitRequest { Services = [Service(root, "first", "first.ready"), Service(root, "second")] },
            };
            await using (var unit = await new ProvisionedPlace(() => new HostProcessProviderModule()).OpenAsync(request))
            {
                var session = unit.Sandbox;
                session.Capabilities.SandboxCapabilities.Should().Contain(f =>
                    f.Fact.Id == StandardSandboxEnvironmentCapabilities.Services && f.Fact.State == CapabilityState.Supported);
                session.Services!.Services.Select(s => (s.Name, s.State))
                    .Should().Equal(("first", SandboxServiceState.Ready), ("second", SandboxServiceState.Ready));
                File.Exists(Path.Combine(root, "first.ready")).Should().BeTrue("the second service starts only once the first is ready");
            }
            File.ReadAllLines(Path.Combine(root, "log"))
                .Should().Equal("first started", "second started", "second stopped", "first stopped");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Host_process_still_refuses_what_only_an_image_or_a_unit_of_its_own_can_honour()
    {
        string root = Path.Combine(Path.GetTempPath(), "hpd-hostprocess-refusals-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            foreach (var request in new[]
                     {
                         Request(root) with { Image = new SandboxImageRequest { Reference = "img" } },
                         Request(root) with { Unit = new SandboxUnitRequest { User = "1000" } },
                         Request(root) with { Unit = new SandboxUnitRequest { StartCommand = ["/bin/true"] } },
                     })
            {
                var act = () => new ProvisionedPlace(() => new HostProcessProviderModule()).OpenAsync(request);
                (await act.Should().ThrowAsync<SandboxRequestException>()).Which.Code.Should().Be(SandboxErrorCodes.CapabilityUnsupported);
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}

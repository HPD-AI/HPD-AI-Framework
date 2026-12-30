namespace HPD.Environment.Virtualization.Apple.Tests;

using HPD.Environment.Contracts;
using HPD.Environment.ProviderConformance;
using HPD.Environment.Runtime;
using HPD.Environment.Virtualization.Apple.Protocol;
using HPD.Environment.Virtualization.Apple.Tests.TestDoubles;
using Xunit;

/// <summary>
/// What every environment must enforce, with the guest agent and the sandbox programs that a guest has, in a container instead of one. Needs
/// Linux, an engine, and HPD_GUEST_IMAGE: any image with a shell, Python 3 and <c>mount</c>.
/// </summary>
public sealed class ContainerGuestConformanceTests : LinuxSandboxConformanceTests, IDisposable
{
    private static readonly string? Image = System.Environment.GetEnvironmentVariable("HPD_GUEST_IMAGE");

    private readonly List<ContainerGuest> _guests = [];

    protected override void RequireProvider()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "The container stands for a guest only on Linux.");
        Skip.If(string.IsNullOrWhiteSpace(Image), "Set HPD_GUEST_IMAGE to an image with a shell and Python 3.");
    }

    protected override ProvisionedEnvironment Create(string? folder = null, SandboxInternet? internet = null)
    {
        var guest = () => AppleVirtualizationTestDiskSet.BootingGuest(Path.Combine(Root, "guest"));
        Func<IAppleVirtualizationHelperClient> helper = () =>
        {
            _guests.Add(new ContainerGuest(Image!));
            return _guests[^1];
        };
        return internet is null
            ? new AppleVirtualizationEnvironment(guest, folder) { PretendGuest = helper }
            : new AppleVirtualizationEnvironment(guest, folder) { PretendGuest = helper, Internet = internet };
    }

    void IDisposable.Dispose()
    {
        foreach (var guest in _guests)
            guest.Dispose();
        Dispose();
    }

    [SkippableFact]
    public async Task MuchOutputAndInput_ArriveWhole()
    {
        RequireProvider();
        await using var session = await OpenAsync(Create(Project));
        var commands = (await session.ForAgentAsync(new AgentEnvironmentSettings())).Commands!;
        byte[] input = new byte[3 * 1024 * 1024];
        new Random(1).NextBytes(input);

        var result = await commands.Processes.RunAsync(new ProcessInvocationSpec
        {
            Target = commands.Target,
            Command = new ProcessCommandSpec { FileName = "/bin/sh", Arguments = ["-c", "tee copy | sha256sum; seq 200000"] },
            Isolation = commands.Isolation,
            Io = ProcessIoSpec.Default with
            {
                StandardInput = new ProcessInputSpec { Kind = ProcessInputKind.InlineBytes, InlineBytes = input },
                StandardOutput = new ProcessOutputSpec { Capture = true, MaxCapturedBytes = 8 * 1024 * 1024 },
            },
        });

        string[] lines = System.Text.Encoding.UTF8.GetString(result.Output.Stdout.CapturedBytes.Span).TrimEnd('\n').Split('\n');
        Assert.StartsWith(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(input)), lines[0]);
        Assert.Equal(200_001, lines.Length);
        Assert.Equal("200000", lines[^1]);
        Assert.Equal(input, File.ReadAllBytes(Path.Combine(Project, "copy")));
    }

    [SkippableFact]
    public async Task AllSandboxes_AreInOneGuest()
    {
        RequireProvider();
        await using var session = await OpenAsync(Create(Project));
        await session.ForAgentAsync(new AgentEnvironmentSettings());
        await session.ForAgentAsync(new AgentEnvironmentSettings { Files = AgentFileAccess.ReadOnly });
        await session.ForAgentAsync(new AgentEnvironmentSettings { Internet = AgentInternetAccess.Blocked });
        Assert.Single(_guests);
    }
}

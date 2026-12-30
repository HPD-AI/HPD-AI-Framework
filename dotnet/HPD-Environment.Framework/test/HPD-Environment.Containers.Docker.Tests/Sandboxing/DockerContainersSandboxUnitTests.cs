namespace HPD.Environment.Containers.Docker.Tests.Sandboxing;

using FluentAssertions;
using HPD.Environment.Contracts;
using HPD.Environment.Runtime;

/// <summary>Per-request image, unit settings and their Docker mapping (sandbox-unit proposal §4.1, §4.4).</summary>
public sealed class DockerContainersSandboxUnitTests : IAsyncLifetime
{
    private const string Digest = "sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "hpd-hc-unit", Guid.NewGuid().ToString("N"));

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_root);
        return Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        return Task.CompletedTask;
    }

    private static SandboxProvisioningRequest Request(SandboxImageRequest? image = null, SandboxUnitRequest? unit = null) => new()
    {
        Isolation = ProcessIsolationPolicy.Default with { Mode = ProcessIsolationMode.Isolated },
        Image = image,
        Unit = unit ?? SandboxUnitRequest.Default,
    };

    private static ResourceRef<RuntimeHost> Host { get; } =
        new(new ResourceId<RuntimeHost>("host"), new ResourceScope("test"), new ResourceGeneration(1));

    private static DockerContainersSandboxUnitOptions Options(SandboxProvisioningPlan plan) =>
        DockerContainersSandboxUnitExtension.TryRead(plan.CreateUnit!(Host))!;

    [Fact]
    public void Requested_image_must_be_digest_pinned_unless_the_host_allows_tags()
    {
        var module = new DockerContainersProviderModule(new DockerContainersProviderOptions { SandboxImage = "hpd/default:latest" });
        module.Invoking(m => m.PrepareSandbox(Request(new SandboxImageRequest { Reference = "ghcr.io/acme/desktop:1.0" })))
            .Should().Throw<SandboxRequestException>().Which.Code.Should().Be(SandboxErrorCodes.ImageUnpinned);

        Options(module.PrepareSandbox(Request(new SandboxImageRequest { Reference = $"ghcr.io/acme/desktop@{Digest}" })))
            .Image.Should().Be($"ghcr.io/acme/desktop@{Digest}");

        var lenient = new DockerContainersProviderModule(new DockerContainersProviderOptions { AllowUnpinnedImages = true });
        Options(lenient.PrepareSandbox(Request(new SandboxImageRequest { Reference = "ghcr.io/acme/desktop:1.0" })))
            .Image.Should().Be("ghcr.io/acme/desktop:1.0");
    }

    [Fact]
    public void Configured_image_is_host_policy_and_is_not_held_to_pinning()
    {
        var module = new DockerContainersProviderModule(new DockerContainersProviderOptions { SandboxImage = "hpd/default:latest" });
        Options(module.PrepareSandbox(Request())).Image.Should().Be("hpd/default:latest");
    }

    [Theory]
    [InlineData("ghcr.io/acme/desktop", true)]
    [InlineData("ghcr.io/acme/desktop-evil", false)]
    [InlineData("ghcr.io/other/desktop", false)]
    [InlineData("ghcr.io/team/anything", true)]
    [InlineData("ghcr.io/team", false)]
    public void Repository_allow_list_matches_exact_names_and_namespaces(string repository, bool allowed)
    {
        var module = new DockerContainersProviderModule(new DockerContainersProviderOptions
        {
            AllowedImageRepositories = ["ghcr.io/acme/desktop", "ghcr.io/team/*"],
        });
        var act = () => module.PrepareSandbox(Request(new SandboxImageRequest { Reference = $"{repository}@{Digest}" }));
        if (allowed) act.Should().NotThrow();
        else act.Should().Throw<SandboxRequestException>().Which.Code.Should().Be(SandboxErrorCodes.ImageNotAllowed);
    }

    [Theory]
    [InlineData("repo@" + Digest, true)]
    [InlineData("registry:5000/repo:tag@" + Digest, true)]
    [InlineData("repo:tag", false)]
    [InlineData("repo@sha256:abc", false)]
    [InlineData("repo@sha256:0123456789ABCDEF0123456789abcdef0123456789abcdef0123456789abcdef", false)]
    public void Digest_pinning_is_exact(string reference, bool pinned) =>
        DockerContainersProviderModule.IsDigestPinned(reference).Should().Be(pinned);

    [Theory]
    [InlineData("registry:5000/acme/app:1.2@" + Digest, "registry:5000/acme/app")]
    [InlineData("registry:5000/acme/app", "registry:5000/acme/app")]
    [InlineData("app:latest", "app")]
    public void Repository_drops_tag_and_digest_but_keeps_registry_port(string reference, string repository) =>
        DockerContainersProviderModule.ImageRepository(reference).Should().Be(repository);

    [Fact]
    public void Unit_settings_map_onto_the_retained_container_options()
    {
        var module = new DockerContainersProviderModule(new DockerContainersProviderOptions { SandboxImage = "hpd/default:latest" });
        var unit = new SandboxUnitRequest
        {
            StartCommand = ["/usr/bin/Xvfb", ":99"],
            ScratchMounts = [new("/tmp"), new("/home/agent", new ByteSize(64 << 20), NoExec: true)],
            SharedMemory = new ByteSize(256 << 20),
            User = "1000:1000",
        };
        var options = Options(module.PrepareSandbox(Request(new SandboxImageRequest { Reference = $"repo@{Digest}", Pull = SandboxImagePullPolicy.Never }, unit)));
        options.StartCommand.Should().Equal("/usr/bin/Xvfb", ":99");
        options.ScratchMounts.Should().Equal(new SandboxScratchMount("/tmp"), new SandboxScratchMount("/home/agent", new ByteSize(64 << 20), true));
        options.SharedMemoryBytes.Should().Be(256 << 20);
        options.User.Should().Be("1000:1000");
        options.Pull.Should().Be(SandboxImagePullPolicy.Never);
        options.ReadOnlyRootFilesystem.Should().BeTrue();
    }

    [Fact]
    public void Default_unit_keeps_todays_container()
    {
        var module = new DockerContainersProviderModule(new DockerContainersProviderOptions { SandboxImage = "hpd/default:latest" });
        var options = Options(module.PrepareSandbox(Request()));
        options.StartCommand.Should().Equal(DockerContainersSandboxUnitOptions.DefaultStartCommand);
        options.ScratchMounts.Should().Equal(new SandboxScratchMount("/tmp"));
        options.SharedMemoryBytes.Should().BeNull();
        options.SecurityProfile.Should().Be(SandboxSecurityProfile.Default);
    }

    [Fact]
    public void Read_only_unit_without_a_private_tmp_is_refused()
    {
        var module = new DockerContainersProviderModule(new DockerContainersProviderOptions { SandboxImage = "img" });
        module.Invoking(m => m.PrepareSandbox(Request(unit: new SandboxUnitRequest { ScratchMounts = [new("/work")] })))
            .Should().Throw<SandboxRequestException>().Which.Code.Should().Be(SandboxErrorCodes.RequestInvalid);
        module.Invoking(m => m.PrepareSandbox(Request(unit: new SandboxUnitRequest { ScratchMounts = [new("/work")], ReadOnlyRootFilesystem = false })))
            .Should().NotThrow();
    }

    [Theory]
    [InlineData("relative")]
    [InlineData("/a/../b")]
    [InlineData("/a,size=1")]
    [InlineData("/")]
    public void Malformed_scratch_mounts_are_refused(string path) =>
        new DockerContainersProviderModule(new DockerContainersProviderOptions { SandboxImage = "img" })
            .Invoking(m => m.PrepareSandbox(Request(unit: new SandboxUnitRequest { ScratchMounts = [new("/tmp"), new(path)] })))
            .Should().Throw<SandboxRequestException>().Which.Code.Should().Be(SandboxErrorCodes.RequestInvalid);

    [Fact]
    public void Services_are_validated_before_anything_starts()
    {
        var module = new DockerContainersProviderModule(new DockerContainersProviderOptions { SandboxImage = "img" });
        SandboxServiceRequest Service(string name) => new() { Name = name, Command = ["/bin/true"] };
        module.Invoking(m => m.PrepareSandbox(Request(unit: new SandboxUnitRequest { Services = [Service("x"), Service("x")] })))
            .Should().Throw<SandboxRequestException>().Which.Code.Should().Be(SandboxErrorCodes.RequestInvalid);
        module.Invoking(m => m.PrepareSandbox(Request(unit: new SandboxUnitRequest { Services = [Service("bad name")] })))
            .Should().Throw<SandboxRequestException>();
    }

    [Fact]
    public void Options_round_trip_through_the_unit_extension()
    {
        var options = new DockerContainersSandboxUnitOptions
        {
            Image = "img",
            StartCommand = ["/bin/app", "--serve"],
            ScratchMounts = [new("/tmp", new ByteSize(1024)), new("/run/user/1000", NoExec: true)],
            SharedMemoryBytes = 4096,
            SecurityProfile = SandboxSecurityProfile.BrowserSandbox,
            Pull = SandboxImagePullPolicy.Never,
        };
        var read = DockerContainersSandboxUnitExtension.TryRead(new ExecutionUnitSpec().WithSandbox(options))!;
        read.StartCommand.Should().Equal(options.StartCommand);
        read.ScratchMounts.Should().Equal(options.ScratchMounts);
        read.SharedMemoryBytes.Should().Be(4096);
        read.SecurityProfile.Should().Be(SandboxSecurityProfile.BrowserSandbox);
        read.Pull.Should().Be(SandboxImagePullPolicy.Never);
    }

    [Fact]
    public async Task Docker_create_carries_every_unit_setting_and_no_privilege()
    {
        if (OperatingSystem.IsWindows()) return;
        var (runtime, log) = await RuntimeAsync(inspect: "true 0");
        var unit = await CreateUnitAsync(runtime, new DockerContainersSandboxUnitOptions
        {
            Image = "img@" + Digest,
            StartCommand = ["/usr/bin/sway", "--unsupported-gpu"],
            ScratchMounts = [new("/tmp"), new("/home/agent", new ByteSize(1 << 20), NoExec: true)],
            SharedMemoryBytes = 2 << 20,
            User = "1000",
            SecurityProfile = SandboxSecurityProfile.BrowserSandbox,
            Pull = SandboxImagePullPolicy.Never,
        });
        unit.Status.UnitPhase.Should().Be(ExecutionUnitPhase.Ready);
        string create = File.ReadAllLines(log).Single(line => line.Contains(" create "));
        create.Should().Contain("--tmpfs /tmp:rw,nosuid,nodev ")
            .And.Contain("--tmpfs /home/agent:rw,nosuid,nodev,noexec,size=1048576 ")
            .And.Contain("--shm-size 2097152 ")
            .And.Contain("--user 1000 ")
            .And.Contain("--pull never ")
            .And.Contain("--read-only ")
            .And.MatchRegex("--security-opt seccomp=\\S+browser-sandbox\\.json ")
            .And.EndWith("img@" + Digest + " /usr/bin/sway --unsupported-gpu ")
            .And.NotContain("--privileged").And.NotContain("--cap-add");
        File.ReadAllLines(log).Should().Contain(line => line.Contains("image inspect"));

        string profile = System.Text.RegularExpressions.Regex.Match(create, "seccomp=(\\S+)").Groups[1].Value;
        using var json = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(profile));
        json.RootElement.GetProperty("defaultAction").GetString().Should().Be("SCMP_ACT_ERRNO");
        json.RootElement.GetProperty("syscalls").EnumerateArray()
            .Where(rule => rule.GetProperty("action").GetString() == "SCMP_ACT_ALLOW" && !rule.TryGetProperty("includes", out System.Text.Json.JsonElement _))
            .SelectMany(rule => rule.GetProperty("names").EnumerateArray().Select(n => n.GetString()))
            .Should().Contain(["unshare", "setns", "clone", "clone3"]);
    }

    [Fact]
    public async Task Start_command_that_exits_fails_unit_creation_and_removes_the_container()
    {
        if (OperatingSystem.IsWindows()) return;
        var (runtime, log) = await RuntimeAsync(inspect: "false 127");
        var act = () => CreateUnitAsync(runtime, new DockerContainersSandboxUnitOptions { Image = "img", StartCommand = ["/missing"] });
        (await act.Should().ThrowAsync<Exception>()).Which.ToString().Should().Contain(SandboxErrorCodes.UnitExited);
        File.ReadAllLines(log).Should().Contain(line => line.Contains("rm --force"));
    }

    [Fact]
    public async Task Missing_image_with_pull_never_fails_before_create()
    {
        if (OperatingSystem.IsWindows()) return;
        var (runtime, log) = await RuntimeAsync(inspect: "true 0", imageMissing: true);
        var act = () => CreateUnitAsync(runtime, new DockerContainersSandboxUnitOptions { Image = "img", Pull = SandboxImagePullPolicy.Never });
        (await act.Should().ThrowAsync<Exception>()).Which.ToString().Should().Contain(SandboxErrorCodes.ImageMissing);
        File.ReadAllLines(log).Should().NotContain(line => line.Contains(" create "));
    }

    [Fact]
    public async Task Unit_capabilities_are_reported()
    {
        if (OperatingSystem.IsWindows()) return;
        var (registry, _) = await RegistryAsync("true 0", imageMissing: false);
        var report = await registry.GetCapabilitiesAsync(DockerContainersProviderDescriptor.ProviderId);
        foreach (var id in new[]
                 {
                     StandardSandboxEnvironmentCapabilities.UnitImage,
                     StandardSandboxEnvironmentCapabilities.UnitStartCommand,
                     StandardSandboxEnvironmentCapabilities.UnitScratchMounts,
                     StandardSandboxEnvironmentCapabilities.UnitSharedMemory,
                     StandardSandboxEnvironmentCapabilities.UnitUser,
                     StandardSandboxEnvironmentCapabilities.Services,
                 })
            report.Capabilities.Should().Contain(fact => fact.Id == id && fact.State == CapabilityState.Supported, id.Value);
        report.Capabilities.Should().Contain(fact =>
            fact.Id == StandardSandboxEnvironmentCapabilities.BrowserSandbox &&
            fact.State == (DockerContainersProviderModule.BrowserSandboxAvailable() ? CapabilityState.Supported : CapabilityState.Unsupported));
    }

    private async Task<ResourceSnapshot<ExecutionUnit, ExecutionUnitSpec, ExecutionUnitStatus>> CreateUnitAsync(
        InMemoryEnvironmentRuntime runtime, DockerContainersSandboxUnitOptions options)
    {
        var host = await runtime.EnsureHostAsync(new RuntimeHostSpec
        {
            PreferredProvider = DockerContainersProviderDescriptor.ProviderId,
            Platform = DockerContainersProviderDescriptor.CurrentPlatform(),
        });
        var hostRef = new ResourceRef<RuntimeHost>(host.Metadata.Id, host.Metadata.Scope, host.Metadata.Generation);
        return await runtime.EnsureExecutionUnitAsync(new ExecutionUnitSpec { PreferredHost = hostRef }.WithSandbox(options));
    }

    private async Task<(InMemoryEnvironmentRuntime Runtime, string Log)> RuntimeAsync(string inspect, bool imageMissing = false)
    {
        var (registry, log) = await RegistryAsync(inspect, imageMissing);
        return (new InMemoryEnvironmentRuntime(registry), log);
    }

    private async Task<(EnvironmentProviderRegistry Registry, string Log)> RegistryAsync(string inspect, bool imageMissing)
    {
        string socket = Path.Combine(_root, "engine.sock");
        await File.WriteAllTextAsync(socket, string.Empty);
        string log = Path.Combine(_root, "docker.log");
        string docker = Path.Combine(_root, "docker");
        await File.WriteAllTextAsync(docker, $$"""
            #!/bin/sh
            printf ' %s \n' "$*" >> '{{log}}'
            while [ "$#" -gt 0 ]; do
              case "$1" in --host) shift 2 ;; *) mode="$1"; shift; break ;; esac
            done
            case "$mode" in
              create) printf '%s\n' '0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef' ;;
              inspect) printf '%s\n' '{{inspect}}' ;;
              image) {{(imageMissing ? "echo 'No such image' >&2; exit 1" : "echo sha256:1")}} ;;
              logs) echo 'exec /missing: no such file' ;;
              *) exit 0 ;;
            esac
            """);
        File.SetUnixFileMode(docker, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var module = new DockerContainersProviderModule(new DockerContainersProviderOptions
        {
            EngineSocketPath = socket,
            DockerCliPath = docker,
            WorkloadStateRoot = Path.Combine(_root, "state"),
        });
        var registry = new EnvironmentProviderRegistry();
        registry.RegisterModule(module);
        return (registry, log);
    }
}

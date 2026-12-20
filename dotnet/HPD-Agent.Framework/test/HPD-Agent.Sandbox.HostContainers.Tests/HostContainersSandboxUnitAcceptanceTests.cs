namespace HPD.Agent.Sandbox.HostContainers.Tests;

using System.Text;
using FluentAssertions;
using HPD.Environment.Contracts;
using HPD.Environment.HostContainers;
using HPD.Environment.HostProcess;

/// <summary>
/// Sandbox-unit settings and services against a real engine, through the Agent's sandbox middleware
/// (sandbox-unit proposal §10). Needs HPD_CONTAINER_IMAGE: any image with a POSIX shell and BusyBox or util-linux.
/// </summary>
public sealed class HostContainersSandboxUnitAcceptanceTests
{
    private static ProcessIsolationPolicy ContainerIsolation { get; } =
        ProcessIsolationPolicy.Default with
        {
            Mode = ProcessIsolationMode.Isolated,
            Violations = ProcessViolationPolicy.Default with { Action = ProcessViolationAction.ObserveOnly },
            Degradation = ProcessIsolationDegradationPolicy.FailClosed with
            {
                Mode = ProcessIsolationDegradationMode.AllowProviderDegraded,
                AllowDegradedFeatures = [StandardSandboxEnvironmentCapabilities.SymlinkHandling.Value],
            },
        };

    /// <summary>Isolation that tags the test's container with a unique variable, so concurrent runs can't be confused.</summary>
    private static (ProcessIsolationPolicy Isolation, string Marker) Tagged()
    {
        string marker = Guid.NewGuid().ToString("N");
        return (ContainerIsolation with
        {
            Environment = ContainerIsolation.Environment with
            {
                InjectedVariables = new Dictionary<string, string> { ["HPD_TEST_MARKER"] = marker },
            },
        }, marker);
    }

    /// <summary>Containers (running or not) that carry the marker.</summary>
    private static async Task<IReadOnlyList<string>> ContainersAsync(string socket, string marker)
    {
        var ids = (await DockerAsync(socket, "ps", "-aq", "--filter", "label=io.hpd.provider=hpd.execution.host-containers"))
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var tagged = new List<string>();
        foreach (var id in ids)
            if ((await DockerAsync(socket, "inspect", "--format", "{{join .Config.Env \" \"}}", id)).Contains("HPD_TEST_MARKER=" + marker))
                tagged.Add(id);
        return tagged;
    }

    private static (string Image, string Socket) RequireEngine()
    {
        Skip.If(OperatingSystem.IsWindows(), "Needs a Unix engine socket.");
        string? image = System.Environment.GetEnvironmentVariable("HPD_CONTAINER_IMAGE");
        Skip.If(string.IsNullOrWhiteSpace(image), "Set HPD_CONTAINER_IMAGE to an existing local test image.");
        string? socket = new[]
        {
            System.Environment.GetEnvironmentVariable("HPD_CONTAINER_ENGINE_SOCKET"),
            "/var/run/docker.sock",
        }.FirstOrDefault(path => !string.IsNullOrWhiteSpace(path) && File.Exists(path));
        Skip.If(socket is null, "Set HPD_CONTAINER_ENGINE_SOCKET to a local Docker-compatible Unix socket.");
        return (image!, socket!);
    }

    private static SandboxWorkspaceRequest ProviderWorkspace() =>
        SandboxWorkspaceRequest.HostDirectory("/tmp/unit-workspace", executionPath: "/tmp/unit-workspace") with
        {
            Source = new ContentSelector
            {
                Kind = ContentSelectorKind.ProviderSource,
                ProviderSource = new ProviderSourceSelection(HostContainersProviderDescriptor.ProviderId, "unit-acceptance"),
            },
        };

    private static async Task<(int Exit, string Output)> RunAsync(ISandboxSession session, string script)
    {
        var result = await session.Execution.EnvironmentRuntime!.RunProcessAsync(new ProcessInvocationSpec
        {
            Target = session.Execution.ExecutionTarget,
            Command = new ProcessCommandSpec { FileName = "/bin/sh", Arguments = ["-c", script] },
            Isolation = session.Execution.Isolation,
        });
        return (result.ExitCode ?? -1,
            Encoding.UTF8.GetString(result.Output.Stdout.CapturedBytes.Span) +
            Encoding.UTF8.GetString(result.Output.Stderr.CapturedBytes.Span));
    }

    private static async Task<string> DockerAsync(string socket, params string[] arguments)
    {
        var start = new System.Diagnostics.ProcessStartInfo("docker") { RedirectStandardOutput = true };
        start.ArgumentList.Add("--host");
        start.ArgumentList.Add("unix://" + socket);
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = System.Diagnostics.Process.Start(start)!;
        string output = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        return output.Trim();
    }

    [SkippableFact]
    [Trait("Category", "RealAdapter")]
    public async Task Unit_settings_and_services_hold_inside_a_real_container()
    {
        var (image, socket) = RequireEngine();
        bool browser = HostContainersProviderModule.BrowserSandboxAvailable();
        string root = Path.Combine(Path.GetTempPath(), "hpd-unit-acceptance-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var (isolation, marker) = Tagged();
        try
        {
            var request = new SandboxSessionRequest
            {
                Isolation = isolation,
                Workspaces = [ProviderWorkspace()],
                Image = new SandboxImageRequest { Reference = image, Pull = SandboxImagePullPolicy.Never },
                Unit = new SandboxUnitRequest
                {
                    StartCommand = ["/bin/sh", "-c", "trap 'exit 0' TERM; echo primary > /tmp/primary; while :; do sleep 1; done"],
                    ScratchMounts = [new("/tmp"), new("/home/agent", new ByteSize(8 << 20), NoExec: true)],
                    SharedMemory = new ByteSize(32 << 20),
                    User = "1000:1000",
                    SecurityProfile = browser ? SandboxSecurityProfile.BrowserSandbox : SandboxSecurityProfile.Default,
                    Services =
                    [
                        new SandboxServiceRequest
                        {
                            Name = "display",
                            Command = ["/bin/sh", "-c", "sleep 1; touch /tmp/display.ready; while :; do sleep 1; done"],
                            ReadinessCommand = ["/bin/sh", "-c", "test -f /tmp/display.ready"],
                            ReadinessTimeout = TimeSpan.FromSeconds(20),
                        },
                        new SandboxServiceRequest
                        {
                            Name = "flaky",
                            Command = ["/bin/sh", "-c", "test -f /tmp/display.ready || exit 9; if [ ! -f /tmp/flaky.ran ]; then touch /tmp/flaky.ran; sleep 1; exit 1; fi; while :; do sleep 1; done"],
                        },
                    ],
                },
            };
            await using (var middleware = new EnvironmentSandboxMiddleware(
                new HostContainersProviderModule(new HostContainersProviderOptions
                {
                    EngineSocketPath = socket,
                    WorkloadStateRoot = Path.Combine(root, "provider"),
                    AllowUnpinnedImages = true,
                }),
                request))
            {
                await middleware.InitializeAsync();
                var session = middleware.Session!;

                session.Services!.Services.Select(s => (s.Name, s.State))
                    .Should().Equal(("display", SandboxServiceState.Ready), ("flaky", SandboxServiceState.Ready));

                (await RunAsync(session, "cat /tmp/primary")).Output.Should().Contain("primary", "the start command is the primary process");
                (await RunAsync(session, "id -u; id -g")).Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Should().Equal("1000", "1000");
                (await RunAsync(session, "grep ' /home/agent ' /proc/mounts")).Output
                    .Should().Contain("tmpfs").And.Contain("noexec").And.Contain("size=8192k");
                (await RunAsync(session, "grep ' /dev/shm ' /proc/mounts")).Output.Should().Contain("size=32768k");
                (await RunAsync(session, "touch /etc/hpd 2>&1")).Exit.Should().NotBe(0, "the root filesystem is read-only");
                var userns = await RunAsync(session, "unshare -U -r true && echo ns-ok");
                if (browser) userns.Output.Should().Contain("ns-ok", "the browser profile allows a user namespace");
                else userns.Output.Should().NotContain("ns-ok");

                var until = DateTime.UtcNow.AddSeconds(20);
                while (session.Services.Services[1] is not { Restarts: 1, State: SandboxServiceState.Ready } && DateTime.UtcNow < until)
                    await Task.Delay(100);
                session.Services.Services[1].Should().Match<SandboxServiceStatus>(s =>
                    s.Restarts == 1 && s.State == SandboxServiceState.Ready && s.LastExitCode == 1);

                (await ContainersAsync(socket, marker)).Should().ContainSingle();
            }
            (await ContainersAsync(socket, marker)).Should().BeEmpty("release removes the unit");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [SkippableFact]
    [Trait("Category", "RealAdapter")]
    public async Task A_service_that_never_becomes_ready_fails_session_creation_and_leaves_no_container()
    {
        var (image, socket) = RequireEngine();
        string root = Path.Combine(Path.GetTempPath(), "hpd-unit-acceptance-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var (isolation, marker) = Tagged();
            await using var middleware = new EnvironmentSandboxMiddleware(
                new HostContainersProviderModule(new HostContainersProviderOptions
                {
                    SandboxImage = image,
                    EngineSocketPath = socket,
                    WorkloadStateRoot = Path.Combine(root, "provider"),
                }),
                new SandboxSessionRequest
                {
                    Isolation = isolation,
                    Workspaces = [ProviderWorkspace()],
                    Unit = new SandboxUnitRequest
                    {
                        Services =
                        [
                            new SandboxServiceRequest
                            {
                                Name = "never",
                                Command = ["/bin/sh", "-c", "while :; do sleep 1; done"],
                                ReadinessCommand = ["/bin/false"],
                                ReadinessTimeout = TimeSpan.FromSeconds(2),
                            },
                        ],
                    },
                });
            var act = () => middleware.InitializeAsync();
            (await act.Should().ThrowAsync<SandboxRequestException>()).Which.Code.Should().Be(SandboxErrorCodes.ServiceNotReady);
            (await ContainersAsync(socket, marker)).Should().BeEmpty("a failed session removes its unit");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [SkippableFact]
    [Trait("Category", "RealAdapter")]
    public async Task A_start_command_that_exits_fails_session_creation()
    {
        var (image, socket) = RequireEngine();
        string root = Path.Combine(Path.GetTempPath(), "hpd-unit-acceptance-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await using var middleware = new EnvironmentSandboxMiddleware(
                new HostContainersProviderModule(new HostContainersProviderOptions
                {
                    SandboxImage = image,
                    EngineSocketPath = socket,
                    WorkloadStateRoot = Path.Combine(root, "provider"),
                }),
                new SandboxSessionRequest
                {
                    Isolation = ContainerIsolation,
                    Workspaces = [ProviderWorkspace()],
                    Unit = new SandboxUnitRequest { StartCommand = ["/bin/sh", "-c", "echo display failed >&2; exit 3"] },
                });
            var act = () => middleware.InitializeAsync();
            (await act.Should().ThrowAsync<Exception>()).Which.ToString()
                .Should().Contain(SandboxErrorCodes.UnitExited).And.Contain("display failed");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [SkippableFact]
    [Trait("Category", "RealAdapter")]
    public async Task Output_streams_while_the_process_runs_so_a_stdio_protocol_works()
    {
        var (image, socket) = RequireEngine();
        string root = Path.Combine(Path.GetTempPath(), "hpd-unit-acceptance-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await using var middleware = new EnvironmentSandboxMiddleware(
                new HostContainersProviderModule(new HostContainersProviderOptions
                {
                    SandboxImage = image,
                    EngineSocketPath = socket,
                    WorkloadStateRoot = Path.Combine(root, "provider"),
                }),
                new SandboxSessionRequest { Isolation = ContainerIsolation, Workspaces = [ProviderWorkspace()] });
            await middleware.InitializeAsync();
            var session = middleware.Session!;
            await using var process = await session.Execution.ProcessProvider.StartAsync(new ProcessInvocationSpec
            {
                Target = session.Execution.ExecutionTarget,
                Role = ProcessRole.Sidecar,
                Command = new ProcessCommandSpec
                {
                    FileName = "/bin/sh",
                    Arguments = ["-c", "while read line; do echo \"got:$line\"; done"],
                },
                Io = new ProcessIoSpec
                {
                    StandardInput = new ProcessInputSpec { Kind = ProcessInputKind.Stream },
                    StandardOutput = new ProcessOutputSpec { Capture = false, Stream = true },
                    StandardError = new ProcessOutputSpec { Capture = false, Stream = true },
                },
                Policy = new ProcessInvocationPolicy { AllowBackground = true, StopOnRunCancellation = false },
                Isolation = session.Execution.Isolation,
                ObservationRetention = ObservationRetentionPolicy.None,
            });
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await using var output = process.ReadOutputAsync(timeout.Token).GetAsyncEnumerator(timeout.Token);
            foreach (var word in new[] { "one", "two" })
            {
                // Each answer arrives before the next question is asked: the process is still running.
                await process.WriteStdinAsync(Encoding.UTF8.GetBytes(word + "\n"), timeout.Token);
                var seen = new StringBuilder();
                while (!seen.ToString().Contains("got:" + word))
                {
                    (await output.MoveNextAsync()).Should().BeTrue("output must not end while the process runs");
                    seen.Append(Encoding.UTF8.GetString(output.Current.Bytes.Span));
                }
            }
            await process.CloseStdinAsync();
            (await process.WaitAsync(timeout.Token)).ExitCode.Should().Be(0);
            while (await output.MoveNextAsync()) { }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Host_process_refuses_unit_features_before_anything_starts()
    {
        string root = Path.Combine(Path.GetTempPath(), "hpd-unit-hostprocess-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            foreach (var request in new[]
                     {
                         HostProcessSandbox.ForDirectory(root) with { Image = new SandboxImageRequest { Reference = "img" } },
                         HostProcessSandbox.ForDirectory(root) with
                         {
                             Unit = new SandboxUnitRequest { Services = [new SandboxServiceRequest { Name = "s", Command = ["/bin/true"] }] },
                         },
                         HostProcessSandbox.ForDirectory(root) with { Unit = new SandboxUnitRequest { User = "1000" } },
                     })
            {
                await using var middleware = new EnvironmentSandboxMiddleware(new HostProcessProviderModule(), request);
                var act = () => middleware.InitializeAsync();
                (await act.Should().ThrowAsync<SandboxRequestException>()).Which.Code.Should().Be(SandboxErrorCodes.CapabilityUnsupported);
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}

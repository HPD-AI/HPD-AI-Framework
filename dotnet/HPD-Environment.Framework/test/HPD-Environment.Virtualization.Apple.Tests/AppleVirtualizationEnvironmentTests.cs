namespace HPD.Environment.Virtualization.Apple.Tests;

using HPD.Environment.Contracts;
using HPD.Environment.Virtualization.Apple.GuestAgent;
using HPD.Environment.Virtualization.Apple.Projections;
using HPD.Environment.Virtualization.Apple.Protocol;
using HPD.Environment.Virtualization.GuestAgent;
using Xunit;

/// <summary>What the environment promises before a guest runs. The helper here is a fake; a real guest needs a Mac and its disks.</summary>
public sealed class AppleVirtualizationEnvironmentTests : IDisposable
{
    private readonly DirectoryInfo _project = Directory.CreateTempSubdirectory("hpd-vm-project-");
    private readonly DirectoryInfo _docs = Directory.CreateTempSubdirectory("hpd-vm-docs-");
    private readonly DirectoryInfo _files = Directory.CreateTempSubdirectory("hpd-vm-files-");
    private readonly List<PretendGuest> _guests = [];

    private AppleVirtualizationProviderOptions Guest() => AppleVirtualizationTestDiskSet.BootingGuest(_files.FullName);

    public void Dispose()
    {
        _files.Delete(recursive: true);
        _project.Delete(recursive: true);
        _docs.Delete(recursive: true);
    }

    private AppleVirtualizationEnvironment Create(string? folder = null, SandboxInternet? internet = null) => new(Guest, folder)
    {
        Internet = internet ?? SandboxInternet.All,
        PretendGuest = Pretend,
        PretendPrograms = AppContext.BaseDirectory,
    };

    private PretendGuest Pretend()
    {
        _guests.Add(new PretendGuest());
        return _guests[^1];
    }

    private AppleVirtualizationEnvironment TwoFolders()
    {
        var environment = Create();
        environment.Folders["project"] = _project.FullName;
        environment.Folders["docs"] = _docs.FullName;
        // Only there where it was packed.
        environment.Programs.Remove("rg");
        return environment;
    }

    private static ValueTask<IEnvironmentSession> OpenAsync(IAgentEnvironment environment) =>
        environment.OpenAsync(new EnvironmentOpenRequest { RuntimeId = "test" });

    [Fact]
    public async Task AnAgentGetsItsFoldersAndCommandsInAGuest()
    {
        await using var session = await OpenAsync(TwoFolders());
        Assert.Empty(_guests);

        var access = await session.ForAgentAsync(new AgentEnvironmentSettings());

        Assert.Single(_guests);
        Assert.Equal(["docs", "project"], access.Files!.Folders.Select(folder => folder.Id.Value).Order());
        Assert.Equal("/workspaces/project/a.txt", access.Files.Paths.ToExecutionPath(new(new("project"), "a.txt")).Value);
        Assert.Equal([("/workspaces/docs", AccessMode.ReadWrite), ("/workspaces/project", AccessMode.ReadWrite)],
            _guests[0].Mounts.Where(mount => mount.GuestPath != "/opt/hpd-sandbox").Select(mount => (mount.GuestPath, mount.AccessMode)).Distinct().Order());
        Assert.Equal(SandboxEnforcementLocation.Guest, access.Commands!.EnforcementLocation);
        Assert.False(access.Commands.EscapeAllowed);
    }

    [Fact]
    public async Task AgentsWithOtherRights_GetASandboxOfTheirOwnInTheSameGuest()
    {
        await using var session = await OpenAsync(TwoFolders());
        var settings = new AgentEnvironmentSettings { Files = AgentFileAccess.For([new("project", FolderAccess.ReadOnly)]) };

        var one = await session.ForAgentAsync(settings);
        await session.ForAgentAsync(settings);
        var guest = Assert.Single(_guests);
        Assert.Single(guest.Sandboxes);
        await session.ForAgentAsync(new AgentEnvironmentSettings());

        Assert.Single(_guests);
        Assert.Equal(2, guest.Sandboxes.Count);
        Assert.Equal("project", Assert.Single(one.Files!.Folders).Id.Value);
        Assert.Equal(AccessMode.ReadOnly, one.Files.Folders[0].Access);
    }

    [Fact]
    public async Task EveryFolder_IsMountedBeforeTheFirstSandbox()
    {
        var environment = TwoFolders();
        string tool = Path.Combine(_project.Parent!.FullName, $"tool-{Guid.NewGuid():N}");
        File.WriteAllText(tool, "#!/bin/sh\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(tool, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        environment.Programs["tool"] = tool;
        await using var session = await OpenAsync(environment);

        await session.ForAgentAsync(new AgentEnvironmentSettings { Files = AgentFileAccess.For([new("project", FolderAccess.ReadOnly)]) });
        File.Delete(tool);

        // One that is mounted later would appear in the sandboxes that already run.
        Assert.Equal(["/opt/hpd-programs/tool", "/opt/hpd-sandbox", "/workspaces/docs", "/workspaces/project"],
            _guests[0].MountsBeforeTheFirstSandbox!.Order(StringComparer.Ordinal));
        Assert.Equal(AccessMode.ReadOnly, _guests[0].Mounts.First(mount => mount.GuestPath == "/opt/hpd-programs/tool").AccessMode);
        Assert.Equal(_guests[0].Shares.Select(share => share.Tag).Order(), _guests[0].Mounts.Select(mount => mount.Tag).Distinct().Order());
    }

    [Fact]
    public async Task InternetIsBlocked_UnlessItIsAllowedByName()
    {
        await using var session = await OpenAsync(new AppleVirtualizationEnvironment(Guest, _project.FullName) { PretendGuest = Pretend, PretendPrograms = AppContext.BaseDirectory });

        var access = await session.ForAgentAsync(new AgentEnvironmentSettings());

        Assert.Equal(NetworkEgressMode.Blocked, access.Commands!.Isolation.Network.Mode);
    }

    [Fact]
    public void WhatAGuestCannotHave_IsRefused()
    {
        var environment = TwoFolders();

        Assert.Equal(EnvironmentErrorCodes.FeatureMissing, Assert.Throws<AgentEnvironmentException>(() =>
            environment.Folders["copied"] = new FolderDefinition(_docs.FullName) { Copy = true }).Code);
        Assert.Equal(EnvironmentErrorCodes.FeatureMissing, Assert.Throws<AgentEnvironmentException>(() =>
            environment.Desktops["screen"] = new DesktopDefinition()).Code);
    }

    [Fact]
    public void AProviderThatIsNoEnvironments_HasNoSandboxes()
    {
        var provider = new AppleVirtualizationProviderModule(new AppleVirtualizationProviderOptions());

        var refused = Assert.Throws<SandboxRequestException>(() => provider.PrepareSandbox(new SandboxProvisioningRequest
        {
            Isolation = ProcessIsolationPolicy.Default with { Mode = ProcessIsolationMode.Isolated },
        }));

        Assert.Equal(SandboxErrorCodes.CapabilityUnsupported, refused.Code);
    }

    /// <summary>Boots in a moment, not at once, mounts what it is told to, and says that each sandbox works.</summary>
    private sealed class PretendGuest : IAppleVirtualizationHelperClient
    {
        private readonly Dictionary<string, (bool Serves, List<byte> Input)> _processes = [];
        private int _probes;

        public IReadOnlyList<AppleVirtualizationVmConfigurationSharedDirectory> Shares { get; private set; } = [];

        /// <summary>By what they were called when they were opened.</summary>
        public HashSet<string> Sandboxes { get; } = [];

        public string[]? MountsBeforeTheFirstSandbox { get; private set; }

        public List<AppleVirtualizationProjectionMountRequest> Mounts { get; } = [];

        public ValueTask<AppleVirtualizationHelperEnvelope> SendAsync(
            AppleVirtualizationHelperEnvelope request, CancellationToken cancellationToken = default)
        {
            var reply = new AppleVirtualizationHelperEnvelope
            {
                MessageType = AppleVirtualizationHelperMessageType.Response,
                Operation = request.Operation,
                ResponseStatus = AppleVirtualizationHelperResponseStatus.Ok,
                SequenceNumber = request.SequenceNumber,
                ProviderGeneration = 1,
            };
            return ValueTask.FromResult(request.Operation switch
            {
                AppleVirtualizationHelperOperation.HostEnsure => Host(RuntimeHostPhase.Preparing),
                AppleVirtualizationHelperOperation.HostStart or AppleVirtualizationHelperOperation.HostStatus => Host(RuntimeHostPhase.Running),
                AppleVirtualizationHelperOperation.HostStop => Host(RuntimeHostPhase.Stopped),
                AppleVirtualizationHelperOperation.HostDelete => Host(RuntimeHostPhase.Deleted),
                AppleVirtualizationHelperOperation.GuestAgentReadinessProbe => Probe(),
                AppleVirtualizationHelperOperation.ProjectionMount =>
                    Projection(request.ProjectionMountRequest!.ProjectionId, request.ProjectionMountRequest),
                AppleVirtualizationHelperOperation.ProcessStart or AppleVirtualizationHelperOperation.ProcessStdin or
                    AppleVirtualizationHelperOperation.ProcessStatus => Process(),
                AppleVirtualizationHelperOperation.UnitEnsure => reply with
                {
                    PayloadSchema = AppleVirtualizationHelperProtocol.UnitResponseSchema,
                    UnitStatusResponse = new AppleVirtualizationUnitStatusResponse
                    {
                        UnitId = request.ResourceId!,
                        UnitPhase = ExecutionUnitPhase.Ready,
                        WorkingDirectory = "/hpd/units/" + request.ResourceId,
                    },
                },
                _ => reply,
            });

            AppleVirtualizationHelperEnvelope Process()
            {
                string id = request.ResourceId!;
                if (request.ProcessStartRequest is { } start)
                {
                    bool serves = start.Command.Arguments.FirstOrDefault() == "serve";
                    if (serves)
                        MountsBeforeTheFirstSandbox = [.. Mounts.Select(mount => mount.GuestPath)];
                    _processes[id] = (serves, []);
                }

                var (runs, input) = _processes[id];
                if (request.ProcessStdinRequest is { } stdin)
                {
                    input.AddRange(stdin.Bytes.Span);
                    if (stdin.CloseAfterWrite)
                    {
                        using var asked = System.Text.Json.JsonDocument.Parse(input.Skip(4).ToArray());
                        if (asked.RootElement.TryGetProperty("Process", out _) || asked.RootElement.TryGetProperty("process", out _))
                            Sandboxes.Add((asked.RootElement.TryGetProperty("Sandbox", out var name) ? name : asked.RootElement.GetProperty("sandbox")).GetString()!);
                    }
                }

                bool ended = !runs && request.Operation == AppleVirtualizationHelperOperation.ProcessStatus;
                return reply with
                {
                    PayloadSchema = AppleVirtualizationHelperProtocol.ProcessResponseSchema,
                    ProcessStatusResponse = new AppleVirtualizationProcessStatusResponse
                    {
                        ProcessId = id,
                        ProcessPhase = ended ? ProcessInvocationPhase.Exited : ProcessInvocationPhase.Running,
                        Result = ended ? new ProcessInvocationResult
                        {
                            CompletionKind = ProcessCompletionKind.Exited, ExitCode = 0, Output = new() { Stdout = new(), Stderr = new() },
                        } : null,
                    },
                };
            }

            AppleVirtualizationHelperEnvelope Host(RuntimeHostPhase phase)
            {
                Shares = request.HostLifecycleRequest?.VmConfigurationValidationRequest?.SharedDirectories ??
                    request.VmConfigurationValidationRequest?.SharedDirectories ?? Shares;
                return reply with
            {
                PayloadSchema = AppleVirtualizationHelperProtocol.HostResponseSchema,
                HostStatusResponse = new AppleVirtualizationHostStatusResponse
                {
                    HostId = request.ResourceId!,
                    HostPhase = phase,
                    Phase = phase is RuntimeHostPhase.Stopped or RuntimeHostPhase.Deleted ? ResourcePhase.Ready : ResourcePhase.Reconciling,
                },
            };
            }

            AppleVirtualizationHelperEnvelope Probe()
            {
                bool ready = ++_probes > 1;
                return reply with
                {
                    PayloadSchema = AppleVirtualizationHelperProtocol.GuestAgentReadinessResponseSchema,
                    GuestAgentReadinessProbeResponse = new AppleVirtualizationGuestAgentReadinessProbeResponse
                    {
                        HostId = request.ResourceId!,
                        State = ready ? VirtualizationGuestAgentReadinessState.Ready : VirtualizationGuestAgentReadinessState.NotReady,
                        TransportState = ready
                            ? VirtualizationGuestAgentTransportState.Connected : VirtualizationGuestAgentTransportState.WaitingForVmRunning,
                        VmRunning = true,
                        TransportConnected = ready,
                        VerifiedReady = ready,
                        ProtocolVersion = "1.0",
                        AgentVersion = "0.1.0",
                        GuestBootId = "boot-1",
                        GuestBootGeneration = 1,
                        GuestAgentGeneration = 1,
                    },
                };
            }

            AppleVirtualizationHelperEnvelope Projection(string id, AppleVirtualizationProjectionMountRequest? mount)
            {
                if (mount is not null)
                    Mounts.Add(mount);
                var phase = mount is null ? ContentProjectionPhase.Projecting : ContentProjectionPhase.Projected;
                Condition[] verified = mount is null ? [] :
                [
                    new(AppleVirtualizationContentProjectionProvider.GuestMountVerifiedCondition, ConditionStatus.True,
                        "Mounted", "Mounted.", DateTimeOffset.UtcNow, request.ResourceGeneration ?? default),
                ];
                return reply with
                {
                    PayloadSchema = AppleVirtualizationHelperProtocol.ProjectionResponseSchema,
                    ProjectionStatusResponse = new AppleVirtualizationProjectionStatusResponse
                    {
                        ProjectionId = id,
                        ProjectionPhase = phase,
                        EffectiveRealization = ProjectionRealizationKind.LiveProjection,
                        EffectiveWriteEffect = mount?.RequestedWriteEffect ?? ProjectionWriteEffect.Unknown,
                        EffectiveCoherence = mount?.RequestedCoherence ?? CoherenceClass.Unknown,
                        GuestAgentReady = true,
                        HostShareConfigured = true,
                        FrameworkShareAccepted = true,
                        VerifiedByGuestAgent = mount is not null,
                        Conditions = verified,
                        GuestProjectionStatus = mount is null ? null : new AppleVirtualizationGuestAgentProjectionStatus
                        {
                            ProjectionId = id,
                            GuestPath = mount.GuestPath,
                            Tag = mount.Tag,
                            Mounted = true,
                            GuestMountVerified = true,
                            HostShareState = AppleVirtualizationGuestAgentProjectionHostShareState.HostShareConfigured,
                            FrameworkShareState = AppleVirtualizationGuestAgentProjectionFrameworkShareState.Accepted,
                            VerificationState = AppleVirtualizationGuestAgentProjectionVerificationState.ReadyForHpdUse,
                            ExpectedGuestPath = mount.GuestPath,
                            ActualGuestPath = mount.GuestPath,
                            RequestedAccessMode = mount.AccessMode,
                            EffectiveAccessMode = mount.AccessMode,
                            ProjectionPhase = phase,
                            EffectiveRealization = ProjectionRealizationKind.LiveProjection,
                            EffectiveWriteEffect = mount.RequestedWriteEffect,
                            EffectiveCoherence = mount.RequestedCoherence,
                            Conditions = verified,
                        },
                    },
                };
            }
        }
    }
}

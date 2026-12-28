namespace HPD.Environment.Virtualization.Apple.Tests;

using System.Runtime.CompilerServices;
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
    private readonly List<PretendGuest> _guests = [];

    public void Dispose()
    {
        _project.Delete(recursive: true);
        _docs.Delete(recursive: true);
    }

    private AppleVirtualizationEnvironment Create(string? folder = null, SandboxInternet? internet = null) => new(() => new(), folder)
    {
        Internet = internet ?? SandboxInternet.All,
        PretendGuest = () =>
        {
            _guests.Add(new PretendGuest());
            return _guests[^1];
        },
    };

    private AppleVirtualizationEnvironment TwoFolders()
    {
        var environment = Create();
        environment.Folders["project"] = _project.FullName;
        environment.Folders["docs"] = _docs.FullName;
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
            _guests[0].Mounts.Select(mount => (mount.GuestPath, mount.AccessMode)).Order());
        Assert.Equal(SandboxEnforcementLocation.Guest, access.Commands!.EnforcementLocation);
        Assert.False(access.Commands.EscapeAllowed);
    }

    [Fact]
    public async Task AgentsWithOtherRights_GetAnotherGuest()
    {
        await using var session = await OpenAsync(TwoFolders());

        await session.ForAgentAsync(new AgentEnvironmentSettings());
        await session.ForAgentAsync(new AgentEnvironmentSettings());
        Assert.Single(_guests);
        var one = await session.ForAgentAsync(new AgentEnvironmentSettings
        {
            Files = AgentFileAccess.For([new("project", FolderAccess.ReadOnly)]),
        });

        Assert.Equal(2, _guests.Count);
        Assert.Equal("project", Assert.Single(one.Files!.Folders).Id.Value);
        Assert.Equal(AccessMode.ReadOnly, one.Files.Folders[0].Access);
        // The other folder is not in this guest at all, and it cannot write to the one it has.
        var mount = Assert.Single(_guests[1].Mounts);
        Assert.Equal((_project.FullName, AccessMode.ReadOnly), (mount.HostPath, mount.AccessMode));
    }

    [Fact]
    public async Task InternetThatCannotBeBlocked_MustBeAllowedByName()
    {
        var silent = new AppleVirtualizationEnvironment(() => new(), _project.FullName);
        Assert.EndsWith("this environment offers all.", Assert.Throws<AgentEnvironmentException>(() => silent.Features).Message);
        Assert.Equal(EnvironmentErrorCodes.FeatureMissing,
            (await Assert.ThrowsAsync<AgentEnvironmentException>(async () => await OpenAsync(silent))).Code);

        await using var session = await OpenAsync(Create(_project.FullName));
        var refused = await Assert.ThrowsAsync<AgentEnvironmentException>(async () =>
            await session.ForAgentAsync(new AgentEnvironmentSettings { Internet = AgentInternetAccess.Blocked }));
        Assert.Equal(EnvironmentErrorCodes.LimitNotEnforceable, refused.Code);
        // Without commands there is nothing to keep from it.
        var files = await session.ForAgentAsync(new AgentEnvironmentSettings { Internet = AgentInternetAccess.Blocked, Commands = false });
        Assert.NotNull(files.Files);
        Assert.Null(files.Commands);
    }

    [Fact]
    public void WhatAGuestCannotHave_IsRefused()
    {
        var environment = TwoFolders();

        Assert.Equal(EnvironmentErrorCodes.FeatureMissing, Assert.Throws<AgentEnvironmentException>(() =>
            environment.Folders["copied"] = new FolderDefinition(_docs.FullName) { Copy = true }).Code);
        Assert.Equal(EnvironmentErrorCodes.FeatureMissing, Assert.Throws<AgentEnvironmentException>(() =>
            environment.Sandboxes["other"] = new SandboxDefinition { Image = "image" }).Code);
        Assert.Equal(EnvironmentErrorCodes.FeatureMissing, Assert.Throws<AgentEnvironmentException>(() =>
            environment.Desktops["screen"] = new DesktopDefinition()).Code);
    }

    [Fact]
    public void TheProvider_PlansAGuestAndTheHelperThatRunsIt()
    {
        var provider = new AppleVirtualizationProviderModule(new AppleVirtualizationProviderOptions());

        var plan = provider.PrepareSandbox(new SandboxProvisioningRequest { Isolation = ProcessIsolationPolicy.Default });

        Assert.Equal(SandboxEnforcementLocation.Guest, plan.EnforcementLocation);
        Assert.Equal(provider.Descriptor.Id, plan.Host.PreferredProvider);
        Assert.NotNull(plan.Activation);
    }

    /// <summary>Boots in a moment, not at once, and mounts what it is told to.</summary>
    private sealed class PretendGuest : IAppleVirtualizationHelperClient
    {
        private int _probes;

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
                AppleVirtualizationHelperOperation.ProjectionConfigure =>
                    Projection(request.ProjectionConfigureRequest!.ProjectionId, null),
                AppleVirtualizationHelperOperation.ProjectionMount =>
                    Projection(request.ProjectionMountRequest!.ProjectionId, request.ProjectionMountRequest),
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

            AppleVirtualizationHelperEnvelope Host(RuntimeHostPhase phase) => reply with
            {
                PayloadSchema = AppleVirtualizationHelperProtocol.HostResponseSchema,
                HostStatusResponse = new AppleVirtualizationHostStatusResponse
                {
                    HostId = request.ResourceId!,
                    HostPhase = phase,
                    Phase = phase is RuntimeHostPhase.Stopped or RuntimeHostPhase.Deleted ? ResourcePhase.Ready : ResourcePhase.Reconciling,
                },
            };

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

        public async IAsyncEnumerable<AppleVirtualizationHelperEnvelope> ReadEventsAsync(
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }
    }
}

using HPD.Environment.Contracts;
using HPD.Environment.ProviderConformance;

namespace HPD.Environment.Containers.Docker.Tests;

public sealed class DockerContainersProviderCapabilityConformanceTests
    : ProviderCapabilityConformanceTests
{
    protected override ProviderCapabilityConformanceFixture
        CreateCapabilityFixture() =>
        new(
            new DockerContainersCapabilityReporter(
                new DockerContainersProviderOptions
                {
                    EngineSocketPath = "/test/docker.sock",
                }),
            DockerContainersProviderDescriptor.ProviderId,
            new ProviderCapabilityQuery(
                HostPlatform:
                    DockerContainersProviderDescriptor
                        .CurrentPlatform()),
            new Dictionary<CapabilityId, CapabilityState>
            {
                [StandardEnvironmentCapabilities.ProcessIsolation] =
                    CapabilityState.Supported,
                [StandardEnvironmentCapabilities.ContainerIsolation] =
                    CapabilityState.Supported,
                [StandardEnvironmentCapabilities.SharedHostKernel] =
                    OperatingSystem.IsLinux()
                        ? CapabilityState.Supported
                        : CapabilityState.Degraded,
                [StandardEnvironmentCapabilities.HardwareVirtualization] =
                    OperatingSystem.IsLinux()
                        ? CapabilityState.Unsupported
                        : CapabilityState.Degraded,
                [StandardEnvironmentCapabilities.GuestAgentBoundary] =
                    CapabilityState.Unsupported,
                [StandardEnvironmentCapabilities.MediatedEngineAuthority] =
                    CapabilityState.Supported,
                [StandardEnvironmentCapabilities.HostLocalEndpointPublication] =
                    CapabilityState.Supported,
            });
}

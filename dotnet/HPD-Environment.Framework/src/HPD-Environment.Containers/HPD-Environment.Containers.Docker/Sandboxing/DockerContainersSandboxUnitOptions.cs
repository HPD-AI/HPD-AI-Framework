namespace HPD.Environment.Containers.Docker;

using System.Text.Json;
using System.Text.Json.Serialization;
using HPD.Environment.Contracts;

/// <summary>A folder of this machine in a sandbox.</summary>
internal sealed record DockerContainersSandboxMount(string HostSource, string ContainerPath, AccessMode Access);

/// <summary>Makes an execution unit a sandbox in the environment's container.</summary>
internal sealed record DockerContainersSandboxUnitOptions
{
    /// <summary>The image of the container.</summary>
    public required string Image { get; init; }

    /// <summary>Where a command starts that names no folder.</summary>
    public required string WorkingDirectory { get; init; }

    public IReadOnlyList<DockerContainersSandboxMount> Mounts { get; init; } = [];

    /// <summary>What every process of the sandbox may do.</summary>
    public required SandboxIsolationPlan Rules { get; init; }
}

[JsonSerializable(typeof(DockerContainersSandboxUnitOptions))]
internal sealed partial class DockerContainersSandboxUnitJson : JsonSerializerContext;

internal static class DockerContainersSandboxUnitExtension
{
    private static SchemaId Schema { get; } = new("hpd.execution.docker-containers.sandbox-unit.v2");

    public static ExecutionUnitSpec WithSandbox(this ExecutionUnitSpec spec, DockerContainersSandboxUnitOptions options) => spec with
    {
        ProviderExtensions =
        [
            .. spec.ProviderExtensions,
            new ProviderExtensionData(
                DockerContainersProviderDescriptor.ProviderId, Schema, new ContentType("application/json"),
                JsonSerializer.SerializeToUtf8Bytes(options, DockerContainersSandboxUnitJson.Default.DockerContainersSandboxUnitOptions)),
        ],
    };

    /// <summary>The sandbox a unit is, or null for one that runs on this machine.</summary>
    public static DockerContainersSandboxUnitOptions? TryRead(ExecutionUnitSpec spec)
    {
        foreach (var extension in spec.ProviderExtensions)
        {
            if (extension.SchemaId.Equals(Schema))
                return JsonSerializer.Deserialize(extension.Payload.Span, DockerContainersSandboxUnitJson.Default.DockerContainersSandboxUnitOptions);
        }

        return null;
    }
}

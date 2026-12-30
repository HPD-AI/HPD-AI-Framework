namespace HPD.Environment.Virtualization.Apple.Sandboxing;

using System.Text.Json;
using System.Text.Json.Serialization;
using HPD.Environment.Contracts;

/// <summary>Makes an execution unit a sandbox in the environment's guest.</summary>
internal sealed record SandboxUnitOptions
{
    /// <summary>Where a command starts that names no folder.</summary>
    public required string WorkingDirectory { get; init; }

    /// <summary>What every process of the sandbox may do.</summary>
    public required SandboxIsolationPlan Rules { get; init; }
}

[JsonSerializable(typeof(SandboxUnitOptions))]
internal sealed partial class SandboxUnitJson : JsonSerializerContext;

internal static class SandboxUnitExtension
{
    private static SchemaId Schema { get; } = new("hpd.execution.virtualization.apple.sandbox-unit.v1");

    public static ExecutionUnitSpec WithSandbox(this ExecutionUnitSpec spec, SandboxUnitOptions options) => spec with
    {
        ProviderExtensions =
        [
            .. spec.ProviderExtensions,
            new ProviderExtensionData(
                AppleVirtualizationProviderDescriptor.ProviderId, Schema, new ContentType("application/json"),
                JsonSerializer.SerializeToUtf8Bytes(options, SandboxUnitJson.Default.SandboxUnitOptions)),
        ],
    };

    /// <summary>The sandbox a unit is, or null for one whose processes nothing keeps apart from the guest.</summary>
    public static SandboxUnitOptions? TryRead(ExecutionUnitSpec? spec)
    {
        foreach (var extension in spec?.ProviderExtensions ?? [])
        {
            if (extension.SchemaId.Equals(Schema))
                return JsonSerializer.Deserialize(extension.Payload.Span, SandboxUnitJson.Default.SandboxUnitOptions);
        }

        return null;
    }
}

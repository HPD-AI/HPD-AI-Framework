using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;
using HPD.Environment.Contracts;

namespace HPD.Environment.Sandboxing.Container;

/// <summary>
/// What an environment outside a container asks of <c>hpd-sandbox-helper</c>, the container's first process. <c>hpd-sandbox-run</c> carries it in.
/// </summary>
[JsonDerivedType(typeof(RunInSandbox), "run")]
[JsonDerivedType(typeof(StopInSandbox), "stop")]
[JsonDerivedType(typeof(CloseSandbox), "close")]
internal abstract record ContainerSandboxRequest
{
    /// <summary>The sandbox it is about. Its processes share temporary files, and what enforces its rules ends with it.</summary>
    public required string Sandbox { get; init; }

    /// <summary>What goes to the standard input of <c>hpd-sandbox-run</c>.</summary>
    public byte[] ToBytes()
    {
        byte[] request = JsonSerializer.SerializeToUtf8Bytes(this, ContainerSandboxJson.Default.ContainerSandboxRequest);
        byte[] bytes = new byte[sizeof(int) + request.Length];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, request.Length);
        request.CopyTo(bytes, sizeof(int));
        return bytes;
    }

    public static ContainerSandboxRequest FromJson(ReadOnlySpan<byte> json) =>
        JsonSerializer.Deserialize(json, ContainerSandboxJson.Default.ContainerSandboxRequest)
        ?? throw new JsonException("The request is empty.");
}

/// <summary>Starts a command. The sandbox begins with its first one.</summary>
internal sealed record RunInSandbox : ContainerSandboxRequest
{
    /// <summary>What <see cref="StopInSandbox"/> calls this process.</summary>
    public required string Process { get; init; }

    public required SandboxIsolationPlan Rules { get; init; }

    /// <summary>The program; null only checks that the sandbox can start.</summary>
    public string? FileName { get; init; }

    public IReadOnlyList<string> Arguments { get; init; } = [];

    public string? WorkingDirectory { get; init; }

    /// <summary>Added to the container's variables. Null takes one away.</summary>
    public IReadOnlyDictionary<string, string?> Environment { get; init; } = new Dictionary<string, string?>();
}

/// <summary>Ends a process and all it started. One that has not started yet does not start.</summary>
internal sealed record StopInSandbox : ContainerSandboxRequest
{
    public required string Process { get; init; }

    /// <summary>How long it may take to end by itself; null for as long as it wants, zero to end it at once.</summary>
    public TimeSpan? Grace { get; init; }
}

/// <summary>Ends all processes of a sandbox and what only it used.</summary>
internal sealed record CloseSandbox : ContainerSandboxRequest;

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ContainerSandboxRequest))]
[JsonSerializable(typeof(SandboxIsolationPlan))]
internal sealed partial class ContainerSandboxJson : JsonSerializerContext;

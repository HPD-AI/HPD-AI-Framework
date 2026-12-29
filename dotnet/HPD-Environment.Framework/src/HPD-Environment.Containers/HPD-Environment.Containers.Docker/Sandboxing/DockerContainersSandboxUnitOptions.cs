namespace HPD.Environment.Containers.Docker;

using System.Text;
using System.Text.Json;
using HPD.Environment.Contracts;
using HPD.Environment.Sandboxing.Container;

/// <summary>Network profile applied to the retained sandbox container.</summary>
public enum DockerContainersSandboxNetworkMode
{
    None,
    EngineDefault,
}

/// <summary>One validated host directory exposed in the sandbox container.</summary>
public sealed record DockerContainersSandboxMount
{
    /// <summary>Absolute source directory on the local HPD host.</summary>
    public required HostPath HostSource { get; init; }

    /// <summary>Absolute destination directory inside the container.</summary>
    public required GuestPath ContainerPath { get; init; }

    /// <summary>Read-only or read-write projection access.</summary>
    public AccessMode Access { get; init; } = AccessMode.ReadOnly;
}

/// <summary>
/// Provider extension that switches one Docker Containers execution unit from
/// the legacy host process topology to a retained sandbox container.
/// </summary>
public sealed record DockerContainersSandboxUnitOptions
{
    /// <summary>Container image already available to the selected engine.</summary>
    public required string Image { get; init; }

    /// <summary>Default working directory inside the container.</summary>
    public GuestPath WorkingDirectory { get; init; } =
        new("/workspace");

    /// <summary>Workspace directories bound into the retained container.</summary>
    public IReadOnlyList<DockerContainersSandboxMount> Mounts { get; init; } =
        Array.Empty<DockerContainersSandboxMount>();

    /// <summary>Container network profile.</summary>
    public DockerContainersSandboxNetworkMode NetworkMode { get; init; } =
        DockerContainersSandboxNetworkMode.None;

    /// <summary>Environment variables injected into the container.</summary>
    public IReadOnlyDictionary<string, string> Environment { get; init; } =
        EmptyContainerValues.Instance;

    /// <summary>The keep-alive loop used when a request sets no start command.</summary>
    public static IReadOnlyList<string> DefaultStartCommand { get; } =
    [
        "/bin/sh",
        "-c",
        "trap 'exit 0' TERM INT; while :; do sleep 3600; done",
    ];

    /// <summary>
    /// The container's primary process. It must keep running while Agent processes execute through the retained
    /// namespace; if it exits the unit is failed.
    /// </summary>
    public IReadOnlyList<string> StartCommand { get; init; } = DefaultStartCommand;

    /// <summary>Whether the engine may pull <see cref="Image"/> when it is missing.</summary>
    public SandboxImagePullPolicy Pull { get; init; } = SandboxImagePullPolicy.IfMissing;

    /// <summary><c>/dev/shm</c> size in bytes; null keeps the engine default.</summary>
    public long? SharedMemoryBytes { get; init; }

    /// <summary>Seccomp posture; <see cref="SandboxSecurityProfile.BrowserSandbox"/> applies the shipped profile.</summary>
    public SandboxSecurityProfile SecurityProfile { get; init; } = SandboxSecurityProfile.Default;

    /// <summary>Makes the container root filesystem read-only.</summary>
    public bool ReadOnlyRootFilesystem { get; init; } = true;

    /// <summary>Container paths mounted as private writable tmpfs areas.</summary>
    public IReadOnlyList<SandboxScratchMount> ScratchMounts { get; init; } =
    [
        new("/tmp"),
    ];

    /// <summary>Optional container user identity.</summary>
    public string? User { get; init; }

    private sealed class EmptyContainerValues :
        Dictionary<string, string>
    {
        public static EmptyContainerValues Instance { get; } =
            new();

        private EmptyContainerValues()
            : base(StringComparer.Ordinal)
        {
        }
    }
}

/// <summary>
/// Encodes and decodes the Docker Containers sandbox-unit provider extension.
/// </summary>
public static class DockerContainersSandboxUnitExtension
{
    /// <summary>Stable provider-extension schema.</summary>
    public static SchemaId Schema { get; } =
        new("hpd.execution.docker-containers.sandbox-unit.v1");

    /// <summary>Adds a validated sandbox-unit extension to an execution spec.</summary>
    public static ExecutionUnitSpec WithSandbox(
        this ExecutionUnitSpec spec,
        DockerContainersSandboxUnitOptions options)
    {
        ArgumentNullException.ThrowIfNull(spec);
        Validate(options);
        return spec with
        {
            ProviderExtensions =
            [
                .. spec.ProviderExtensions.Where(extension =>
                    !extension.SchemaId.Equals(Schema)),
                new ProviderExtensionData(
                    DockerContainersProviderDescriptor.ProviderId,
                    Schema,
                    new ContentType("application/json"),
                    Encode(options)),
            ],
        };
    }

    /// <summary>Reads a sandbox-unit extension or returns null for legacy units.</summary>
    public static DockerContainersSandboxUnitOptions? TryRead(
        ExecutionUnitSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ProviderExtensionData? extension =
            spec.ProviderExtensions
                .Where(candidate =>
                candidate.ProviderId.Equals(
                    DockerContainersProviderDescriptor.ProviderId) &&
                candidate.SchemaId.Equals(Schema))
                .Cast<ProviderExtensionData?>()
                .SingleOrDefault();
        if (extension is null)
        {
            return null;
        }
        DockerContainersSandboxUnitOptions options =
            Decode(extension.Value.Payload);
        Validate(options);
        return options;
    }

    private static SchemaId RulesSchema { get; } = new("hpd.execution.docker-containers.sandbox-rules.v1");

    /// <summary>Makes the unit a sandbox in the shared container, with these rules for every process.</summary>
    internal static ExecutionUnitSpec WithRules(this ExecutionUnitSpec spec, SandboxIsolationPlan rules) => spec with
    {
        ProviderExtensions =
        [
            .. spec.ProviderExtensions,
            new ProviderExtensionData(
                DockerContainersProviderDescriptor.ProviderId, RulesSchema, new ContentType("application/json"),
                JsonSerializer.SerializeToUtf8Bytes(rules, ContainerSandboxJson.Default.SandboxIsolationPlan)),
        ],
    };

    internal static SandboxIsolationPlan? TryReadRules(ExecutionUnitSpec spec)
    {
        foreach (var extension in spec.ProviderExtensions)
        {
            if (extension.SchemaId.Equals(RulesSchema))
                return JsonSerializer.Deserialize(extension.Payload.Span, ContainerSandboxJson.Default.SandboxIsolationPlan);
        }

        return null;
    }

    /// <summary>Validates all values before they reach a container-engine command.</summary>
    public static void Validate(
        DockerContainersSandboxUnitOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.Image) ||
            options.Image.Length > 512 ||
            options.Image.Any(character =>
                char.IsWhiteSpace(character) ||
                char.IsControl(character)))
        {
            throw new ArgumentException(
                "Sandbox container image must be a non-empty engine image reference without whitespace or control characters.",
                nameof(options));
        }
        ValidateContainerPath(
            options.WorkingDirectory.Value,
            nameof(options.WorkingDirectory));
        if (options.StartCommand.Count == 0 ||
            options.StartCommand.Any(argument =>
                argument.Contains('\0')))
        {
            throw new ArgumentException(
                "Sandbox container start command must contain at least one NUL-free argument.",
                nameof(options));
        }
        if (options.SharedMemoryBytes is <= 0)
        {
            throw new ArgumentException(
                "Sandbox shared memory size must be positive.",
                nameof(options));
        }
        HashSet<string> containerPaths =
            new(StringComparer.Ordinal);
        foreach (DockerContainersSandboxMount mount in options.Mounts)
        {
            string source = Path.GetFullPath(mount.HostSource.Value);
            if (!Path.IsPathFullyQualified(source) ||
                !Directory.Exists(source))
            {
                throw new ArgumentException(
                    $"Sandbox mount source '{source}' must be an existing absolute directory.",
                    nameof(options));
            }
            ValidateContainerPath(
                mount.ContainerPath.Value,
                nameof(options.Mounts));
            if (!containerPaths.Add(mount.ContainerPath.Value))
            {
                throw new ArgumentException(
                    $"Sandbox mount destination '{mount.ContainerPath.Value}' is duplicated.",
                    nameof(options));
            }
            if (mount.Access is not (
                AccessMode.ReadOnly or
                AccessMode.ReadWrite))
            {
                throw new ArgumentException(
                    $"Sandbox mount access mode '{mount.Access}' is unsupported.",
                    nameof(options));
            }
        }
        foreach ((string name, string value) in options.Environment)
        {
            if (!IsEnvironmentName(name) ||
                value.Contains('\0'))
            {
                throw new ArgumentException(
                    $"Sandbox environment entry '{name}' is invalid.",
                    nameof(options));
            }
        }
        if (options.User is { Length: > 256 } ||
            options.User?.Contains('\0') == true)
        {
            throw new ArgumentException(
                "Sandbox user identity is invalid.",
                nameof(options));
        }
        HashSet<string> scratch = new(StringComparer.Ordinal);
        foreach (SandboxScratchMount mount in options.ScratchMounts)
        {
            ValidateContainerPath(
                mount.Path,
                nameof(options.ScratchMounts));
            if (mount.Path.Contains(',') || mount.Path.Contains(':') ||
                !scratch.Add(mount.Path) || mount.Size is { Value: <= 0 })
            {
                throw new ArgumentException(
                    $"Sandbox scratch mount '{mount.Path}' is invalid or duplicated.",
                    nameof(options));
            }
        }
    }

    private static byte[] Encode(
        DockerContainersSandboxUnitOptions options)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("image", options.Image);
            writer.WriteString(
                "workingDirectory",
                options.WorkingDirectory.Value);
            writer.WriteString(
                "networkMode",
                options.NetworkMode.ToString());
            writer.WriteBoolean(
                "readOnlyRootFilesystem",
                options.ReadOnlyRootFilesystem);
            if (options.User is not null)
            {
                writer.WriteString("user", options.User);
            }
            writer.WriteStartArray("mounts");
            foreach (DockerContainersSandboxMount mount in
                     options.Mounts)
            {
                writer.WriteStartObject();
                writer.WriteString(
                    "hostSource",
                    Path.GetFullPath(mount.HostSource.Value));
                writer.WriteString(
                    "containerPath",
                    mount.ContainerPath.Value);
                writer.WriteString(
                    "access",
                    mount.Access.ToString());
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteStartObject("environment");
            foreach ((string name, string value) in
                     options.Environment.OrderBy(
                         pair => pair.Key,
                         StringComparer.Ordinal))
            {
                writer.WriteString(name, value);
            }
            writer.WriteEndObject();
            writer.WriteStartArray("startCommand");
            foreach (string argument in options.StartCommand)
            {
                writer.WriteStringValue(argument);
            }
            writer.WriteEndArray();
            writer.WriteStartArray("scratchMounts");
            foreach (SandboxScratchMount mount in options.ScratchMounts)
            {
                writer.WriteStartObject();
                writer.WriteString("path", mount.Path);
                if (mount.Size is { } size)
                {
                    writer.WriteNumber("size", size.Value);
                }
                writer.WriteBoolean("noExec", mount.NoExec);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteString("pull", options.Pull.ToString());
            if (options.SharedMemoryBytes is { } shm)
            {
                writer.WriteNumber("sharedMemoryBytes", shm);
            }
            writer.WriteString(
                "securityProfile",
                options.SecurityProfile.ToString());
            writer.WriteEndObject();
        }
        return stream.ToArray();
    }

    private static DockerContainersSandboxUnitOptions Decode(
        ReadOnlyMemory<byte> payload)
    {
        using JsonDocument document = JsonDocument.Parse(payload);
        JsonElement root = document.RootElement;
        var mounts = new List<DockerContainersSandboxMount>();
        foreach (JsonElement mount in
                 root.GetProperty("mounts").EnumerateArray())
        {
            mounts.Add(new DockerContainersSandboxMount
            {
                HostSource = new HostPath(
                    mount.GetProperty("hostSource").GetString()!),
                ContainerPath = new GuestPath(
                    mount.GetProperty("containerPath").GetString()!),
                Access = Enum.Parse<AccessMode>(
                    mount.GetProperty("access").GetString()!,
                    ignoreCase: false),
            });
        }
        var environment =
            new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (JsonProperty property in
                 root.GetProperty("environment").EnumerateObject())
        {
            environment[property.Name] =
                property.Value.GetString()!;
        }
        return new DockerContainersSandboxUnitOptions
        {
            Image = root.GetProperty("image").GetString()!,
            WorkingDirectory = new GuestPath(
                root.GetProperty(
                    "workingDirectory").GetString()!),
            NetworkMode = Enum.Parse<
                DockerContainersSandboxNetworkMode>(
                root.GetProperty(
                    "networkMode").GetString()!,
                ignoreCase: false),
            ReadOnlyRootFilesystem =
                root.GetProperty(
                    "readOnlyRootFilesystem").GetBoolean(),
            User = root.TryGetProperty(
                    "user",
                    out JsonElement user) &&
                user.ValueKind == JsonValueKind.String
                    ? user.GetString()
                    : null,
            Mounts = mounts,
            Environment = environment,
            StartCommand = root.GetProperty("startCommand")
                .EnumerateArray()
                .Select(value => value.GetString()!)
                .ToArray(),
            ScratchMounts = root.GetProperty("scratchMounts")
                .EnumerateArray()
                .Select(mount => new SandboxScratchMount(
                    mount.GetProperty("path").GetString()!,
                    mount.TryGetProperty("size", out JsonElement size)
                        ? new ByteSize(size.GetInt64())
                        : null,
                    mount.GetProperty("noExec").GetBoolean()))
                .ToArray(),
            Pull = Enum.Parse<SandboxImagePullPolicy>(
                root.GetProperty("pull").GetString()!,
                ignoreCase: false),
            SharedMemoryBytes = root.TryGetProperty(
                    "sharedMemoryBytes",
                    out JsonElement shm)
                ? shm.GetInt64()
                : null,
            SecurityProfile = Enum.Parse<SandboxSecurityProfile>(
                root.GetProperty("securityProfile").GetString()!,
                ignoreCase: false),
        };
    }

    private static void ValidateContainerPath(
        string value,
        string parameterName)
    {
        string[] segments = value.Split('/');
        if (!value.StartsWith('/') ||
            value.Contains('\0') ||
            value.Contains('\\') ||
            segments.Any(segment =>
                segment is "." or ".."))
        {
            throw new ArgumentException(
                $"Container path '{value}' must be an absolute normalized POSIX path.",
                parameterName);
        }
    }

    private static bool IsEnvironmentName(string value)
    {
        if (value.Length == 0 ||
            !(value[0] == '_' || char.IsAsciiLetter(value[0])))
        {
            return false;
        }
        foreach (char character in value.AsSpan(1))
        {
            if (character != '_' &&
                !char.IsAsciiLetterOrDigit(character))
            {
                return false;
            }
        }
        return true;
    }
}

namespace HPD.Environment.Containers.Docker;

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using HPD.Environment.Contracts;
using HPD.Environment.Runtime;

internal sealed class DockerContainersProviderState
{
    private readonly object _engineGate = new();
    private bool _engineWasReady;
    private string? _engineFingerprint;
    private long _engineGeneration;
    private EngineAuthorityMode _engineAuthorityMode =
        EngineAuthorityMode.ProviderDefined;
    private string? _engineSocketPath;
    private readonly Dictionary<string, long>
        _authorityEngineGenerations = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long>
        _endpointEngineGenerations = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long>
        _networkEngineGenerations = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DockerContainersEngineNetworkObservation>
        _engineNetworks = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DockerContainersSandboxContainer>
        _sandboxContainers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TargetHandle<ExecutionUnit>>
        _projectionUnits = new(StringComparer.Ordinal);
    private readonly BoundedAuditLedger<string, AuthorityAuditEvent>
        _authorityAudit = new(32);
    private Action? _releaseStorage;

    /// <param name="shared">What all sandboxes with rules of their own run in, when there is a container for them.</param>
    public DockerContainersProviderState(
        DockerContainersProviderOptions options, SharedSandboxContainerDefinition? shared = null)
    {
        Options = options;
        Shared = shared is null ? null : new SharedSandboxContainer(this, shared);
        Ledger = new ProviderResourceLedger(
            DockerContainersProviderDescriptor.ProviderId,
            DockerContainersProviderGeneration.Next(options.WorkloadStateRoot));
    }

    public DockerContainersProviderOptions Options { get; }

    /// <summary>The container of the sandboxes; null when every unit has a container of its own.</summary>
    public SharedSandboxContainer? Shared { get; }
    public ProviderResourceLedger Ledger { get; }

    public void RegisterStorageRelease(Action releaseStorage)
    {
        ArgumentNullException.ThrowIfNull(releaseStorage);
        lock (_engineGate)
        {
            if (_releaseStorage is not null)
                throw new InvalidOperationException(
                    "DockerContainers.StorageReleaseAlreadyRegistered: the Local provider has more than one storage lifecycle owner.");
            _releaseStorage = releaseStorage;
        }
    }

    public void ReleaseStorageMounts()
    {
        Action? release;
        lock (_engineGate)
            release = _releaseStorage;
        release?.Invoke();
    }

    public EngineAuthorityMode CurrentEngineAuthorityMode
    {
        get
        {
            lock (_engineGate)
                return _engineAuthorityMode;
        }
    }

    public string CurrentEngineSocketPath
    {
        get
        {
            lock (_engineGate)
            {
                return _engineSocketPath ??
                    throw new InvalidOperationException(
                        "The Local engine socket is not currently available.");
            }
        }
    }

    public long CurrentEngineGeneration
    {
        get
        {
            lock (_engineGate)
                return _engineGeneration;
        }
    }

    /// <summary>The engine's socket, or null for the one the command line chooses.</summary>
    public string? EngineSocket => IsEngineReady ? CurrentEngineSocketPath : DockerContainersCli.ResolveEngineSocket(Options);

    public bool IsEngineReady
    {
        get
        {
            lock (_engineGate)
                return _engineWasReady;
        }
    }

    public void BindAuthorityToCurrentEngine(
        string authorityId)
    {
        lock (_engineGate)
            _authorityEngineGenerations[authorityId] =
                _engineGeneration;
    }

    public bool IsAuthorityBoundToCurrentEngine(
        string authorityId)
    {
        lock (_engineGate)
            return _authorityEngineGenerations.TryGetValue(
                    authorityId,
                    out long generation) &&
                generation == _engineGeneration &&
                _engineWasReady;
    }

    public void ReleaseAuthority(string authorityId)
    {
        lock (_engineGate)
            _authorityEngineGenerations.Remove(authorityId);
    }

    public void AppendAuthorityAudit(
        string authorityId,
        IReadOnlyList<AuthorityAuditEvent> events) =>
        _authorityAudit.Append(authorityId, events);

    public AuthorityAuditEvent[] GetAuthorityAudit(
        string authorityId) =>
        _authorityAudit.Get(authorityId);

    public void BindEndpointToCurrentEngine(string endpointId)
    {
        lock (_engineGate)
        {
            if (!_engineWasReady)
                throw new InvalidOperationException(
                    "The Local engine is not currently ready.");
            _endpointEngineGenerations[endpointId] = _engineGeneration;
        }
    }

    public bool IsEndpointBoundToCurrentEngine(string endpointId)
    {
        lock (_engineGate)
            return _engineWasReady &&
                _endpointEngineGenerations.TryGetValue(
                    endpointId,
                    out long generation) &&
                generation == _engineGeneration;
    }

    public void ReleaseEndpoint(string endpointId)
    {
        lock (_engineGate)
            _endpointEngineGenerations.Remove(endpointId);
    }

    public void BindNetworkResourceToCurrentEngine(string resourceKey)
    {
        lock (_engineGate)
        {
            if (!_engineWasReady)
                throw new InvalidOperationException(
                    "The Local engine is not currently ready.");
            _networkEngineGenerations[resourceKey] =
                _engineGeneration;
        }
    }

    public bool IsNetworkResourceBoundToCurrentEngine(
        string resourceKey)
    {
        lock (_engineGate)
            return _engineWasReady &&
                _networkEngineGenerations.TryGetValue(
                    resourceKey,
                    out long generation) &&
                generation == _engineGeneration;
    }

    public void ReleaseNetworkResource(string resourceKey)
    {
        lock (_engineGate)
            _networkEngineGenerations.Remove(resourceKey);
    }

    public void StoreEngineNetwork(
        string resourceKey,
        DockerContainersEngineNetworkObservation network)
    {
        lock (_engineGate)
        {
            if (!_engineWasReady)
                throw new InvalidOperationException(
                    "The Local engine is not currently ready.");
            _networkEngineGenerations[resourceKey] =
                _engineGeneration;
            _engineNetworks[resourceKey] = network;
        }
    }

    public DockerContainersEngineNetworkObservation? GetEngineNetwork(
        string resourceKey)
    {
        lock (_engineGate)
            return _engineNetworks.GetValueOrDefault(resourceKey);
    }

    public void ForgetEngineNetwork(string resourceKey)
    {
        lock (_engineGate)
        {
            _networkEngineGenerations.Remove(resourceKey);
            _engineNetworks.Remove(resourceKey);
        }
    }

    public string WorkloadStateRoot
    {
        get
        {
            string root = string.IsNullOrWhiteSpace(
                Options.WorkloadStateRoot)
                ? Path.Combine(
                    System.Environment.GetFolderPath(
                        System.Environment.SpecialFolder.LocalApplicationData),
                    "HPD-OS",
                    "local-environment")
                : Options.WorkloadStateRoot;
            return Path.GetFullPath(root);
        }
    }

    public long AcceptEngineObservation(
        DockerContainersEngineObservation observation,
        EngineAuthorityMode authorityMode)
    {
        lock (_engineGate)
        {
            if (!_engineWasReady ||
                !string.Equals(
                    _engineFingerprint,
                    observation.Fingerprint,
                    StringComparison.Ordinal))
            {
                _engineGeneration++;
            }
            _engineWasReady = true;
            _engineFingerprint = observation.Fingerprint;
            _engineAuthorityMode = authorityMode;
            _engineSocketPath = observation.SocketPath;
            return _engineGeneration;
        }
    }

    public void MarkEngineUnavailable()
    {
        lock (_engineGate)
        {
            _engineWasReady = false;
            _engineAuthorityMode = EngineAuthorityMode.ProviderDefined;
            _engineSocketPath = null;
        }
    }

    public void RegisterSandboxContainer(
        DockerContainersSandboxContainer container)
    {
        ArgumentNullException.ThrowIfNull(container);
        lock (_engineGate)
        {
            if (!_sandboxContainers.TryAdd(
                    container.ExecutionUnitId,
                    container))
            {
                throw new InvalidOperationException(
                    "DockerContainers.SandboxContainerAlreadyRegistered: the execution unit already owns a sandbox container.");
            }
        }
    }

    public void RegisterProjectionUnit(
        string projectionId,
        TargetHandle<ExecutionUnit> unit)
    {
        lock (_engineGate)
        {
            _projectionUnits[projectionId] = unit;
        }
    }

    public TargetHandle<ExecutionUnit>? GetProjectionUnit(
        string projectionId)
    {
        lock (_engineGate)
        {
            return _projectionUnits.GetValueOrDefault(projectionId);
        }
    }

    public void ForgetProjectionUnit(string projectionId)
    {
        lock (_engineGate)
        {
            _projectionUnits.Remove(projectionId);
        }
    }

    public DockerContainersSandboxContainer? GetSandboxContainer(
        string executionUnitId)
    {
        lock (_engineGate)
        {
            return _sandboxContainers.GetValueOrDefault(
                executionUnitId);
        }
    }

    public DockerContainersSandboxContainer?
        RemoveSandboxContainer(string executionUnitId)
    {
        lock (_engineGate)
        {
            return _sandboxContainers.Remove(
                executionUnitId,
                out DockerContainersSandboxContainer? container)
                ? container
                : null;
        }
    }
}

internal sealed record DockerContainersSandboxContainer(
    string ExecutionUnitId,
    ResourceScope Scope,
    string ContainerId,
    string ContainerName,
    DockerContainersSandboxUnitOptions Options,
    string DockerCliPath,
    string? EngineSocketPath,
    ResourceGeneration Generation)
{
    /// <summary>The rules of every process of the unit, when it is a sandbox in the shared container. Otherwise the container is its limit.</summary>
    public SandboxIsolationPlan? Rules { get; init; }

    public DockerContainersSandboxMount? FindMount(
        string hostSource,
        string containerPath) =>
        Options.Mounts.SingleOrDefault(mount =>
            string.Equals(
                Path.GetFullPath(mount.HostSource.Value),
                Path.GetFullPath(hostSource),
                OperatingSystem.IsLinux()
                    ? StringComparison.Ordinal
                    : StringComparison.OrdinalIgnoreCase) &&
            string.Equals(
                mount.ContainerPath.Value,
                containerPath,
                StringComparison.Ordinal));
}

internal static class DockerContainersProviderGeneration
{
    private const int MaxGenerationBytes = 20;

    public static ulong Next(string? stateRoot)
    {
        if (string.IsNullOrWhiteSpace(stateRoot))
            return Ephemeral();

        string root = Path.GetFullPath(stateRoot);
        Directory.CreateDirectory(root);
        string path = Path.Combine(root, "provider-generation");
        string lockPath = Path.Combine(
            root,
            "provider-generation.lock");
        using var generationLock = new FileStream(
            lockPath,
            FileMode.OpenOrCreate,
            FileAccess.ReadWrite,
            FileShare.None);
        ulong previous = File.Exists(path)
            ? Read(path)
            : 0;
        ulong next = checked(previous + 1);
        Write(path, next);
        return next;
    }

    private static ulong Ephemeral()
    {
        Span<byte> bytes = stackalloc byte[sizeof(ulong)];
        RandomNumberGenerator.Fill(bytes);
        ulong value = BitConverter.ToUInt64(bytes) &
            long.MaxValue;
        return value == 0 ? 1UL : value;
    }

    private static ulong Read(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        if (bytes.Length is 0 or > MaxGenerationBytes)
            throw Malformed();
        string text;
        try
        {
            text = new UTF8Encoding(
                encoderShouldEmitUTF8Identifier: false,
                throwOnInvalidBytes: true).GetString(bytes);
        }
        catch (DecoderFallbackException exception)
        {
            throw new InvalidOperationException(
                "DockerContainers.ProviderGenerationMalformed: the persisted provider generation is not valid UTF-8.",
                exception);
        }
        if (!ulong.TryParse(
                text,
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out ulong value) ||
            value == 0 ||
            value > long.MaxValue ||
            !string.Equals(
                text,
                value.ToString(CultureInfo.InvariantCulture),
                StringComparison.Ordinal))
            throw Malformed();
        return value;
    }

    private static void Write(string path, ulong value)
    {
        string directory = Path.GetDirectoryName(path)!;
        string temporary = Path.Combine(
            directory,
            $".provider-generation.{Guid.NewGuid():N}.tmp");
        try
        {
            byte[] bytes = Encoding.UTF8.GetBytes(
                value.ToString(CultureInfo.InvariantCulture));
            using (var stream = new FileStream(
                temporary,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 4096,
                FileOptions.WriteThrough))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }

    private static InvalidOperationException Malformed() =>
        new(
            "DockerContainers.ProviderGenerationMalformed: the persisted provider generation must be one canonical positive 64-bit decimal integer.");
}

namespace HPD.Environment.Containers.Docker;

using System.Runtime.InteropServices;
using HPD.Environment.Contracts;
using HPD.Environment.Sandboxing.Programs;
using HPD.Environment.Runtime;
using HPD.Environment.Sandboxing.Container;

/// <summary>What the container of an environment's sandboxes holds.</summary>
internal sealed record SharedSandboxContainerDefinition
{
    /// <summary>Every folder of the environment. What a sandbox may do with each is up to its rules.</summary>
    public IReadOnlyList<SharedSandboxFolder> Folders { get; init; } = [];

    /// <summary>The programs of the environment that run on the container's processor, and the folder each gets in it.</summary>
    public Func<Architecture, IReadOnlyList<(EnvironmentProgram Program, string Folder)>> Programs { get; init; } = static _ => [];
}

/// <param name="Source">The folder on this machine.</param>
/// <param name="Path">Where it is in the container.</param>
/// <param name="Copied">Whether the container has a copy, which is written back when the container closes.</param>
internal sealed record SharedSandboxFolder(string Source, string Path, bool ReadOnly, bool Copied)
{
    /// <summary>Where the folder without a name is.</summary>
    public const string Default = "/workspace";
}

/// <summary>
/// The container in which all sandboxes of an environment run. It starts with the first of them, and a new one replaces it when it has ended.
/// Its first process is <c>hpd-sandbox-helper</c>, which starts every sandbox.
/// </summary>
internal sealed class SharedSandboxContainer(DockerContainersProviderState state, SharedSandboxContainerDefinition definition)
{
    private static readonly TimeSpan Quick = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Slow = TimeSpan.FromMinutes(10);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _running;

    /// <summary>Whether the running container has a network.</summary>
    private bool _connected;
    private readonly List<IDisposable> _claims = [];

    public IReadOnlyList<SharedSandboxFolder> Folders => definition.Folders;

    /// <summary>The container's id, once it runs.</summary>
    /// <param name="internet">
    /// Whether the sandbox to be opened may reach something on the internet. The container has no network until the first that may, so one that
    /// never needs it cannot be used to get out.
    /// </param>
    public async Task<string> EnsureAsync(string image, ResourceQuotaPolicy resources, bool internet, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_running is { } existing)
            {
                if (await IsRunningAsync(existing, cancellationToken).ConfigureAwait(false))
                {
                    await ConnectAsync(existing).ConfigureAwait(false);
                    return existing;
                }

                await RemoveAsync(existing).ConfigureAwait(false);
                _running = null;
            }

            Claim();
            string? container = null;
            _connected = false;
            try
            {
                container = await CreateAsync(image, resources, cancellationToken).ConfigureAwait(false);
                await StartAsync(container, cancellationToken).ConfigureAwait(false);
                foreach (var folder in definition.Folders.Where(folder => folder.Copied))
                    await CopyInAsync(container, folder, cancellationToken).ConfigureAwait(false);
                await ConnectAsync(container).ConfigureAwait(false);
            }
            catch
            {
                if (container is not null)
                    await RemoveAsync(container).ConfigureAwait(false);
                Release();
                throw;
            }

            return _running = container;
        }
        finally
        {
            _gate.Release();
        }

        async Task ConnectAsync(string container)
        {
            if (!internet || _connected)
                return;
            string engine = await DockerAsync(["version", "--format", "{{range .Server.Components}}{{.Name}} {{end}}"], Quick, CancellationToken.None).ConfigureAwait(false);
            if (engine.Contains("Podman", StringComparison.OrdinalIgnoreCase))
                throw new SandboxRequestException(
                    SandboxErrorCodes.CapabilityUnsupported,
                    "Podman cannot give a running container a network, so its sandboxes have no internet. Use Docker, or keep the sandbox without internet.");
            // The engine lets a container without a network have one only after it has left "none", which counts as one.
            try { await DockerAsync(["network", "disconnect", "none", container], Quick, CancellationToken.None).ConfigureAwait(false); }
            catch (InvalidOperationException error) when (error.Message.Contains("not connected", StringComparison.OrdinalIgnoreCase))
            {
                // An earlier attempt came this far.
            }

            await DockerAsync(["network", "connect", "bridge", container], Quick, CancellationToken.None).ConfigureAwait(false);
            _connected = true;
        }
    }

    /// <summary>Holds the folders that are copied, until the copies are written back.</summary>
    private void Claim()
    {
        if (_claims.Count > 0)
            return;
        try
        {
            foreach (var folder in definition.Folders.Where(folder => folder.Copied))
            {
                string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder.Source));
                _claims.Add(HostClaim.Take("copied-folders", path, error => new AgentEnvironmentException(EnvironmentErrorCodes.FolderInUse,
                    $"Folder '{path}' is already copied into another environment, and each would write its copy back over the other's. Close that one, " +
                    "or give this one the folder without Copy.", error)));
            }
        }
        catch
        {
            Release();
            throw;
        }
    }

    private void Release()
    {
        _claims.ForEach(static claim => claim.Dispose());
        _claims.Clear();
    }

    /// <summary>Has the helper do something other than start a command. Returns whether the container still ran.</summary>
    public async Task<bool> RequestAsync(string container, ContainerSandboxRequest request, TimeSpan timeout, CancellationToken cancellationToken)
    {
        byte[] bytes = request.ToBytes();
        try
        {
            await DockerAsync(
                ["exec", "--interactive", "--workdir", "/", container, SandboxPrograms.Run, SandboxPrograms.Socket], timeout, cancellationToken,
                input: (stream, token) => stream.WriteAsync(bytes, token).AsTask()).ConfigureAwait(false);
            return true;
        }
        catch (InvalidOperationException) when (!cancellationToken.IsCancellationRequested)
        {
            if (await IsRunningAsync(container, cancellationToken).ConfigureAwait(false))
                throw;
            return false;
        }
    }

    /// <summary>Whether the container runs. Throws when the engine cannot tell.</summary>
    public async Task<bool> IsRunningAsync(string container, CancellationToken cancellationToken)
    {
        try
        {
            return await DockerAsync(["container", "inspect", "--format", "{{.State.Running}}", container], Quick, cancellationToken).ConfigureAwait(false) == "true";
        }
        catch (InvalidOperationException error) when (error.Message.Contains("No such container", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
    }

    /// <summary>Writes copied folders back, and removes the container. No sandbox may be open any more.</summary>
    public async Task CloseAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_running is not { } container)
                return;
            _running = null;
            List<Exception> failures = [];
            // A container that ended by itself has lost its copies.
            if (definition.Folders.Any(folder => folder.Copied) && await IsRunningAsync(container, CancellationToken.None).ConfigureAwait(false))
            {
                foreach (var folder in definition.Folders.Where(folder => folder.Copied))
                {
                    try { await CopyOutAsync(container, folder).ConfigureAwait(false); }
                    catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException or OperationCanceledException)
                    {
                        failures.Add(new IOException($"Folder '{folder.Source}' was not written back completely: {error.Message}", error));
                    }
                }
            }

            await RemoveAsync(container).ConfigureAwait(false);
            if (failures.Count > 0)
                throw failures.Count == 1 ? failures[0] : new AggregateException(failures);
        }
        finally
        {
            Release();
            _gate.Release();
        }
    }

    private async Task<string> CreateAsync(string image, ResourceQuotaPolicy resources, CancellationToken cancellationToken)
    {
        string engine = await DockerAsync(["info", "--format", "{{.OSType}} {{json .SecurityOptions}}"], Quick, cancellationToken).ConfigureAwait(false);
        if (engine.StartsWith("windows", StringComparison.OrdinalIgnoreCase))
            throw new SandboxRequestException(
                SandboxErrorCodes.CapabilityUnsupported,
                "This container engine runs Windows containers, and sandboxes need Linux containers. Switch it to those (in Docker Desktop: 'Switch to Linux containers').");
        Architecture architecture;
        try { architecture = await ArchitectureAsync().ConfigureAwait(false); }
        catch (InvalidOperationException error) when (error.Message.Contains("No such image", StringComparison.OrdinalIgnoreCase))
        {
            await DockerAsync(["pull", "--quiet", image], Slow, cancellationToken).ConfigureAwait(false);
            architecture = await ArchitectureAsync().ConfigureAwait(false);
        }

        List<string> arguments =
        [
            "create", "--pull", "never",
            "--label", $"io.hpd.provider={DockerContainersProviderDescriptor.ProviderId.Value}",
            "--read-only", "--tmpfs", "/tmp:rw,exec,nosuid,nodev",
            // On the disk, for what the sandboxes write in their home folders. It is removed with the container.
            "--volume", "/var/tmp",
            "--network", "none",
            "--security-opt", "no-new-privileges",
            "--security-opt", "seccomp=" + SecurityProfiles.WriteSeccomp(state.WorkloadStateRoot, "container-sandbox.json"),
            "--volume", Volume(SandboxPrograms.Find(architecture), SandboxPrograms.Inside, readOnly: true),
            "--volume", Volume(DesktopScript.HostPath, DesktopScript.InContainer, readOnly: true),
        ];
        if (engine.Contains("name=apparmor", StringComparison.Ordinal))
            arguments.AddRange(["--security-opt", $"apparmor={state.Options.SandboxAppArmorProfile}"]);
        foreach (var folder in definition.Folders)
        {
            // A copy is held in memory, because the container's own files are read-only.
            arguments.AddRange(folder.Copied
                ? ["--tmpfs", $"{folder.Path}:rw,exec,nosuid,nodev"]
                : ["--volume", Volume(folder.Source, folder.Path, folder.ReadOnly)]);
        }

        foreach (var (program, folder) in definition.Programs(architecture))
            arguments.AddRange(["--volume", Volume(program.Source, program.IsFolder ? folder : $"{folder}/{program.Name}", readOnly: true)]);

        arguments.AddRange(DockerContainersExecutionUnitProvider.ResourceArguments(resources));
        arguments.AddRange([image, SandboxPrograms.Helper, "serve", SandboxPrograms.Socket]);
        // What commands make belongs to this folder's owner and not to root, who is the machine's root. A copy is written back by the application.
        var mounted = definition.Folders.Where(static folder => folder is { Copied: false, ReadOnly: false }).ToArray();
        if ((mounted.FirstOrDefault(static folder => folder.Path == SharedSandboxFolder.Default) ?? mounted.FirstOrDefault()) is { } project)
            arguments.Add(project.Path);
        // The image's own first program would run in front of the helper.
        arguments.InsertRange(1, ["--entrypoint", ""]);
        return await DockerAsync(arguments, Slow, cancellationToken).ConfigureAwait(false);

        async Task<Architecture> ArchitectureAsync() =>
            await DockerAsync(["image", "inspect", "--format", "{{.Architecture}}", image], Quick, cancellationToken).ConfigureAwait(false) switch
            {
                "amd64" => Architecture.X64,
                "arm64" => Architecture.Arm64,
                var other => throw new SandboxRequestException(
                    SandboxErrorCodes.CapabilityUnsupported, $"Sandboxes in a container need an amd64 or arm64 Linux image, and '{image}' is for '{other}'."),
            };
    }

    private static string Volume(string source, string path, bool readOnly)
    {
        source = Path.GetFullPath(source);
        if (source.Contains(',', StringComparison.Ordinal) || source.IndexOf(':', StringComparison.Ordinal) > (OperatingSystem.IsWindows() ? 1 : -1))
            throw new SandboxRequestException(
                SandboxErrorCodes.RequestInvalid, $"'{source}' cannot be mounted, because the engine gives ':' and ',' in a path another meaning.");
        return $"{source}:{path}:{(readOnly ? "ro" : "rw")}";
    }

    private async Task StartAsync(string container, CancellationToken cancellationToken)
    {
        try { await DockerAsync(["start", container], Quick, cancellationToken).ConfigureAwait(false); }
        catch (InvalidOperationException error) when (error.Message.Contains("apparmor", StringComparison.OrdinalIgnoreCase))
        {
            throw new SandboxRequestException(
                SandboxErrorCodes.CapabilityUnsupported,
                $"The engine uses AppArmor, and its profile '{state.Options.SandboxAppArmorProfile}' for containers with sandboxes is not loaded. Load it once, as root{(OperatingSystem.IsLinux() ? "" : ", in the virtual machine the engine runs in")}: " +
                $"install -m 644 '{SecurityProfiles.AppArmorPath}' /etc/apparmor.d/ && apparmor_parser -r /etc/apparmor.d/{SecurityProfiles.AppArmorName}. ({error.Message})");
        }
    }

    private async Task CopyInAsync(string container, SharedSandboxFolder folder, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(folder.Source))
            throw new DirectoryNotFoundException($"Folder '{folder.Source}', which is to be copied, does not exist.");
        IReadOnlyList<string> leftOut = [];
        await DockerAsync(
            ["exec", "--interactive", "--workdir", "/", container, SandboxPrograms.Helper, "unpack", folder.Path], Slow, cancellationToken,
            input: async (stream, token) => leftOut = await FolderArchive.WriteAsync(folder.Source, stream, token).ConfigureAwait(false)).ConfigureAwait(false);
        if (leftOut.Count > 0)
            throw new IOException($"Folder '{folder.Source}' cannot be copied, because of {Names(leftOut)}.");
    }

    private async Task CopyOutAsync(string container, SharedSandboxFolder folder)
    {
        IReadOnlyList<string> leftOut = [];
        await DockerAsync(
            ["exec", "--workdir", "/", container, SandboxPrograms.Helper, "pack", folder.Path], Slow, CancellationToken.None,
            output: async (stream, token) => leftOut = await FolderArchive.ReadAsync(stream, folder.Source, token).ConfigureAwait(false)).ConfigureAwait(false);
        if (leftOut.Count > 0)
            throw new IOException($"these stayed behind: {Names(leftOut)}.");
    }

    private static string Names(IReadOnlyList<string> entries) =>
        string.Join(", ", entries.Take(10)) + (entries.Count > 10 ? $" and {entries.Count - 10} more" : string.Empty);

    private async Task RemoveAsync(string container)
    {
        try { await DockerAsync(["rm", "--force", "--volumes", container], Quick, CancellationToken.None).ConfigureAwait(false); }
        catch (InvalidOperationException error) when (error.Message.Contains("No such container", StringComparison.OrdinalIgnoreCase)) { }
    }

    private async Task<string> DockerAsync(
        IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken,
        Func<Stream, CancellationToken, Task>? input = null, Func<Stream, CancellationToken, Task>? output = null) =>
        await DockerContainersCli.RunAsync(state.Options, state.EngineSocket, arguments, timeout, cancellationToken, input: input, output: output).ConfigureAwait(false);
}

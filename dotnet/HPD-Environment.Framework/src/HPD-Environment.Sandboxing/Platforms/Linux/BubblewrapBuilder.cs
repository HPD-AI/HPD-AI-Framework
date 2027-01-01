using HPD.Environment.Sandboxing.Security;
using HPD.Environment.Contracts;

namespace HPD.Environment.Sandboxing.Platforms.Linux;

/// <summary>
/// Fluent builder for bubblewrap (bwrap) command arguments.
/// </summary>
/// <remarks>
/// <para><b>Bubblewrap Features Used:</b></para>
/// <list type="bullet">
/// <item>--ro-bind: Read-only bind mount</item>
/// <item>--bind: Read-write bind mount</item>
/// <item>--tmpfs: Mount tmpfs (blocks reads)</item>
/// <item>--unshare-net: Network namespace isolation</item>
/// <item>--unshare-pid: PID namespace isolation</item>
/// <item>--proc: Mount /proc in the new namespace</item>
/// <item>--dev: Mount /dev with standard devices</item>
/// <item>--setenv: Set environment variable</item>
/// <item>--die-with-parent: Kill sandbox if parent dies</item>
/// </list>
/// </remarks>
internal sealed class BubblewrapBuilder
{
    private readonly string _program;
    private readonly List<string> _args = [];
    private readonly HashSet<string> _writablePaths = [];
    private readonly List<string> _cleanupMountPoints = [];
    private readonly List<string> _filesystemWarnings = [];
    private bool _networkIsolated;

    /// <summary>
    /// Creates a new builder with secure defaults.
    /// </summary>
    /// <param name="program">bubblewrap, by name or by path.</param>
    public BubblewrapBuilder(string program = "bwrap")
    {
        _program = program;
        _args.AddRange(["--new-session", "--die-with-parent"]);
        // Started by root, bubblewrap leaves a command root's powers, and with them it could unmount what hides a file. It keeps those over
        // files, without which root could not write into the folders of others. Anyone else has none to begin with.
        _args.AddRange(["--cap-drop", "ALL"]);
        if (System.Environment.IsPrivilegedProcess)
            _args.AddRange(["--cap-add", "CAP_DAC_OVERRIDE", "--cap-add", "CAP_CHOWN", "--cap-add", "CAP_FOWNER"]);
    }

    /// <summary>
    /// Sets up the root filesystem as read-only with selective write permissions.
    /// </summary>
    public BubblewrapBuilder WithReadOnlyRoot()
    {
        _args.AddRange(["--ro-bind", "/", "/"]);
        return this;
    }

    /// <summary>The host's system directories, read-only; nothing else of the host (FilesystemRootView.SystemOnly).</summary>
    public static IReadOnlyList<string> SystemDirectories { get; } =
        ["/usr", "/etc", "/opt", "/bin", "/sbin", "/lib", "/lib32", "/lib64", "/libx32"];

    /// <summary>
    /// Builds the root from the system directories only. A merged-/usr link (/bin -> usr/bin) stays a link.
    /// </summary>
    public BubblewrapBuilder WithSystemRoot()
    {
        foreach (var path in SystemDirectories)
        {
            var info = new FileInfo(path);
            if (info.LinkTarget is { } target)
                _args.AddRange(["--symlink", target, path]);
            else if (Directory.Exists(path))
                _args.AddRange(["--ro-bind", path, path]);
        }
        return this;
    }

    /// <summary>
    /// Allows writes to a specific path.
    /// </summary>
    /// <param name="path">Path to allow writes to</param>
    public BubblewrapBuilder WithWritablePath(string path)
    {
        var normalized = PathNormalizer.Normalize(path, resolveSymlinks: true);

        if (!Directory.Exists(normalized) && !File.Exists(normalized))
            return this; // Skip non-existent paths

        // Skip /dev paths (handled separately)
        if (normalized.StartsWith("/dev/"))
            return this;

        if (_writablePaths.Add(normalized))
        {
            _args.AddRange(["--bind", normalized, normalized]);
        }

        return this;
    }

    /// <summary>
    /// Allows writes to multiple paths.
    /// </summary>
    public BubblewrapBuilder WithWritablePaths(IEnumerable<string> paths)
    {
        foreach (var path in paths)
            WithWritablePath(path);
        return this;
    }

    /// <summary>
    /// Applies the ordered filesystem mount plan used by Linux sandbox parity.
    /// </summary>
    public BubblewrapBuilder WithFilesystemPlan(
        IEnumerable<string> allowWritePaths,
        IEnumerable<string> denyReadPaths,
        IEnumerable<string> allowReadPaths,
        IEnumerable<string> denyWritePaths)
    {
        var plan = BubblewrapFilesystemPlanner.PlanSandboxFilesystemMounts(
            allowWritePaths,
            denyReadPaths,
            allowReadPaths,
            denyWritePaths);
        ApplyMountPlan(plan);
        return this;
    }

    internal BubblewrapBuilder WithFilesystemPlan(
        SandboxFilesystemIsolationPlan filesystem,
        IEnumerable<string> mandatoryDenyWritePaths)
    {
        return WithFilesystemPlan(
            filesystem.AllowWritePaths(),
            filesystem.DenyReadPaths(),
            filesystem.AllowReadPaths(),
            mandatoryDenyWritePaths.Concat(filesystem.DenyWritePaths()));
    }

    /// <summary>
    /// Denies read access to a path by mounting tmpfs over it.
    /// </summary>
    /// <param name="path">Path to hide</param>
    public BubblewrapBuilder WithDeniedReadPath(string path)
    {
        WithDeniedReadPaths([path]);
        return this;
    }

    /// <summary>
    /// Denies read access to multiple paths.
    /// </summary>
    public BubblewrapBuilder WithDeniedReadPaths(IEnumerable<string> paths)
    {
        var plan = BubblewrapFilesystemPlanner.PlanReadDenyMounts(paths);
        ApplyMountPlan(plan);
        return this;
    }

    /// <summary>
    /// Re-allows read access to a path inside a denied read region.
    /// </summary>
    /// <param name="path">Path to expose read-only</param>
    public BubblewrapBuilder WithAllowedReadPath(string path)
    {
        WithAllowedReadPaths([path]);
        return this;
    }

    /// <summary>
    /// Re-allows read access to multiple paths inside denied read regions.
    /// </summary>
    public BubblewrapBuilder WithAllowedReadPaths(IEnumerable<string> paths)
    {
        var plan = BubblewrapFilesystemPlanner.PlanReadAllowMounts(paths);
        ApplyMountPlan(plan);
        return this;
    }

    /// <summary>
    /// Denies write access to a path (makes it read-only even within a writable parent).
    /// </summary>
    /// <param name="path">Path to protect</param>
    public BubblewrapBuilder WithDeniedWritePath(string path)
    {
        WithDeniedWritePaths([path]);
        return this;
    }

    /// <summary>
    /// Denies write access to multiple paths.
    /// </summary>
    public BubblewrapBuilder WithDeniedWritePaths(IEnumerable<string> paths)
    {
        var plan = BubblewrapFilesystemPlanner.PlanWriteDenyMounts(paths, _writablePaths);
        ApplyMountPlan(plan);
        return this;
    }

    /// <summary>
    /// Isolates the network namespace (no network access unless bridges are set up).
    /// </summary>
    public BubblewrapBuilder WithNetworkIsolation()
    {
        if (!_networkIsolated)
        {
            _args.Add("--unshare-net");
            _networkIsolated = true;
        }
        return this;
    }

    /// <summary>
    /// Sets an environment variable in the sandbox.
    /// </summary>
    public BubblewrapBuilder WithEnvironmentVariable(string name, string value)
    {
        _args.AddRange(["--setenv", name, value]);
        return this;
    }

    /// <summary>
    /// Sets multiple environment variables.
    /// </summary>
    public BubblewrapBuilder WithEnvironmentVariables(IEnumerable<KeyValuePair<string, string>> variables)
    {
        foreach (var (name, value) in variables)
            WithEnvironmentVariable(name, value);
        return this;
    }

    /// <summary>Gives the command process ids of its own; the first process it starts is process 1, on which the others depend.</summary>
    /// <param name="freshProc">Whether <c>/proc</c> shows only these processes. Otherwise it is the surrounding one, read-only.</param>
    public BubblewrapBuilder WithPidIsolation(bool freshProc = true)
    {
        _args.AddRange(["--unshare-pid", "--as-pid-1"]);
        _args.AddRange(freshProc ? ["--proc", "/proc"] : ["--ro-bind", "/proc", "/proc"]);
        return this;
    }

    /// <summary>The surrounding process ids and <c>/proc</c>, read-only. What the command starts has to keep its processes apart itself.</summary>
    public BubblewrapBuilder WithSurroundingProcesses()
    {
        _args.AddRange(["--ro-bind", "/proc", "/proc"]);
        return this;
    }

    /// <summary>A name of the machine that the command can change only for itself.</summary>
    public BubblewrapBuilder WithHostNameIsolation()
    {
        _args.Add("--unshare-uts");
        return this;
    }

    /// <summary>System V shared memory, semaphores and message queues, and POSIX message queues, of the command's own.</summary>
    public BubblewrapBuilder WithSharedMemoryIsolation()
    {
        _args.Add("--unshare-ipc");
        return this;
    }

    /// <summary>A user namespace also for root, who does not need one to start but has no other way to mount in a container.</summary>
    public BubblewrapBuilder WithUserNamespace()
    {
        _args.Add("--unshare-user");
        return this;
    }

    /// <summary>Starts the command in a directory, or not at all: it must not run in another one because this one is hidden from it.</summary>
    public BubblewrapBuilder WithWorkingDirectory(string path)
    {
        _args.AddRange(["--chdir", path]);
        return this;
    }

    /// <summary>
    /// Sets up standard device access.
    /// </summary>
    public BubblewrapBuilder WithDevices()
    {
        _args.AddRange(["--dev", "/dev"]);
        return this;
    }

    /// <summary>Binds a host directory, writable, at another path in the sandbox.</summary>
    public BubblewrapBuilder WithBind(string source, string destination)
    {
        _args.AddRange(["--bind", source, destination]);
        return this;
    }

    /// <summary>Binds a host path, read-only, at a path in the sandbox.</summary>
    public BubblewrapBuilder WithReadOnlyBind(string source, string destination)
    {
        _args.AddRange(["--ro-bind", source, destination]);
        return this;
    }

    /// <summary>Makes a link in the sandbox.</summary>
    public BubblewrapBuilder WithLink(string path, string target)
    {
        _args.AddRange(["--symlink", target, path]);
        return this;
    }

    /// <summary>
    /// Sets up a tmpfs at /tmp.
    /// </summary>
    public BubblewrapBuilder WithTmpfs(string path = "/tmp")
    {
        _args.AddRange(["--tmpfs", path]);
        return this;
    }

    /// <summary>The bubblewrap command that runs this one in the sandbox.</summary>
    public PreparedSandboxCommand BuildCommand(IEnumerable<string> command) => new(_program, [.. _args, "--", .. command]);

    /// <summary>
    /// Gets the current arguments (for debugging).
    /// </summary>
    public IReadOnlyList<string> GetArguments() => _args.AsReadOnly();

    /// <summary>
    /// Host-side temporary mount sources created while planning bwrap mounts.
    /// </summary>
    public IReadOnlyList<string> GetCleanupMountPoints() => _cleanupMountPoints.AsReadOnly();

    /// <summary>
    /// Non-fatal filesystem planning warnings, such as skipped unmatched globs.
    /// </summary>
    public IReadOnlyList<string> GetFilesystemWarnings() => _filesystemWarnings.AsReadOnly();

    private void ApplyMountPlan(BubblewrapMountPlan plan)
    {
        foreach (var mount in plan.Mounts)
        {
            switch (mount.Kind)
            {
                case BubblewrapMountKind.Bind:
                    _args.AddRange(["--bind", mount.SourcePath!, mount.DestinationPath]);
                    break;
                case BubblewrapMountKind.ReadOnlyBind:
                    _args.AddRange(["--ro-bind", mount.SourcePath!, mount.DestinationPath]);
                    break;
                case BubblewrapMountKind.Tmpfs:
                    _args.AddRange(["--tmpfs", mount.DestinationPath]);
                    break;
                default:
                    throw new InvalidOperationException($"Unsupported bwrap mount kind: {mount.Kind}");
            }
        }

        _cleanupMountPoints.AddRange(plan.CleanupPaths);
        _filesystemWarnings.AddRange(plan.Warnings);
    }
}

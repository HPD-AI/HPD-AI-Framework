using System.Threading.Channels;
using HPD.Environment.Contracts;
using HPD.Environment.Sandboxing.Network;
using HPD.Environment.Sandboxing.Security;
using Microsoft.Extensions.Logging;

namespace HPD.Environment.Sandboxing.Platforms.Linux;

/// <summary>What the machine a Linux sandbox starts on offers; the default is an ordinary host.</summary>
internal sealed record LinuxSandboxHost
{
    public string Bubblewrap { get; init; } = "bwrap";

    /// <summary>
    /// <c>hpd-sandbox-run</c> in a container, which starts bubblewrap for root with all the users there are. By itself it can only map its own,
    /// and the files of the others could not be written. Null on an ordinary host.
    /// </summary>
    public string? UserMapper { get; init; }

    /// <summary>
    /// The user and the group, as numbers, to whom it belongs what a command makes as root, with a <see cref="UserMapper"/>: those of the
    /// project. In the sandbox the two change places, so that the command is root there and the project its own.
    /// </summary>
    public (uint User, uint Group) Owner { get; init; }

    /// <summary>The command that starts bubblewrap with these arguments.</summary>
    /// <param name="arguments">bubblewrap's.</param>
    /// <param name="forOwner">Whether it is for a command, whose files are the <see cref="Owner"/>'s, and not for what belongs to the sandbox.</param>
    public PreparedSandboxCommand StartBubblewrap(IEnumerable<string> arguments, bool forOwner) =>
        UserMapper is null ? new(Bubblewrap, arguments)
            : new(UserMapper, ["--map-users", forOwner ? $"{Owner.User}:{Owner.Group}" : "0:0", Bubblewrap, .. arguments]);

    /// <summary>The path of <see cref="LinuxSandboxInit"/>; null looks for it next to the application.</summary>
    public string? Init { get; init; }

    /// <summary>The home folder of the programs that run in the sandboxes.</summary>
    public string? Home { get; init; } = System.Environment.GetEnvironmentVariable("HOME");

    /// <summary>
    /// Inside a container, which may not mount a fresh <c>/proc</c>: a sandbox sees the container's, read-only, and with it the names of other
    /// processes, but nothing else of them.
    /// </summary>
    public bool InContainer { get; init; }

    /// <summary>
    /// Whether a sandbox in a container keeps the container's process ids, so that <c>/proc</c> is right for it, and has its processes kept
    /// apart by the kernel in another way. Without this it has ids of its own that <c>/proc</c> does not know, and debuggers find no program.
    /// </summary>
    public bool ProcessDomains { get; init; } = LinuxProcessDomain.IsAvailable;
}

/// <summary>
/// The sandbox on Linux. bubblewrap gives a command its own view of the files, processes and network, without the powers root has.
/// <c>hpd-sandbox-init</c> then keeps it from the Unix sockets of others, which no other wall covers, such as that of a container engine.
/// </summary>
/// <remarks>
/// A sandbox that may reach some internet names still has no network: the only way out is <see cref="FilterSockets"/>.
/// </remarks>
internal sealed class LinuxProcessIsolationBackend(
    SandboxIsolationPlan plan,
    IHttpProxyServer? httpProxy,
    ISocks5ProxyServer? socksProxy,
    ILogger? logger = null,
    LinuxSandboxHost? host = null) : ISandboxBackend
{
    // Where a sandbox finds the filter, next to its first process.
    private const string HttpSocket = "/dev/hpd/http";
    private const string SocksSocket = "/dev/hpd/socks";

    // Links to what the sandbox can run by name.
    private const string Programs = "/dev/hpd/programs";
    private const string LoginSettings = "/etc/profile";

    private readonly LinuxSandboxHost _host = host ?? new();
    private readonly DangerousPathScanner _pathScanner = new();
    private readonly BwrapMountPointCleaner _mountPointCleaner = new();
    private readonly string? _init = host?.Init ?? LinuxSandboxInit.Find();
    private readonly Lazy<string?> _loginSettings = new(WriteLoginSettings);
    private readonly FilterSockets? _filter = plan.Network.Mode == NetworkEgressMode.Filtered && httpProxy is not null
        ? new FilterSockets(httpProxy.Port, socksProxy?.Port ?? httpProxy.Port, logger)
        : null;

    public ChannelReader<ProcessIsolationViolation>? Violations => null; // Not supported on Linux

    public Task<ProcessIsolationDependencyCheck> GetDependencyCheckAsync(CancellationToken cancellationToken)
    {
        var issues = new List<ProcessIsolationDependencyIssue>();
        if (!IsInstalled(_host.Bubblewrap))
            issues.Add(ProcessIsolationDependencyIssue.Error("linux.bwrap.missing", "bubblewrap", "bubblewrap (bwrap) is not installed"));
        if (_init is null)
            issues.Add(ProcessIsolationDependencyIssue.Error(
                "linux.init.missing", LinuxSandboxInit.FileName,
                $"{LinuxSandboxInit.FileName}, which comes with the HPD-Environment.Sandboxing package, is not next to the application"));
        return Task.FromResult(ProcessIsolationDependencyCheck.FromIssues(issues));
    }

    public async Task<PreparedSandboxCommand> WrapCommandAsync(
        CommandInvocation command, SandboxIsolationPlan rules, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(rules);
        string init = _init ?? throw new InvalidOperationException($"{LinuxSandboxInit.FileName} is missing.");
        var builder = new BubblewrapBuilder(_host.Bubblewrap);

        // 1. Read-only root: the whole host, or only its system directories (and then no host socket outside them
        // exists for the process; a live socket inside them refuses the view).
        if (rules.Filesystem.RootView == FilesystemRootView.SystemOnly)
        {
            if (LiveSocketInSystemDirectories() is { } socket)
                throw new UnauthorizedAccessException(
                    $"hpd.environment.host-process.system-view-socket: '{socket}' is a live Unix socket inside the system directories a system-only view exposes; refusing to start rather than leave it reachable.");
            builder.WithSystemRoot();
        }
        else
        {
            builder.WithReadOnlyRoot();
        }

        // A private /tmp and /var/tmp, mounted before the writable workspace binds so a workspace beneath /tmp is not
        // shadowed: the unit's own directory, shared by its processes, or a fresh in-memory one for a process outside
        // any unit. The host's /tmp is never bound in (lessons ledger O51).
        if (SandboxPrivateTemp.Read(rules) is { } privateTemp)
        {
            builder.WithBind(SandboxPrivateTemp.Tmp(privateTemp), "/tmp");
            builder.WithBind(SandboxPrivateTemp.VarTmp(privateTemp), "/var/tmp");
        }
        else
        {
            builder.WithTmpfs("/tmp");
            builder.WithTmpfs("/var/tmp");
        }

        // The home folder, which the sandbox reads and changes only for itself. Before what the sandbox was given in it, and what is hidden there.
        var home = rules.Filesystem.RootView == FilesystemRootView.Host && SandboxPrivateTemp.Read(rules) is { } sandbox
            ? await LinuxHomeLayer.OfAsync(sandbox, _host, init, logger, cancellationToken).ConfigureAwait(false)
            : null;
        if (home is not null)
        {
            builder.WithBind(home.Layer, home.Home);
            foreach (string mount in home.MountsInside().Where(static path => Directory.Exists(path) || File.Exists(path)))
                builder.WithReadOnlyBind(mount, mount);
        }

        // 2. Writable paths (user-specified + defaults; the temp directories are private mounts above).
        var writePaths = rules.Filesystem.AllowWritePaths()
            .Concat(SandboxDefaults.DefaultWritePaths.Where(path => path is not ("/tmp" or "/var/tmp" or "/private/tmp")))
            .DefaultIfEmpty(".")
            .Distinct()
            .ToArray();

        // 3. Bubblewrap cannot create bind destinations beneath read-only paths, so only dangerous files that already exist in this
        // workspace are protected.
        var dangerousPaths = rules.Filesystem.DangerousPaths.ProtectSensitiveDefaults is false
            ? []
            : await _pathScanner.GetDangerousPathsAsync(
                command.WorkingDirectory ?? System.Environment.CurrentDirectory,
                allowGitConfig: false,
                cancellationToken).ConfigureAwait(false);

        // 4. In this order: write allows, read denies, write allow rebinds, read allow-backs, and final write denies.
        builder.WithFilesystemPlan(
            writePaths,
            rules.Filesystem.DenyReadPaths().Concat(rules.Filesystem.DangerousPaths.AdditionalDeniedReads.Select(path => path.Value)),
            rules.Filesystem.AllowReadPaths(),
            dangerousPaths
                .Concat(rules.Filesystem.DangerousPaths.AdditionalDeniedWrites.Select(path => path.Value))
                .Concat(rules.Filesystem.DenyWritePaths()));
        _mountPointCleaner.Track(builder.GetCleanupMountPoints());
        foreach (var warning in builder.GetFilesystemWarnings())
            logger?.LogWarning("Linux sandbox filesystem planning warning: {Warning}", warning);

        // 5. Devices, processes and environment.
        builder.WithDevices();
        builder.WithHostNameIsolation();
        builder.WithSharedMemoryIsolation();
        bool ownDomain = _host is { InContainer: true, ProcessDomains: true };
        if (ownDomain)
            builder.WithSurroundingProcesses();
        else
            builder.WithPidIsolation(freshProc: !_host.InContainer);
        if (_host.InContainer)
            builder.WithUserNamespace();
        if (command.WorkingDirectory is { } directory)
            builder.WithWorkingDirectory(directory);
        // /tmp is the private one (above); a host TMPDIR passed through would point outside it.
        builder.WithEnvironmentVariable("TMPDIR", "/tmp");
        builder.WithEnvironmentVariables(rules.Environment.InjectedVariables);

        // 6. Network.
        var start = new List<string> { LinuxSandboxInit.InSandbox };
        if (ownDomain)
            start.Add("--own-domain");
        if (rules.Network.Mode is NetworkEgressMode.Filtered)
        {
            if (_filter is null)
                throw new InvalidOperationException("Internet access by name needs the filter, and it is not running.");
            builder.WithNetworkIsolation();
            builder.WithBind(_filter.HttpSocket, HttpSocket);
            builder.WithBind(_filter.SocksSocket, SocksSocket);
            start.AddRange(["--forward", $"{FilterSockets.HttpPort}", HttpSocket, "--forward", $"{FilterSockets.SocksPort}", SocksSocket]);
            builder.WithEnvironmentVariables(FilterSockets.Environment);
        }
        else if (rules.Network.Mode is NetworkEgressMode.Blocked)
        {
            builder.WithNetworkIsolation();
        }

        // 7. The ports it offers.
        if (command.Ports.Count > 0)
        {
            string owner = SandboxPrivateTemp.Read(rules) ?? throw new InvalidOperationException("Only a process of a sandbox can offer ports.");
            builder.WithBind(Directory.CreateDirectory(SandboxPorts.Folder(owner)).FullName, SandboxPorts.InSandbox);
            foreach (string port in command.Ports.Select(SandboxPorts.Name))
                start.AddRange(["--port", port, $"{SandboxPorts.InSandbox}/{port}"]);
        }

        // 8. Its programs. Links are enough: the kernel resolves them, so a program still finds what lies beside it.
        if (rules.Programs.Count > 0)
        {
            foreach (var program in rules.Programs.Where(static program => File.Exists(program.Path) || Directory.Exists(program.Path)))
            {
                // Also where a folder the command can write to has it, or a private /tmp would hide it.
                builder.WithReadOnlyBind(program.Path, program.Path);
                foreach (var (name, path) in program.Commands)
                    builder.WithLink($"{Programs}/{name}", path);
            }

            start.AddRange(["--programs", Programs]);
            if (_loginSettings.Value is { } settings)
                builder.WithReadOnlyBind(settings, LoginSettings);
        }

        // 9. The command, under the first process.
        builder.WithReadOnlyBind(init, LinuxSandboxInit.InSandbox);
        if (rules.UnixSockets.AllowAll)
            start.Add("--allow-unix-sockets");
        else if (rules.Network.Mode is NetworkEgressMode.Filtered or NetworkEgressMode.Blocked)
            start.Add("--own-unix-sockets"); // Known by the network they were made in, so not where that is the machine's.
        var prepared = _host.StartBubblewrap(builder.BuildCommand([.. start, "--", command.FileName, .. command.ArgumentList]).ArgumentList, forOwner: true);
        return home?.Enter(prepared, init) ?? prepared;
    }

    /// <summary>
    /// The machine's settings for login shells, which on some set PATH anew, with the programs put in front again. Null when it has none.
    /// </summary>
    private static string? WriteLoginSettings()
    {
        var machine = new FileInfo(LoginSettings);
        if (!machine.Exists || machine.LinkTarget is not null)
            return null;
        string file = Path.Combine(Directory.CreateTempSubdirectory("hpd-login-").FullName, "profile");
        File.WriteAllText(file, $"{File.ReadAllText(LoginSettings)}\nPATH=\"{Programs}:$PATH\"\nexport PATH\n");
        File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        return file;
    }

    private static bool IsInstalled(string program) => program.Contains('/')
        ? File.Exists(program)
        : (System.Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Any(directory => File.Exists(Path.Combine(directory, program)));

    /// <summary>
    /// A live Unix socket inside the system directories, or null. Only a socket something listens on can be connected
    /// to, and the kernel lists every bound socket with its path in <c>/proc/&lt;pid&gt;/net/unix</c>, one table per network
    /// namespace: reading the table of every namespace a process here belongs to covers the host and its containers
    /// (a pathname socket is reachable across network namespaces). Instant at any disk size, unlike walking /usr.
    /// Checked at each system-only view, so a socket bound since the last command is still seen.
    /// </summary>
    private static string? LiveSocketInSystemDirectories()
    {
        var roots = BubblewrapBuilder.SystemDirectories
            .Where(path => Directory.Exists(path) && new FileInfo(path).LinkTarget is null)
            .Select(path => path + "/")
            .ToArray();
        var tables = new List<string> { "/proc/net/unix" };
        var namespaces = new HashSet<string>(StringComparer.Ordinal);
        foreach (var process in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(process), out _)) continue;
            try
            {
                if (new FileInfo(Path.Combine(process, "ns", "net")).LinkTarget is { } netns && namespaces.Add(netns))
                    tables.Add(Path.Combine(process, "net", "unix"));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        foreach (var table in tables)
        {
            string[] lines;
            try { lines = File.ReadAllLines(table); }
            catch (IOException) { continue; }
            catch (UnauthorizedAccessException) { continue; }
            foreach (var line in lines.Skip(1))
            {
                // Num RefCount Protocol Flags Type St Inode [Path]; abstract sockets start with '@', pathname ones with '/'.
                var fields = line.Split(' ', 8, StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length == 8 && fields[7].StartsWith('/') && roots.Any(root => fields[7].StartsWith(root, StringComparison.Ordinal)))
                    return fields[7];
            }
        }
        return null;
    }

    public async ValueTask DisposeAsync()
    {
        if (_filter is not null)
            await _filter.DisposeAsync().ConfigureAwait(false);
        if (_loginSettings is { IsValueCreated: true, Value: { } settings })
            Directory.Delete(Path.GetDirectoryName(settings)!, recursive: true);
        _mountPointCleaner.ForceCleanup();
    }
}

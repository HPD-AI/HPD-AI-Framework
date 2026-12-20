using System.Threading.Channels;
using HPD.Environment.HostProcess.Network;
using HPD.Environment.HostProcess.Platforms.Linux.Seccomp;
using HPD.Environment.HostProcess.ProcessIsolation;
using HPD.Environment.HostProcess.Security;
using HPD.Environment.Contracts;
using Microsoft.Extensions.Logging;

namespace HPD.Environment.HostProcess.Platforms.Linux;

/// <summary>
/// Linux sandbox using bubblewrap (bwrap) with network isolation via Unix socket bridges
/// and seccomp filtering to block Unix socket creation.
/// </summary>
/// <remarks>
/// <para><b>Architecture:</b></para>
/// <code>
/// ┌─────────────────────────────────────────────────────────────────┐
/// │ HOST                                                            │
/// │  ┌─────────────────┐    ┌──────────────────┐                   │
/// │  │ HTTP Proxy      │    │ SOCKS5 Proxy     │                   │
/// │  │ localhost:random│    │ localhost:random │                   │
/// │  └────────┬────────┘    └────────┬─────────┘                   │
/// │           │                      │                              │
/// │  ┌────────▼────────┐    ┌────────▼─────────┐                   │
/// │  │ socat bridge    │    │ socat bridge     │                   │
/// │  │ → Unix socket   │    │ → Unix socket    │                   │
/// │  └────────┬────────┘    └────────┬─────────┘                   │
/// └───────────┼──────────────────────┼──────────────────────────────┘
///             │ bind mount           │ bind mount
/// ┌───────────▼──────────────────────▼──────────────────────────────┐
/// │ SANDBOX (bwrap --unshare-net)                                   │
/// │                                                                  │
/// │  STAGE 1: Setup (no seccomp - can use Unix sockets)            │
/// │  ┌────────────────┐    ┌─────────────────┐                      │
/// │  │ socat listener │    │ socat listener  │                      │
/// │  │ TCP:3128       │    │ TCP:1080        │                      │
/// │  │ → Unix socket  │    │ → Unix socket   │                      │
/// │  └────────────────┘    └─────────────────┘                      │
/// │                                                                  │
/// │  STAGE 2: apply-seccomp (blocks socket(AF_UNIX, ...))          │
/// │  ┌─────────────────────────────────────────┐                    │
/// │  │ USER COMMAND                            │                    │
/// │  │ (isolated network namespace,            │                    │
/// │  │  read-only filesystem,                  │                    │
/// │  │  dangerous paths protected,             │                    │
/// │  │  Unix socket creation BLOCKED)          │                    │
/// │  └─────────────────────────────────────────┘                    │
/// └──────────────────────────────────────────────────────────────────┘
/// </code>
///
/// <para><b>Security Layers:</b></para>
/// <list type="bullet">
/// <item>Network namespace isolation (--unshare-net)</item>
/// <item>PID namespace isolation (--unshare-pid)</item>
/// <item>Read-only root filesystem</item>
/// <item>Dangerous file write protection</item>
/// <item>Seccomp filter blocking Unix socket creation</item>
/// </list>
/// </remarks>
internal sealed class LinuxProcessIsolationBackend : ISandboxBackend
{
    private readonly SandboxIsolationPlan _plan;
    private readonly IHttpProxyServer? _httpProxy;
    private readonly ISocks5ProxyServer? _socksProxy;
    private readonly ILogger? _logger;
    private readonly DangerousPathScanner _pathScanner;
    private readonly SeccompChildProcess _seccompHelper;
    private UnixSocketBridge? _socketBridge;
    private bool _initialized;
    private string? _seccompHelperPath;
    private readonly BwrapMountPointCleaner _mountPointCleaner = new();

    public LinuxProcessIsolationBackend(
        SandboxIsolationPlan plan,
        IHttpProxyServer? httpProxy,
        ISocks5ProxyServer? socksProxy,
        ILogger? logger = null)
    {
        _plan = plan;
        _httpProxy = httpProxy;
        _socksProxy = socksProxy;
        _logger = logger;
        _pathScanner = new DangerousPathScanner();
        _seccompHelper = new SeccompChildProcess(logger, explicitHelperPath: null, allowRuntimeCompilation: true);
    }

    public ChannelReader<ProcessIsolationViolation>? Violations => null; // Not supported on Linux

    public Task<PreparedSandboxCommand> WrapCommandAsync(CommandInvocation command, CancellationToken cancellationToken)
    {
        return WrapShellCommandAsync(
            PosixShellQuoter.RenderCommand(command),
            plan: null,
            command.WorkingDirectory,
            cancellationToken);
    }

    public Task<PreparedSandboxCommand> WrapCommandAsync(
        CommandInvocation command,
        SandboxIsolationPlan plan,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(plan);
        return WrapShellCommandAsync(
            PosixShellQuoter.RenderCommand(command),
            plan,
            command.WorkingDirectory,
            cancellationToken);
    }

    public async Task<string> WrapCommandAsync(string command, CancellationToken cancellationToken)
    {
        var wrapped = await WrapShellCommandAsync(command, cancellationToken);
        return RenderCommand(wrapped);
    }

    public async Task<ProcessIsolationDependencyCheck> GetDependencyCheckAsync(CancellationToken cancellationToken)
    {
        var issues = new List<ProcessIsolationDependencyIssue>();

        // Check for bwrap
        if (!await IsCommandAvailableAsync("bwrap", cancellationToken))
        {
            issues.Add(ProcessIsolationDependencyIssue.Error(
                "linux.bwrap.missing",
                "bubblewrap",
                "bubblewrap (bwrap) is not installed"));
        }

        // Check for socat (needed for network bridging)
        if (_plan.Network.Mode == HPD.Environment.Contracts.NetworkEgressMode.Filtered)
        {
            if (!await UnixSocketBridge.IsSocatAvailableAsync(cancellationToken))
            {
                issues.Add(ProcessIsolationDependencyIssue.Error(
                    "linux.socat.missing",
                    "socat",
                    "socat is not installed (required for network filtering)"));
            }
        }

        // Check for seccomp support (unless AllowAllUnixSockets is true)
        if (!_plan.UnixSockets.AllowAll)
        {
            if (!SeccompFilter.IsSupported)
            {
                issues.Add(ProcessIsolationDependencyIssue.Warning(
                    "linux.seccomp.unsupported",
                    "seccomp",
                    "Seccomp is not supported on this system. Unix socket blocking will be disabled. " +
                    "Set AllowAllUnixSockets=true to suppress this warning."));
            }
            else
            {
                var hasHelper = false;
                try
                {
                    hasHelper = _seccompHelper.TryResolvePrebuiltHelper(out _);
                }
                catch (FileNotFoundException ex)
                {
                    issues.Add(ProcessIsolationDependencyIssue.Warning(
                        "linux.seccomp.helper.invalid",
                        "seccomp",
                        ex.Message));
                }

                if (!hasHelper && !await IsCommandAvailableAsync("gcc", cancellationToken))
                {
                    issues.Add(ProcessIsolationDependencyIssue.Warning(
                        "linux.seccomp.helper.missing",
                        "seccomp",
                        "No pre-built seccomp helper was found and gcc is not installed. " +
                        "Unix socket blocking will be disabled unless a helper is provided or runtime compilation can run."));
                }
            }
        }

        var check = ProcessIsolationDependencyCheck.FromIssues(issues);

        foreach (var error in check.Errors)
            _logger?.LogError("{DependencyError}", error);
        foreach (var warning in check.Warnings)
            _logger?.LogWarning("{DependencyWarning}", warning);

        return check;
    }

    public async Task<bool> CheckDependenciesAsync(CancellationToken cancellationToken) =>
        (await GetDependencyCheckAsync(cancellationToken)).IsAvailable;

    private async Task<PreparedSandboxCommand> WrapShellCommandAsync(string command, CancellationToken cancellationToken)
        => await WrapShellCommandAsync(
            command,
            plan: null,
            workingDirectory: null,
            cancellationToken);

    private async Task<PreparedSandboxCommand> WrapShellCommandAsync(
        string command,
        SandboxIsolationPlan? plan,
        string? workingDirectory,
        CancellationToken cancellationToken)
    {
        // Initialize socket bridge and seccomp helper if needed
        await EnsureInitializedAsync(cancellationToken);

        var builder = new BubblewrapBuilder();
        var effectivePlan = plan ?? _plan;

        // 1. Read-only root: the whole host, or only its system directories (and then no host socket outside them
        // exists for the process; the audit refuses a view that would still hold one).
        if (effectivePlan.Filesystem.RootView == FilesystemRootView.SystemOnly)
        {
            if (SystemRootSockets.Value is { } socket)
                throw new UnauthorizedAccessException(
                    $"hpd.environment.host-process.system-view-socket: '{socket}' is a Unix socket inside the system directories a system-only view exposes; refusing to start rather than leave it reachable.");
            builder.WithSystemRoot();
        }
        else
        {
            builder.WithReadOnlyRoot();
        }

        // A private /tmp and /var/tmp, mounted before the writable workspace binds so a workspace beneath /tmp is not
        // shadowed: the unit's own directory, shared by its processes, or a fresh in-memory one for a process outside
        // any unit. The host's /tmp is never bound in (lessons ledger O51).
        if (HostProcessPrivateTemp.Read(effectivePlan) is { } privateTemp)
        {
            builder.WithBind(HostProcessPrivateTemp.Tmp(privateTemp), "/tmp");
            builder.WithBind(HostProcessPrivateTemp.VarTmp(privateTemp), "/var/tmp");
        }
        else
        {
            builder.WithTmpfs("/tmp");
            builder.WithTmpfs("/var/tmp");
        }

        // 2. Prepare writable paths (user-specified + defaults; the temp directories are private mounts above)
        var writePaths = effectivePlan.Filesystem.AllowWritePaths()
            .Concat(SandboxDefaults.DefaultWritePaths.Where(path => path is not ("/tmp" or "/var/tmp" or "/private/tmp")))
            .DefaultIfEmpty(".")
            .Distinct()
            .ToArray();

        // 3. Add mandatory deny paths (dangerous files)
        // Bubblewrap cannot create bind destinations beneath read-only paths,
        // so protect only dangerous paths that already exist in this workspace.
        var dangerousPaths = effectivePlan.Filesystem.DangerousPaths.ProtectSensitiveDefaults is false
            ? []
            : await _pathScanner.GetDangerousPathsAsync(
                workingDirectory ?? System.Environment.CurrentDirectory,
                allowGitConfig: false,
                cancellationToken);

        var deniedReads = effectivePlan.Filesystem.DenyReadPaths()
            .Concat(effectivePlan.Filesystem.DangerousPaths.AdditionalDeniedReads.Select(path => path.Value))
            .ToArray();

        var allowedReads = effectivePlan.Filesystem.AllowReadPaths();

        var deniedWrites = dangerousPaths
            .Concat(effectivePlan.Filesystem.DangerousPaths.AdditionalDeniedWrites.Select(path => path.Value))
            .Concat(effectivePlan.Filesystem.DenyWritePaths());

        // 5. Apply filesystem policy in reference-sensitive order:
        // write allows, read denies, write allow rebinds, read allow-backs,
        // and final write denies.
        builder.WithFilesystemPlan(
            writePaths,
            deniedReads,
            allowedReads,
            deniedWrites);
        _mountPointCleaner.Track(builder.GetCleanupMountPoints());
        foreach (var warning in builder.GetFilesystemWarnings())
            _logger?.LogWarning("Linux sandbox filesystem planning warning: {Warning}", warning);

        _logger?.LogDebug("Protected {Count} dangerous paths", dangerousPaths.Count);

        // 6. Essential system access
        builder.WithDevices();

        // 7. PID/proc isolation. In weaker nested mode, keep the reference-style
        // user namespace and host /proc bind instead of dropping proc handling.
        builder.WithPidIsolation(mountProc: true);

        // 8. Pass through safe environment variables
        builder.WithSafeEnvironmentVariables();
        // /tmp is the private one (above); a host TMPDIR passed through would point outside it.
        builder.WithEnvironmentVariable("TMPDIR", "/tmp");
        builder.WithEnvironmentVariables(effectivePlan.Environment.InjectedVariables);

        // 9. Network isolation and proxy setup
        var needsNetwork = effectivePlan.Network.Mode == HPD.Environment.Contracts.NetworkEgressMode.Filtered;
        var shell = GetShellPath();

        if (needsNetwork && _socketBridge != null)
        {
            // Isolate network namespace
            builder.WithNetworkIsolation();

            // Bind Unix sockets into the sandbox
            var socketPaths = new List<string>();
            if (_socketBridge.HttpSocketPath != null)
                socketPaths.Add(_socketBridge.HttpSocketPath);
            if (_socketBridge.SocksSocketPath != null)
                socketPaths.Add(_socketBridge.SocksSocketPath);

            builder.WithUnixSocketBinds(socketPaths);

            // Set proxy environment variables
            var proxyEnv = _socketBridge.GetProxyEnvironmentVariables();
            builder.WithEnvironmentVariables(proxyEnv);

            // Build command with setup script for internal socat listeners
            var setupScript = _socketBridge.GetSandboxSetupScript();

            // Use seccomp if available and not disabled
            if (_seccompHelperPath != null && !AllowAllUnixSockets(plan))
            {
                // Bind the seccomp helper into the sandbox
                builder.WithUnixSocketBinds([_seccompHelperPath]);

                _logger?.LogDebug("Using seccomp to block Unix socket creation");
                return builder.BuildWithSeccompCommand(setupScript, command, _seccompHelperPath, shell);
            }
            else
            {
                _logger?.LogDebug("Running without seccomp (Unix sockets allowed)");
                return builder.BuildWithSetupCommand(setupScript, command, shell);
            }
        }
        else if (effectivePlan.Network.Mode == HPD.Environment.Contracts.NetworkEgressMode.Blocked)
        {
            // No network allowed at all
            builder.WithNetworkIsolation();
        }

        // For non-network cases, still apply seccomp if available
        if (_seccompHelperPath != null && !AllowAllUnixSockets(plan))
        {
            builder.WithUnixSocketBinds([_seccompHelperPath]);
            var seccompCommand = $"{QuoteArg(_seccompHelperPath)} {shell} -c {QuoteArg(command)}";
            return builder.BuildCommand(seccompCommand, shell);
        }

        return builder.BuildCommand(command, shell);
    }

    private async Task EnsureInitializedAsync(CancellationToken cancellationToken)
    {
        if (_initialized) return;

        var needsNetwork = _plan.Network.Mode == HPD.Environment.Contracts.NetworkEgressMode.Filtered;

        // Initialize network bridge if needed
        if (needsNetwork)
        {
            // Determine proxy ports - use external if configured, otherwise use internal
            int httpPort;
            int socksPort;

            if (_httpProxy != null)
            {
                httpPort = _httpProxy.Port;
            }
            else
            {
                _logger?.LogWarning("Network requested but no HTTP proxy available");
                return;
            }

            socksPort = _socksProxy?.Port ?? httpPort;

            _socketBridge = new UnixSocketBridge(_logger);
            await _socketBridge.InitializeAsync(httpPort, socksPort, cancellationToken);

            _logger?.LogInformation(
                "Linux sandbox initialized with network bridges: HTTP={Http}, SOCKS={Socks}",
                _socketBridge.HttpSocketPath,
                _socketBridge.SocksSocketPath);
        }

        // Initialize seccomp helper if needed and available.
        if (!_plan.UnixSockets.AllowAll && !SeccompFilter.IsSupported)
        {
            _logger?.LogWarning(
                "Seccomp is not supported on this system. Unix socket blocking is degraded.");
        }
        else if (!_plan.UnixSockets.AllowAll)
        {
            try
            {
                _seccompHelperPath = await _seccompHelper.EnsureHelperAsync(cancellationToken);
                _logger?.LogInformation("Seccomp helper ready: {Path}", _seccompHelperPath);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex,
                    "Failed to initialize seccomp helper. Unix socket blocking will be disabled.");
                _seccompHelperPath = null;
            }
        }

        _initialized = true;
    }

    private static string QuoteArg(string arg)
    {
        return $"'{arg.Replace("'", "'\\''")}'";
    }

    private static string RenderCommand(PreparedSandboxCommand command)
    {
        return $"{command.FileName} {string.Join(" ", command.ArgumentList.Select(PosixShellQuoter.Quote))}";
    }

    private static string GetShellPath()
    {
        // Try to find a suitable shell
        var shells = new[] { "/bin/bash", "/bin/sh", "/usr/bin/bash", "/usr/bin/sh" };
        foreach (var shell in shells)
        {
            if (File.Exists(shell))
                return shell;
        }
        return "/bin/sh";
    }

    /// <summary>
    /// The first Unix socket in the system directories, or null: checked once per process. Standard systems keep none
    /// there (sockets live in /run, /var, /tmp and homes); a view with one would not be airtight.
    /// </summary>
    private static readonly Lazy<string?> SystemRootSockets = new(() =>
    {
        var roots = BubblewrapBuilder.SystemDirectories
            .Where(path => Directory.Exists(path) && new FileInfo(path).LinkTarget is null)
            .ToArray();
        var start = new System.Diagnostics.ProcessStartInfo("find") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var root in roots) start.ArgumentList.Add(root);
        foreach (var argument in new[] { "-xdev", "-type", "s", "-print", "-quit" }) start.ArgumentList.Add(argument);
        using var find = System.Diagnostics.Process.Start(start)
            ?? throw new InvalidOperationException("hpd.environment.host-process.system-view-audit: find could not be started.");
        var found = find.StandardOutput.ReadToEnd().Trim();
        find.WaitForExit();
        return found.Length > 0 ? found.Split('\n')[0] : null;
    }, LazyThreadSafetyMode.ExecutionAndPublication);

    private bool AllowAllUnixSockets(SandboxIsolationPlan? plan) =>
        plan?.UnixSockets.AllowAll ?? _plan.UnixSockets.AllowAll;

    private static async Task<bool> IsCommandAvailableAsync(string command, CancellationToken cancellationToken)
    {
        try
        {
            var process = new System.Diagnostics.Process
            {
                StartInfo = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "which",
                    Arguments = command,
                    RedirectStandardOutput = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                }
            };
            process.Start();
            await process.WaitForExitAsync(cancellationToken);
            return process.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_socketBridge != null)
        {
            await _socketBridge.DisposeAsync();
            _socketBridge = null;
        }

        _seccompHelper.Dispose();
        _mountPointCleaner.ForceCleanup();
    }
}

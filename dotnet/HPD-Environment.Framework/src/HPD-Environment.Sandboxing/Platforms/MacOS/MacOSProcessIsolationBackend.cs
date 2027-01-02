using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using HPD.Environment.Contracts;
using HPD.Environment.Sandboxing.Network;
using HPD.Environment.Sandboxing.Security;
using HPD.Environment.Sandboxing.State;
using Microsoft.Extensions.Logging;

namespace HPD.Environment.Sandboxing.Platforms.MacOS;

/// <summary>
/// Enhanced macOS sandbox using sandbox-exec (Apple Seatbelt).
/// </summary>
/// <remarks>
/// <para><b>Improvements over base implementation:</b></para>
/// <list type="bullet">
/// <item>Glob pattern support via regex conversion</item>
/// <item>Move-blocking rules to prevent bypass via mv/rename</item>
/// <item>Automatic dangerous file protection</item>
/// <item>Better violation monitoring with command correlation</item>
/// </list>
/// </remarks>
internal sealed class MacOSProcessIsolationBackend : ISandboxBackend
{
    private readonly SandboxIsolationPlan _plan;
    private readonly IHttpProxyServer? _httpProxy;
    private readonly ISocks5ProxyServer? _socksProxy;
    private readonly ILogger? _logger;
    private readonly Channel<ProcessIsolationViolation> _violationChannel;
    private readonly ProcessIsolationViolationStore _violationStore;
    private readonly string _sessionSuffix;
    private Process? _logStreamProcess;

    public MacOSProcessIsolationBackend(
        SandboxIsolationPlan plan,
        IHttpProxyServer? httpProxy,
        ISocks5ProxyServer? socksProxy,
        ILogger? logger = null)
    {
        _plan = plan;
        _httpProxy = httpProxy;
        _socksProxy = socksProxy;
        _logger = logger;
        _violationChannel = Channel.CreateUnbounded<ProcessIsolationViolation>();
        _violationStore = new ProcessIsolationViolationStore();
        _sessionSuffix = $"_{GenerateSessionId()}_SBX";
    }

    public ChannelReader<ProcessIsolationViolation>? Violations =>
        _plan.Violations.Action is not ProcessViolationAction.ProviderDefault ? _violationChannel.Reader : null;

    internal ProcessIsolationViolationStore ViolationStore => _violationStore;

    public Task<ProcessIsolationDependencyCheck> GetDependencyCheckAsync(CancellationToken cancellationToken)
    {
        var errors = new List<string>();
        var warnings = new List<string>();

        if (!File.Exists("/usr/bin/sandbox-exec"))
            errors.Add("/usr/bin/sandbox-exec is not available");

        if (_plan.Violations.Action is not ProcessViolationAction.ProviderDefault && !File.Exists("/usr/bin/log"))
            warnings.Add("/usr/bin/log is not available; macOS violation monitoring will be disabled");

        foreach (var error in errors)
            _logger?.LogError("{DependencyError}", error);
        foreach (var warning in warnings)
            _logger?.LogWarning("{DependencyWarning}", warning);

        return Task.FromResult(new ProcessIsolationDependencyCheck
        {
            Errors = errors,
            Warnings = warnings,
        });
    }

    public Task<PreparedSandboxCommand> WrapCommandAsync(
        CommandInvocation command,
        SandboxIsolationPlan plan,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(plan);
        cancellationToken.ThrowIfCancellationRequested();

        var shellCommand = PosixShellQuoter.RenderCommand(command);
        var logTag = GenerateLogTag(shellCommand);

        // Build the profile
        var builder = new SeatbeltProfileBuilder(logTag);

        var dangerousPaths = plan.Filesystem.DangerousPaths.ProtectSensitiveDefaults is false
            ? []
            : GetMandatoryDenyPatterns(command.WorkingDirectory).ToList();

        // The execution unit's temp directory, which TMPDIR points at. Seatbelt cannot put it at /tmp as the Linux
        // sandbox does, and many programs name /tmp themselves, so the shared temp areas stay open beside it.
        var privateTemp = SandboxPrivateTemp.Read(plan);
        // In another account's GUI session (ProcessInteractivePolicy.SessionAccount) the process is an AppKit app or
        // its helper: it needs the window server and the services AppKit looks up, and it writes its own account's
        // per-user temp and cache directories (under /private/var/folders, each its owner's alone).
        if (plan.Interactive.SessionAccount is not null)
        {
            builder.AllowGuiSession();
            builder.AllowWrite("/private/var/folders");
        }
        builder.AllowWrite(SandboxDefaults.DefaultWritePaths);
        if (privateTemp is not null)
            builder.AllowWrite(privateTemp).KeepOutOfOtherUnits(privateTemp);
        builder.WithFilesystemPlan(
            plan.Filesystem,
            dangerousPaths.Concat(plan.Filesystem.DangerousPaths.AdditionalDeniedWrites.Select(path => path.Value)));

        if (plan.Filesystem.DangerousPaths.ProtectSensitiveDefaults)
            builder.DenyRead(SandboxDefaults.SensitiveDirectories);

        builder.DenyRead(plan.Filesystem.DangerousPaths.AdditionalDeniedReads.Select(path => path.Value));

        // 4. Configure network
        var hasNetwork = plan.Network.Mode == NetworkEgressMode.Filtered;

        // Use external proxy ports if configured, otherwise use internal
        var httpProxyPort = _httpProxy?.Port;
        var socksProxyPort = _socksProxy?.Port;

        builder.WithNetwork(
            allowed: hasNetwork ||
                plan.Network.Mode == NetworkEgressMode.Unrestricted,
            httpProxyPort: httpProxyPort,
            socksProxyPort: socksProxyPort);

        // Go and .NET ask it whether a certificate is good. It can be made to fetch addresses for a program, past the filter, so a sandbox that
        // may not reach all of the internet does without.
        if (plan.Network.Mode == NetworkEgressMode.Unrestricted)
            builder.AllowTrustdLookup();

        if (plan.Interactive.AllowLocalBinding)
            builder.AllowLocalBinding();

        if (plan.Interactive.AllowPty)
            builder.AllowPty();

        builder.AllowMachLookup(plan.Interactive.AllowedMachLookups);
        builder.AllowMachNames(plan.Interactive.OwnMachNames);
        builder.AllowApps(plan.Interactive.Apps, privateTemp);
        builder.AllowOwnPorts(plan.Interactive.OwnPorts);

        // 4b. Configure Unix socket access
        if (plan.UnixSockets.AllowAll)
        {
            builder.AllowAllUnixSockets();
        }
        else if (plan.UnixSockets.AllowedSockets.Count > 0)
        {
            builder.AllowUnixSockets(plan.UnixSockets.AllowedUnixSocketPaths());
        }
        if (privateTemp is not null)
            builder.AllowUnixSocketsIn(SandboxPrivateTemp.Tmp(privateTemp));

        // 5. Build profile
        var profile = builder.Build();

        // 6. Build environment variables
        var environment = new Dictionary<string, string>(BuildEnvironment(plan));
        if (privateTemp is not null)
            environment["TMPDIR"] = SandboxPrivateTemp.Tmp(privateTemp) + "/";

        // 7. Get shell
        var shell = GetShellPath();

        // 8. Build final command. Inline -p avoids temp profile lifecycle leaks.
        var wrappedCommand = new PreparedSandboxCommand(
            "sandbox-exec",
            ["-p", profile, shell, "-c", shellCommand],
            environment);

        // 9. Start violation monitoring if enabled
        if (plan.Violations.Action is not ProcessViolationAction.ProviderDefault && _logStreamProcess == null)
        {
            StartViolationMonitoring();
        }

        _logger?.LogDebug(
            "Created macOS sandbox profile with {WriteCount} write paths, {DenyCount} deny paths",
            plan.Filesystem.AllowWritePaths().Count + SandboxDefaults.DefaultWritePaths.Count,
            dangerousPaths.Count);

        return Task.FromResult(wrappedCommand);
    }

    private IReadOnlyDictionary<string, string> BuildEnvironment(SandboxIsolationPlan plan)
    {
        var environment = new Dictionary<string, string>
        {
            ["SANDBOX_RUNTIME"] = "1"
        };

        // Determine proxy ports - use external if configured, otherwise use internal
        var httpProxyPort = _httpProxy?.Port;
        var socksProxyPort = _socksProxy?.Port;

        // Proxy environment variables
        if (httpProxyPort.HasValue)
        {
            foreach (var (name, value) in ProxyVariables.At(httpProxyPort.Value))
                environment[name] = value;
            // .NET otherwise writes this machine's address as one of IPv6, which the profile does not know as "localhost". All that goes out goes
            // through the filter, so nothing is lost.
            environment["DOTNET_SYSTEM_NET_DISABLEIPV6"] = "1";
        }

        if (socksProxyPort.HasValue)
        {
            var socksProxy = $"socks5h://127.0.0.1:{socksProxyPort.Value}";
            environment["ALL_PROXY"] = socksProxy;
            environment["all_proxy"] = socksProxy;
        }

        foreach (var (key, value) in plan.Environment.InjectedVariables)
            environment[key] = value;

        return environment;
    }

    /// <summary>
    /// Gets mandatory deny patterns using globs (no filesystem scanning needed on macOS).
    /// </summary>
    private IEnumerable<string> GetMandatoryDenyPatterns(string? workingDirectory)
    {
        var cwd = workingDirectory ?? System.Environment.CurrentDirectory;
        var patterns = new List<string>();

        // Dangerous files in CWD and subtree
        foreach (var file in SandboxDefaults.DangerousFiles)
        {
            patterns.Add(Path.Combine(cwd, file));
            patterns.Add($"**/{file}");
        }

        // Dangerous directories
        foreach (var dir in SandboxDefaults.DangerousDirectories)
        {
            patterns.Add(Path.Combine(cwd, dir));
            patterns.Add($"**/{dir}/**");
        }

        // Git hooks always protected
        patterns.Add(Path.Combine(cwd, ".git/hooks"));
        patterns.Add("**/.git/hooks/**");

        // Git config conditionally protected
        patterns.Add(Path.Combine(cwd, ".git/config"));
        patterns.Add("**/.git/config");

        return patterns.Distinct();
    }

    private void StartViolationMonitoring()
    {
        _logStreamProcess = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "log",
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };
        _logStreamProcess.StartInfo.ArgumentList.Add("stream");
        _logStreamProcess.StartInfo.ArgumentList.Add("--predicate");
        _logStreamProcess.StartInfo.ArgumentList.Add($"eventMessage ENDSWITH \"{_sessionSuffix}\"");

        _logStreamProcess.OutputDataReceived += (sender, e) =>
        {
            if (e.Data != null && e.Data.Contains("deny"))
            {
                var violation = ParseViolation(e.Data);
                if (violation != null && !ShouldIgnoreViolation(violation))
                {
                    _violationStore.Add(violation);
                    _violationChannel.Writer.TryWrite(violation);
                }
            }
        };

        _logStreamProcess.Start();
        _logStreamProcess.BeginOutputReadLine();

        _logger?.LogDebug("Started macOS sandbox log monitor with session suffix: {Suffix}", _sessionSuffix);
    }

    private ProcessIsolationViolation? ParseViolation(string logLine)
    {
        // Extract the sandbox violation details
        var sandboxIndex = logLine.IndexOf("Sandbox:", StringComparison.Ordinal);
        if (sandboxIndex == -1) return null;

        var details = logLine[(sandboxIndex + 8)..].Trim();

        // Determine violation type
        ProcessIsolationViolationType type;
        if (details.Contains("file-read"))
            type = ProcessIsolationViolationType.FilesystemRead;
        else if (details.Contains("file-write"))
            type = ProcessIsolationViolationType.FilesystemWrite;
        else if (details.Contains("network"))
            type = ProcessIsolationViolationType.NetworkAccess;
        else
            return null;

        // Extract path if present
        string? path = null;
        var pathMatch = System.Text.RegularExpressions.Regex.Match(details, @"(?:subpath|literal|regex)\s+""([^""]+)""");
        if (pathMatch.Success)
            path = pathMatch.Groups[1].Value;

        return new ProcessIsolationViolation
        {
            Type = type,
            Message = details,
            Path = path,
            Timestamp = DateTimeOffset.UtcNow
        };
    }

    private bool ShouldIgnoreViolation(ProcessIsolationViolation violation)
    {
        // Filter out noisy system violations
        if (violation.Message.Contains("mDNSResponder") ||
            violation.Message.Contains("com.apple.diagnosticd") ||
            violation.Message.Contains("com.apple.analyticsd"))
        {
            return true;
        }

        // Check user-configured ignore patterns
        if (_plan.Violations.IgnorePatterns.Count > 0)
        {
            foreach (var pattern in _plan.Violations.IgnorePatterns)
            {
                if (System.Text.RegularExpressions.Regex.IsMatch(violation.Message, pattern) ||
                    (violation.Path != null && System.Text.RegularExpressions.Regex.IsMatch(violation.Path, pattern)))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private string GenerateLogTag(string command)
    {
        var truncated = command.Length > 100 ? command[..100] : command;
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(truncated));
        return $"CMD64_{encoded}_END{_sessionSuffix}";
    }

    private static string GenerateSessionId()
    {
        return Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();
    }

    private static string GetShellPath()
    {
        var shell = System.Environment.GetEnvironmentVariable("SHELL");
        if (!string.IsNullOrEmpty(shell) && File.Exists(shell))
            return shell;

        return "/bin/zsh"; // macOS default
    }

    public async ValueTask DisposeAsync()
    {
        if (_logStreamProcess != null)
        {
            try
            {
                _logStreamProcess.Kill();
                await _logStreamProcess.WaitForExitAsync();
            }
            catch { }
            finally
            {
                _logStreamProcess.Dispose();
            }
        }

        _violationChannel.Writer.Complete();
    }
}
